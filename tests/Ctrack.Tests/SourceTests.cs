using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ctrack.Api;
using Ctrack.Core;
using Ctrack.Plugins;
using Ctrack.Worker;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>
/// A made-up plugin that brings payments in, under the description of the bank plugin. What is tested with it is what Talerino does with any
/// source. The real one has its own repository, with its own tests.
/// </summary>
public sealed class SourcePlugin : IPlugin
{
    public static Plugin About => Plugin.Find("bank")!;
    public string Id => "bank";
    /// <summary>What its own storage holds: who has a key.</summary>
    public HashSet<Guid> Boxes { get; } = [];
    public List<Line> Lines { get; } = [];
    public Balance? Balance;
    public string? Trouble;
    /// <summary>What happens while it reads.</summary>
    public Func<Task>? Meanwhile;

    public static Line Line(string id, string on, string amount, string kind, string? who, string currency = "EUR") =>
        new(id, DateOnly.Parse(on), (long)(decimal.Parse(amount) * 100), currency, kind == "CRDT", who);

    public async Task<Answer> AnswerAsync(Ask ask, CancellationToken ct)
    {
        if (ask.Read is not null && Meanwhile is { } happens) await happens();
        return await AnswerNowAsync(ask);
    }

    private Task<Answer> AnswerNowAsync(Ask ask)
    {
        var until = DateTimeOffset.UtcNow.AddDays(180);
        if (ask.End) { Boxes.Remove(ask.Storage!.Box); return Task.FromResult(new Answer()); }
        if (ask.Forget is not null) return Task.FromResult(new Answer());
        if (ask.Read is { } read) return Task.FromResult(Trouble is not null ? new Answer(Trouble: Trouble) : new Answer(Lines: [.. Lines.Where(l => l.On >= read.From)], Balance: Balance, ValidUntil: until));
        return Task.FromResult(ask.Do switch
        {
            null => new Answer(new PageView("Bank", [new Block("text", Text: ask.Storage is { } at && Boxes.Contains(at.Box) ? "Ready" : "Nothing here yet")])),
            "make" => Made(ask.Storage!.Box),
            "back" => new Answer(Sources: [new("hash-a", "Test Bank", "Everyday, SI56 … 1234", "EUR", until), new("hash-b", "Test Bank", "Dollars, SI56 … 9876", "USD", until)]),
            _ => new Answer(Problem: "No"),
        });
    }

    private Answer Made(Guid box) { Boxes.Add(box); return new(Say: "Made"); }
}

/// <summary>Sources (docs/plugins.md): which account a source belongs to, and what is entered, asked and left out.</summary>
public sealed class SourceTests
{
    /// <summary>One account that is bound, and the worker behind it, for what the bank brings in.</summary>
    private sealed class Bound(SourcePlugin plugin, ApiFactory api, NpgsqlDataSource data, HttpClient a, Guid account, Guid source, PluginClient client) : IAsyncDisposable
    {
        public HttpClient A => a;
        public Guid Account => account;
        public Guid Source => source;
        public SourcePlugin Bank => plugin;
        public string Super => api.Db.ConnectionString("super");
        public static readonly DateOnly Day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-10);
        public static string On(int days = 0) => $"{Day.AddDays(days):yyyy-MM-dd}";

