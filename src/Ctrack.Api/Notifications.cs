using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Ctrack.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <param name="Endpoint">With P256dh and Auth, what the browser gives for this server.</param>
public sealed record PushDeviceBody(string Endpoint, string P256dh, string Auth, string? Name, string? Language);
/// <param name="Kinds">events, payments, documents, warranties, food.</param>
/// <param name="Morning">When the day's summary comes, like 07:30.</param>
/// <param name="Details">Names and amounts in the message.</param>
public sealed record PushSettingsBody(string[]? Kinds, TimeOnly Morning, bool Details = false);

/// <summary>The way out for messages; another one in tests.</summary>
public sealed class PushWay(HttpMessageHandler? handler = null)
{
    // No redirects: only the services' own addresses are allowed (WebPush.IsKnown).
    public HttpClient Http { get; } = new(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = true, PooledConnectionLifetime = TimeSpan.FromMinutes(10) }) { Timeout = TimeSpan.FromSeconds(20) };
}

/// <summary>What a phone shows. Tag: a newer one with the same tag takes its place.</summary>
public sealed record PushMessage(string Title, string Body, string Url, string Tag, bool Urgent);

/// <summary>Tells people about events before they start, and in the morning what the day brings. docs/notifications.md</summary>
public sealed class Notifications(Db db, NpgsqlDataSource data, IDataProtectionProvider protection, PushWay way, ILogger<Notifications> log) : BackgroundService
{
    public static readonly string[] AllKinds = ["events", "payments", "documents", "warranties", "food"];
    private readonly IDataProtector _seal = protection.CreateProtector("ctrack.push.v1");
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stop))
                try { await SendDueAsync(stop); }
                catch (Exception e) when (e is NpgsqlException or TimeoutException or CryptographicException) { log.LogWarning("Notifications were not sent: {Reason}", e.GetType().Name); }
        }
        catch (OperationCanceledException) { }
    }

    /// <param name="at">Instead of now, for tests.</param>
    public async Task SendDueAsync(CancellationToken ct, DateTimeOffset? at = null)
    {
        var people = new List<Guid>();
        await using (var cmd = data.CreateCommand("select * from app.push_people()"))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) people.Add(r.GetGuid(0));
        foreach (var user in people)
            // One person's odd record must not keep the messages of all others.
            try
            {
                foreach (var (key, message) in await DueAsync(user, at ?? DateTimeOffset.UtcNow, ct))
                    // Written down first: sent twice is worse than, once in a while, not at all. Nothing arrived anywhere: again in a minute.
                    if (await FirstAsync(user, key) && await SendAsync(user, message, ct) == 0) await ForgetAsync(user, key);
            }
            catch (PostgresException e) { log.LogWarning("Notifications for one person failed: {State}", e.SqlState); }
    }

    // ---------- what to say ----------

    private sealed record Settings(string[] Kinds, TimeSpan Morning, bool Details, bool Slovenian);

    private async Task<List<(string Key, PushMessage Message)>> DueAsync(Guid user, DateTimeOffset at, CancellationToken ct)
    {
        // First without a time zone, to learn it. This runs in its own flow, so the zone set here is nobody else's.
        var own = await db.AsUserAsync(user, (c, t) => Cmd(c, t, "select kinds, time_zone, morning, details, language = 'sl' as sl from app.push_settings where user_id = app.current_user_id()").RowAsync(), ct);
        if (own is null) return [];
        Db.TimeZone = (string)own["time_zone"]!;
        var s = new Settings((string[])own["kinds"]!, own["morning"] is TimeOnly m ? m.ToTimeSpan() : (TimeSpan)own["morning"]!, (bool)own["details"]!, (bool)own["sl"]!);
        return await db.AsUserAsync(user, async (c, t) =>
        {
            var due = new List<(string, PushMessage)>();
            var now = (DateTime)(await Cmd(c, t, "select @at::timestamptz at time zone current_setting('TimeZone')").P("at", at.UtcDateTime, NpgsqlDbType.TimestampTz).ExecuteScalarAsync())!;
            var today = DateOnly.FromDateTime(now);
            if (s.Kinds.Contains("events"))
                // Not later than ten minutes after it began: after a pause of the server nobody wants to hear of the morning.
                foreach (var e in await Cmd(c, t, """
                    select e.id, e.title, e.place, d.r_on as "on", d.r_on + e.starts_at as at from app.event_dates(@today, @today + 31) d join app.events e on e.id = d.r_event
                    where e.remind_minutes is not null and e.starts_at is not null and not d.r_done
                      and d.r_on + e.starts_at - make_interval(mins => e.remind_minutes) <= @now and d.r_on + e.starts_at > @now::timestamp - interval '10 minutes'
                      -- What was sent already must not take the place of what wasn't. The key is the one below.
                      and not exists (select 1 from app.push_sent s where s.user_id = app.current_user_id() and s.key = 'event:' || e.id || ':' || to_char(d.r_on + e.starts_at, 'YYYYMMDDHH24MI'))
                    order by 5 limit 20
                    """).P("today", today, NpgsqlDbType.Date).P("now", now, NpgsqlDbType.Timestamp).RowsAsync())
                {
                    var starts = (DateTime)e["at"]!;
                    var when = (starts.Date == now.Date ? "" : starts.Date == now.Date.AddDays(1) ? Say(s, "Tomorrow, ", "Jutri, ") : s.Slovenian ? $"{starts:d. M.}, " : $"{starts.ToString("d MMM", System.Globalization.CultureInfo.InvariantCulture)}, ") + $"{starts:HH:mm}";
                    due.Add(($"event:{e["id"]}:{starts:yyyyMMddHHmm}", s.Details
                        ? new((string)e["title"]!, e["place"] is string place ? $"{when} · {place}" : when, $"/events?open={e["id"]}", $"event-{e["id"]}", true)
                        : new(Say(s, "Event", "Dogodek"), when, $"/events?open={e["id"]}", $"event-{e["id"]}", true)));
                }
            var since = now.TimeOfDay - s.Morning;
            if (since >= TimeSpan.Zero && since < TimeSpan.FromHours(4) && await SummaryAsync(c, t, s, today) is { } summary) due.Add(($"day:{today:yyyyMMdd}", summary));
            return due;
        }, ct);
    }

    /// <summary>One message for everything without a time of day. Null: the day brings nothing, so nothing is sent.</summary>
    private static async Task<PushMessage?> SummaryAsync(NpgsqlConnection c, NpgsqlTransaction t, Settings s, DateOnly today)
    {
        // Each thing speaks up on a few days, not every morning until it is done: a payment on its day, the day after and a week later; what ends, a month and a week ahead and on the day.
        var rows = await Cmd(c, t, """
            select 'events' as kind, a.r_title as title, a.r_on as "on", null::bigint as minor, null::text as currency, a.r_at is null as "allDay" from app.agenda(@today, @today) a where a.r_kind = 'event' and not a.r_done
            union all
            select 'ahead', e.title, d.r_on, null, null, true from app.event_dates(@today + 1, @today + 31) d join app.events e on e.id = d.r_event
              where e.starts_at is null and not d.r_done and e.remind_minutes >= 1440 and d.r_on - e.remind_minutes / 1440 = @today
            union all
            select case when a.r_on < @today then 'late' else 'payments' end, a.r_title, a.r_on, a.r_minor, a.r_currency, true from app.agenda(@today - 7, @today) a
              where a.r_kind in ('planned', 'loan') and a.r_on in (@today, @today - 1, @today - 7)
            union all
            select 'documents', a.r_title, a.r_on, null, null, true from app.agenda(@today, @today + 30) a where a.r_kind in ('document', 'notice') and a.r_on in (@today, @today + 7, @today + 30)
            union all
            select 'warranties', a.r_title, a.r_on, null, null, true from app.agenda(@today + 30, @today + 30) a where a.r_kind = 'warranty'
            union all
            select 'food', a.r_title, a.r_on, null, null, true from app.agenda(@today, @today + 2) a where a.r_kind = 'food' and a.r_on in (@today, @today + 2)
            order by 3, 2
            """).P("today", today, NpgsqlDbType.Date).RowsAsync();
        var lines = new List<string>();
        var pages = new HashSet<string>();
        void Add(string kind, string of, string en, string sl, string page)
        {
            var here = rows.Where(r => (string)r["kind"]! == kind).ToList();
            if (here.Count == 0 || !s.Kinds.Contains(of)) return;
            pages.Add(page);
            var names = here.Take(3).Select(r => r["minor"] is long minor ? $"{r["title"]} {(minor / 100m).ToString("N2", CalendarEndpoints.Numbers(s.Slovenian))} {r["currency"]}" : (string)r["title"]!);
            lines.Add(Say(s, en, sl) + ": " + (s.Details ? string.Join(", ", names) + (here.Count > 3 ? Say(s, $" and {here.Count - 3} more", $" in še {here.Count - 3}") : "") : here.Count.ToString()));
        }
        Add("events", "events", "Events today", "Dogodki danes", "/calendar");
        Add("ahead", "events", "Upcoming events", "Prihajajoči dogodki", "/events");
        Add("payments", "payments", "Payments due today", "Danes zapadejo plačila", "/planned");
        Add("late", "payments", "Overdue payments", "Zapadla plačila", "/planned");
        Add("documents", "documents", "Documents that end or need notice", "Dokumenti, ki potečejo ali jih je treba odpovedati", "/documents/expiring");
        Add("warranties", "warranties", "Warranties that end in 30 days", "Garancije, ki potečejo čez 30 dni", "/inventory");
        Add("food", "food", "Food to use soon", "Živila, ki jih je treba kmalu porabiti", "/consumables");
        return lines.Count == 0 ? null : new(Say(s, "Today", "Danes"), string.Join("\n", lines), pages.Count == 1 ? pages.Single() : "/calendar", "day", false);
    }

    private static string Say(Settings s, string en, string sl) => s.Slovenian ? sl : en;

    // ---------- sending ----------

    private Task<bool> FirstAsync(Guid user, string key) => db.AsUserAsync(user, async (c, t) =>
    {
        await Cmd(c, t, "delete from app.push_sent where sent_at < now() - interval '40 days'").ExecuteNonQueryAsync();
        return await Cmd(c, t, "insert into app.push_sent (user_id, key) values (app.current_user_id(), @key) on conflict do nothing").P("key", key, NpgsqlDbType.Text).ExecuteNonQueryAsync() == 1;
    });
    private Task<int> ForgetAsync(Guid user, string key) => db.AsUserAsync(user, (c, t) => Cmd(c, t, "delete from app.push_sent where key = @key").P("key", key, NpgsqlDbType.Text).ExecuteNonQueryAsync());

    /// <summary>To every device of the person. Returns how many took it; a device that is gone counts too, and is forgotten.</summary>
    public async Task<int> SendAsync(Guid user, PushMessage message, CancellationToken ct, Guid? only = null)
    {
        var (publicKey, key) = await KeyAsync(user);
        using var _ = key;
        var text = JsonSerializer.SerializeToUtf8Bytes(message with { Body = message.Body.Length > 600 ? message.Body[..599] + "…" : message.Body, Title = message.Title.Length > 150 ? message.Title[..150] : message.Title }, Web);
        var devices = await db.AsUserAsync(user, (c, t) => Cmd(c, t, "select id, endpoint, p256dh, auth from app.push_devices where @only is null or id = @only").P("only", only, NpgsqlDbType.Uuid).RowsAsync(), ct);
        var taken = 0;
        foreach (var d in devices)
        {
            if (!WebPush.IsKnown((string)d["endpoint"]!)) continue;
            var to = new Uri((string)d["endpoint"]!);
            using var request = new HttpRequestMessage(HttpMethod.Post, to) { Content = new ByteArrayContent(WebPush.Seal(text, (byte[])d["p256dh"]!, (byte[])d["auth"]!)) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            request.Content.Headers.ContentEncoding.Add("aes128gcm");
            request.Headers.TryAddWithoutValidation("Authorization", WebPush.Sign(key, publicKey, to, DateTimeOffset.UtcNow));
            request.Headers.Add("TTL", message.Urgent ? "3600" : "43200"); // a phone that is off gets it later, but not when it is too late
            request.Headers.Add("Urgency", message.Urgent ? "high" : "normal");
            HttpStatusCode status;
            try { using var answer = await way.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct); status = answer.StatusCode; }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { log.LogWarning("A push service could not be reached: {Host}", to.Host); continue; }
            var gone = status is HttpStatusCode.NotFound or HttpStatusCode.Gone;
            if (!gone && (int)status is < 200 or >= 300) { log.LogWarning("A push service refused a message: {Host} {Status}", to.Host, (int)status); continue; }
            taken++;
            await db.AsUserAsync(user, (c, t) => Cmd(c, t, gone ? "delete from app.push_devices where id = @id" : "update app.push_devices set sent_at = now() where id = @id").P("id", d["id"], NpgsqlDbType.Uuid).ExecuteNonQueryAsync(), ct);
        }
        return taken;
    }

    /// <summary>The server's key pair. Made when it is first needed, and again when the key ring that seals it is a new one: then devices sign up again when the app is opened.</summary>
    public async Task<(byte[] Public, ECDsa Key)> KeyAsync(Guid user) => await db.AsUserAsync(user, async (c, t) =>
    {
        for (var tries = 0; ; tries++)
        {
            var row = await Cmd(c, t, "select public_key, sealed from app.push_server").RowAsync();
            if (row is not null)
            {
                var key = ECDsa.Create();
                try { key.ImportPkcs8PrivateKey(_seal.Unprotect(Convert.FromBase64String((string)row["sealed"]!)), out _); return ((byte[])row["public_key"]!, key); }
                catch (CryptographicException) when (tries == 0) { key.Dispose(); await Cmd(c, t, "delete from app.push_server").ExecuteNonQueryAsync(); }
            }
            using var made = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            await Cmd(c, t, "insert into app.push_server (public_key, sealed) values (@public, @sealed) on conflict do nothing").P("public", WebPush.Bytes(made.ExportParameters(false)), NpgsqlDbType.Bytea)
                .P("sealed", Convert.ToBase64String(_seal.Protect(made.ExportPkcs8PrivateKey())), NpgsqlDbType.Text).ExecuteNonQueryAsync();
        }
    });
}

