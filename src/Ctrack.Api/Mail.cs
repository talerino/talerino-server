using System.Security.Cryptography;
using System.Threading.Channels;
using Ctrack.Core;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.AspNetCore.WebUtilities;
using MimeKit;
using Npgsql;
using NpgsqlTypes;

namespace Ctrack.Api;

/// <summary>
/// The mail server, from .env only. The console shows it and can't change it: whoever got into the console could otherwise have the links
/// that set people's passwords sent to a server of their own (docs/auth.md).
/// </summary>
public sealed record MailSettings(string Host, int Port, string? User, string? Password, MailboxAddress From, bool Plain, int PerDay)
{
    /// <summary>Null: this server sends no email.</summary>
    public static MailSettings? Read(IConfiguration config)
    {
        var host = config["Mail:Host"]?.Trim();
        if (string.IsNullOrEmpty(host) || !MailboxAddress.TryParse(config["Mail:From"]?.Trim(), out var from)) return null;
        var user = config["Mail:User"]?.Trim();
        return new(host, int.TryParse(config["Mail:Port"], out var port) && port is > 0 and < 65536 ? port : 587, string.IsNullOrEmpty(user) ? null : user, config["Mail:Password"],
            string.IsNullOrEmpty(from.Name) ? new MailboxAddress("Talerino", from.Address) : from, config["Mail:Security"]?.Trim() == "none",
            int.TryParse(config["Mail:PerDay"], out var most) && most > 0 ? most : 250);
    }

    public override string ToString() => $"{Host}:{Port}, from {From.Address}";
}

/// <summary>Sends one email, or throws.</summary>
public interface IMailSender { Task SendAsync(MailSettings settings, string to, string subject, string text, CancellationToken ct); }

public sealed class SmtpSender : IMailSender
{
    public async Task SendAsync(MailSettings s, string to, string subject, string text, CancellationToken ct)
    {
        using var message = new MimeMessage { Subject = subject, Body = new TextPart("plain") { Text = text } };
        message.From.Add(s.From);
        message.To.Add(new MailboxAddress("", to));
        message.Headers.Add("Auto-Submitted", "auto-generated"); // so that nobody's holiday reply comes back
        using var client = new SmtpClient { Timeout = 20_000 };
        await client.ConnectAsync(s.Host, s.Port, s.Plain ? SecureSocketOptions.None : s.Port == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls, ct);
        // Without encryption the password stays here: such a server must take email without one.
        if (s.User is not null && !s.Plain) await client.AuthenticateAsync(s.User, s.Password ?? "", ct);
        await client.SendAsync(message, ct);
        await client.DisconnectAsync(true, ct);
    }
}

/// <summary>
/// Writes to people who make an account or have forgotten their password. The page has its answer before anything is looked up here, so
/// neither its words nor its time say whether somebody has an account. A link is only ever in memory and in the email.
/// </summary>
public sealed class Mail(IConfiguration config, NpgsqlDataSource data, SignInKeys keys, SignInMethods methods, IMailSender sender, ILogger<Mail> log) : BackgroundService
{
    public const int PerAddress = 5;
    private sealed record Asked(string Email, string Want);
    private readonly Channel<Asked> _asked = Channel.CreateBounded<Asked>(new BoundedChannelOptions(200) { FullMode = BoundedChannelFullMode.Wait });
    private readonly MailSettings? _settings = MailSettings.Read(config);
    private readonly string? _domain = config["Auth:Domain"] is { Length: > 0 } d ? d : null;

