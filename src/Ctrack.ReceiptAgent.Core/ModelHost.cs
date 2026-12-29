namespace Ctrack.ReceiptAgent;

/// <summary>What was asked for in the app; null means "as in agent.json".</summary>
/// <param name="Graphics">Use the graphics card, if there is one.</param>
/// <param name="Large">The larger model (<see cref="LargeModel"/>), once it is here.</param>
public sealed record ModelSettings(int? Threads, int? ContextSize, bool Graphics = false, bool Large = false);

/// <summary>Owns the local model; restarts it when settings that need a restart change.</summary>
public interface IModelHost : IAsyncDisposable
{
    IReceiptModel Model { get; }
    string ModelName { get; }
    /// <summary>The model can be asked. False once its process has ended; a server that somebody else runs is never missed.</summary>
    bool IsRunning { get; }
    /// <summary>It runs, but not as asked for, and could now: the large model has arrived. <see cref="EnsureRunningAsync"/> changes that.</summary>
    bool Outdated => false;
    /// <summary>The graphics card in use; null while the processor does the work.</summary>
    string? Device => null;
    /// <summary>What a person should know about the model, such as how far a download is.</summary>
    string? Note => null;
    Task ApplyAsync(ModelSettings settings, CancellationToken ct);
    /// <summary>Restarts the local model if it has stopped (crashed, killed), or is outdated.</summary>
    Task EnsureRunningAsync(CancellationToken ct);
}

public sealed class LlamaModelHost(AgentConfig config, TextWriter log) : IModelHost
{
    /// <summary>What the model is started with: only what is possible now.</summary>
    private readonly record struct Plan(int Threads, int Context, bool Graphics, bool Large);

    public const string NoCard = "No graphics card that can be used was found; the processor is used.",
        CardFailed = "The model could not run on the graphics card; the processor is used. It is tried again within an hour.",
        LargeFailed = "The large model could not be started, perhaps for lack of memory; the standard model is used. It is tried again within an hour.",
        NotHere = "The large model is not on this computer. Run \"ctrack-agent model download\" in the agent's folder. The standard model is used until then.";

    /// <summary>Kept until its process has really ended, so that a model that can't be ended is not forgotten.</summary>
    private LlamaServer? _server;
    private IReceiptModel? _model;
    private Plan _running;
    private ModelSettings? _wanted;
    private DateTime _noGraphicsBefore = DateTime.MinValue, _noLargeBefore = DateTime.MinValue;
    private string? _graphicsNote, _largeNote;
    private volatile string? _downloadNote;
    private CancellationTokenSource? _download;
    private Task _downloading = Task.CompletedTask;

    internal ModelProcess Process { get; init; } = new();
    internal LargeModel Large { get; init; } = LargeModel.Current;
    internal HttpMessageHandler? Downloads { get; init; }
    /// <summary>The pause after a failed download, and how long the graphics card or the large model is left alone after a failure.</summary>
    internal TimeSpan DownloadPause { get; init; } = TimeSpan.FromMinutes(5);
    internal TimeSpan CarefulPause { get; init; } = TimeSpan.FromHours(1);

    private bool External => config.Llama.ExternalUrl is { Length: > 0 };
    public bool IsRunning => _server is { IsRunning: true };
    public bool Outdated => IsRunning && _wanted is { } wanted && Possible(wanted) != _running;
    public IReceiptModel Model => _model ?? throw new InvalidOperationException("The model is not started");
    public string ModelName => Path.GetFileNameWithoutExtension(External ? config.Llama.ExternalUrl : _running.Large ? Large.Model.Path : config.Llama.Model)!;
    public string? Device => IsRunning ? _server!.Device : null;
    public string? Note => string.Join('\n', new[] { _graphicsNote, _largeNote, _downloadNote }.OfType<string>()) is { Length: > 0 } note ? note : null;

    private Plan Possible(ModelSettings s) => new(s.Threads ?? config.Llama.Threads, s.ContextSize ?? config.Llama.ContextSize,
        s.Graphics && !External && DateTime.UtcNow >= _noGraphicsBefore, s.Large && !External && DateTime.UtcNow >= _noLargeBefore && Large.IsHere(config));

    public async Task ApplyAsync(ModelSettings settings, CancellationToken ct)
    {
        if (settings.Graphics != _wanted?.Graphics) (_noGraphicsBefore, _graphicsNote) = (DateTime.MinValue, null);
        if (settings.Large != _wanted?.Large) (_noLargeBefore, _largeNote) = (DateTime.MinValue, null);
        _wanted = settings;
        KeepDownloading(settings.Large && !External && !Large.IsHere(config));
        if (IsRunning)
        {
            if (!Outdated) return;
            log.WriteLine("Model settings changed; restarting the local model.");
        }
        await StartAsync(Possible(settings), ct);
    }

    /// <summary>With the settings last asked for, also when the model failed to start with them before.</summary>
    public async Task EnsureRunningAsync(CancellationToken ct)
    {
        if (_wanted is not { } wanted) return;
        if (Outdated) log.WriteLine("The local model can now run as chosen; restarting it.");
        else if (IsRunning) return;
        else
        {
            log.WriteLine("The local model is not running; starting it again.");
            // Ended in the middle of its work on the card (its memory, its driver, the computer slept): the receipt is read, only slower.
            if (_server?.Device is not null) LeaveTheCard();
        }
        await StartAsync(Possible(wanted), ct);
    }

