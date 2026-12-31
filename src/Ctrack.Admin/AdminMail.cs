using Ctrack.Core;
using Npgsql;
using NpgsqlTypes;

namespace Ctrack.Admin;

/// <param name="InUse">The mail server the app uses now; null: none.</param>
/// <param name="FromEnv">It is the one in .env.</param>
public sealed record MailState(string? InUse, bool FromEnv, DateTime? TestRequestedAt, DateTime? TestedAt, string? Problem, bool Passwords = true)
{
    public bool Testing => TestRequestedAt is { } asked && (TestedAt is null || TestedAt < asked);
}

/// <summary>As entered here. The password can't be read, only that there is one.</summary>
public sealed record MailRow(MailServer Server, int PerDay, bool HasSecret, bool Approved);
/// <param name="Recipient">In outline: v…@example.com.</param>
public sealed record MailLogRow(DateTime At, string Kind, string Recipient, string State, string? Problem);

/// <summary>The Email page. What is entered here is used only once the server's own command has confirmed it (0062_mail_links.sql).</summary>
public sealed partial class AdminData
{
    public async Task<MailState> MailAsync()
    {
        await using var cmd = data.CreateCommand("select mail_in_use, mail_from_env, mail_test_requested_at, mail_tested_at, mail_test_problem, exists (select 1 from app.sign_in_methods where kind = 'local' and enabled) from app.sign_in_settings");
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return new MailState(null, false, null, null, null);
        return new MailState(r.IsDBNull(0) ? null : r.GetString(0), r.GetBoolean(1), r.IsDBNull(2) ? null : r.GetDateTime(2), r.IsDBNull(3) ? null : r.GetDateTime(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetBoolean(5));
    }

    public async Task<MailRow?> MailServerAsync()
    {
        await using var cmd = data.CreateCommand("""
            select m.host, m.port, m.username, m.sender, m.per_day, m.has_secret,
                   exists (select 1 from app.mail_approvals a where a.host = m.host and a.port = m.port and a.username = m.username and a.sender = m.sender)
            from app.mail_server m
            """);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? new MailRow(new MailServer(r.GetString(0), r.GetInt32(1), r.GetString(2), r.GetString(3)), r.GetInt32(4), r.GetBoolean(5), r.GetBoolean(6)) : null;
    }

    // The new password comes as the parameter again: "excluded.secret_sealed" would need the right to read the column, which this role hasn't.
    /// <param name="secret">Sealed; null: the one stored stays when <paramref name="keepSecret"/>, otherwise there is none.</param>
    public Task SaveMailServerAsync(MailServer s, int perDay, byte[]? secret, bool keepSecret, string adminName) => ChangeAsync($"""
        insert into app.mail_server (host, port, username, sender, per_day, secret_sealed) values (@h, @p, @u, @s, @d, @x)
        on conflict (only_row) do update set host = excluded.host, port = excluded.port, username = excluded.username, sender = excluded.sender, per_day = excluded.per_day,
          updated_at = now(){(keepSecret ? "" : ", secret_sealed = @x")}
        """, cmd =>
    {
        cmd.Parameters.AddWithValue("h", s.Host);
        cmd.Parameters.AddWithValue("p", s.Port);
        cmd.Parameters.AddWithValue("u", s.User);
        cmd.Parameters.AddWithValue("s", s.Sender);
        cmd.Parameters.AddWithValue("d", perDay);
        cmd.Parameters.Add(new NpgsqlParameter("x", NpgsqlDbType.Bytea) { Value = (object?)secret ?? DBNull.Value });
    }, adminName, "sign_in.mail_saved", null);

    public Task RemoveMailServerAsync(string adminName) => ChangeAsync("delete from app.mail_server", _ => { }, adminName, "sign_in.mail_removed", null);

    public Task TestMailAsync(string to, string adminName) => ChangeAsync("update app.sign_in_settings set mail_test_to = @t, mail_test_requested_at = now()",
        cmd => cmd.Parameters.AddWithValue("t", to), adminName, "sign_in.mail_tested", null);

    public const int MailsShown = 100;
    public async Task<List<MailLogRow>> MailLogAsync()
    {
        await using var cmd = data.CreateCommand("select at, kind, recipient, state, problem from app.mail_log where at > now() - interval '30 days' order by at desc, id desc limit @n");
        cmd.Parameters.AddWithValue("n", MailsShown);
        await using var r = await cmd.ExecuteReaderAsync();
        var list = new List<MailLogRow>();
        while (await r.ReadAsync()) list.Add(new MailLogRow(r.GetDateTime(0), r.GetString(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
        return list;
    }
}