    /// <summary>Waits between tries; tests make them short.</summary>
    public TimeSpan[] Pauses { get; set; } = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)];

    /// <summary>The address in the links comes from .env, never from the request: the request's could be anybody's.</summary>
    public bool On => _settings is not null && _domain is not null && methods.Local is not null && !methods.OtherPasswordKey && Demo.Minutes(config) is null;
    /// <summary>There is somebody who could make an account.</summary>
    public bool Registers => On && (methods.Registration.Open || methods.Registration.Addresses.Count > 0);

    /// <returns>False: too much to do at the moment.</returns>
    public bool Ask(string email, string want) => _asked.Writer.TryWrite(new Asked(email, want));

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (config["Mail:Host"] is { Length: > 0 } && _settings is null) log.LogError("Mail: MAIL_FROM in .env is missing or is not an email address; no email is sent");
        await Task.WhenAll(WriteAsync(ct), TestsAsync(ct));
    }

    private async Task WriteAsync(CancellationToken ct)
    {
        await foreach (var a in _asked.Reader.ReadAllAsync(ct))
        {
            try { await HandleAsync(a, ct); }
            catch (Exception e) when (!ct.IsCancellationRequested) { log.LogError("Mail: an email was not sent ({Kind})", e.GetType().Name); } // never whom it was for
        }
    }

    private async Task HandleAsync(Asked a, CancellationToken ct)
    {
        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var allowed = methods.Registration.Open || methods.Registration.Addresses.Contains(a.Email, StringComparer.OrdinalIgnoreCase);
        string what;
        await using (var cmd = data.CreateCommand("select app.mail_link(@h, @e, @w, @a)"))
        {
            cmd.P("h", PairingCode.Hash(token), NpgsqlDbType.Bytea).P("e", a.Email, NpgsqlDbType.Text).P("w", a.Want, NpgsqlDbType.Text).P("a", allowed, NpgsqlDbType.Boolean);
            what = (string)(await cmd.ExecuteScalarAsync(ct))!;
        }
        if (Letter(what, $"https://{_domain}", token) is not (var subject, var text)) return;
        if (!await CountAsync(a.Email, ct)) { log.LogWarning("Mail: today's limit is reached, an email was not sent"); return; }
        for (var i = 0; ; i++)
        {
            try { await sender.SendAsync(_settings!, a.Email, subject, text, ct); return; }
            catch (Exception e) when (i < Pauses.Length && !ct.IsCancellationRequested && e is not SmtpCommandException { StatusCode: >= (SmtpStatusCode)500 } and not AuthenticationException) { await Task.Delay(Pauses[i], ct); }
        }
    }

    private async Task<bool> CountAsync(string email, CancellationToken ct)
    {
        await using var cmd = data.CreateCommand("select app.mail_count(@k, @m)");
        cmd.P("k", new[] { keys.TryKey("mail\nall"), keys.TryKey($"mail\n{email}") }, NpgsqlDbType.Array | NpgsqlDbType.Bytea).P("m", new[] { _settings!.PerDay, PerAddress }, NpgsqlDbType.Array | NpgsqlDbType.Integer);
        return await cmd.ExecuteScalarAsync(ct) is true;
    }

    /// <summary>In English only, plain text, and nothing that anybody typed: otherwise a stranger could have their own words sent from here.</summary>
    private static (string Subject, string Text)? Letter(string what, string site, string token)
    {
        const string ignore = "If you did not request this, you can ignore this email.";
        (string Subject, string Text)? letter = what switch
        {
            "register" => ("Confirm your email address", $"Open this link to create your Talerino account:\n\n{site}/welcome#{token}\n\nThe link works once and is valid for 24 hours, or one hour after you first open it. No account is created until you use it.\n\n{ignore}"),
            "forgot" => ("Set a new password", $"Open this link to set a new password for Talerino:\n\n{site}/welcome#{token}\n\nThe link works once and is valid for one hour.\n\n{ignore} Your password stays the same."),
            "known" => ("You already have an account", $"Someone tried to create a Talerino account with your email address, but you already have one.\n\nSign in here:\n{site}/\n\nIf you do not remember your password, select \"Forgot your password?\" on that page.\n\n{ignore}"),
            "other" => ("You already have an account", $"You already have a Talerino account with this email address. It has no password: you sign in with another method, for example Google or Microsoft.\n\nSign in here:\n{site}/\n\nYou can add a password in your profile afterwards.\n\n{ignore}"),
            "unconfirmed" => ("Your password cannot be reset by email", $"A new password was requested for your Talerino account. This email address has not been confirmed for the account, so the password cannot be reset by email.\n\nUse one of your recovery codes on the sign-in page, or contact the server administrator:\n{site}/\n\n{ignore}"),
            _ => null,
        };
        return letter is (var s, var t) ? (s, $"{t}\n\n--\nTalerino, {site[8..]}\nThis email was sent automatically.\n") : null;
    }

    // ---------- "Send test email" in the console ----------

    private async Task TestsAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(SignInMethods.Every);
        do
        {
            try { await TestAsync(ct); }
            catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning("Mail: the settings could not be read ({Kind})", e.GetType().Name); }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    /// <summary>Tells the console what .env has, and sends the test it asked for in the last ten minutes.</summary>
    public async Task TestAsync(CancellationToken ct = default)
    {
        await using (var say = data.CreateCommand("update app.sign_in_settings set mail_server = @s where mail_server is distinct from @s"))
        {
            say.P("s", _settings?.ToString(), NpgsqlDbType.Text);
            await say.ExecuteNonQueryAsync(ct);
        }
        if (_settings is null) return;
        await using var ask = data.CreateCommand("select mail_test_to from app.sign_in_settings where mail_test_requested_at > now() - interval '10 minutes' and (mail_tested_at is null or mail_tested_at < mail_test_requested_at)");
        if (await ask.ExecuteScalarAsync(ct) is not string to) return;
        string? problem = null;
        try
        {
            if (PasswordRules.Address(to) is not { } address) problem = "This is not an email address.";
            else if (!await CountAsync(address, ct)) problem = "Today's limit for emails is reached.";
            else await sender.SendAsync(_settings, address, "Test email", $"This is a test email from Talerino. Your server can send email.\n\n--\nTalerino, {_domain}\n", ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested) { problem = Problem(e); }
        await using var done = data.CreateCommand("update app.sign_in_settings set mail_tested_at = now(), mail_test_problem = @p");
        done.P("p", problem, NpgsqlDbType.Text);
        await done.ExecuteNonQueryAsync(ct);
    }

    private static string Problem(Exception e) => e switch
    {
        AuthenticationException => "The mail server does not accept the user name or the password (MAIL_USER, MAIL_PASSWORD).",
        SslHandshakeException or NotSupportedException => "No encrypted connection to the mail server is possible. Check MAIL_PORT: 587 or 465.",
        SmtpCommandException { ErrorCode: SmtpErrorCode.SenderNotAccepted } => "The mail server does not accept the sender address (MAIL_FROM). Verify it with your mail provider.",
        SmtpCommandException { ErrorCode: SmtpErrorCode.RecipientNotAccepted } => "The mail server does not accept the recipient address.",
        SmtpCommandException c => $"The mail server refused the email (status {(int)c.StatusCode}).",
        ServiceNotAuthenticatedException => "The mail server requires a user name and a password (MAIL_USER, MAIL_PASSWORD).",
        _ => "The mail server cannot be reached. Check MAIL_HOST and MAIL_PORT.",
    };
}
