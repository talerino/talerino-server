using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Ctrack.Api;
using Ctrack.Core;
using Ctrack.Plugins;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Record = Ctrack.Plugins.Record;

namespace Ctrack.Tests;

/// <summary>What Talerino lets a plugin do and show, whatever the plugin says (docs/plugins.md).</summary>
public sealed class PluginRules
{
    /// <summary>With records as they could be after some use. The real plugins do the same in their own repositories.</summary>
    private static readonly List<Record> Used = [Record.Of("thing", "a", new { name = "Zajtrk", on = "2027-01-05", minor = 1250 }), Record.Of("thing", "b", new { name = "x", on = "2026-01-05" })];
    private static readonly DateOnly Today = new(2027, 1, 1);

    [Theory, InlineData("en"), InlineData("sl")]
    public async Task Its_pages_can_be_drawn_and_everything_on_them_works(string language)
    {
        foreach (var edit in new[] { true, false }) foreach (var records in new[] { Used, [] }) await PluginCheck.PagesAsync(new ExamplePlugin(), language, Today, edit, records);
    }

    private static readonly Plugin Allowed = Plugin.Parse("""
        {"contract":1,"id":"abc","name":{"en":"A","sl":"A"},"about":{"en":"B","sl":"B"},"runsOn":["server"],"may":["add:dates"],"hosts":["example.com"],
         "pages":[{"id":"main","title":{"en":"M","sl":"M"},"place":"finance","kinds":["thing"]}]}
        """);