        public static async Task<Bound> StartAsync(bool match = false, long opening = 0)
        {
            var plugin = new SourcePlugin();
            var api = new ApiFactory(await TestDatabase.CreateAsync(), new Dictionary<string, string?> { ["Auth:Domain"] = "budget.example.com" });
            var data = NpgsqlDataSource.Create(api.Db.ConnectionString("ctrack_worker"));
            var client = new PluginClient(new HttpClient(new PluginWay(plugin)), null, new PluginRelay(new Db(data)), NullLogger<PluginClient>.Instance);
            var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton(client)));
            var ana = await api.UserAsync("ana");
            var a = host.CreateClient();
            a.DefaultRequestHeaders.Add(TestAuthHandler.Header, ana.ToString());
            a.DefaultRequestHeaders.Add(CsrfHeaderMiddleware.HeaderName, "1");
            await Q.Exec(api.Db.ConnectionString("super"), null, "insert into app.plugins (id) values ('bank')");
            await a.PutAsJsonAsync("/api/plugins/bank", new { allow = new[] { "add:entries" }, runs = "server" });
            const string Page = "/api/plugins/bank/pages/main";
            await a.PostAsJsonAsync($"{Page}/make", new { });
            await a.PostAsJsonAsync($"{Page}/back", new { });
            var account = (await a.PostJsonAsync("/api/accounts", new { name = "Everyday", currency = "EUR", openingMinor = opening })).Id();
            var source = (await a.GetJsonAsync("/api/sources")).EnumerateArray().Single(x => x.GetProperty("currency").GetString() == "EUR").Id();
            Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync($"/api/sources/{source}/account", new { accountId = account, from = On(-5), matchBalance = match })).StatusCode);
            return new(plugin, api, data, a, account, source, client);
        }

        public async Task ReadAsync()
        {
            await Q.Exec(Super, null, "update app.integration_connections set next_sync_at = now() where account_id is not null");
            Assert.Equal(1, await new SourceSchedule(data, NullLogger<SourceSchedule>.Instance).RunOnceAsync(default));
            await new IntegrationSyncJob(data, new Db(data), [new PluginSourceProvider(SourcePlugin.About, new Db(data), client)], new CredentialProtector(new ConfigurationBuilder().Build()), NullLogger<IntegrationSyncJob>.Instance)
                .HandleAsync(JsonSerializer.SerializeToElement(new { connectionId = source }), default);
        }
        public void Books(string reference, int day, string amount, string? who, string kind = "DBIT", string currency = "EUR") => Bank.Lines.Add(SourcePlugin.Line(reference, On(day), amount, kind, who, currency));
        public async Task<Guid> TypeAsync(int day, long minor, string? payee, string kind = "expense", Guid? on = null)
        {
            var id = Guid.NewGuid();
            await a.PostJsonAsync("/api/entries", new { id, accountId = on ?? account, kind, occurredOn = On(day), amountMinor = minor, payee });
            return id;
        }
        public async Task<List<JsonElement>> WaitingAsync() => [.. (await a.GetJsonAsync("/api/sources/lines")).EnumerateArray()];
        public async Task<HttpStatusCode> DecideAsync(JsonElement line, object what) => (await a.PostAsJsonAsync($"/api/sources/lines/{line.GetProperty("id").GetInt64()}", what)).StatusCode;
        public Task<long> SpentAsync() => Q.Scalar<long>(Super, null, $"select coalesce(sum(case kind when 'income' then -amount_minor else amount_minor end), 0)::bigint from app.entries where account_id = '{account}' and kind <> 'transfer'");
        public async Task<JsonElement> StateAsync() => (await a.GetJsonAsync("/api/sources")).EnumerateArray().Single(x => x.Id() == source);
        public async Task<long> BalanceAsync() => (await a.GetJsonAsync("/api/accounts")).EnumerateArray().Single(x => x.Id() == account).GetProperty("balanceMinor").GetInt64();
        public async ValueTask DisposeAsync() { await data.DisposeAsync(); await api.DisposeAsync(); }
    }

    [Fact]
    public async Task Equal_payments_are_two_also_when_they_come_one_after_the_other()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var b = await Bound.StartAsync();
        b.Books("c1", 0, "5.00", "Cafe");
        await b.ReadAsync();
        b.Books("c2", 0, "5.00", "Cafe");
        await b.ReadAsync();
        await b.ReadAsync();
        Assert.Equal(1_000, await b.SpentAsync());
        Assert.Empty(await b.WaitingAsync());
    }

    [Fact]
    public async Task Switched_off_while_the_bank_is_read_nothing_is_entered()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var b = await Bound.StartAsync();
        b.Books("c1", 0, "5.00", "Cafe");
        b.Bank.Meanwhile = async () => Assert.Equal(HttpStatusCode.NoContent, (await b.A.DeleteAsync("/api/plugins/bank")).StatusCode);
        await b.ReadAsync();
        Assert.Equal(0L, await Q.Scalar<long>(b.Super, null, "select (select count(*) from app.entries) + (select count(*) from app.import_staging)"));
        // On again: it comes then, once.
        b.Bank.Meanwhile = null;
        Assert.Equal(HttpStatusCode.NoContent, (await b.A.PutAsJsonAsync("/api/plugins/bank", new { allow = new[] { "add:entries" }, runs = "server" })).StatusCode);
        await b.ReadAsync();
        await b.ReadAsync();
        Assert.Equal(500, await b.SpentAsync());
    }

    [Fact]
    public async Task What_could_be_meant_in_two_ways_waits_for_the_person_and_is_entered_once()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var b = await Bound.StartAsync();
        var groceries = await b.TypeAsync(0, 2_500, "Supermarket");
        var tyres = await b.TypeAsync(-4, 10_000, "Tyres");
        await b.TypeAsync(1, 700, "Rožič");
        b.Books("p", 0, "25.00", "Petrol station");       // somebody else, the same amount and day
        b.Books("t", 0, "100.00", "Tyres");               // booked four days later
        b.Books("r", 1, "7.00", "PEKARNA ROZIC 0042 LJUBLJANA"); // plainly the same
        b.Books("x", 2, "30.00", "Shop abroad", currency: "USD");
        await b.ReadAsync();
        Assert.Equal(2_500 + 10_000 + 700, await b.SpentAsync()); // nothing twice, nothing guessed
        var waiting = await b.WaitingAsync();
        Assert.Equal(["currency Shop abroad", "same Petrol station", "same Tyres"], waiting.Select(w => $"{w.GetProperty("reason").GetString()} {w.GetProperty("payee").GetString()}").Order());
        Assert.Equal(3, (await b.StateAsync()).GetProperty("waiting").GetInt32());
        JsonElement Of(string payee) => waiting.Single(w => w.GetProperty("payee").GetString() == payee);
        Assert.Equal((groceries, "Supermarket"), (Of("Petrol station").GetProperty("entryId").GetGuid(), Of("Petrol station").GetProperty("entryPayee").GetString()));

        // Nonsense changes nothing; each is decided once; reading again brings none of them back.
        foreach (var wrong in new object[] { new { action = "same" }, new { action = "pay" }, new { action = "new", entryId = groceries }, new { } }) Assert.Equal(HttpStatusCode.BadRequest, await b.DecideAsync(Of("Petrol station"), wrong));
        Assert.Equal(HttpStatusCode.BadRequest, await b.DecideAsync(Of("Shop abroad"), new { action = "new" }));
        Assert.Equal(HttpStatusCode.NoContent, await b.DecideAsync(Of("Petrol station"), new { action = "new" }));
        Assert.Equal(HttpStatusCode.NoContent, await b.DecideAsync(Of("Tyres"), new { action = "same", entryId = tyres }));
        Assert.Equal(HttpStatusCode.NoContent, await b.DecideAsync(Of("Shop abroad"), new { action = "new", amountMinor = 2_760 }));
        Assert.Equal(HttpStatusCode.NotFound, await b.DecideAsync(Of("Tyres"), new { action = "new" }));
        await b.ReadAsync();
        Assert.Equal(2_500 + 2_500 + 10_000 + 700 + 2_760, await b.SpentAsync());
        Assert.Empty(await b.WaitingAsync());
        Assert.Equal(0L, await Q.Scalar<long>(b.Super, null, "select count(payload) from app.import_staging"));

        // Money that arrived from another own account: a transfer only if the person says so.
        var savings = (await b.A.PostJsonAsync("/api/accounts", new { name = "Savings", currency = "EUR" })).Id();
        var half = await b.TypeAsync(3, 40_000, "To everyday", on: savings);
        b.Books("s", 3, "400.00", "Ana", "CRDT");
        await b.ReadAsync();
        var transfer = Assert.Single(await b.WaitingAsync());
        Assert.Equal(("transfer", half, "Savings"), (transfer.GetProperty("reason").GetString(), transfer.GetProperty("entryId").GetGuid(), transfer.GetProperty("entryAccount").GetString()));
        Assert.Equal(HttpStatusCode.NoContent, await b.DecideAsync(transfer, new { action = "transfer", entryId = half }));
        Assert.Equal("transfer", await Q.Scalar<string>(b.Super, null, $"select kind from app.entries where id = '{half}'"));
    }

    /// <summary>Amount and day alone don't say that it is the same: with nobody looking, half of what was spent would be missing.</summary>
    [Fact]
    public async Task Without_a_name_that_says_so_nothing_is_taken_for_the_same()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var b = await Bound.StartAsync();
        await b.TypeAsync(0, 5_000, null);              // money from a machine
        await b.TypeAsync(1, 300, "Ok");
        await b.TypeAsync(2, 900, "Kmetija Novak");
        await b.TypeAsync(3, 800, "Lipa");
        b.Books("card", 0, "50.00", "Shoe shop");
        b.Books("short", 1, "3.00", "Cafe");
        b.Books("first", 2, "9.00", "Kmetija Kos");
        b.Books("lipa", 3, "8.00", "LIPA 12 LJUBLJANA"); // this one does
        b.Books("none", 4, "4.00", null);                // nothing like it is there
        await b.ReadAsync();
        await b.ReadAsync();
        var waiting = await b.WaitingAsync();
        Assert.Equal(["Cafe", "Kmetija Kos", "Shoe shop"], waiting.Select(w => w.GetProperty("payee").GetString()!).Order());
        Assert.Equal(5_000 + 300 + 900 + 800 + 400, await b.SpentAsync());
        foreach (var line in waiting) Assert.Equal(HttpStatusCode.NoContent, await b.DecideAsync(line, new { action = "new" }));
        await b.ReadAsync();
        Assert.Empty(await b.WaitingAsync());
        Assert.Equal(2 * (5_000 + 300 + 900) + 800 + 400, await b.SpentAsync());
        Assert.Equal(5L, await Q.Scalar<long>(b.Super, null, "select count(distinct entry_id) from app.bank_refs"));
    }

    [Fact]
    public async Task The_opening_balance_follows_only_what_is_booked_up_to_its_day_and_never_while_something_waits()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var b = await Bound.StartAsync(match: true, opening: 50_000);
        // The source doesn't say what is booked: nothing is moved.
        b.Books("a", 0, "10.00", "Shop");
        await b.ReadAsync();
        Assert.Equal(49_000, await b.BalanceAsync());
        Assert.Equal(JsonValueKind.Null, (await b.StateAsync()).GetProperty("balanceMinor").ValueKind);

        // A closing balance of day 1: what was booked later isn't in it.
        await b.TypeAsync(2, 2_500, "Supermarket");
        b.Bank.Balance = new(30_000, "EUR", Bound.Day.AddDays(1));
        b.Books("w", 2, "25.00", "Petrol station");
        await b.ReadAsync();
        Assert.Equal(46_500, await b.BalanceAsync()); // one waits
        Assert.Equal(HttpStatusCode.Conflict, (await b.A.PostAsJsonAsync($"/api/sources/{b.Source}/match", new { })).StatusCode);
        await b.DecideAsync(Assert.Single(await b.WaitingAsync()), new { action = "new" });
        await b.ReadAsync();
        Assert.Equal(30_000 - 2_500 - 2_500, await b.BalanceAsync());
        var state = await b.StateAsync();
        Assert.Equal((30_000L, 30_000L), (state.GetProperty("balanceMinor").GetInt64(), state.GetProperty("hereMinor").GetInt64()));
        await b.ReadAsync();
        Assert.Equal(25_000, await b.BalanceAsync()); // once
    }

    [Fact]
    public async Task A_payment_is_recognised_when_whoever_imported_it_is_gone()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var b = await Bound.StartAsync();
        b.Books("a", 0, "10.00", "Shop");
        await b.ReadAsync();
        var bor = await Q.Scalar<Guid>(b.Super, null, "insert into app.users (email, display_name) values ('bor@example.com', 'Bor') returning id");
        await Q.Exec(b.Super, null, $"update app.bank_refs set created_by = '{bor}'; delete from app.users where id = '{bor}'");
        Assert.Equal(1L, await Q.Scalar<long>(b.Super, null, "select count(*) from app.bank_refs where created_by is null"));
    }

    [Fact]
    public async Task A_real_account_is_bound_to_one_here_and_its_payments_arrive()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var plugin = new SourcePlugin();
        var way = new PluginWay(plugin);
        await using var api = new ApiFactory(await TestDatabase.CreateAsync(), new Dictionary<string, string?> { ["Auth:Domain"] = "budget.example.com" });
        await using var data = NpgsqlDataSource.Create(api.Db.ConnectionString("ctrack_worker"));
        var client = new PluginClient(new HttpClient(way), null, new PluginRelay(new Db(data)), NullLogger<PluginClient>.Instance);
        var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton(client)));
        HttpClient As(Guid user) { var c = host.CreateClient(); c.DefaultRequestHeaders.Add(TestAuthHandler.Header, user.ToString()); c.DefaultRequestHeaders.Add(CsrfHeaderMiddleware.HeaderName, "1"); return c; }
        var (ana, bor) = (await api.UserAsync("ana"), await api.UserAsync("bor"));
        var (a, b) = (As(ana), As(bor));
        var super = api.Db.ConnectionString("super");
        async Task<HttpStatusCode> PostAsync(HttpClient c, string url, object? body = null) => (await c.PostAsJsonAsync(url, body ?? new { })).StatusCode;
        const string Page = "/api/plugins/bank/pages/main";
        Task<HttpResponseMessage> PressAsync(string what, object? values = null) => a.PostAsJsonAsync($"{Page}/{what}?language=en", new { values = values ?? new { } });
        async Task<HttpStatusCode> SwitchOnAsync(HttpClient c, string? runs) => (await c.PutAsJsonAsync("/api/plugins/bank", new { allow = new[] { "add:entries" }, runs })).StatusCode;

        await Q.Exec(super, null, "insert into app.plugins (id) values ('bank')");
        Assert.Equal(HttpStatusCode.BadRequest, await SwitchOnAsync(a, null)); // where it runs is the person's choice
        Assert.Equal(HttpStatusCode.NoContent, await SwitchOnAsync(a, "server"));
        Assert.Equal("Bank", (await a.GetJsonAsync(Page)).GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.OK, (await PressAsync("make")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PressAsync("make")).StatusCode); // twice makes one
        Assert.Single(plugin.Boxes);
        Assert.Equal(HttpStatusCode.Conflict, await SwitchOnAsync(a, "computer")); // a key can't be moved
        async Task ApproveAsync() => Assert.Equal(HttpStatusCode.OK, (await PressAsync("back")).StatusCode);
        await ApproveAsync();
        async Task<JsonElement> SourceAsync(string name = "Everyday") => (await a.GetJsonAsync("/api/sources")).EnumerateArray().Single(x => x.GetProperty("number").GetString()!.StartsWith(name));
        Assert.Equal("Everyday, SI56 … 1234", (await SourceAsync()).GetProperty("number").GetString());

        // One real account, one here; same currency; only where one may enter something; not somebody else's.
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-10);
        var everyday = (await a.PostJsonAsync("/api/accounts", new { name = "Everyday", currency = "EUR" })).Id();
        var other = (await a.PostJsonAsync("/api/accounts", new { name = "Other", currency = "EUR" })).Id();
        var bors = (await b.PostJsonAsync("/api/accounts", new { name = "Bor's", currency = "EUR" })).Id();
        var (connection, dollars) = ((await SourceAsync()).Id(), (await SourceAsync("Dollars")).Id());
        async Task<HttpStatusCode> BindAsync(HttpClient c, Guid source, Guid account) => (await c.PutAsJsonAsync($"/api/sources/{source}/account", new { accountId = account, from = $"{day:yyyy-MM-dd}", matchBalance = true })).StatusCode;
        Assert.Equal(HttpStatusCode.NotFound, await BindAsync(a, connection, bors));
        Assert.Equal(HttpStatusCode.NotFound, await BindAsync(b, connection, bors));
        Assert.Equal(HttpStatusCode.NotFound, await BindAsync(a, Guid.NewGuid(), everyday));
        Assert.Equal(HttpStatusCode.BadRequest, await BindAsync(a, dollars, everyday));
        Assert.Equal(HttpStatusCode.NoContent, await BindAsync(a, connection, everyday));
        Assert.Equal(HttpStatusCode.Conflict, await BindAsync(a, connection, other));

        // Typed by hand before the bank knew it: recognised, not entered twice.
        await a.PostJsonAsync("/api/entries", new { accountId = everyday, kind = "expense", occurredOn = $"{day.AddDays(1):yyyy-MM-dd}", amountMinor = 1250, payee = "Shop" });
        plugin.Lines.AddRange([SourcePlugin.Line("r1", $"{day.AddDays(2):yyyy-MM-dd}", "12.50", "DBIT", "Shop"), SourcePlugin.Line("r2", $"{day.AddDays(3):yyyy-MM-dd}", "100.00", "CRDT", "Work")]);
        async Task<int> WorkAsync()
        {
            var due = await new SourceSchedule(data, NullLogger<SourceSchedule>.Instance).RunOnceAsync(default);
            if (due > 0) await new IntegrationSyncJob(data, new Db(data), [new PluginSourceProvider(SourcePlugin.About, new Db(data), client)], new CredentialProtector(new ConfigurationBuilder().Build()), NullLogger<IntegrationSyncJob>.Instance)
                .HandleAsync(JsonSerializer.SerializeToElement(new { connectionId = connection }), default);
            return due;
        }
        async Task<JsonElement> AccountAsync(HttpClient c, Guid id) => (await c.GetJsonAsync("/api/accounts")).EnumerateArray().Single(x => x.Id() == id);

        plugin.Balance = new(100_000, "EUR", day.AddDays(9));
        Assert.Equal(1, await WorkAsync());
        Assert.Equal(0, await WorkAsync()); // not again for twelve hours
        var here = await AccountAsync(a, everyday);
        Assert.Equal((100_000L, "mine"), (here.GetProperty("balanceMinor").GetInt64(), here.GetProperty("source").GetString())); // set to the bank's, once
        Assert.Equal(100_000 - 10_000 + 1250, here.GetProperty("openingMinor").GetInt64());
        Assert.Equal(2L, await Q.Scalar<long>(super, null, $"select count(*) from app.entries where account_id = '{everyday}'"));
        Assert.Equal(0L, await Q.Scalar<long>(super, null, "select count(payload) from app.import_staging"));
        Assert.Equal(HttpStatusCode.Conflict, await PostAsync(a, $"/api/sources/{connection}/read")); // read a moment ago

        // Read again with a new line and another balance: the difference shows, nothing is moved by itself.
        async Task AgainAsync() { await Q.Exec(super, null, "update app.integration_connections set next_sync_at = now(), last_sync_at = now() - interval '1 day' where account_id is not null"); await WorkAsync(); }
        plugin.Lines.Add(SourcePlugin.Line("r3", $"{day.AddDays(4):yyyy-MM-dd}", "20.00", "DBIT", "Cafe"));
        plugin.Balance = plugin.Balance with { Minor = 98_500 };
        await AgainAsync();
        Assert.Equal(98_000, (await AccountAsync(a, everyday)).GetProperty("balanceMinor").GetInt64());
        Assert.Equal(98_500, (await SourceAsync()).GetProperty("balanceMinor").GetInt64());
        Assert.Equal(HttpStatusCode.NotFound, await PostAsync(b, $"/api/sources/{connection}/match"));
        Assert.Equal(HttpStatusCode.NoContent, await PostAsync(a, $"/api/sources/{connection}/match"));
        Assert.Equal(98_500, (await AccountAsync(a, everyday)).GetProperty("balanceMinor").GetInt64());

        // The bank is busy: later, without five tries. The access ended: nothing until it is approved again, then it goes on.
        plugin.Trouble = "busy";
        await AgainAsync();
        Assert.Equal(("active", "busy"), ((await SourceAsync()).GetProperty("status").GetString(), (await SourceAsync()).GetProperty("problem").GetString()));
        plugin.Trouble = "expired";
        await AgainAsync();
        Assert.Equal("expired", (await SourceAsync()).GetProperty("status").GetString());
        await Q.Exec(super, null, "update app.integration_connections set next_sync_at = now()");
        Assert.Equal(0, await WorkAsync());
        plugin.Trouble = null;
        await ApproveAsync();
        Assert.Equal((connection, "active"), ((await SourceAsync()).Id(), (await SourceAsync()).GetProperty("status").GetString()));
        Assert.Equal(1, await WorkAsync());
        Assert.Equal(3L, await Q.Scalar<long>(super, null, $"select count(*) from app.entries where account_id = '{everyday}'"));

        // Others: see on a shared account that something feeds it, can't bind it a second time, and nothing else.
        await a.PostJsonAsync($"/api/accounts/{everyday}/members", new { email = "bor@example.com", role = "contributor" });
        Assert.Equal("other", (await AccountAsync(b, everyday)).GetProperty("source").GetString());
        Assert.Equal(0, (await b.GetJsonAsync("/api/sources")).GetArrayLength());
        foreach (var url in new[] { $"/api/sources/{connection}", $"/api/sources/{connection}/account" }) Assert.Equal(HttpStatusCode.NotFound, (await b.DeleteAsync(url)).StatusCode);
        foreach (var (role, sql) in new[] { ("ctrack_admin", "select part from app.plugin_boxes"), ("ctrack_admin", "select source_name from app.integration_connections"), ("ctrack_worker", "delete from app.plugin_boxes") })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(api.Db.ConnectionString(role), null, sql))).SqlState);
        Assert.Equal(0L, await Q.Scalar<long>(api.Db.ConnectionString("ctrack_app"), bor, "select count(*) from app.plugin_boxes"));
        var end = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(180);
        Assert.Contains((await a.GetJsonAsync($"/api/calendar?from={end.AddDays(-2):yyyy-MM-dd}&to={end.AddDays(2):yyyy-MM-dd}")).EnumerateArray(), x => x.GetProperty("kind").GetString() == "source");
        Assert.All(way.Heard, x => { Assert.DoesNotContain(ana.ToString(), x); Assert.DoesNotContain("ana@", x); });

        // Switched off, by the person or for everybody, or with the account disabled: it waits.
        foreach (var (no, yes) in new[] { ($"update app.users set status = 'disabled' where id = '{ana}'", $"update app.users set status = 'active' where id = '{ana}'"),
            ("update app.plugins set state = 'off'", "update app.plugins set state = 'on'"), ("update app.plugin_people set allowed = '{}'", "update app.plugin_people set allowed = '{add:entries}'") })
        {
            await Q.Exec(super, null, "update app.integration_connections set next_sync_at = now() where account_id is not null; " + no);
            Assert.Equal(0, await WorkAsync());
            await Q.Exec(super, null, yes);
        }
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync("/api/plugins/bank")).StatusCode);
        Assert.Equal(0, await WorkAsync());
        Assert.Equal(HttpStatusCode.NoContent, await SwitchOnAsync(a, null)); // where its key is, is known
        Assert.Equal(1, await WorkAsync());

        // Unbound and bound again to the same account: nothing arrives twice. Then all of it is removed: entries stay, the key is gone.
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/sources/{connection}/account")).StatusCode);
        Assert.Equal(JsonValueKind.Null, (await AccountAsync(a, everyday)).GetProperty("source").ValueKind);
        connection = (await SourceAsync()).Id();
        Assert.Equal(HttpStatusCode.NoContent, await BindAsync(a, connection, everyday));
        Assert.Equal(1, await WorkAsync());
        Assert.Equal(3L, await Q.Scalar<long>(super, null, $"select count(*) from app.entries where account_id = '{everyday}'"));
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync($"/api/sources/{dollars}")).StatusCode);
        Assert.Single((await a.GetJsonAsync("/api/sources")).EnumerateArray());
        Assert.Equal(HttpStatusCode.OK, (await a.DeleteAsync("/api/plugins/bank/data")).StatusCode);
        Assert.Empty(plugin.Boxes);
        Assert.Equal(0L, await Q.Scalar<long>(super, null, "select (select count(*) from app.plugin_boxes) + (select count(*) from app.integration_connections) + (select count(*) from app.plugin_people)"));
        Assert.Equal(3L, await Q.Scalar<long>(super, null, $"select count(*) from app.entries where account_id = '{everyday}'"));

        // And the page is there to start again on.
        await SwitchOnAsync(a, "server");
        Assert.Contains("Nothing here yet", await a.GetStringAsync(Page));
    }
}
