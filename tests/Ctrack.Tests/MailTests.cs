using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Ctrack.Api;
using Ctrack.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>Emails that stay in the test.</summary>
public sealed class FakeMails : IMailSender
{
    private readonly List<(string To, string Subject, string Text)> _sent = [];
    /// <summary>So many tries fail first.</summary>
    public int Fails { get; set; }
    public MailSettings? Last { get; private set; }

    public Task SendAsync(MailSettings settings, string to, string subject, string text, CancellationToken ct)
    {
        lock (_sent)
        {
            if (Fails-- > 0) throw new SocketException();
            Last = settings;
            _sent.Add((to, subject, text));
        }
        return Task.CompletedTask;
    }

    public int Count { get { lock (_sent) return _sent.Count; } }

    /// <summary>The n-th email, once it has gone out.</summary>
    public async Task<(string To, string Subject, string Text)> AtAsync(int n)
    {
        for (var i = 0; i < 200 && Count <= n; i++) await Task.Delay(50);
        lock (_sent) { Assert.True(_sent.Count > n, $"Email {n} was not sent"); return _sent[n]; }
    }

    public static string Token(string text) => Regex.Match(text, @"^https://budget\.example\.com/welcome#([\w-]{43})$", RegexOptions.Multiline) is { Success: true } m ? m.Groups[1].Value : throw new InvalidOperationException("No link in: " + text);
}

/// <summary>Making an account and resetting a password by email (docs/auth.md, "By email").</summary>
public class MailTests
{
    private static bool Off => TestDatabase.SuperConnectionString is null;
    private const string Other = "sadna solata 7 luna";

    private static async Task<SignInFactory> StartAsync(bool open = true, params (string, string?)[] more)
    {
        var settings = new Dictionary<string, string?> { ["Mail:Host"] = "mail.example.com", ["Mail:User"] = "u", ["Mail:Password"] = "p", ["Mail:From"] = "no-reply@example.com", ["Auth:OpenRegistration"] = open ? "true" : "false" };
        foreach (var (k, v) in more) settings[k] = v;
        var f = await SignInFactory.StartAsync(settings);
        f.Services.GetRequiredService<Mail>().Pauses = [TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(10)];
        return f;
    }

    private static Task<HttpResponseMessage> AskAsync(HttpClient b, string what, string email) => b.PostAsJsonAsync($"/auth/local/{what}", new { email });
    /// <summary>Something that always sends an email, after what must not have sent one: when it is there, the other has been dealt with.</summary>
    private static async Task NothingButAsync(SignInFactory f, int before, string email)
    {
        Assert.Equal(HttpStatusCode.NoContent, (await AskAsync(f.Browser(from: "203.0.113.77"), "register", email)).StatusCode);
        Assert.Equal(email, (await f.Mails.AtAsync(before)).To);
        Assert.Equal(before + 1, f.Mails.Count);
    }

