using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ctrack.Api;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>One's own agent reads one's own documents, and only proposes: who gets which file, and what may change.</summary>
public sealed class DocumentReadingTests : IDisposable
{
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.7\nMARKED-CONTENT of the lease\n%%EOF");
    private readonly string _dir = Directory.CreateTempSubdirectory("ctrack-files-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task<ApiFactory> StartAsync()
    {
        var api = new ApiFactory(await TestDatabase.CreateAsync(), new Dictionary<string, string?> { ["Files:Path"] = _dir, ["Files:Key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) });
        await Q.Exec(api.Db.ConnectionString("super"), null, "update app.file_settings set accepted_without_backup = true");
        return api;
    }

    private static async Task<(Guid Id, Guid Version)> StoreAsync(HttpClient c, string name = "scan0001.pdf", string query = "", byte[]? content = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/documents" + query) { Content = new ByteArrayContent(content ?? Pdf) };
        request.Headers.Add(DocumentEndpoints.NameHeader, Uri.EscapeDataString(name));
        var made = await (await c.SendAsync(request)).JsonAsync();
        return (made.Id(), made.GetProperty("versionId").GetGuid());
    }

    private static async Task<(Guid Id, HttpClient Agent)> PairAsync(ApiFactory api, HttpClient owner)
    {
        var code = (await owner.PostJsonAsync("/api/agents/pairing", new { name = "PC" })).GetProperty("code").GetString();
        var paired = await api.As(null).PostJsonAsync("/agent/pair", new { code });
        var agent = api.As(null, csrf: false);
        agent.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", paired.GetProperty("token").GetString());
        return (paired.GetProperty("agentId").GetGuid(), agent);
    }

    private static async Task<Guid?> NextAsync(HttpClient agent)
    {
        var answer = await agent.GetAsync("/agent/documents/next");
        return answer.StatusCode == HttpStatusCode.NoContent ? null : (await answer.JsonAsync()).GetProperty("versionId").GetGuid();
    }

    private static Task<HttpResponseMessage> ChooseAsync(HttpClient c, Guid? agent, bool all = false) => c.PutAsJsonAsync("/api/documents/reading", new { agentId = agent, all });

    [Fact]
    public async Task An_agent_reads_a_scan_and_its_owner_decides()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var ana = await api.UserAsync("ana");
        var a = api.As(ana);
        var (id, agent) = await PairAsync(api, a);
        var (old, oldVersion) = await StoreAsync(a, "old.pdf");
        await Q.Exec(api.Db.ConnectionString("super"), null, $"update app.document_versions set created_at = now() - interval '1 day' where id = '{oldVersion}'");
        await a.PutAsJsonAsync($"/api/documents/{old}", new { title = "House", type = "Insurance", tags = new[] { "Home" } });

        Assert.Null(await NextAsync(agent)); // off until switched on
        Assert.Equal(HttpStatusCode.NoContent, (await ChooseAsync(a, id)).StatusCode);
        Assert.Null(await NextAsync(agent)); // only new ones
        var (doc, version) = await StoreAsync(a);
        Assert.Equal(1, (await a.GetJsonAsync("/api/documents/reading")).GetProperty("waiting").GetInt32());

        var job = await agent.GetJsonAsync("/agent/documents/next");
        Assert.Equal((version, "application/pdf"), (job.GetProperty("versionId").GetGuid(), job.GetProperty("contentType").GetString()));
        Assert.Equal(["Home"], job.GetProperty("tags").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("Insurance", job.GetProperty("types").EnumerateArray().Select(x => x.GetString()));
        Assert.DoesNotContain("scan0001", job.GetRawText()); // the name stays here
        Assert.Null(await NextAsync(agent)); // handed out once
        Assert.Equal(Pdf, await agent.GetByteArrayAsync($"/agent/documents/{version}/file"));

        // The browser finds no words in a scan; what the agent read stays, whichever comes first.
        var result = new { text = "Zavarovalna polica za hišo", title = "Home insurance", type = "insurance", party = "Zavarovalnica Primer", validFrom = "2026-01-01", validUntil = "2027-01-01", tags = new[] { "home", "2026", "x\u0007" } };
        Assert.Equal(HttpStatusCode.NoContent, (await agent.PostAsJsonAsync($"/agent/documents/{version}/result", result)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await agent.PostAsJsonAsync($"/agent/documents/{version}/result", result)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await agent.GetAsync($"/agent/documents/{version}/file")).StatusCode); // read: no longer held
        await a.PutAsJsonAsync($"/api/document-versions/{version}/text", new { text = "" });
        Assert.Equal(doc, Assert.Single((await a.PostJsonAsync("/api/documents/search", new { text = "polica hiso" })).EnumerateArray()).Id());

        // Proposed, not done; its owner's own spelling is used.
        var before = (await a.GetJsonAsync($"/api/documents/{doc}")).GetProperty("document");
        Assert.Equal(("scan0001", JsonValueKind.Null, true), (before.GetProperty("title").GetString(), before.GetProperty("type").ValueKind, before.GetProperty("suggested").GetBoolean()));
        var s = (await a.GetJsonAsync($"/api/documents/{doc}/reading")).GetProperty("suggestions");
        Assert.Equal(("Home insurance", "Insurance", "Zavarovalnica Primer", "2027-01-01"), (s.GetProperty("title").GetString(), s.GetProperty("type").GetString(), s.GetProperty("party").GetString(), s.GetProperty("validUntil").GetString()));
        Assert.Equal(["Home", "2026", "x"], s.GetProperty("tags").EnumerateArray().Select(x => x.GetString()));
        // Encrypted in the database, like the text.
        var box = await Q.Scalar<byte[]>(api.Db.ConnectionString("super"), null, "select suggested from app.document_readings");
        Assert.True(box!.AsSpan().IndexOf("insurance"u8) < 0);

        // Saving settles it; so does dismissing. Read again: proposed again, but not what has been filled in.
        await a.PutAsJsonAsync($"/api/documents/{doc}", new { title = "Policy", party = "Zavarovalnica Primer", tags = new[] { "Home" } });
        Assert.Equal(JsonValueKind.Null, (await a.GetJsonAsync($"/api/documents/{doc}/reading")).GetProperty("suggestions").ValueKind);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsync($"/api/documents/{doc}/reading", null)).StatusCode);
        Assert.Equal(version, await NextAsync(agent));
        await agent.PostAsJsonAsync($"/agent/documents/{version}/result", result);
        s = (await a.GetJsonAsync($"/api/documents/{doc}/reading")).GetProperty("suggestions");
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null, "Insurance"), (s.GetProperty("title").ValueKind, s.GetProperty("party").ValueKind, s.GetProperty("type").GetString()));
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsync($"/api/documents/{doc}/reading/dismiss", null)).StatusCode);
        Assert.False((await a.GetJsonAsync($"/api/documents/{doc}")).GetProperty("document").GetProperty("suggested").GetBoolean());

        // All of them: now the old one too.
        await ChooseAsync(a, id, all: true);
        Assert.Equal(oldVersion, await NextAsync(agent));
        Assert.Equal(HttpStatusCode.NoContent, (await agent.PostAsJsonAsync($"/agent/documents/{oldVersion}/error", new { message = "The PDF is damaged and could not be opened." })).StatusCode);
        var failed = await a.GetJsonAsync($"/api/documents/{old}/reading");
        Assert.Equal(("failed", "The PDF is damaged and could not be opened."), (failed.GetProperty("status").GetString(), failed.GetProperty("error").GetString()));
        Assert.Equal(1, (await a.GetJsonAsync("/api/documents/reading")).GetProperty("failed").GetInt32());
        Assert.Null(await NextAsync(agent)); // not again by itself
    }

    [Fact]
    public async Task Only_ones_own_agent_gets_only_ones_own_documents()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var (ana, luka) = (await api.UserAsync("ana"), await api.UserAsync("luka"));
        var (a, l) = (api.As(ana), api.As(luka));
        var super = api.Db.ConnectionString("super");
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(super, null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{luka}', 'member')");
        var (his, hisAgent) = await PairAsync(api, l);
        var (hers, herAgent) = await PairAsync(api, a);
        await l.PutAsJsonAsync($"/api/agents/{his}", new { name = "PC", communityId = home }); // shared, for receipts

        // Another person's agent can't be chosen, not even one that is shared, nor put there past the check.
        var (secret, secretVersion) = await StoreAsync(a);
        var (_, sharedVersion) = await StoreAsync(a, query: $"?community={home}");
        Assert.Equal(HttpStatusCode.BadRequest, (await ChooseAsync(a, his, all: true)).StatusCode);
        await Q.Exec(super, null, $"insert into app.user_preferences (user_id, document_agent_id) values ('{ana}', '{his}') on conflict (user_id) do update set document_agent_id = excluded.document_agent_id");
        await ChooseAsync(l, his, all: true); // his own, which are none: hers that are shared with him are not his
        Assert.Null(await NextAsync(hisAgent));
        foreach (var version in new[] { secretVersion, sharedVersion })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await hisAgent.GetAsync($"/agent/documents/{version}/file")).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await hisAgent.PostAsJsonAsync($"/agent/documents/{version}/result", new { text = "x" })).StatusCode);
        }

        await ChooseAsync(a, hers, all: true);
        Assert.Equal(sharedVersion, await NextAsync(herAgent));
        Assert.Equal(HttpStatusCode.NotFound, (await hisAgent.GetAsync($"/agent/documents/{sharedVersion}/file")).StatusCode); // held by hers
        await herAgent.PostAsJsonAsync($"/agent/documents/{sharedVersion}/result", new { text = "words", title = "Lease" });
        // The one it is shared with neither sees what is proposed nor can he settle it.
        var shared = await Q.Scalar<Guid>(super, null, $"select document_id from app.document_versions where id = '{sharedVersion}'");
        var seen = await l.GetJsonAsync($"/api/documents/{shared}/reading");
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null, false), (seen.GetProperty("suggestions").ValueKind, seen.GetProperty("status").ValueKind, seen.GetProperty("canRead").GetBoolean()));
        await l.PostAsync($"/api/documents/{shared}/reading/dismiss", null);
        Assert.Equal(HttpStatusCode.Conflict, (await l.PostAsync($"/api/documents/{shared}/reading", null)).StatusCode);
        Assert.Equal("Lease", (await a.GetJsonAsync($"/api/documents/{shared}/reading")).GetProperty("suggestions").GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await l.GetAsync($"/api/documents/{secret}/reading")).StatusCode);

        // Taken back while the agent holds the file: switched off, thrown away, revoked.
        Assert.Equal(secretVersion, await NextAsync(herAgent));
        await ChooseAsync(a, null);
        Assert.Equal(HttpStatusCode.NotFound, (await herAgent.GetAsync($"/agent/documents/{secretVersion}/file")).StatusCode);
        await ChooseAsync(a, hers, all: true);
        Assert.Equal(HttpStatusCode.OK, (await herAgent.GetAsync($"/agent/documents/{secretVersion}/file")).StatusCode);
        await a.DeleteAsync($"/api/documents/{secret}");
        Assert.Equal(HttpStatusCode.NotFound, (await herAgent.GetAsync($"/agent/documents/{secretVersion}/file")).StatusCode);
        await a.PostAsync($"/api/documents/{secret}/restore", null);
        await a.PostJsonAsync($"/api/agents/{hers}/revoke", new { });
        Assert.Equal(HttpStatusCode.Unauthorized, (await herAgent.GetAsync($"/agent/documents/{secretVersion}/file")).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await a.GetJsonAsync("/api/documents/reading")).GetProperty("agentId").ValueKind);

        // The tables themselves.
        var (app, admin) = (api.Db.ConnectionString("ctrack_app"), api.Db.ConnectionString("ctrack_admin"));
        Assert.Equal(0, await Q.Scalar<long>(app, luka, "select count(*) from app.document_readings"));
        Assert.Equal(0, await Q.Scalar<long>(app, null, "select count(*) from app.document_readings"));
        Assert.Equal(2, await Q.Scalar<long>(app, ana, "select count(*) from app.document_readings"));
        foreach (var sql in new[] { "update app.document_readings set suggested = null", "delete from app.document_readings", "select app.document_queue(null)" })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(app, ana, sql))).SqlState);
        foreach (var sql in new[] { "select * from app.document_readings", $"select * from app.agent_document('{hers}', '{secretVersion}')", "select * from app.agent_document_words(null)" })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(admin, null, sql))).SqlState);

        // Two answers at the same moment: one counts, the other is refused, and the first one's words stay.
        var (_, twiceVersion) = await StoreAsync(l, "twice.pdf");
        var (twice, twiceAgent) = await PairAsync(api, l);
        await ChooseAsync(l, twice, all: true);
        Assert.Equal(twiceVersion, await NextAsync(twiceAgent));
        var both = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Q.Scalar<bool>(api.Db.ConnectionString("super"), null, $"select app.agent_submit_document('{twice}', '{twiceVersion}', null, null, null)")));
        Assert.Single(both, x => x);
    }

    [Fact]
    public async Task Receipts_other_types_and_a_paused_agent_are_left_alone_and_nothing_is_tried_for_ever()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = await StartAsync();
        var a = api.As(await api.UserAsync("ana"));
        var super = api.Db.ConnectionString("super");
        var (id, agent) = await PairAsync(api, a);
        await ChooseAsync(a, id, all: true);
        await StoreAsync(a, "notes.txt", content: "words"u8.ToArray());
        var (receipt, _) = await StoreAsync(a, "receipt.pdf");
        await Q.Exec(super, null, $"update app.documents set source = 'receipt' where id = '{receipt}'");
        Assert.Null(await NextAsync(agent));

        var (doc, version) = await StoreAsync(a);
        await a.PutAsJsonAsync($"/api/agents/{id}/settings", new { paused = true, graphics = true, model = "large" });
        Assert.Null(await NextAsync(agent));
        var settings = (await agent.PostJsonAsync("/agent/heartbeat", new { })).GetProperty("settings");
        Assert.Equal((true, "large"), (settings.GetProperty("graphics").GetBoolean(), settings.GetProperty("model").GetString()));
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync($"/api/agents/{id}/settings", new { model = "huge" })).StatusCode);
        await a.PutAsJsonAsync($"/api/agents/{id}/settings", new { });
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(version, await NextAsync(agent));
            await Q.Exec(super, null, "update app.document_readings set lease_until = now() - interval '1 second'");
        }
        Assert.Null(await NextAsync(agent));
        Assert.Equal("failed", (await a.GetJsonAsync($"/api/documents/{doc}/reading")).GetProperty("status").GetString());

        // What a model makes up is not proposed: too long, impossible dates.
        await a.PostAsync($"/api/documents/{doc}/reading", null);
        await NextAsync(agent);
        await agent.PostAsJsonAsync($"/agent/documents/{version}/result", new { title = new string('x', 300), type = "\u0001 ", validFrom = "2027-01-01", validUntil = "2026-01-01", tags = Enumerable.Range(0, 50).Select(i => $"t{i}") });
        var s = (await a.GetJsonAsync($"/api/documents/{doc}/reading")).GetProperty("suggestions");
        Assert.All(new[] { "title", "type", "validFrom", "validUntil" }, f => Assert.Equal(JsonValueKind.Null, s.GetProperty(f).ValueKind));
        Assert.Equal(5, s.GetProperty("tags").GetArrayLength());

        // A new version is read again.
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/documents/{doc}/versions") { Content = new ByteArrayContent(Pdf) };
        request.Headers.Add(DocumentEndpoints.NameHeader, "scan2.pdf");
        await a.SendAsync(request);
        Assert.NotNull(await NextAsync(agent));
    }
}
