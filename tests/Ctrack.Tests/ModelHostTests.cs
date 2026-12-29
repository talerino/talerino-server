using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Ctrack.ReceiptAgent;

namespace Ctrack.Tests;

/// <summary>The real model host with a real process: a script in the place of llama-server that gives fixed answers.</summary>
public sealed class ModelHostTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("ctrack-model-").FullName;
    private readonly AgentConfig _config;

    public ModelHostTests()
    {
        _config = AgentConfig.Load(Path.Combine(_dir, "agent.json"));
        _config.Llama = new LlamaOptions { Executable = "llama-server", Model = "model", Mmproj = "mmproj", Port = FreePort() };
        foreach (var name in new[] { "model", "mmproj" }) File.WriteAllText(Path.Combine(_dir, name), "");
        var script = Path.Combine(_dir, "llama-server");
        File.WriteAllText(script, """
            #!/bin/sh
            cd "$(dirname "$0")"
            if [ "$1" = "--list-devices" ]; then echo "Available devices:"; cat cards 2>/dev/null || echo "  (none)"; exit 0; fi
            echo "$$ $*" >> starts
            [ -e broken ] && exit 1
            case "$*" in *"--device none"*) ;; *) [ -e broken-card ] && exit 1 ;; esac
            case "$*" in *large.gguf*) [ -e broken-large ] && exit 1 ;; esac
            while [ "$1" != "--port" ]; do shift; done
            exec python3 -c '
            import json, os, sys, http.server
            class Healthy(http.server.BaseHTTPRequestHandler):
                def do_GET(self): self.send_response(200); self.end_headers()
                def do_POST(self):
                    if os.path.exists("crash"): os.remove("crash"); os._exit(9)
                    while size := int(self.rfile.readline(), 16): self.rfile.read(size + 2) # HttpClient sends JSON in chunks
                    self.rfile.readline()
                    answer = json.dumps(dict(store="LIPA", date=None, currency="EUR", total=1, lines=[]))
                    body = json.dumps(dict(choices=[dict(message=dict(content=answer))])).encode()
                    self.send_response(200); self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
                def log_message(self, *a): pass
            http.server.HTTPServer(("127.0.0.1", int(sys.argv[1])), Healthy).serve_forever()
            ' "$2"
            """);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private string Broken => Path.Combine(_dir, "broken");
    private string[] Starts => File.ReadAllLines(Path.Combine(_dir, "starts"));
    private Process LastStarted() => Process.GetProcessById(int.Parse(Starts[^1].Split(' ')[0]));

    private async Task KillAsync()
    {
        using var process = LastStarted();
        process.Kill();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(300); // the host's own view of it
    }

    [Fact]
    public async Task Failed_restart_does_not_block_the_next_ones()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var host = new LlamaModelHost(_config, TextWriter.Null);
        await host.ApplyAsync(new(null, null), CancellationToken.None);
        File.WriteAllText(Broken, "");
        await KillAsync();
        for (var i = 0; i < 2; i++)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.EnsureRunningAsync(CancellationToken.None));
            Assert.Contains("exit code 1", error.Message); // really started again, and the reason is the model's
        }
        File.Delete(Broken);
        await host.EnsureRunningAsync(CancellationToken.None);
        Assert.Equal(4, Starts.Length);
        using (var running = LastStarted()) Assert.False(running.HasExited);
        await host.EnsureRunningAsync(CancellationToken.None); // runs: nothing to do
        Assert.Equal(4, Starts.Length);
    }

    [Fact]
    public async Task Settings_that_failed_are_used_for_the_next_try()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var host = new LlamaModelHost(_config, TextWriter.Null);
        await host.ApplyAsync(new(1, 2048), CancellationToken.None);
        File.WriteAllText(Broken, "");
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.ApplyAsync(new(2, 4096), CancellationToken.None));
        File.Delete(Broken);
        await host.EnsureRunningAsync(CancellationToken.None);
        Assert.Contains("-c 4096", Starts[^1]);
        Assert.Contains("-t 2 ", Starts[^1]);
    }

    [Fact]
    public async Task Model_process_that_dies_during_a_read_is_replaced_and_asked_again()
    {
        if (!OperatingSystem.IsLinux()) return;
        var server = new AgentDesktopTests.FakeServer();
        var log = new StringWriter();
        await using var host = new LlamaModelHost(_config, log);
        var runner = new AgentRunner(new CtrackClient(new HttpClient(server) { BaseAddress = new Uri("http://localhost/") }, "ctra_test"), host, _config, log);
        File.WriteAllText(Path.Combine(_dir, "crash"), "");
        Assert.True(await runner.ProcessOnceAsync(CancellationToken.None));
        Assert.Equal(2, Starts.Length);
        Assert.Equal((1, 0), (AgentStatusFile.Read(_dir)!.Read, server.Errors.Count));
        Assert.DoesNotContain("LIPA", log.ToString());
    }

    /// <summary>Forgotten, it would keep its memory for as long as the computer runs, next to the new one.</summary>
    [Fact]
    public async Task Model_process_that_could_not_be_ended_is_ended_before_another_is_started()
    {
        if (!OperatingSystem.IsLinux()) return;
        var refuse = true;
        await using var host = new LlamaModelHost(_config, TextWriter.Null)
        {
            Process = new ModelProcess { Kill = process => { if (refuse) throw new Win32Exception(5); process.Kill(entireProcessTree: true); } },
        };
        await host.ApplyAsync(new(1, null), CancellationToken.None);
        using var old = LastStarted();
        await Assert.ThrowsAsync<Win32Exception>(() => host.ApplyAsync(new(2, null), CancellationToken.None));
        Assert.False(old.HasExited);
        Assert.Single(Starts);
        refuse = false;
        await host.EnsureRunningAsync(CancellationToken.None);
        Assert.True(old.WaitForExit(5000));
        Assert.Contains("-t 2 ", Starts[^1]);
        Assert.Equal(2, Starts.Length);
        Assert.True(host.IsRunning);
    }

    [Fact]
    public async Task Missing_protection_against_a_killed_agent_is_logged_once()
    {
        if (!OperatingSystem.IsLinux()) return;
        var log = new StringWriter();
        await using var host = new LlamaModelHost(_config, log) { Process = new ModelProcess { Protect = _ => false } };
        await host.ApplyAsync(new(1, null), CancellationToken.None);
        await host.ApplyAsync(new(2, null), CancellationToken.None);
        Assert.Equal(2, Starts.Length);
        Assert.Single(log.ToString().Split('\n'), line => line.Contains("llama-server can stay behind"));
    }

    /// <summary>A model server left behind by an agent that was killed answers on the usual port.</summary>
    [Fact]
    public async Task Another_server_on_the_port_is_not_taken_for_the_model()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using (var old = new LlamaModelHost(_config, TextWriter.Null))
        {
            await old.ApplyAsync(new(null, null), CancellationToken.None);
            await using var host = new LlamaModelHost(_config, TextWriter.Null);
            await host.ApplyAsync(new(null, null), CancellationToken.None);
            await Task.Delay(1000); // one that can't have the port has ended by now
            using var running = LastStarted();
            Assert.False(running.HasExited);
            Assert.DoesNotContain($"--port {_config.Llama.Port} ", Starts[^1]);
            Assert.Contains($"--port {_config.Llama.Port} ", Starts[0]);
        }
    }

    [Fact]
    public async Task Model_server_of_somebody_else_is_never_started_or_missed()
    {
        _config.Llama.ExternalUrl = "http://127.0.0.1:9";
        var log = new StringWriter();
        await using var host = new LlamaModelHost(_config, log);
        await host.ApplyAsync(new(null, null), CancellationToken.None);
        await host.EnsureRunningAsync(CancellationToken.None);
        Assert.True(host.IsRunning);
        Assert.DoesNotContain("is not running", log.ToString());
    }

    // ---------- graphics card and the large model ----------

    private void Cards(params string[] cards) => File.WriteAllLines(Path.Combine(_dir, "cards"), cards);
    private const string Nvidia = "  Vulkan1: NVIDIA GeForce RTX 3060 (12288 MiB, 11500 MiB free)", Intel = "  Vulkan0: Intel(R) UHD Graphics 770 (RPL-S) (32000 MiB, 30000 MiB free)";

    [Fact]
    public async Task The_graphics_card_is_used_only_when_chosen_and_the_processor_when_it_fails()
    {
        if (!OperatingSystem.IsLinux()) return;
        Cards(Intel, Nvidia);
        await using var host = new LlamaModelHost(_config, TextWriter.Null) { CarefulPause = TimeSpan.FromSeconds(4) };
        await host.ApplyAsync(new(null, null), CancellationToken.None);
        Assert.Contains("--device none", Starts[^1]); // llama.cpp alone would take the card
        Assert.Null(host.Device);
        await host.ApplyAsync(new(null, null, Graphics: true), CancellationToken.None);
        Assert.DoesNotContain("--device", Starts[^1]);
        Assert.Equal(("NVIDIA GeForce RTX 3060", null), (host.Device, host.Note));

        // It ends in the middle of its work (a sleeping computer, full memory): on with the processor, and later the card once more.
        await KillAsync();
        await host.EnsureRunningAsync(CancellationToken.None);
        Assert.Contains("--device none", Starts[^1]);
        Assert.Equal((null, LlamaModelHost.CardFailed, false), (host.Device, host.Note, host.Outdated));
        await Task.Delay(4100);
        Assert.True(host.Outdated);
        File.WriteAllText(Path.Combine(_dir, "broken-card"), "");
        await host.EnsureRunningAsync(CancellationToken.None);
        Assert.Equal((null, true, LlamaModelHost.CardFailed), (host.Device, host.IsRunning, host.Note));

        // No card: it says so, and runs. Switched off: nothing to say.
        File.Delete(Path.Combine(_dir, "cards"));
        await host.ApplyAsync(new(null, null), CancellationToken.None);
        Assert.Null(host.Note);
        await host.ApplyAsync(new(null, null, Graphics: true), CancellationToken.None);
        Assert.Equal((LlamaModelHost.NoCard, true, false), (host.Note, host.IsRunning, host.Outdated));
    }

    [Theory]
    [InlineData("Available devices:\n  (none)", null)]
    [InlineData("load_backend: loaded\nAvailable devices:\r\n  Vulkan0: AMD Radeon(TM) Graphics (16000 MiB, 15000 MiB free)\r\n  Vulkan1: AMD Radeon RX 7800 XT (16368 MiB, 16000 MiB free)\r\n", "AMD Radeon RX 7800 XT")]
    [InlineData("  Vulkan0: AMD Radeon 780M Graphics (16000 MiB, 15000 MiB free)\n  Vulkan1: Intel(R) Arc(TM) A770 Graphics (16000 MiB, 15000 MiB free)", "Intel(R) Arc(TM) A770 Graphics")]
    [InlineData("  Vulkan0: Intel(R) Iris(R) Xe Graphics (16000 MiB, 15000 MiB free)", "Intel(R) Iris(R) Xe Graphics")]
    public void The_name_of_the_card(string said, string? name) => Assert.Equal(name, LlamaServer.Card(said));

    private sealed class Files(byte[] content) : HttpMessageHandler
    {
        public List<string?> Ranges { get; } = [];
        /// <summary>The first answers break off after so many bytes.</summary>
        public int BreakAfter { get; set; } = -1;
        public TaskCompletionSource? Until { get; init; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Until is not null) await Until.Task.WaitAsync(ct);
            Ranges.Add(request.Headers.Range?.ToString());
            var from = (int)(request.Headers.Range?.Ranges.Single().From ?? 0);
            var rest = content[from..];
            var answer = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new ByteArrayContent(BreakAfter >= 0 ? rest[..BreakAfter] : rest) };
            answer.Content.Headers.ContentLength = rest.Length;
            BreakAfter = -1;
            return answer;
        }
    }

    private static readonly byte[] Weights = [.. Enumerable.Range(0, 5000).Select(i => (byte)i)];
    private static LargeModel Large(string? sha = null)
    {
        sha ??= Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Weights));
        return new("Large", new("http://localhost/m", "large.gguf", sha), new("http://localhost/p", "large-mmproj.gguf", sha), ["--reasoning-budget", "0"]);
    }

    [Fact]
    public async Task The_large_model_is_fetched_beside_the_standard_one_and_then_used()
    {
        if (!OperatingSystem.IsLinux()) return;
        var files = new Files(Weights) { BreakAfter = 1000, Until = new() };
        await using var host = new LlamaModelHost(_config, TextWriter.Null) { Large = Large(), Downloads = files, DownloadPause = TimeSpan.FromMilliseconds(50), CarefulPause = TimeSpan.FromHours(1) };
        await host.ApplyAsync(new(null, null, Large: true), CancellationToken.None);
        Assert.Equal(("model", true, false), (host.ModelName, host.IsRunning, host.Outdated)); // it reads meanwhile
        Assert.StartsWith("Downloading the large model", host.Note);
        files.Until.SetResult();
        for (var i = 0; i < 100 && !host.Outdated; i++) await Task.Delay(50);
        Assert.Equal([null, "bytes=1000-", null], files.Ranges); // on from where it broke off, then the second file
        await host.EnsureRunningAsync(CancellationToken.None);
        Assert.Equal(("large", null, false), (host.ModelName, host.Note, host.Outdated));
        Assert.Contains("large-mmproj.gguf", Starts[^1]);
        Assert.Contains("--reasoning-budget 0", Starts[^1]);

        // Too much for this computer: back to the standard one, and it says so.
        File.WriteAllText(Path.Combine(_dir, "broken-large"), "");
        await KillAsync();
        await host.EnsureRunningAsync(CancellationToken.None);
        Assert.Equal(("model", LlamaModelHost.LargeFailed, true, false), (host.ModelName, host.Note, host.IsRunning, host.Outdated));
        await host.ApplyAsync(new(null, null), CancellationToken.None);
        Assert.Null(host.Note);
    }

    [Fact]
    public async Task Large_model_files_that_were_exchanged_are_fetched_again_before_they_are_used()
    {
        if (!OperatingSystem.IsLinux()) return;
        foreach (var name in new[] { "large.gguf", "large-mmproj.gguf" }) File.WriteAllBytes(Path.Combine(_dir, name), Weights);
        File.WriteAllText(Path.Combine(_dir, "large.gguf"), "something else");
        await using var host = new LlamaModelHost(_config, TextWriter.Null) { Large = Large(), Downloads = new Files(Weights) };
        await host.ApplyAsync(new(null, null, Large: true), CancellationToken.None);
        Assert.Equal("model", host.ModelName);
        for (var i = 0; i < 100 && !host.Outdated; i++) await Task.Delay(50);
        await host.EnsureRunningAsync(CancellationToken.None);
        Assert.Equal("large", host.ModelName);
        Assert.DoesNotContain(Starts[..^1], s => s.Contains("large.gguf"));
    }

    [Fact]
    public async Task A_download_that_is_not_the_expected_file_is_never_used()
    {
        var large = Large(new string('0', 64));
        await Assert.ThrowsAsync<HttpRequestException>(() => large.DownloadAsync(_config, (_, _, _) => { }, CancellationToken.None, new Files(Weights)));
        Assert.False(large.IsHere(_config));
        Assert.Equal(0, new FileInfo(Path.Combine(_dir, "large-mmproj.gguf.part")).Length); // the next try starts anew
        // What is part of the program names exact files.
        Assert.All(new[] { LargeModel.Current.Model, LargeModel.Current.Projector }, f => Assert.Matches("^https://huggingface.co/.+/resolve/[0-9a-f]{40}/.+ [0-9a-f]{64}$", $"{f.Url} {f.Sha256}"));
    }
}
