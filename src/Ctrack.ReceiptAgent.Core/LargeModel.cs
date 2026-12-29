using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace Ctrack.ReceiptAgent;

/// <summary>A file of a model: where it comes from, where it lies (relative to the agent folder), and what it must be.</summary>
public sealed record ModelFile(string Url, string Path, string Sha256);

/// <summary>
/// The larger model that can be chosen in the app. It doesn't come with the program (7 GB) but is downloaded when it is wanted. What is
/// downloaded is named in agent/large-model.json, which is part of the program: a file that isn't exactly that one is not used.
/// </summary>
public sealed record LargeModel(string Name, ModelFile Model, ModelFile Projector, string[] Arguments)
{
    public static LargeModel Current { get; } = Load();

    private static LargeModel Load()
    {
        using var file = typeof(LargeModel).Assembly.GetManifestResourceStream("large-model.json")!;
        return JsonSerializer.Deserialize<LargeModel>(file, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    /// <summary>A file has its name only once it was complete and checked.</summary>
    public bool IsHere(AgentConfig config) => File.Exists(config.Resolve(Model.Path)) && File.Exists(config.Resolve(Projector.Path));

    /// <summary>What was looked at since this program started: a file that hasn't changed isn't read again.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long, DateTime)> Checked = new();

    /// <summary>
    /// Whether the files are the expected ones, before they are given to llama.cpp. The background service, which opens other people's photos,
    /// may write into their folder. Takes some seconds, once. Files that are something else are deleted.
    /// </summary>
    public async Task<bool> IsGenuineAsync(AgentConfig config, CancellationToken ct)
    {
        foreach (var file in new[] { Projector, Model })
        {
            var info = new FileInfo(config.Resolve(file.Path));
            if (!info.Exists) return false;
            if (Checked.TryGetValue(info.FullName, out var before) && before == (info.Length, info.LastWriteTimeUtc)) continue;
            await using (var stream = info.OpenRead())
                if (Is(file, await SHA256.HashDataAsync(stream, ct))) { Checked[info.FullName] = (info.Length, info.LastWriteTimeUtc); continue; }
            info.Delete();
            return false;
        }
        return true;
    }

    private static bool Is(ModelFile file, byte[] hash) => Convert.ToHexStringLower(hash).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Downloads what is missing. Goes on where an earlier try ended. Throws <see cref="IOException"/> or
    /// <see cref="UnauthorizedAccessException"/> when it can't be written here, and <see cref="HttpRequestException"/> when it doesn't arrive.
    /// </summary>
    /// <param name="progress">Bytes there and bytes in all, of the file under way.</param>
    public async Task DownloadAsync(AgentConfig config, Action<ModelFile, long, long> progress, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        // The time limit is for an answer to begin; a file takes as long as it takes, but not without a byte for two minutes.
        using var http = new HttpClient(handler ?? new HttpClientHandler(), disposeHandler: handler is null) { Timeout = TimeSpan.FromMinutes(2) };
        foreach (var file in new[] { Projector, Model })
            if (!File.Exists(config.Resolve(file.Path))) await DownloadAsync(http, file, config.Resolve(file.Path), progress, ct);
    }

    private static async Task DownloadAsync(HttpClient http, ModelFile file, string path, Action<ModelFile, long, long> progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var part = path + ".part";
        // Nobody else gets it meanwhile: two at once would write into each other's file.
        await using (var to = new FileStream(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
            if (to.Length > 0) request.Headers.Range = new RangeHeaderValue(to.Length, null);
            using var answer = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (answer.StatusCode != HttpStatusCode.RequestedRangeNotSatisfiable) // that one means: it is all there
            {
                answer.EnsureSuccessStatusCode();
                if (answer.StatusCode != HttpStatusCode.PartialContent) to.SetLength(0);
                var left = answer.Content.Headers.ContentLength ?? 0;
                var all = to.Length + left;
                if (FreeSpace(Path.GetDirectoryName(Path.GetFullPath(path))!) < left + (1L << 30)) throw new NoRoomException();
                to.Seek(0, SeekOrigin.End);
                await using var from = await answer.Content.ReadAsStreamAsync(ct);
                var buffer = new byte[1 << 20];
                using var silence = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (true)
                {
                    silence.CancelAfter(TimeSpan.FromMinutes(2));
                    int n;
                    try { n = await from.ReadAsync(buffer, silence.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new HttpRequestException("The download stopped."); }
                    if (n == 0) break;
                    await to.WriteAsync(buffer.AsMemory(0, n), ct);
                    progress(file, to.Length, all);
                }
                if (to.Length < all) throw new HttpRequestException("The download broke off.");
            }
            to.Seek(0, SeekOrigin.Begin);
            if (!Is(file, await SHA256.HashDataAsync(to, ct)))
            {
                to.SetLength(0);
                throw new HttpRequestException("The downloaded file is not the expected one.");
            }
        }
        File.Move(part, path, overwrite: true);
        var there = new FileInfo(path);
        Checked[there.FullName] = (there.Length, there.LastWriteTimeUtc);
    }

    /// <summary>As much as there could be where the system doesn't tell, like on a network drive: then writing fails by itself.</summary>
    private static long FreeSpace(string directory)
    {
        try { return new DriveInfo(directory).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return long.MaxValue; }
    }

    /// <summary>The disk is too full for the rest of the file.</summary>
    public sealed class NoRoomException() : IOException("There is not enough free disk space for the large model (about 7 GB). The standard model is used.");
}