public static class NotificationEndpoints
{
    private const int MostDevices = 20;

    public static void MapNotificationEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/notifications").RequireAuthorization();
        Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) => Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

        api.MapGet("", async (HttpContext ctx, Db db, Notifications sender) =>
        {
            var (key, own) = await sender.KeyAsync(ctx.User.UserId());
            own.Dispose();
            return await Run(ctx, db, async (c, t) => Results.Ok(new
            {
                key = WebEncoders.Base64UrlEncode(key),
                settings = await Cmd(c, t, "select kinds, to_char(morning, 'HH24:MI') as morning, details from app.push_settings").RowAsync() ?? new() { ["kinds"] = Notifications.AllKinds, ["morning"] = "07:30", ["details"] = false },
                devices = await Cmd(c, t, """select id, name, created_at as "createdAt", sent_at as "sentAt", encode(sha256(convert_to(endpoint, 'UTF8')), 'hex') as mark from app.push_devices order by created_at""").RowsAsync(),
            }));
        });

        api.MapPut("/settings", (PushSettingsBody b, HttpContext ctx, Db db) =>
            b.Kinds is null || b.Kinds.Any(k => !Notifications.AllKinds.Contains(k)) ? Task.FromResult(Results.BadRequest("Unknown kind")) : Run(ctx, db, async (c, t) =>
            {
                await Cmd(c, t, """
                    insert into app.push_settings (kinds, morning, details, time_zone) values (@kinds, @morning, @details, @zone)
                    on conflict (user_id) do update set kinds = excluded.kinds, morning = excluded.morning, details = excluded.details, time_zone = excluded.time_zone
                    """).P("kinds", b.Kinds.Distinct().ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text).P("morning", b.Morning, NpgsqlDbType.Time).P("details", b.Details, NpgsqlDbType.Boolean)
                    .P("zone", Db.TimeZone ?? "UTC", NpgsqlDbType.Text).ExecuteNonQueryAsync();
                return Results.NoContent();
            }));

        // Sent again whenever the app is opened: the time zone may be another one, and the server may have lost it.
        api.MapPost("/devices", (PushDeviceBody b, HttpContext ctx, Db db) =>
        {
            byte[] key, auth;
            try { (key, auth) = (WebEncoders.Base64UrlDecode(b.P256dh ?? ""), WebEncoders.Base64UrlDecode(b.Auth ?? "")); } catch (FormatException) { (key, auth) = ([], []); }
            if (auth.Length != 16 || !WebPush.IsKey(key)) return Task.FromResult(Results.BadRequest("The browser's answer could not be used"));
            if (!WebPush.IsKnown(b.Endpoint)) return Task.FromResult(Results.BadRequest("The push service of this browser is not supported"));
            return Run(ctx, db, async (c, t) =>
            {
                NpgsqlCommand With(string sql) => Cmd(c, t, sql).P("endpoint", b.Endpoint, NpgsqlDbType.Text);
                await With("select app.push_take(@endpoint)").ExecuteNonQueryAsync();
                await With("delete from app.push_devices where endpoint = @endpoint and (p256dh <> @key or auth <> @auth)").P("key", key, NpgsqlDbType.Bytea).P("auth", auth, NpgsqlDbType.Bytea).ExecuteNonQueryAsync();
                if (await Cmd(c, t, "select count(*) from app.push_devices").ExecuteScalarAsync() is >= (long)MostDevices) return Results.BadRequest("Remove a device that you no longer use first");
                await With("insert into app.push_devices (endpoint, p256dh, auth, name) values (@endpoint, @key, @auth, @name) on conflict (endpoint) do nothing")
                    .P("key", key, NpgsqlDbType.Bytea).P("auth", auth, NpgsqlDbType.Bytea).P("name", string.IsNullOrWhiteSpace(b.Name) ? "Browser" : b.Name.Trim() is { Length: > 100 } n ? n[..100] : b.Name.Trim(), NpgsqlDbType.Text).ExecuteNonQueryAsync();
                await Cmd(c, t, "insert into app.push_settings (time_zone, language) values (@zone, @language) on conflict (user_id) do update set time_zone = excluded.time_zone, language = excluded.language").P("language", b.Language == "sl" ? "sl" : "en", NpgsqlDbType.Text).P("zone", Db.TimeZone ?? "UTC", NpgsqlDbType.Text).ExecuteNonQueryAsync();
                return Results.NoContent();
            });
        });

        api.MapDelete("/devices/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            await Cmd(c, t, "delete from app.push_devices where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync() == 0 ? Results.NotFound() : Results.NoContent()));

        api.MapPost("/devices/{id:guid}/test", async (Guid id, HttpContext ctx, Db db, Notifications sender) =>
        {
            var slovenian = await db.AsUserAsync(ctx.User.UserId(), (c, t) => Cmd(c, t, "select language from app.push_settings").ExecuteScalarAsync()) is "sl";
            var taken = await sender.SendAsync(ctx.User.UserId(), new("Talerino", slovenian ? "Obvestila na tej napravi delujejo." : "Notifications work on this device.", "/settings/notifications", "test", true), ctx.RequestAborted, id);
            return taken > 0 ? Results.NoContent() : Results.Problem("The message could not be sent. Try again later.", statusCode: StatusCodes.Status502BadGateway);
        });
    }
}