    [Fact]
    public void An_answer_can_do_no_more_than_the_description_says()
    {
        var look = new Ask("main", "en", Today, true, []);
        var press = look with { Do = "x" };
        string? Page(params Block[] blocks) => Check.Problem(Allowed, look, new Answer(new PageView("T", [.. blocks])));
        string? Link(string to) => Page(new Block("actions", Actions: [new Act("L", Link: to)]));
        Assert.Null(Link("https://example.com/a?b=c"));
        Assert.Null(Link("https://www.example.com/"));
        foreach (var bad in new[] { "http://example.com/", "https://example.com.evil.net/", "https://evilexample.com/", "https://a@example.com/", "https://example.com:444/", "javascript:alert(1)", "//example.com", "" }) Assert.NotNull(Link(bad));
        Assert.NotNull(Page(new Block("html", Text: "<script>")));
        Assert.NotNull(Page(new Block("table", Columns: ["A"], Rows: [new Row(["x", "y"])])));
        Assert.NotNull(Page(new Block("facts", Facts: [new Fact("A", new Value("x", Minor: 5, Currency: "EUR"))])));
        Assert.NotNull(Page(new Block("facts", Facts: [new Fact("A", new Value(Minor: 5))])));
        Assert.NotNull(Page(new Block("actions", Actions: [new Act("A", Form: "missing")])));
        Assert.NotNull(Page(new Block("actions", Actions: [new Act("A", Do: "x", Link: "https://example.com")])));
        Assert.NotNull(Page(new Block("text", Text: new string('x', 6000))));
        Assert.NotNull(Page(new Block("steps", Steps: [[new Block("steps", Steps: [[new Block("steps", Steps: [[new Block("text", Text: "x")]])]])]])));
        // Looking never changes anything; pressing changes only what is its own.
        Assert.NotNull(Check.Problem(Allowed, look, new Answer(new PageView("T", []), Put: [Record.Of("thing", "a", new { })])));
        Assert.NotNull(Check.Problem(Allowed, look, new Answer()));
        string? Put(Record r) => Check.Problem(Allowed, press, new Answer(Put: [r]));
        Assert.Null(Put(Record.Of("thing", "a", new { x = 1 })));
        Assert.Null(Put(Record.DateOf("a", Today, "T")));
        Assert.NotNull(Put(Record.Of("other", "a", new { })));
        Assert.NotNull(Put(Record.Of("thing", "a b", new { })));
        Assert.NotNull(Put(Record.Of("thing", "a", "text")));
        Assert.NotNull(Put(Record.Of("thing", "a", new { x = new string('x', 30_000) })));
        Assert.NotNull(Put(Record.Of("date", "a", new { on = "2027-02-31", title = "T" })));
        Assert.NotNull(Check.Problem(Allowed with { May = [] }, press, new Answer(Put: [Record.DateOf("a", Today, "T")])));
        Assert.NotNull(Check.Problem(Allowed, press, new Answer(Go: "https://evil.net/")));
        // Accounts and payments only from a plugin that may enter them, and only when it was asked to read.
        var enters = Allowed with { May = ["add:entries"] };
        var found = new Answer(Sources: [new Source("r", "Bank")]);
        Assert.Null(Check.Problem(enters, press, found));
        Assert.NotNull(Check.Problem(Allowed, press, found));
        Assert.NotNull(Check.Problem(enters, look, found with { Page = new PageView("T", []) }));
        var read = look with { Read = new ReadAsk("r", Today) };
        string? Lines(params Line[] lines) => Check.Problem(enters, read, new Answer(Lines: [.. lines]));
        var line = new Line("a", Today, 100, "EUR", false);
        Assert.Null(Lines(line, line with { Id = "b" }));
        Assert.Null(Check.Problem(enters, read, new Answer(Trouble: "busy")));
        foreach (var wrong in new[] { line with { Minor = 0 }, line with { Minor = -5 }, line with { Currency = "EURO" }, line with { Id = "" }, line with { On = default }, line with { Name = "a\0b" } }) Assert.NotNull(Lines(wrong));
        Assert.NotNull(Lines(line, line));
        Assert.NotNull(Check.Problem(Allowed, read, new Answer(Lines: [line])));
        Assert.NotNull(Check.Problem(enters, press, new Answer(Lines: [line])));
        Assert.NotNull(Check.Problem(enters, read, new Answer(Lines: [line], Go: "https://example.com/")));
        Assert.NotNull(Check.Problem(enters, read, new Answer(Trouble: "Ana's bank said no")));
        Assert.NotNull(Page(new Block("file", Text: "x", Name: "../a.pem")));
        Assert.NotNull(Page(new Block("file", Text: "x", Name: "a.exe")));
        Assert.NotNull(Check.Problem(Allowed, press, new Answer(Delete: [new RecordName("other", "a")])));
        Assert.NotNull(Check.Problem(Allowed with { May = [] }, press, new Answer(Delete: [new RecordName("date", "a")])));
        Assert.Null(Check.Problem(Allowed, press, new Answer(Delete: [new RecordName("thing", "a"), new RecordName("date", "a")])));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Answer>("""{"script":"x"}""", Wire.Json));
    }

    /// <summary>The real API and the example, one asking the other.</summary>
    [Fact]
    public async Task A_page_from_end_to_end_with_data_that_Talerino_keeps()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var api = new ApiFactory(await TestDatabase.CreateAsync());
        var other = new Other();
        PluginClient? way = null;
        var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddTransient(_ => way!)));
        await using var data = Npgsql.NpgsqlDataSource.Create(api.Db.ConnectionString("ctrack_app"));
        void Use(HttpClient http) => way = new PluginClient(http, null, new PluginRelay(new Db(data)), NullLogger<PluginClient>.Instance);
        Use(new HttpClient(new PluginWay(new ExamplePlugin())));
        HttpClient As(Guid user) { var c = host.CreateClient(); c.DefaultRequestHeaders.Add(TestAuthHandler.Header, user.ToString()); c.DefaultRequestHeaders.Add(CsrfHeaderMiddleware.HeaderName, "1"); return c; }
        var (ana, bor, eva) = (await api.UserAsync("ana"), await api.UserAsync("bor"), await api.UserAsync("eva"));
        var (a, b, e) = (As(ana), As(bor), As(eva));
        var super = api.Db.ConnectionString("super");
        const string Page = "/api/plugins/example/pages/main";
        async Task<int> RowsAsync(HttpClient c, string whose = "") => (await c.GetJsonAsync($"{Page}?language=en{whose}")).GetProperty("blocks").EnumerateArray().Single(x => x.GetProperty("kind").GetString() == "table").GetProperty("rows").GetArrayLength();
        async Task<HttpStatusCode> SaveAsync(HttpClient c, string name, Guid? whose = null) => (await c.PostAsJsonAsync($"{Page}/save", new { values = new { name, on = "2027-01-05", cost = "1250" }, whose })).StatusCode;

        // Not installed, not switched on, no such page: nothing.
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync(Page)).StatusCode);
        await Q.Exec(super, null, "insert into app.plugins (id) values ('example')");
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync(Page)).StatusCode);
        foreach (var c in new[] { a, b, e }) Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsJsonAsync("/api/plugins/example", new { allow = new[] { "add:dates" } })).StatusCode);
        foreach (var no in new[] { "/api/plugins/example/pages/other", "/api/plugins/nothing/pages/main", $"{Page}?whose={Guid.NewGuid()}" }) Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync(no)).StatusCode);

        Assert.Equal("Primer", (await a.GetJsonAsync($"{Page}?language=sl")).GetProperty("title").GetString());
        Assert.Equal(HttpStatusCode.OK, await SaveAsync(a, "Course"));
        Assert.Equal((1, 0), (await RowsAsync(a), await RowsAsync(b)));
        var refused = await a.PostAsJsonAsync($"{Page}/save", new { values = new { name = "" } });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("Enter a name", await refused.Content.ReadAsStringAsync());
        async Task<string> DatesAsync(HttpClient c) => string.Join(",", (await c.GetJsonAsync("/api/calendar?from=2027-01-01&to=2027-01-31")).EnumerateArray().Select(d => $"{d.GetProperty("kind").GetString()} {d.GetProperty("title").GetString()}"));
        Assert.Equal(("plugin Course", ""), (await DatesAsync(a), await DatesAsync(b)));

        // A community's data: its members have it, a viewer only looks, everybody else has nothing.
        var home = (await a.PostJsonAsync("/api/communities", new { name = "Home" })).Id();
        await Q.Exec(super, null, $"insert into app.community_members (community_id, user_id, role) values ('{home}', '{bor}', 'viewer')");
        Assert.Equal(HttpStatusCode.OK, await SaveAsync(a, "Together", home));
        Assert.Equal((1, 1, 1), (await RowsAsync(a), await RowsAsync(a, $"&whose={home}"), await RowsAsync(b, $"&whose={home}")));
        Assert.Equal(HttpStatusCode.Forbidden, await SaveAsync(b, "Mine", home));
        Assert.Equal(HttpStatusCode.NotFound, await SaveAsync(e, "Mine", home));
        Assert.Equal(HttpStatusCode.NotFound, (await e.GetAsync($"{Page}?whose={home}")).StatusCode);
        Assert.Equal("plugin Together", await DatesAsync(b));

        // The plugin never learns who asks. What it answers wrongly is neither shown nor saved, and its texts don't get out.
        Use(new HttpClient(other));
        foreach (var wrong in new[] { """{"page":{"title":"T","blocks":[{"kind":"html","text":"Secret"}]}}""", """{"page":{"title":"T","blocks":[]},"put":[{"kind":"thing","key":"x","value":{}}]}""", "<html>Secret", "null", """{"evil":1}""" })
        {
            other.Says = wrong;
            var answer = await a.GetAsync(Page);
            Assert.Equal(HttpStatusCode.BadGateway, answer.StatusCode);
            Assert.DoesNotContain("Secret", await answer.Content.ReadAsStringAsync());
        }
        Assert.DoesNotContain(ana.ToString(), other.Heard);
        Assert.DoesNotContain("ana@example.com", other.Heard);
        Assert.Equal(["http://plugin-example:8080/v1/ask"], other.Where.Distinct());
        other.Says = """{"put":[{"kind":"other","key":"x","value":{}}]}""";
        Assert.Equal(HttpStatusCode.BadGateway, await SaveAsync(a, "x"));
        // More than the person allowed: the date is left out, the rest is kept.
        await Q.Exec(super, null, "update app.plugin_people set allowed = '{}'");
        other.Says = """{"put":[{"kind":"thing","key":"n","value":{"name":"N","on":"2027-01-09"}},{"kind":"date","key":"n","value":{"on":"2027-01-09","title":"N"}}]}""";
        Assert.Equal(HttpStatusCode.OK, await SaveAsync(a, "x"));
        Assert.Equal(0L, await Q.Scalar<long>(super, null, "select count(*) from app.plugin_records where kind = 'date' and key = 'n'"));
        Assert.Equal("", await DatesAsync(a));
        other.Status = HttpStatusCode.InternalServerError;
        Assert.Contains("currently unavailable", await (await a.GetAsync(Page)).Content.ReadAsStringAsync());
        Use(new HttpClient(new PluginWay(new ExamplePlugin())));
        Assert.Equal(2, await RowsAsync(a));

        // Switched off: the data waits. Uninstalled with its data: gone for everybody.
        Assert.Equal(HttpStatusCode.NoContent, (await a.DeleteAsync("/api/plugins/example")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync(Page)).StatusCode);
        Assert.True(await Q.Scalar<long>(super, null, "select count(*) from app.plugin_records") > 0);
        foreach (var role in new[] { "ctrack_admin", "ctrack_worker" })
            Assert.Equal("42501", (await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Q.Exec(api.Db.ConnectionString(role), null, "select * from app.plugin_records"))).SqlState);
        await Q.Exec(api.Db.ConnectionString("ctrack_admin"), null, "delete from app.plugins where id = 'example'");
        Assert.Equal(0L, await Q.Scalar<long>(super, null, "select count(*) from app.plugin_records"));
    }

    /// <summary>A plugin that was taken over: it says what it likes.</summary>
    private sealed class Other : HttpMessageHandler
    {
        public string Says = "", Heard = "";
        public HttpStatusCode Status = HttpStatusCode.OK;
        public List<string> Where { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Where.Add(request.RequestUri!.ToString());
            Heard += request.Headers + await request.Content!.ReadAsStringAsync(ct);
            return new(Status) { Content = new StringContent(Says, Encoding.UTF8, "application/json") };
        }
    }
}