    private void LeaveTheCard()
    {
        (_noGraphicsBefore, _graphicsNote) = (DateTime.UtcNow + CarefulPause, CardFailed);
        log.WriteLine($"{DateTime.Now:HH:mm:ss} {CardFailed}");
    }

    private async Task StartAsync(Plan plan, CancellationToken ct)
    {
        await StopAsync(); // when the old one can't be ended this throws: no second model beside it
        if (plan.Large && !await GenuineAsync(ct)) plan = plan with { Large = false };
        string? card = null;
        if (plan.Graphics)
        {
            card = await LlamaServer.CardAsync(config, ct);
            _graphicsNote = card is null ? NoCard : null;
            if (card is null) log.WriteLine($"{DateTime.Now:HH:mm:ss} {NoCard}");
        }
        // What was chosen on top is given up one after the other; the standard model on the processor has to run.
        if (card is not null)
        {
            if (await TryAsync("on the graphics card", plan, card)) { if (plan.Large) _largeNote = null; return; }
            LeaveTheCard();
            plan = plan with { Graphics = false };
        }
        if (plan.Large)
        {
            if (await TryAsync("as the large one", plan, null)) { _largeNote = null; return; }
            (_noLargeBefore, _largeNote) = (DateTime.UtcNow + CarefulPause, LargeFailed);
            plan = plan with { Large = false };
        }
        await LaunchAsync(plan, null, ct);

        async Task<bool> TryAsync(string how, Plan with, string? on)
        {
            try { await LaunchAsync(with, on, ct); return true; }
            catch (Exception ex) when (_server is null && !ct.IsCancellationRequested) // its process is gone, so another may start
            {
                log.WriteLine($"{DateTime.Now:HH:mm:ss} the model did not start {how}: {ex.Message}");
                return false;
            }
        }
    }

    /// <summary>False: something else had taken its place. It is downloaded again.</summary>
    private async Task<bool> GenuineAsync(CancellationToken ct)
    {
        try
        {
            if (await Large.IsGenuineAsync(config, ct)) return true;
            log.WriteLine($"{DateTime.Now:HH:mm:ss} the files of the large model are not the expected ones; they are downloaded again");
            KeepDownloading(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) // it can be neither read nor deleted
        {
            (_noLargeBefore, _largeNote) = (DateTime.UtcNow + CarefulPause, LargeFailed);
        }
        return false;
    }

    private async Task LaunchAsync(Plan plan, string? card, CancellationToken ct)
    {
        (config.Llama.Threads, config.Llama.ContextSize) = (plan.Threads, plan.Context);
        _server = LlamaServer.Launch(config, log, Process, plan.Large ? Large : null, card);
        try { await _server.WaitUntilReadyAsync(log, ct); }
        catch
        {
            // Also when the agent is stopped while the model loads: don't leave llama-server running.
            try { await StopAsync(); }
            catch (Exception ex) { log.WriteLine($"The local model's process could not be ended ({ex.GetType().Name}); that is tried again before the next start."); }
            throw;
        }
        _model = new LlamaReceiptModel(LlamaReceiptModel.Client(_server.BaseAddress), contextSize: plan.Context);
        _running = plan;
    }

    // ---------- the large model ----------

    /// <summary>In the background, while the standard model goes on reading. When it is here, <see cref="Outdated"/> says so.</summary>
    private void KeepDownloading(bool wanted)
    {
        if (_downloading.IsCompleted) _download = null;
        if (wanted == _download is not null) return;
        _download?.Cancel();
        (_download, _downloadNote) = (null, null);
        if (!wanted) return;
        _download = new CancellationTokenSource();
        _downloading = DownloadAsync(_download.Token);
    }

    private async Task DownloadAsync(CancellationToken ct)
    {
        await Task.Yield();
        void Say(string? note) { if (!ct.IsCancellationRequested) _downloadNote = note; }
        log.WriteLine($"{DateTime.Now:HH:mm:ss} downloading the large model ({Large.Name})");
        try
        {
            while (!Large.IsHere(config)) // also when somebody puts it there with the command
            {
                try
                {
                    Say("Downloading the large model (about 7 GB). The standard model is used until then.");
                    await Large.DownloadAsync(config, (file, there, all) =>
                    {
                        if (file == Large.Model) Say($"Downloading the large model: {there * 100 / Math.Max(1, all)} % of {all / 1e9:0.0} GB. The standard model is used until then.");
                    }, ct, Downloads);
                    log.WriteLine($"{DateTime.Now:HH:mm:ss} the large model is here");
                    break;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // The background service may not write into the folder: then only a person can.
                    Say(ex is UnauthorizedAccessException || ex is IOException and not LargeModel.NoRoomException && !CanWrite() ? NotHere
                        : ex is LargeModel.NoRoomException ? ex.Message : "The large model could not be downloaded yet; it is tried again. The standard model is used until then.");
                    log.WriteLine($"{DateTime.Now:HH:mm:ss} the large model was not downloaded ({ex.GetType().Name}); trying again in {DownloadPause.TotalMinutes:0} min");
                }
                await Task.Delay(DownloadPause, ct);
            }
            Say(null);
        }
        catch (OperationCanceledException) { }
    }

    private bool CanWrite()
    {
        var test = config.Resolve(Large.Model.Path) + ".test";
        try { File.WriteAllText(test, ""); File.Delete(test); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private async ValueTask StopAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
        _server = null;
    }

    public ValueTask DisposeAsync()
    {
        KeepDownloading(false);
        return StopAsync();
    }
}