    [Fact]
    public async Task Without_a_mail_server_nothing_is_offered()
    {
        if (Off) return;
        await using var f = await SignInFactory.StartAsync(new Dictionary<string, string?> { ["Auth:OpenRegistration"] = "true" });
        var ways = await f.Browser().GetJsonAsync("/auth/methods");
        Assert.False(ways.GetProperty("register").GetBoolean());
        Assert.False(ways.GetProperty("mail").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await AskAsync(f.Browser(), "register", "vanessa@example.com")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await AskAsync(f.Browser(), "forgot", "vanessa@example.com")).StatusCode);
    }

    [Fact]
    public async Task An_account_is_made_only_with_the_link_and_has_a_confirmed_address()
    {
        if (Off) return;
        await using var f = await StartAsync();
        f.Mails.Fails = 2; // it tries again
        var browser = f.Browser();
        Assert.True((await browser.GetJsonAsync("/auth/methods")).GetProperty("register").GetBoolean());
        var ask = new HttpRequestMessage(HttpMethod.Post, "/auth/local/register") { Content = JsonContent.Create(new { email = "Vanessa@Example.com" }) };
        ask.Headers.Host = "evil.example.net"; // the link's address is the server's own, whatever the request says
        Assert.Equal(HttpStatusCode.NoContent, (await browser.SendAsync(ask)).StatusCode);
        var mail = await f.Mails.AtAsync(0);
        Assert.Equal("vanessa@example.com", mail.To);
        Assert.DoesNotContain("evil", mail.Text);
        Assert.Equal(0L, await Q.Scalar<long>(f.Super, null, "select count(*) from app.users"));

        var token = FakeMails.Token(mail.Text);
        Assert.Equal("register", (await browser.PostJsonAsync("/auth/local/link", new { token })).GetProperty("kind").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/auth/local/link/accept", new { token, name = " ", password = SignInFactory.Password })).StatusCode);
        var made = await browser.PostJsonAsync("/auth/local/link/accept", new { token, name = "Vanessa", password = SignInFactory.Password });
        Assert.Equal("done", made.GetProperty("next").GetString());
        Assert.Equal(10, made.GetProperty("codes").GetArrayLength());
        Assert.Equal("local", await Q.Scalar<string>(f.Super, null, "select email_from from app.users where email_verified and email = 'vanessa@example.com'"));
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Browser().PostAsJsonAsync("/auth/local/link/accept", new { token, name = "Marco", password = SignInFactory.Password })).StatusCode);
    }

    [Fact]
    public async Task Only_who_may_join_gets_a_link_and_the_answer_says_nothing()
    {
        if (Off) return;
        await using var f = await StartAsync(open: false); // .env lets ana@example.com in
        await f.JoinAsync("bor@example.com");
        var answers = new List<(HttpStatusCode, string)>();
        foreach (var email in new[] { "stranger@example.com", "bor@example.com" })
        {
            var r = await AskAsync(f.Browser(), "register", email);
            answers.Add((r.StatusCode, await r.Content.ReadAsStringAsync()));
        }
        foreach (var email in new[] { "stranger@example.com", "bor@example.com" })
        {
            var r = await AskAsync(f.Browser(from: "203.0.113.5"), "forgot", email);
            answers.Add((r.StatusCode, await r.Content.ReadAsStringAsync()));
        }
        Assert.Equal((HttpStatusCode.NoContent, ""), Assert.Single(answers.Distinct()));
        var known = await f.Mails.AtAsync(0);
        Assert.Equal(("bor@example.com", "You already have an account"), (known.To, known.Subject));
        // He was invited: nobody knows whether the address is his, so no link goes there.
        var unconfirmed = await f.Mails.AtAsync(1);
        Assert.Equal(("bor@example.com", "Your password cannot be reset by email"), (unconfirmed.To, unconfirmed.Subject));
        Assert.DoesNotContain("welcome#", known.Text + unconfirmed.Text);
        await NothingButAsync(f, 2, "ana@example.com");
        Assert.Equal(HttpStatusCode.BadRequest, (await AskAsync(f.Browser(from: "203.0.113.6"), "register", "a@b, c@d")).StatusCode);
    }

    private static async Task<(HttpClient Browser, string[] Codes)> RegisterAsync(SignInFactory f, string email, int n)
    {
        var b = f.Browser(from: $"198.51.100.{n + 1}");
        await AskAsync(b, "register", email);
        var made = await b.PostJsonAsync("/auth/local/link/accept", new { token = FakeMails.Token((await f.Mails.AtAsync(n)).Text), name = "Vanessa", password = SignInFactory.Password });
        return (b, SignInFactory.Strings(made.GetProperty("codes")));
    }

    [Fact]
    public async Task A_forgotten_password_is_replaced_and_nothing_else()
    {
        if (Off) return;
        await using var f = await StartAsync();
        const string email = "vanessa@example.com";
        var (old, codes) = await RegisterAsync(f, email, 0);
        // A second factor: reading somebody's mail must not get past it.
        await Q.Exec(f.Super, null, "update app.local_accounts set totp_sealed = '\\x01', totp_since = now()");
        await AskAsync(f.Browser(from: "203.0.113.1"), "forgot", email);
        await AskAsync(f.Browser(from: "203.0.113.2"), "forgot", email);
        var (first, second) = (FakeMails.Token((await f.Mails.AtAsync(1)).Text), FakeMails.Token((await f.Mails.AtAsync(2)).Text));
        var thief = f.Browser();
        var done = await thief.PostJsonAsync("/auth/local/link/accept", new { token = first, password = Other });
        Assert.Equal("code", done.GetProperty("next").GetString());
        Assert.Equal(0, done.GetProperty("codes").GetArrayLength());
        Assert.Equal(HttpStatusCode.Unauthorized, (await thief.GetAsync("/api/me")).StatusCode);
        Assert.Equal(10L, await Q.Scalar<long>(f.Super, null, "select count(*) from app.recovery_codes where used_at is null"));
        Assert.Equal(10, codes.Length);
        Assert.Equal(HttpStatusCode.Unauthorized, (await old.GetAsync("/api/me")).StatusCode); // signed out everywhere
        Assert.Equal(HttpStatusCode.BadRequest, (await SignInFactory.SignInAsync(f.Browser(), email)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SignInFactory.SignInAsync(f.Browser(), email, Other)).StatusCode);
        // The other link has ended with it.
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Browser().PostAsJsonAsync("/auth/local/link/accept", new { token = second, password = SignInFactory.Password })).StatusCode);
    }

    [Fact]
    public async Task A_link_used_several_times_at_once_counts_once()
    {
        if (Off) return;
        await using var f = await StartAsync();
        const string email = "vanessa@example.com";
        async Task<int> GoodAsync(string token, Func<int, string> password)
        {
            var all = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => f.Browser(from: $"198.51.100.{i + 1}").PostAsJsonAsync("/auth/local/link/accept", new { token, name = $"Vanessa {i}", password = password(i) })));
            return all.Count(r => r.StatusCode == HttpStatusCode.OK);
        }
        await AskAsync(f.Browser(), "register", email);
        Assert.Equal(1, await GoodAsync(FakeMails.Token((await f.Mails.AtAsync(0)).Text), _ => SignInFactory.Password));
        Assert.Equal(1L, await Q.Scalar<long>(f.Super, null, "select count(*) from app.users"));
        await AskAsync(f.Browser(), "forgot", email);
        Assert.Equal(1, await GoodAsync(FakeMails.Token((await f.Mails.AtAsync(1)).Text), i => $"{Other} {i}"));
    }

    [Fact]
    public async Task A_link_ends_when_the_address_is_no_longer_confirmed_or_the_account_disabled()
    {
        if (Off) return;
        await using var f = await StartAsync();
        const string email = "vanessa@example.com";
        await RegisterAsync(f, email, 0);
        await AskAsync(f.Browser(), "forgot", email);
        var token = FakeMails.Token((await f.Mails.AtAsync(1)).Text);
        foreach (var change in new[] { "email_verified = false", "email_verified = true, email = 'other@example.com'", "email = 'vanessa@example.com', status = 'disabled'" })
        {
            await Q.Exec(f.Super, null, $"update app.users set {change}");
            Assert.Equal(HttpStatusCode.BadRequest, (await f.Browser().PostAsJsonAsync("/auth/local/link/accept", new { token, password = Other })).StatusCode);
        }
        await Q.Exec(f.Super, null, "update app.users set status = 'active'; update app.sign_in_links set expires_at = now() where used_at is null");
        Assert.Equal(HttpStatusCode.BadRequest, (await f.Browser().PostAsJsonAsync("/auth/local/link/accept", new { token, password = Other })).StatusCode);
    }

    [Fact]
    public async Task Whoever_signs_in_with_a_provider_is_told_so()
    {
        if (Off) return;
        await using var f = await StartAsync();
        await Q.Exec(f.Super, null, "insert into app.users (email, display_name, email_verified, email_from) values ('marco@example.com', 'Marco', true, 'google')");
        await AskAsync(f.Browser(), "register", "marco@example.com");
        var mail = await f.Mails.AtAsync(0);
        Assert.Contains("sign in with another method", mail.Text);
        Assert.DoesNotContain("welcome#", mail.Text);
    }

    [Fact]
    public async Task Emails_are_limited_for_an_address_a_network_and_a_day()
    {
        if (Off) return;
        await using var f = await StartAsync(true, ("Mail:PerDay", "7"));
        for (var i = 0; i < Mail.PerAddress + 2; i++) Assert.Equal(HttpStatusCode.NoContent, (await AskAsync(f.Browser(from: $"198.51.100.{i + 1}"), "register", "vanessa@example.com")).StatusCode);
        await NothingButAsync(f, Mail.PerAddress, "marco@example.com");
        // One network: soon it has to wait, also for other addresses.
        var b = f.Browser(from: "192.0.2.9");
        var last = HttpStatusCode.NoContent;
        for (var i = 0; i < 12 && last == HttpStatusCode.NoContent; i++) last = (await AskAsync(b, "register", $"p{i}@example.com")).StatusCode;
        Assert.Equal(HttpStatusCode.TooManyRequests, last);
        await f.Mails.AtAsync(6);
        await Task.Delay(500);
        Assert.Equal(7, f.Mails.Count); // the day's share
    }

    [Fact]
    public async Task The_console_can_test_but_not_change_the_mail_server_or_make_links()
    {
        if (Off) return;
        await using var f = await StartAsync();
        var (console, mail) = (f.Console(), f.Services.GetRequiredService<Mail>());
        await mail.TestAsync();
        Assert.Equal("mail.example.com:587, from no-reply@example.com", (await console.MailAsync()).InUse);
        Assert.True((await console.MailAsync()).FromEnv);
        await console.TestMailAsync("vanessa@example.com", "root");
        Assert.True((await console.MailAsync()).Testing);
        await mail.TestAsync();
        Assert.Equal("Test email", (await f.Mails.AtAsync(0)).Subject);
        Assert.True(await console.MailAsync() is { Testing: false, Problem: null });
        f.Mails.Fails = 1;
        await console.TestMailAsync("vanessa@example.com", "root");
        await mail.TestAsync();
        Assert.Contains("cannot be reached", (await console.MailAsync()).Problem);

        foreach (var role in new[] { "ctrack_admin", "ctrack_worker" })
            foreach (var sql in new[] { "update app.sign_in_settings set mail_in_use = 'x'", "insert into app.mail_approvals values ('h', 587, '', 'a@b.c')", "select secret_sealed from app.mail_server", "select app.mail_logged('test', 'a', 'sent', null)", "delete from app.mail_log", "select app.mail_link('\\x00', 'a@b.c', 'forgot', true)", "select app.mail_count('{}', '{}')", "select * from app.mail_counts" })
                Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(f.Db.ConnectionString(role), null, sql))).SqlState);
        foreach (var sql in new[] { "select * from app.mail_log", "insert into app.mail_approvals values ('h', 587, '', 'a@b.c')", "update app.mail_server set host = 'x'", "select * from app.mail_counts", "insert into app.mail_counts values (current_date, '\\x00', 1)", "select * from app.sign_in_links" })
            Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(f.App, null, sql))).SqlState);
    }

    [Fact]
    public async Task The_consoles_mail_server_counts_only_once_the_server_has_confirmed_it()
    {
        if (Off) return;
        await using var f = await StartAsync();
        var (console, mail) = (f.Console(), f.Services.GetRequiredService<Mail>());
        async Task<string?> InUseAsync() { await mail.TestAsync(); return (await console.MailAsync()).InUse; }
        async Task<(int, string)> ApproveAsync(string answer)
        {
            var say = new StringWriter();
            return (await Ctrack.Migrator.SignInLinks.RunAsync(f.Super, "x", ["approve-mail"], say, say, new StringReader(answer)), say.ToString());
        }
        const string env = "mail.example.com:587, from no-reply@example.com";
        Assert.Equal(1, (await ApproveAsync("yes")).Item1); // nothing entered yet

        var server = new MailServer("smtp.example.net", 465, "me", "hello@example.net");
        await console.SaveMailServerAsync(server, 9, SealedBox.Seal(SignInFactory.Pair.Public, "smtp-key", server.SecretPurpose), false, "root");
        Assert.Equal(env, await InUseAsync());
        Assert.False((await console.MailServerAsync())!.Approved);
        var (code, said) = await ApproveAsync("no");
        Assert.Equal(1, code);
        Assert.Contains("smtp.example.net, port 465", said);
        Assert.Contains("hello@example.net", said);
        Assert.Equal(env, await InUseAsync());
        Assert.Equal(0, (await ApproveAsync("yes")).Item1);
        Assert.Equal("smtp.example.net:465, from hello@example.net", await InUseAsync());
        Assert.False((await console.MailAsync()).FromEnv);
        await AskAsync(f.Browser(), "register", "vanessa@example.com");
        await f.Mails.AtAsync(0);
        Assert.Equal(("smtp.example.net", "me", "smtp-key", 9), (f.Mails.Last!.Host, f.Mails.Last.User, f.Mails.Last.Password, f.Mails.Last.PerDay));

        // The limit may change; where emails go, as whom, and where they come back to may not.
        await console.SaveMailServerAsync(server, 20, null, true, "root");
        Assert.StartsWith("smtp.example.net", await InUseAsync());
        foreach (var other in new[] { server with { Host = "evil.example.org" }, server with { User = "evil" }, server with { Sender = "evil@example.org" }, server with { Port = 587 } })
        {
            await console.SaveMailServerAsync(other, 20, null, true, "root");
            Assert.Equal(env, await InUseAsync());
        }
        // A password for one server doesn't open for another, even a confirmed one.
        await console.SaveMailServerAsync(server with { User = "second" }, 20, SealedBox.Seal(SignInFactory.Pair.Public, "smtp-key", server.SecretPurpose), false, "root");
        Assert.Equal(0, (await ApproveAsync("yes")).Item1);
        Assert.Equal(env, await InUseAsync());
        await console.RemoveMailServerAsync("root");
        Assert.Equal(env, await InUseAsync());
    }

    [Fact]
    public async Task The_console_sees_what_went_out_but_neither_addresses_nor_links()
    {
        if (Off) return;
        await using var f = await StartAsync(open: false);
        await AskAsync(f.Browser(), "register", "stranger@example.com");
        await AskAsync(f.Browser(), "forgot", "stranger@example.com");
        await AskAsync(f.Browser(), "register", "ana@example.com");
        var token = FakeMails.Token((await f.Mails.AtAsync(0)).Text);
        f.Mails.Fails = 3;
        await AskAsync(f.Browser(), "register", "ana@example.com");
        var log = new List<Ctrack.Admin.MailLogRow>();
        for (var i = 0; i < 100 && log.Count < 4; i++) { await Task.Delay(50); log = await f.Console().MailLogAsync(); }
        Assert.Equal([("register", "a…@example.com", "failed"), ("register", "a…@example.com", "sent"), ("forgot", "s…@example.com", "refused"), ("register", "s…@example.com", "refused")], log.Select(l => (l.Kind, l.Recipient, l.State)));
        Assert.Contains("cannot be reached", log[0].Problem);
        Assert.DoesNotContain(token, string.Join('|', log));
        // After 30 days nobody sees it, and it is deleted although nothing else is sent.
        await Q.Exec(f.Super, null, "update app.mail_log set at = now() - interval '31 days' where state <> 'sent'");
        Assert.Equal("sent", Assert.Single(await f.Console().MailLogAsync()).State);
        await f.Services.GetRequiredService<Mail>().TidyAsync(default);
        Assert.Equal(1L, await Q.Scalar<long>(f.Super, null, "select count(*) from app.mail_log"));
        await Q.Exec(f.Super, null, "update app.mail_log set at = now() - interval '31 days'");
        await AskAsync(f.Browser(from: "203.0.113.8"), "register", "ana@example.com");
        for (var i = 0; i < 100 && log.Count != 1; i++) { await Task.Delay(50); log = await f.Console().MailLogAsync(); }
        Assert.Single(log);
    }

    [Theory]
    [InlineData("smtp-relay.brevo.com", 587, "me", "a@example.com", true)]
    [InlineData("localhost", 587, "", "a@example.com", true)]
    [InlineData("smtp.example.com/x", 587, "me", "a@example.com", false)]
    [InlineData("smtp.example.com\n", 587, "me", "a@example.com", false)]
    [InlineData("smtp.example.com", 25, "me", "a@example.com", false)]
    [InlineData("smtp.example.com", 587, "me\nx", "a@example.com", false)]
    [InlineData("smtp.example.com", 587, "me", "a@example.com, b@example.com", false)]
    public void A_mail_server_must_make_sense(string host, int port, string user, string sender, bool good) => Assert.Equal(good, new MailServer(host, port, user, sender).Problem is null);

    [Fact]
    public void Settings_come_with_sensible_values()
    {
        static MailSettings? Read(params (string, string)[] s) => MailSettings.Read(new ConfigurationBuilder().AddInMemoryCollection(s.Select(x => KeyValuePair.Create(x.Item1, (string?)x.Item2))).Build());
        Assert.Null(Read());
        Assert.Null(Read(("Mail:Host", "h")));
        var s = Read(("Mail:Host", " h "), ("Mail:From", "a@example.com"), ("Mail:Port", ""), ("Mail:PerDay", "0"))!;
        Assert.Equal(("h", 587, 250, false, "Talerino"), (s.Host, s.Port, s.PerDay, s.Plain, s.From.Name));
    }

    /// <summary>The real sender against a mail server that offers no encryption.</summary>
    [Fact]
    public async Task The_password_never_goes_over_a_connection_without_encryption()
    {
        var heard = new List<string>();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serve = Task.Run(async () =>
        {
            for (var n = 0; n < 2; n++)
            {
                using var c = await listener.AcceptTcpClientAsync();
                using var r = new StreamReader(c.GetStream());
                await using var w = new StreamWriter(c.GetStream()) { AutoFlush = true, NewLine = "\r\n" };
                try
                {
                    await w.WriteLineAsync("220 test");
                    var body = false;
                    while (await r.ReadLineAsync() is { } line)
                    {
                        lock (heard) heard.Add(line);
                        if (body) { if (line == ".") { body = false; await w.WriteLineAsync("250 ok"); } continue; }
                        if (line.StartsWith("EHLO", StringComparison.Ordinal)) { await w.WriteLineAsync("250-test"); await w.WriteLineAsync("250 AUTH PLAIN LOGIN"); }
                        else if (line == "DATA") { body = true; await w.WriteLineAsync("354 go"); }
                        else await w.WriteLineAsync("250 ok");
                        if (line == "QUIT") break;
                    }
                }
                catch (IOException) { }
            }
        });
        var settings = new MailSettings("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, "somebody", "hidden", new MimeKit.MailboxAddress("Talerino", "no-reply@example.com"), false, 250);
        await Assert.ThrowsAsync<NotSupportedException>(() => new SmtpSender().SendAsync(settings, "vanessa@example.com", "S", "T", default));
        await new SmtpSender().SendAsync(settings with { Plain = true }, "vanessa@example.com", "Set a new password", "Text", default);
        await serve;
        Assert.DoesNotContain(heard, l => l.StartsWith("AUTH", StringComparison.Ordinal));
        Assert.Single(heard, l => l.StartsWith("RCPT TO:<vanessa@example.com>", StringComparison.Ordinal));
        Assert.Contains("Subject: Set a new password", heard);
    }
}
