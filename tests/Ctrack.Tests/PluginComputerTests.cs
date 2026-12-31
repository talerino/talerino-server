using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ctrack.Core;
using Ctrack.Plugins;
using Ctrack.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>A plugin on a person's own computer, as the server sees it: pairing, questions and answers, being away, and the end.</summary>
public sealed class PluginComputerTests
{
    [Fact]
    public async Task It_is_paired_once_asked_and_waited_for_and_nobody_else_learns_of_it()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync(), new Dictionary<string, string?> { ["Auth:Domain"] = "budget.example.com", ["Plugins:HoldSeconds"] = "1" });
        var (ana, bor) = (await api.UserAsync("ana"), await api.UserAsync("bor"));
        var (a, b) = (api.As(ana), api.As(bor));
        var (super, app) = (api.Db.ConnectionString("super"), api.Db.ConnectionString("ctrack_app"));
        var plugin = new SourcePlugin();
        const string Page = "/api/plugins/bank/pages/main";
        await Q.Exec(super, null, "insert into app.plugins (id) values ('bank')");
        Assert.Equal(HttpStatusCode.NotFound, (await a.PostAsJsonAsync("/api/plugins/bank/computer", new { })).StatusCode); // not switched on
        async Task ChooseAsync(HttpClient c) => Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsJsonAsync("/api/plugins/bank", new { allow = new[] { "add:entries" }, runs = "computer" })).StatusCode);
        await ChooseAsync(a); await ChooseAsync(b);
        async Task<JsonElement> AboutAsync(HttpClient c) => (await c.GetJsonAsync("/api/plugins")).EnumerateArray().Single();

        // The program: it only asks, and says which build it is.
        HttpClient Program(string? token)
        {
            var c = api.CreateClient();
            c.DefaultRequestHeaders.Add("X-Agent-Version", "dev");
            if (token is not null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return c;
        }
        Task<HttpResponseMessage> PairAsync(string with) => Program(null).PostAsJsonAsync("/agent/plugin/pair", new { code = with, name = "PC", plugin = "bank" });
        Assert.Equal(HttpStatusCode.Unauthorized, (await PairAsync("ABCD-2345")).StatusCode);
        var code = (await a.PostJsonAsync("/api/plugins/bank/computer", new { })).GetProperty("code").GetString()!;
        var token = (await (await PairAsync(code)).JsonAsync()).GetProperty("token").GetString()!;
        Assert.Equal(HttpStatusCode.Unauthorized, (await PairAsync(code)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await a.PostAsJsonAsync("/api/plugins/bank/computer", new { })).StatusCode);
        var program = Program(token);
        Task<HttpResponseMessage> NextAsync() => program.PostAsJsonAsync("/agent/plugin/next", new { });

        // Paired but not heard of yet: said at once, without waiting.
        Assert.Equal(("computer", false), ((await AboutAsync(a)).GetProperty("kept").GetString(), (await AboutAsync(a)).GetProperty("computer").GetProperty("online").GetBoolean()));
        Assert.Contains("Your computer is not responding", await (await a.GetAsync(Page)).Content.ReadAsStringAsync());

        using var stop = new CancellationTokenSource();
        var running = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var next = await NextAsync();
                if (next.StatusCode == HttpStatusCode.NoContent) continue;
                var question = await next.JsonAsync();
                var ask = question.GetProperty("ask").Deserialize<Ask>(Wire.Newer)!;
                Assert.Null(ask.Storage); // it has its own
                var answer = await plugin.AnswerAsync(ask, default);
                (await program.PostAsJsonAsync("/agent/plugin/answer", new { id = question.Id(), answer = JsonSerializer.Serialize(answer, Wire.Json) })).EnsureSuccessStatusCode();
            }
        });
        for (var i = 0; !(await AboutAsync(a)).GetProperty("computer").GetProperty("online").GetBoolean(); i++) { Assert.True(i < 100); await Task.Delay(100); }
        Assert.Equal("Bank", (await a.GetJsonAsync(Page)).GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.OK, (await a.PostAsJsonAsync($"{Page}/back?language=en", new { values = new { } })).StatusCode);
        var source = (await a.GetJsonAsync("/api/sources")).EnumerateArray().Single(x => x.GetProperty("currency").GetString() == "EUR").Id();

        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-5);
        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Everyday", currency = "EUR" })).Id();
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/sources/{source}/account", new { accountId = account, from = $"{day:yyyy-MM-dd}" })).StatusCode);
        plugin.Lines.Add(SourcePlugin.Line("r1", $"{day:yyyy-MM-dd}", "12.50", "DBIT", "Shop"));
        await using var data = NpgsqlDataSource.Create(api.Db.ConnectionString("ctrack_worker"));
        var way = new PluginClient(new HttpClient(), null, new PluginRelay(new Db(data)) { Look = TimeSpan.FromMilliseconds(50) }, NullLogger<PluginClient>.Instance);
        async Task WorkAsync()
        {
            Assert.Equal(1, await new SourceSchedule(data, NullLogger<SourceSchedule>.Instance).RunOnceAsync(default));
            await new IntegrationSyncJob(data, new Db(data), [new PluginSourceProvider(SourcePlugin.About, new Db(data), way)], new CredentialProtector(new ConfigurationBuilder().Build()), NullLogger<IntegrationSyncJob>.Instance)
                .HandleAsync(JsonSerializer.SerializeToElement(new { connectionId = source }), default);
        }
        Task<string?> ProblemAsync() => Q.Scalar<string?>(super, null, $"select coalesce(last_error, status) from app.integration_connections where id = '{source}'");
        await WorkAsync();
        Assert.Equal("active", await ProblemAsync());
        Assert.Equal(1L, await Q.Scalar<long>(super, null, $"select count(*) from app.entries where account_id = '{account}' and amount_minor = 1250"));

        // The server has nothing that opens anything, keeps no answer, and nobody else learns of it.
        Assert.Equal(0L, await Q.Scalar<long>(super, null, "select (select count(*) from app.plugin_boxes) + (select count(*) from app.plugin_questions)"));
        Assert.Equal(0L, await Q.Scalar<long>(app, bor, "select (select count(user_id) from app.plugin_computers) + (select count(*) from app.plugin_questions)"));
        Assert.Equal(JsonValueKind.Null, (await AboutAsync(b)).GetProperty("computer").ValueKind);
        foreach (var (role, sql) in new[] { ("ctrack_admin", "select user_id from app.plugin_computers"), ("ctrack_admin", "select answer from app.plugin_questions"), ("ctrack_app", "select token_hash from app.plugin_computers") })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(api.Db.ConnectionString(role), role == "ctrack_app" ? ana : null, sql))).SqlState);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Program(null).PostAsJsonAsync("/agent/plugin/next", new { })).StatusCode);

        // The computer is off: it waits, and goes on as soon as it is back.
        stop.Cancel();
        await running;
        await Q.Exec(super, null, "update app.plugin_computers set last_seen_at = now() - interval '10 minutes'; update app.integration_connections set next_sync_at = now() where account_id is not null");
        await WorkAsync();
        Assert.Equal("away", await ProblemAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await NextAsync()).StatusCode);
        Assert.True(await Q.Scalar<bool>(super, null, "select next_sync_at <= now() and last_error is null from app.integration_connections where account_id is not null"));

        // A switched off account, or a pause, isn't the end, so the program must not take it for one. Being disconnected is, and it is told so.
        async Task<bool> OverAsync() { var r = await NextAsync(); return !r.IsSuccessStatusCode ? (await r.Content.ReadAsStringAsync()).Contains("disconnected") : throw new InvalidOperationException("It was let in"); }
        await Q.Exec(super, null, $"update app.users set status = 'disabled' where id = '{ana}'");
        Assert.False(await OverAsync());
        await Q.Exec(super, null, $"update app.users set status = 'active' where id = '{ana}'");
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync("/api/plugins/bank")).StatusCode);
        Assert.False(await OverAsync());
        Assert.Equal("ctrack-bank forget", (await (await a.DeleteAsync("/api/plugins/bank/data")).JsonAsync()).GetProperty("command").GetString());
        Assert.True(await OverAsync());
        Assert.Equal(1L, await Q.Scalar<long>(super, null, $"select count(*) from app.entries where account_id = '{account}'"));
    }
}
