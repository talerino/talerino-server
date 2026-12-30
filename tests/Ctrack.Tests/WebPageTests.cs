using System.Net;

namespace Ctrack.Tests;

/// <summary>The server gives out the web app itself (docs/deployment.md): every address of the app is its page, and nothing of the API is.</summary>
public sealed class WebPageTests : IDisposable
{
    private readonly string _root = Made();

    private static string Made()
    {
        var root = Directory.CreateTempSubdirectory("pages").FullName;
        Directory.CreateDirectory(Path.Combine(root, "assets"));
        Directory.CreateDirectory(Path.Combine(root, "pdfjs"));
        File.WriteAllText(Path.Combine(root, "index.html"), "<title>the page</title>");
        File.WriteAllText(Path.Combine(root, "sw.js"), "self");
        File.WriteAllText(Path.Combine(root, "assets", "a-1.js"), "script");
        File.WriteAllText(Path.Combine(root, "assets", "w-1.mjs"), "script");
        File.WriteAllText(Path.Combine(root, "pdfjs", "x.bcmap"), "map");
        File.WriteAllText(Path.Combine(root, ".secret"), "hidden");
        File.WriteAllText(root + ".outside", "outside");
        return root;
    }

    public void Dispose() { Directory.Delete(_root, true); File.Delete(_root + ".outside"); }

    private async Task<ApiFactory> ServerAsync(int perMinute = 300) =>
        new(await TestDatabase.CreateAsync(), new Dictionary<string, string?> { ["Pages:Path"] = _root, ["RateLimit:RequestsPerMinute"] = perMinute.ToString() });

    [Theory]
    [InlineData("/")]
    [InlineData("/ledger")]
    [InlineData("/agents")]
    [InlineData("/projects/1/costs")]
    [InlineData("/.secret")]
    [InlineData("/pdfjs")]
    public async Task Every_address_of_the_app_is_its_page_and_is_asked_for_again(string path)
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var f = await ServerAsync();
        var r = await f.As(null, csrf: false).GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("text/html", r.Content.Headers.ContentType?.MediaType);
        Assert.Contains("the page", await r.Content.ReadAsStringAsync());
        Assert.Equal("no-cache", r.Headers.CacheControl?.ToString());
    }

    [Theory]
    [InlineData("/assets/a-1.js", "text/javascript")]
    [InlineData("/assets/w-1.mjs", "text/javascript")]
    [InlineData("/pdfjs/x.bcmap", "application/octet-stream")]
    public async Task Files_come_as_what_they_are(string path, string type)
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var f = await ServerAsync();
        var r = await f.As(null, csrf: false).GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(type, r.Content.Headers.ContentType?.MediaType);
        Assert.Equal(path.StartsWith("/assets"), r.Headers.CacheControl?.MaxAge > TimeSpan.FromDays(300));
    }

    [Fact]
    public async Task A_missing_script_and_the_API_never_answer_with_the_page()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var f = await ServerAsync();
        var client = f.As(null);
        foreach (var path in new[] { "/assets/gone.js", "/api/nothing", "/auth/nothing", "/agent/nothing" })
        {
            var r = await client.GetAsync(path);
            Assert.False(r.IsSuccessStatusCode, path);
            Assert.DoesNotContain("the page", await r.Content.ReadAsStringAsync());
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/accounts")).StatusCode);
        Assert.DoesNotContain("the page", await (await client.GetAsync("/health")).Content.ReadAsStringAsync());
        Assert.False((await client.PostAsync("/ledger", null)).IsSuccessStatusCode);
        foreach (var path in new[] { "/..%2f" + Path.GetFileName(_root) + ".outside", "/assets/..%2f..%2f" + Path.GetFileName(_root) + ".outside" })
            Assert.DoesNotContain("outside", await (await client.GetAsync(path)).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Pages_and_answers_carry_the_headers_and_files_do_not_count_as_requests()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        await using var f = await ServerAsync(perMinute: 3);
        var client = f.As(null, csrf: false);
        for (var i = 0; i < 10; i++) Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/assets/a-1.js")).StatusCode);
        foreach (var path in new[] { "/", "/api/accounts" })
        {
            var r = await client.GetAsync(path);
            Assert.Contains("default-src 'self'", r.Headers.GetValues("Content-Security-Policy").Single());
            Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal("DENY", r.Headers.GetValues("X-Frame-Options").Single());
            Assert.True(r.Headers.Contains("Referrer-Policy") && r.Headers.Contains("Permissions-Policy"));
        }
    }
}
