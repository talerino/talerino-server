using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ctrack.Api;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Ctrack.Tests;

/// <summary>Notifications (docs/notifications.md): sealed as the standard says, sent once, to the right person only, and never anywhere else than to a browser's own service.</summary>
public sealed class NotificationTests
{
    private static byte[] B(string s) => WebEncoders.Base64UrlDecode(s);

    /// <summary>The example of RFC 8291, appendix A.</summary>
    [Fact]
    public void A_message_is_sealed_as_in_the_standard()
    {
        var pub = B("BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8");
        using var own = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = B("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw"), Q = new() { X = pub[1..33], Y = pub[33..] } });
        var sealed_ = WebPush.Seal(Encoding.UTF8.GetBytes("When I grow up, I want to be a watermelon"), B("BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4"), B("BTBZMqHH6r4Tts7J_aSIgg"), own, B("DGv6ra1nlYgDCS1FRnbzlw"));
        Assert.Equal("DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_yl95bQpu6cVPTpK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN", WebEncoders.Base64UrlEncode(sealed_));
    }

    [Theory]
    [InlineData("https://fcm.googleapis.com/fcm/send/abc", true)]
    [InlineData("https://updates.push.services.mozilla.com/wpush/v2/abc", true)]
    [InlineData("https://web.push.apple.com/abc", true)]
    [InlineData("https://wns2-am3p.notify.windows.com/w/?token=abc", true)]
    [InlineData("http://fcm.googleapis.com/x", false)]
    [InlineData("https://fcm.googleapis.com:8443/x", false)]
    [InlineData("https://fcm.googleapis.com.example.com/x", false)]
    [InlineData("https://push.apple.com.example.com/x", false)]
    [InlineData("https://evilpush.apple.com/x", false)]
    [InlineData("https://someone@fcm.googleapis.com/x", false)]
    [InlineData("https://127.0.0.1/x", false)]
    [InlineData("https://db/x", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("", false)]
    public void Only_the_browsers_own_services_are_written_to(string address, bool known) => Assert.Equal(known, WebPush.IsKnown(address));

    /// <summary>A browser: opens what the server sends.</summary>
    private sealed class Browser(string endpoint) : IDisposable
    {
        private readonly ECDiffieHellman _key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        private readonly byte[] _auth = RandomNumberGenerator.GetBytes(16);
        public string Endpoint => endpoint;
        private byte[] Public => WebPush.Bytes(_key.ExportParameters(false));
        public object Body(string language = "en") => new { endpoint, p256dh = WebEncoders.Base64UrlEncode(Public), auth = WebEncoders.Base64UrlEncode(_auth), name = "Test", language };

        public JsonElement Open(byte[] m)
        {
            using var theirs = ECDiffieHellman.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new() { X = m[22..54], Y = m[54..86] } });
            var secret = HKDF.DeriveKey(HashAlgorithmName.SHA256, _key.DeriveRawSecretAgreement(theirs.PublicKey), 32, _auth, [.. "WebPush: info\0"u8, .. Public, .. m[21..86]]);
            using var aes = new AesGcm(HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 16, m[..16], "Content-Encoding: aes128gcm\0"u8.ToArray()), 16);
            var text = new byte[m.Length - 86 - 16];
            aes.Decrypt(HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 12, m[..16], "Content-Encoding: nonce\0"u8.ToArray()), m.AsSpan(86, text.Length), m.AsSpan(m.Length - 16), text);
            return JsonDocument.Parse(text.AsMemory(0, text.Length - 1)).RootElement;
        }
        public void Dispose() => _key.Dispose();
    }

    private sealed class Service : HttpMessageHandler
    {
        public readonly ConcurrentQueue<(string To, string Sign, byte[] Body)> Got = new();
        public HttpStatusCode Answer = HttpStatusCode.Created;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Got.Enqueue((r.RequestUri!.ToString(), r.Headers.NonValidated["Authorization"].ToString(), await r.Content!.ReadAsByteArrayAsync(ct)));
            return new(Answer);
        }
        public List<(string To, string Sign, byte[] Body)> Take() { var all = Got.ToList(); Got.Clear(); return all; }
    }

    // A Wednesday in winter: Ljubljana is an hour ahead of UTC.
    private static readonly DateTimeOffset Morning = new(2030, 1, 16, 6, 40, 0, TimeSpan.Zero);
    private static HttpClient Zone(HttpClient c) { c.DefaultRequestHeaders.Add("X-Time-Zone", "Europe/Ljubljana"); return c; }

    [Fact]
    public async Task Each_message_comes_once_at_the_right_time_and_says_no_more_than_allowed()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var service = new Service();
        await using var api = new ApiFactory(await TestDatabase.CreateAsync(), push: new PushWay(service));
        var (ana, bor) = (await api.UserAsync("ana"), await api.UserAsync("bor"));
        var (a, b) = (Zone(api.As(ana)), Zone(api.As(bor)));
        var sender = api.Services.GetRequiredService<Notifications>();
        using var phone = new Browser("https://fcm.googleapis.com/fcm/send/ana");
        using var other = new Browser("https://web.push.apple.com/bor");
        async Task<List<JsonElement>> AtAsync(DateTimeOffset at) { await sender.SendDueAsync(CancellationToken.None, at); return [.. service.Take().Select(m => (m.To == phone.Endpoint ? phone : other).Open(m.Body))]; }

        var account = (await a.PostJsonAsync("/api/accounts", new { name = "Main", currency = "EUR", openingMinor = 100_000 })).Id();
        await a.PostJsonAsync("/api/events", new { title = "SECRET-DENTIST", startsOn = "2030-01-16", startsAt = "10:00", place = "Main street 1", remindMinutes = 60 });
        await a.PostJsonAsync("/api/events", new { title = "SECRET-BIRTHDAY", startsOn = "2030-01-18", remindMinutes = 2880 });
        await a.PostJsonAsync("/api/events", new { title = "Quiet", startsOn = "2030-01-17", startsAt = "09:00" });
        await a.PostJsonAsync("/api/planned", new { name = "SECRET-RENT", expectedMinor = 123_456, currency = "EUR", accountId = account, intervalUnit = "month", intervalCount = 1, nextDue = "2030-01-16" });

        // Nobody has asked for anything yet.
        Assert.Empty(await AtAsync(Morning));
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/api/notifications/devices", phone.Body())).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await b.PostAsJsonAsync("/api/notifications/devices", other.Body("sl"))).StatusCode);

        Assert.Empty(await AtAsync(Morning.AddMinutes(-20))); // 07:20 there
        var m = Assert.Single(await AtAsync(Morning)); // Bor has nothing due
        Assert.Equal(("Today", "Events today: 1\nUpcoming events: 1\nPayments due today: 1", "/calendar"), (m.GetProperty("title").GetString(), m.GetProperty("body").GetString(), m.GetProperty("url").GetString()));
        Assert.Empty(await AtAsync(Morning.AddMinutes(1)));

        // The dentist at ten: told at nine. Without the name, as nobody has allowed it.
        Assert.Empty(await AtAsync(new(2030, 1, 16, 7, 59, 0, TimeSpan.Zero)));
        m = Assert.Single(await AtAsync(new(2030, 1, 16, 8, 0, 0, TimeSpan.Zero)));
        Assert.Equal(("Event", "10:00"), (m.GetProperty("title").GetString(), m.GetProperty("body").GetString()));
        Assert.Empty(await AtAsync(new(2030, 1, 16, 8, 1, 0, TimeSpan.Zero)));

        // The next day the rent is overdue. Refused by the service: tried again. With names and amounts, now that they are allowed.
        Assert.Equal(HttpStatusCode.NoContent, (await a.PutAsJsonAsync("/api/notifications/settings", new { kinds = new[] { "payments" }, morning = "08:00", details = true })).StatusCode);
        service.Answer = HttpStatusCode.TooManyRequests;
        Assert.Single(await AtAsync(Morning.AddDays(1).AddMinutes(30)));
        service.Answer = HttpStatusCode.Created;
        m = Assert.Single(await AtAsync(Morning.AddDays(1).AddMinutes(31)));
        Assert.Equal(("Overdue payments: SECRET-RENT 1,234.56 EUR", "/planned"), (m.GetProperty("body").GetString(), m.GetProperty("url").GetString()));
        Assert.Empty(await AtAsync(Morning.AddDays(2).AddMinutes(30)));

        // Signed by this server, for that one service.
        var key = B((await a.GetJsonAsync("/api/notifications")).GetProperty("key").GetString()!);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsync($"/api/notifications/devices/{(await a.GetJsonAsync("/api/notifications")).GetProperty("devices")[0].Id()}/test", null)).StatusCode);
        var sign = Assert.Single(service.Take()).Sign;
        Assert.EndsWith($", k={WebEncoders.Base64UrlEncode(key)}", sign);
        var parts = sign["vapid t=".Length..sign.IndexOf(',')].Split('.');
        using var ecdsa = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new() { X = key[1..33], Y = key[33..] } });
        Assert.True(ecdsa.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), B(parts[2]), HashAlgorithmName.SHA256));
        Assert.Equal("https://fcm.googleapis.com", JsonDocument.Parse(B(parts[1])).RootElement.GetProperty("aud").GetString());

        // The browser is gone: forgotten.
        service.Answer = HttpStatusCode.Gone;
        await a.PostJsonAsync("/api/planned", new { name = "Bin", expectedMinor = 100, currency = "EUR", accountId = account, nextDue = "2030-01-20" });
        Assert.Single(await AtAsync(Morning.AddDays(4).AddMinutes(30)));
        Assert.Equal(0, (await a.GetJsonAsync("/api/notifications")).GetProperty("devices").GetArrayLength());
    }

    [Fact]
    public async Task A_device_is_its_persons_alone()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var service = new Service();
        await using var api = new ApiFactory(await TestDatabase.CreateAsync(), push: new PushWay(service));
        var (ana, bor) = (await api.UserAsync("ana"), await api.UserAsync("bor"));
        var (a, b) = (api.As(ana), api.As(bor));
        using var phone = new Browser("https://fcm.googleapis.com/fcm/send/one");
        using var inside = new Browser("https://127.0.0.1/admin");
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/api/notifications/devices", inside.Body())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsJsonAsync("/api/notifications/devices", new { endpoint = phone.Endpoint, p256dh = WebEncoders.Base64UrlEncode(new byte[65]), auth = WebEncoders.Base64UrlEncode(new byte[16]) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PutAsJsonAsync("/api/notifications/settings", new { kinds = new[] { "gossip" }, morning = "08:00" })).StatusCode);
        await a.PostAsJsonAsync("/api/notifications/devices", phone.Body());
        var device = (await a.GetJsonAsync("/api/notifications")).GetProperty("devices")[0];
        Assert.DoesNotContain("fcm.googleapis.com", device.ToString());

        Assert.Equal(0, (await b.GetJsonAsync("/api/notifications")).GetProperty("devices").GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await b.DeleteAsync($"/api/notifications/devices/{device.Id()}")).StatusCode);
        await b.PostAsync($"/api/notifications/devices/{device.Id()}/test", null);
        Assert.Empty(service.Take());
        var app = api.Db.ConnectionString("ctrack_app");
        foreach (var table in new[] { "push_devices", "push_settings", "push_sent" }) Assert.Equal(0L, await Q.Scalar<long>(app, bor, $"select count(*) from app.{table}"));
        Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(app, bor, $"insert into app.push_settings (user_id) values ('{ana}')"))).SqlState);
        foreach (var role in new[] { "ctrack_admin", "ctrack_worker" })
            foreach (var sql in new[] { "select count(*) from app.push_devices", "select count(*) from app.push_settings", "select count(*) from app.push_sent", "select count(*) from app.push_server", "select count(*) from app.push_people()" })
                Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => Q.Exec(api.Db.ConnectionString(role), null, sql))).SqlState);

        // Somebody else signs in on the same browser: from then on it gets theirs, and nothing of the one before.
        Assert.Equal(HttpStatusCode.NoContent, (await b.PostAsJsonAsync("/api/notifications/devices", phone.Body())).StatusCode);
        Assert.Equal(0, (await a.GetJsonAsync("/api/notifications")).GetProperty("devices").GetArrayLength());
        Assert.Equal(1, (await b.GetJsonAsync("/api/notifications")).GetProperty("devices").GetArrayLength());

        // Who may not sign in any more gets nothing.
        Assert.Equal(1L, await Q.Scalar<long>(app, null, "select count(*) from app.push_people()"));
        await Q.Exec(api.Db.ConnectionString("super"), null, $"update app.users set status = 'disabled' where id = '{bor}'");
        Assert.Equal(0L, await Q.Scalar<long>(app, null, "select count(*) from app.push_people()"));
    }

    [Fact]
    public async Task Many_reminders_at_once_all_arrive()
    {
        if (TestDatabase.SuperConnectionString is null) return;
        var service = new Service();
        await using var api = new ApiFactory(await TestDatabase.CreateAsync(), push: new PushWay(service));
        var ana = await api.UserAsync("ana");
        var a = Zone(api.As(ana));
        using var phone = new Browser("https://fcm.googleapis.com/fcm/send/ana");
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsJsonAsync("/api/notifications/devices", phone.Body())).StatusCode);
        await Q.Exec(api.Db.ConnectionString("super"), null, $"""
            insert into app.events (owner_id, title, starts_on, starts_at, ends_on, interval_count, remind_minutes)
            select '{ana}', 'e' || n, '2030-01-16', time '10:00' + make_interval(secs => n), '2030-01-16', 1, 60 from generate_series(1, 25) n
            """);
        var sender = api.Services.GetRequiredService<Notifications>();
        var got = 0;
        for (var minute = 1; minute <= 3; minute++)
        {
            await sender.SendDueAsync(CancellationToken.None, new(2030, 1, 16, 8, minute, 0, TimeSpan.Zero));
            got += service.Take().Count;
        }
        Assert.Equal(25 + 1, got); // and the one message of the morning
    }
}
