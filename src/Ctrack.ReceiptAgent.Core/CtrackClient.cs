using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ctrack.Versions;

namespace Ctrack.ReceiptAgent;

public sealed record AgentJob(Guid ScanId, string ContentType, string Image);
public sealed record ResultLine(string Text, decimal Qty, long TotalMinor);
public sealed record ReceiptResult(string? Store, DateOnly? PurchasedOn, long? TotalMinor, string? Currency, IReadOnlyList<ResultLine> Lines);

public sealed class AgentUnauthorizedException() : Exception("The server rejected this agent's token. Pair it again (ctrack-agent pair ...).");

/// <summary>Talks to the ctrack server's /agent API. Only outgoing HTTPS; nothing listens on this computer.</summary>
public sealed class CtrackClient : IDisposable
{
    /// <summary>The number of this build, like "105", or "dev" (docs/versions.md).</summary>
    public static string Version => Build.Text;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;

    public CtrackClient(HttpClient http, string? token)
    {
        _http = http;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"ctrack-agent/{Version}");
        _http.DefaultRequestHeaders.Add("X-Agent-Version", Version);
        if (!string.IsNullOrEmpty(token)) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public static CtrackClient For(string serverUrl, string? token) =>
        new(new HttpClient { BaseAddress = new Uri(serverUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(60) }, token);

    public void Dispose() => _http.Dispose();

    /// <summary>The oldest server this agent can talk to (compatibility.json; tests set another).</summary>
    public int NeedsServer { get; init; } = Compatibility.Current.Agents[Compatibility.OcrAgent].NeedsServer;

    private Task CheckBuildAsync(HttpResponseMessage response, CancellationToken ct, bool paired = true) =>
        WrongBuildException.ThrowIfAsync(response, Compatibility.OcrAgent, paired, NeedsServer, ct);

    public async Task<(Guid AgentId, string Token)> PairAsync(string code, string? name, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync("agent/pair", new { code, name }, Json, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new InvalidOperationException("The pairing code is invalid or has expired.");
        await CheckBuildAsync(response, ct, paired: false);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
        return (body.GetProperty("agentId").GetGuid(), body.GetProperty("token").GetString()!);
    }

    /// <summary>Reports status; returns the settings version and the settings managed in the app.</summary>
    /// <exception cref="WrongBuildException">This agent and the server don't fit together.</exception>
    public async Task<(int Version, JsonElement Settings)> HeartbeatAsync(object status, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync("agent/heartbeat", status, Json, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new AgentUnauthorizedException();
        await CheckBuildAsync(response, ct);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
        return (body.GetProperty("settingsVersion").GetInt32(), body.GetProperty("settings").Clone());
    }

    /// <summary>The next scan to read, or null when there is nothing to do.</summary>
    public async Task<AgentJob?> NextAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync("agent/jobs/next", ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new AgentUnauthorizedException();
        await CheckBuildAsync(response, ct);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AgentJob>(Json, ct);
    }

    /// <summary>Throws an <see cref="HttpRequestException"/> with the status when the server doesn't take it, also for 409.</summary>
    public async Task SubmitResultAsync(Guid scanId, ReceiptResult result, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync($"agent/jobs/{scanId}/result", new
        {
            store = result.Store,
            purchasedOn = result.PurchasedOn,
            totalMinor = result.TotalMinor,
            currency = result.Currency,
            lines = result.Lines.Select(l => new { text = l.Text, qty = l.Qty, totalMinor = l.TotalMinor }),
        }, Json, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new AgentUnauthorizedException();
        response.EnsureSuccessStatusCode();
    }

    public async Task SubmitErrorAsync(Guid scanId, string message, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync($"agent/jobs/{scanId}/error", new { message }, Json, ct);
        await EnsureAsync(response);
    }

    // ---------- documents ----------

    /// <summary>The next of the owner's own documents, or null: nothing to do, not switched on, or a server from before this existed.</summary>
    public async Task<DocumentJob?> NextDocumentAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync("agent/documents/next", ct);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound) return null;
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new AgentUnauthorizedException();
        await CheckBuildAsync(response, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DocumentJob>(Json, ct);
    }

    /// <summary>Null when the server doesn't give it (any more): switched off, thrown away.</summary>
    public async Task<byte[]?> DocumentFileAsync(Guid version, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(15)); // the client's own minute counts only until the answer begins
        using var response = await _http.GetAsync($"agent/documents/{version}/file", HttpCompletionOption.ResponseHeadersRead, limit.Token);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new AgentUnauthorizedException();
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var length = response.Content.Headers.ContentLength;
        if (length > MaxDocumentBytes) throw new NotSupportedException("The file is too large to be read (over 100 MB).");
        using var file = new MemoryStream((int)(length ?? 0));
        await using var from = await response.Content.ReadAsStreamAsync(limit.Token);
        await from.CopyToAsync(file, limit.Token);
        if (length is not null && file.Length != length) throw new HttpRequestException("The file did not arrive completely.");
        return file.ToArray();
    }

    private const long MaxDocumentBytes = 100 << 20;

    /// <summary>Throws like <see cref="SubmitResultAsync"/>.</summary>
    public async Task SubmitDocumentAsync(Guid version, DocumentResult result, CancellationToken ct = default)
    {
        var f = result.Fields;
        using var response = await _http.PostAsJsonAsync($"agent/documents/{version}/result",
            new { text = result.Text, title = f.Title, type = f.Type, party = f.Party, validFrom = f.ValidFrom, validUntil = f.ValidUntil, tags = f.Tags }, Json, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new AgentUnauthorizedException();
        response.EnsureSuccessStatusCode();
    }

    public async Task SubmitDocumentErrorAsync(Guid version, string message, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync($"agent/documents/{version}/error", new { message }, Json, ct);
        await EnsureAsync(response);
    }

    private static async Task EnsureAsync(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new AgentUnauthorizedException();
        if (response.StatusCode == HttpStatusCode.Conflict) return; // lease expired and someone else has it: nothing to do
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Server answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }
}
