using System.Net;
using System.Net.Http.Json;
using Ctrack.Api;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace Ctrack.Tests;

public sealed class DemoTests
{
    /// <summary>With the real sessions, as SignInTests does it, not the test's own way to sign in.</summary>
    private sealed class DemoServer(TestDatabase db, string? minutes = "120", Dictionary<string, string?>? settings = null) : WebApplicationFactory<CsrfHeaderMiddleware>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:App"] = db.ConnectionString("ctrack_app"), ["Demo:Minutes"] = minutes,
                ["Files:Path"] = Path.Combine(Path.GetTempPath(), db.Name), ["Files:KeepFreeMegabytes"] = "0", ["Files:Key"] = Convert.ToBase64String(new byte[32]) }).AddInMemoryCollection(settings ?? []));
        }

        public HttpClient Visitor()
        {
            var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true, BaseAddress = new Uri("https://localhost") });
            client.DefaultRequestHeaders.Add(CsrfHeaderMiddleware.HeaderName, "1");
            return client;
        }
    }

    [Fact]
    public async Task Each_visitor_has_a_household_of_their_own_until_the_time_is_over()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        await using var server = new DemoServer(db);
        var (one, two) = (server.Visitor(), server.Visitor());
        Assert.Equal(120, (await one.GetJsonAsync("/auth/methods")).GetProperty("demoMinutes").GetInt32());
        foreach (var (who, language) in new[] { (one, "en"), (two, "sl") })
        {
            var started = await who.PostAsJsonAsync("/auth/demo", new { language });
            Assert.True(started.StatusCode == HttpStatusCode.NoContent, await started.Content.ReadAsStringAsync());
        }
        var ends = (await one.GetJsonAsync("/api/me")).GetProperty("demoEndsAt").GetDateTimeOffset() - DateTimeOffset.UtcNow;
        Assert.InRange(ends.TotalMinutes, 118, 121);

        async Task<string[]> NamesAsync(HttpClient who) => [.. (await who.GetJsonAsync("/api/accounts")).EnumerateArray().Select(a => a.GetProperty("name").GetString()!)];
        Assert.Contains("Current account", await NamesAsync(one));
        Assert.Contains("Osebni račun", await NamesAsync(two));
        await one.PostJsonAsync("/api/accounts", new { name = "Mine alone", currency = "EUR" });
        Assert.Equal(8, (await NamesAsync(one)).Length);
        Assert.Equal(7, (await NamesAsync(two)).Length);
        foreach (var page in new[] { "/api/items", "/api/projects", "/api/forecasts", "/api/shopping-lists", "/api/cost-centres", "/api/recurring", "/api/documents", "/api/communities" })
            Assert.NotEqual(0, (await two.GetJsonAsync(page)).GetArrayLength());

        // The second person of the household: shares, and keeps something to themselves.
        var super = db.ConnectionString("super");
        Assert.Equal(4, await Q.Scalar<long>(super, null, "select count(*) from app.users"));
        var visitor = await Q.Scalar<Guid>(super, null, "select owner_id from app.accounts where name = 'Mine alone'");
        var app = db.ConnectionString("ctrack_app");
        Assert.Equal(1, await Q.Scalar<long>(app, visitor, "select count(*) from app.entries e where visibility = 'amount_only' and not app.can_see_details(e.id)"));
        Assert.Equal(1, await Q.Scalar<long>(app, visitor, "select count(*) from app.shopping_items where text = 'Toilet paper' and added_by <> app.current_user_id()"));
        Assert.Equal(0, await Q.Scalar<long>(super, null, "select count(*) from app.entries where occurred_on > current_date"));
        Assert.Equal(0, await Q.Scalar<long>(super, null, "select count(*) from app.entries e where not exists (select 1 from app.entry_details d where d.entry_id = e.id)")); // would look private
        // Consumables shows what is counted in stock; receipts know the items.
        Assert.Equal(6, await Q.Scalar<long>(app, visitor, "select count(*) from app.products where track_mode = 'stock'"));
        Assert.Equal(2, await Q.Scalar<long>(app, visitor, "select count(*) from app.receipt_lines where product_id is not null"));
        Assert.Equal(1, await Q.Scalar<long>(app, visitor, "select count(*) from app.receipt_scans where status = 'read'"));
        // Each paper can be opened, and is a PDF.
        foreach (var paper in (await two.GetJsonAsync("/api/documents")).EnumerateArray())
            Assert.StartsWith("%PDF-", await two.GetStringAsync($"/api/document-versions/{paper.GetProperty("versionId").GetGuid()}/file"));
        // Nobody can ask for a third person, and nobody but a visitor for a second.
        await Assert.ThrowsAsync<PostgresException>(() => Q.Scalar<Guid>(app, visitor, "select app.demo_companion('X')"));
        await Assert.ThrowsAsync<PostgresException>(() => Q.Scalar<Guid>(app, null, "select app.demo_companion('X')"));

        // Starting again while signed in keeps what is there.
        Assert.Equal(HttpStatusCode.NoContent, (await one.PostAsJsonAsync("/auth/demo", new { language = "en" })).StatusCode);
        Assert.Contains("Mine alone", await NamesAsync(one));

        await Q.Exec(super, null, $"update app.user_identities set created_at = now() - interval '3 hours' where user_id = '{visitor}' or subject = 'with:{visitor}'");
        await using var data = NpgsqlDataSource.Create(db.ConnectionString("ctrack_app"));
        Assert.Equal((1, 0, null), await DemoClearing.ClearAsync(data, 120));
        Assert.Equal(7, (await NamesAsync(two)).Length);
        foreach (var (what, left) in new[] { ("accounts", 7), ("users", 2), ("communities", 1), ("documents", 4), ("receipt_scans", 2) })
            Assert.Equal((what, left), (what, await Q.Scalar<long>(super, null, $"select count(*) from app.{what}")));
    }

    /// <summary>The sample receipt waits to be looked at, so that has to work: corrected, then added to the ledger, as the page does it.</summary>
    [Fact]
    public async Task The_waiting_receipt_can_be_added_to_the_ledger()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var server = new DemoServer(await TestDatabase.CreateAsync());
        var who = server.Visitor();
        await who.PostAsJsonAsync("/auth/demo", new { language = "en" });
        var id = (await who.GetJsonAsync("/api/receipts/scans")).EnumerateArray().Single(s => s.GetProperty("status").GetString() == "read").Id();
        var url = $"/api/receipts/scans/{id}";
        var read = (await who.GetJsonAsync(url)).GetProperty("result");
        var account = (await who.GetJsonAsync("/api/accounts")).EnumerateArray().First(a => a.GetProperty("currency").GetString() == read.GetProperty("currency").GetString()).Id();
        var saved = await who.PutAsJsonAsync(url, read);
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
        var applied = await who.PostAsJsonAsync($"{url}/apply", new { accountId = account });
        Assert.True(applied.IsSuccessStatusCode, await applied.Content.ReadAsStringAsync());
        Assert.Equal("applied", (await who.GetJsonAsync(url)).GetProperty("status").GetString());
        // A photo of one's own is still refused.
        using var form = new MultipartFormDataContent { { new ByteArrayContent([1, 2, 3]), "file", "receipt.jpg" } };
        Assert.Equal(HttpStatusCode.Forbidden, (await who.PostAsync("/api/receipts/scans", form)).StatusCode);
    }

    [Fact]
    public async Task One_visitor_cannot_fill_the_server()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var server = new DemoServer(await TestDatabase.CreateAsync(), settings: new() { ["RateLimit:RequestsPerMinute"] = "100000" });
        var (one, two) = (server.Visitor(), server.Visitor());
        foreach (var who in new[] { one, two }) await who.PostAsJsonAsync("/auth/demo", new { language = "en" });
        Task<HttpResponseMessage> Write(HttpClient who, string note) => who.PostAsJsonAsync("/api/shopping-lists", new { name = "", note });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await one.PostAsync("/api/shopping-lists", new StringContent(new string('x', DemoMiddleware.MostBytes + 1)))).StatusCode);
        // Refused ones count too: they are work as well.
        await Parallel.ForAsync(0, DemoMiddleware.MostChanges, new ParallelOptions { MaxDegreeOfParallelism = 8 }, async (_, _) => Assert.NotEqual(HttpStatusCode.TooManyRequests, (await Write(one, "")).StatusCode));
        var refused = await Write(one, "");
        Assert.Equal((HttpStatusCode.TooManyRequests, DemoMiddleware.Enough), (refused.StatusCode, await refused.Content.ReadAsStringAsync()));
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await Write(two, "")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await one.GetAsync("/api/accounts")).StatusCode); // looking goes on
        Assert.True((await one.PostAsync("/api/logout", null)).IsSuccessStatusCode);
    }

    /// <summary>The household is the same in every language: what belongs together is found by its name, and a text can have an apostrophe in it.</summary>
    [Fact]
    public async Task The_household_is_complete_in_every_language()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        await using var server = new DemoServer(db);
        var counts = new Dictionary<string, string>();
        foreach (var language in Texts.Languages.Append("en"))
        {
            var who = server.Visitor();
            var started = await who.PostAsJsonAsync("/auth/demo", new { language });
            Assert.True(started.StatusCode == HttpStatusCode.NoContent, $"{language}: {await started.Content.ReadAsStringAsync()}");
            var me = (await who.GetJsonAsync("/api/me")).GetProperty("id").GetGuid();
            counts[language] = await Q.Scalar<string>(db.ConnectionString("ctrack_app"), me, """
                select concat_ws(' ', (select count(*) from app.entries), (select count(*) from app.entry_details where category_id is not null), (select count(*) from app.categories), (select count(*) from app.items), (select count(*) from app.products),
                  (select count(*) from app.document_links), (select count(*) from app.receipt_lines where product_id is not null), (select count(*) from app.receipt_scans), (select count(*) from app.payees))
                """);
        }
        Assert.All(counts, c => Assert.Equal((c.Key, counts["en"]), (c.Key, c.Value)));
    }

    /// <summary>0060: entries are found by the accounts one may see, asked for once, and must be the same as when each entry was asked about.</summary>
    [Fact]
    public async Task The_faster_check_shows_the_same_entries()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        await using var server = new DemoServer(db);
        foreach (var language in new[] { "en", "sl" }) await server.Visitor().PostAsJsonAsync("/auth/demo", new { language });
        var super = db.ConnectionString("super");
        // Every role on every kind of account: people of one household on accounts of the other, directly and through a community.
        await Q.Exec(super, null, """
            insert into app.account_members (account_id, user_id, role) select a.id, u.id, (array['manager', 'contributor', 'viewer'])[1 + (row_number() over ())::int % 3]
              from app.accounts a cross join app.users u where hashtext(a.id::text || u.id::text) % 3 = 0 on conflict do nothing;
            insert into app.community_members (community_id, user_id, role) select c.id, u.id, 'viewer' from app.communities c cross join app.users u where hashtext(c.id::text || u.id::text) % 2 = 0 on conflict do nothing;
            """);
        var app = db.ConnectionString("ctrack_app");
        var seen = 0L;
        for (var n = 0; n < 4; n++)
        {
            var user = await Q.Scalar<Guid>(super, null, $"select id from app.users order by id offset {n} limit 1");
            // As the owner of the tables, whom row-level security doesn't hide anything from, but asking as that person.
            var old = await Q.Scalar<string>(super, user, "select coalesce(string_agg(id::text, ',' order by id), '') from app.entries where app.member_role(account_id) is not null or (to_account_id is not null and app.member_role(to_account_id) is not null)");
            Assert.Equal(old, await Q.Scalar<string>(app, user, "select coalesce(string_agg(id::text, ',' order by id), '') from app.entries"));
            seen += old.Length;
        }
        Assert.NotEqual(0, seen);
        Assert.Equal(0, await Q.Scalar<long>(app, null, "select count(*) from app.entries"));
        Assert.Equal(0, await Q.Scalar<long>(app, Guid.NewGuid(), "select count(*) from app.entries"));
    }

    [Theory]
    [InlineData("mailto:ana@example.com", "mailto:ana@example.com")]
    [InlineData(" https://example.com/contact ", "https://example.com/contact")]
    [InlineData("http://example.com/", null)]
    [InlineData("javascript:alert(1)", null)]
    [InlineData("example.com", null)]
    [InlineData("", null)]
    public void Only_addresses_become_links(string text, string? link) => Assert.Equal(link, SignInEndpoints.Link(text, Uri.UriSchemeMailto));

    [Fact]
    public async Task Off_unless_set_and_refused_where_people_have_accounts()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        await using (var ordinary = new DemoServer(db, null))
        {
            Assert.Equal(HttpStatusCode.NotFound, (await ordinary.Visitor().PostAsJsonAsync("/auth/demo", new { language = "en" })).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await ordinary.Visitor().PostAsJsonAsync("/api/documents", new { })).StatusCode);
        }
        var app = db.ConnectionString("ctrack_app");
        var ana = await Q.Scalar<Guid>(app, null, "select app.resolve_user('google', 'ana', 'ana@example.com', 'Ana', true)");
        await Q.Exec(app, ana, $"insert into app.accounts (owner_id, name) values ('{ana}', 'Real')");
        await using var server = new DemoServer(db);
        Assert.Equal(HttpStatusCode.Conflict, (await server.Visitor().PostAsJsonAsync("/auth/demo", new { language = "en" })).StatusCode);
        // The clean-up never finds anybody but visitors.
        await Q.Exec(db.ConnectionString("super"), null, "update app.users set created_at = now() - interval '1 year'; update app.user_identities set created_at = now() - interval '1 year'");
        await using var data = NpgsqlDataSource.Create(app);
        Assert.Equal((0, 0, null), await DemoClearing.ClearAsync(data, 5));
        Assert.Equal(1, await Q.Scalar<long>(app, ana, "select count(*) from app.accounts"));
    }

    [Theory]
    [InlineData("POST", "/api/documents", true)]
    [InlineData("post", "/API/Documents/", true)]
    [InlineData("POST", "/api/receipts/scans", true)]
    [InlineData("POST", "/api/receipts/scans/", true)]
    [InlineData("PUT", "/api/receipts/scans/11111111-1111-1111-1111-111111111111", false)]
    [InlineData("POST", "/api/receipts/scans/11111111-1111-1111-1111-111111111111/apply", false)]
    [InlineData("POST", "/api/communities/6f1c/invites", true)]
    [InlineData("POST", "/api/communities/6f1c/links", true)]
    [InlineData("POST", "/api/agents/pairing", true)]
    [InlineData("POST", "/api/calendar/feed", true)]
    [InlineData("POST", "/api/sign-in/password", true)]
    [InlineData("POST", "/auth/local/link/accept", true)]
    [InlineData("POST", "/api/import/bank", true)]
    [InlineData("POST", "/api/import/entries/save", true)]
    [InlineData("POST", "/api/export/entries", false)]
    [InlineData("GET", "/api/documents", false)]
    [InlineData("POST", "/auth/demo", false)]
    [InlineData("POST", "/api/communities", false)]
    [InlineData("POST", "/api/entries", false)]
    [InlineData("POST", "/api/documentsx", false)]
    [InlineData("PUT", "/api/documents/11111111-1111-1111-1111-111111111111", false)] // title, tags
    [InlineData("DELETE", "/api/documents/11111111-1111-1111-1111-111111111111", true)]
    [InlineData("PUT", "/api/documents/11111111-1111-1111-1111-111111111111/community", true)]
    [InlineData("PUT", "/api/document-versions/11111111-1111-1111-1111-111111111111/text", true)]
    public void What_a_visitor_cannot_do(string method, string path, bool refused) => Assert.Equal(refused, DemoMiddleware.Refuses(method, path));

    [Fact]
    public async Task Visitors_do_not_send_the_server_out_to_ask_about_barcodes()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var db = await TestDatabase.CreateAsync();
        await using var server = new DemoServer(db);
        var who = server.Visitor();
        await who.PostAsJsonAsync("/auth/demo", new { language = "en" });
        var answer = await who.PostJsonAsync("/api/barcodes", new { code = "3838800012345" });
        Assert.False(answer.GetProperty("pending").GetBoolean());
        Assert.Equal(0L, await Q.Scalar<long>(db.ConnectionString("super"), null, "select count(*) from app.jobs where kind = 'barcode.lookup'"));
    }
}
