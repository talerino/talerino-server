using Ctrack.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Ctrack.Admin.Pages;

/// <summary>The mail server, a test email, and what went out in the last 30 days.</summary>
public class MailModel(AdminData data, IConfiguration config) : PageModel
{
    public MailState State { get; private set; } = new(null, false, null, null, null);
    public MailRow? Row { get; private set; }
    public List<MailLogRow> Log { get; private set; } = [];
    public string? Error { get; private set; }
    public string? Said { get; private set; }
    /// <summary>What the form shows: what is stored, or what was typed when something is wrong with it.</summary>
    public MailServer Typed { get; private set; } = new("", 587, "", "");
    public int PerDay { get; private set; } = 250;

    private string Me => User.Identity?.Name ?? "unknown";

    private async Task LoadAsync()
    {
        State = await data.MailAsync();
        Row = await data.MailServerAsync();
        Log = await data.MailLogAsync();
        if (Row is not null) (Typed, PerDay) = (Row.Server, Row.PerDay);
        if (State is { Testing: true, TestRequestedAt: { } asked } && asked > DateTime.UtcNow.AddMinutes(-1)) ViewData["Refresh"] = "3";
    }

    public async Task OnGetAsync(string? said)
    {
        await LoadAsync();
        Said = said switch { "saved" => "Saved.", "removed" => "Removed.", _ => null };
    }

    private async Task<IActionResult> NoAsync(string error, MailServer? typed = null, int? perDay = null)
    {
        await LoadAsync();
        (Error, Typed, PerDay) = (error, typed ?? Typed, perDay ?? PerDay);
        return Page();
    }

    public async Task<IActionResult> OnPostSaveAsync(string? host, int port, string? user, string? password, string? sender, int perDay)
    {
        var server = new MailServer((host ?? "").Trim().ToLowerInvariant(), port, (user ?? "").Trim(), (sender ?? "").Trim().ToLowerInvariant());
        if (server.Problem is { } wrong) return await NoAsync(wrong, server, perDay);
        if (perDay is < 1 or > 100_000) return await NoAsync("Enter a daily limit from 1 to 100000.", server, 250);
        if (password?.Length > 1000) return await NoAsync("The password is too long.", server, perDay);
        var before = await data.MailServerAsync();
        byte[]? secret = null;
        var keep = false;
        if (!string.IsNullOrEmpty(password))
        {
            if (server.User.Length == 0) return await NoAsync("Enter the user name that belongs to the password.", server, perDay);
            if (!SealedBox.IsPublicKey(config["SignIn:PublicKey"])) return await NoAsync("The password cannot be stored because the server has no encryption key. The next release creates one automatically (docs/auth.md).", server, perDay);
            secret = SealedBox.Seal(config["SignIn:PublicKey"]!, password, server.SecretPurpose);
        }
        else if (server.User.Length > 0)
        {
            keep = before is { HasSecret: true } && before.Server.SecretPurpose == server.SecretPurpose;
            if (!keep) return await NoAsync(before?.HasSecret == true ? "The stored password belongs to a different server or user name. Enter the password for this one." : "Enter the password.", server, perDay);
        }
        await data.SaveMailServerAsync(server, perDay, secret, keep, Me);
        return RedirectToPage(new { said = "saved" });
    }

    public async Task<IActionResult> OnPostRemoveAsync()
    {
        await data.RemoveMailServerAsync(Me);
        return RedirectToPage(new { said = "removed" });
    }

    public async Task<IActionResult> OnPostTestAsync(string? to)
    {
        to = (to ?? "").Trim().ToLowerInvariant();
        if (to.Length is < 3 or > 320 || to.IndexOf('@') is <= 0 || to.EndsWith('@') || to.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch))) return await NoAsync("Enter an email address.");
        await data.TestMailAsync(to, Me);
        return RedirectToPage();
    }

    public static string KindName(string kind) => kind switch
    {
        "register" => "Link to create an account", "forgot" => "Link to set a new password", "known" => "Notice: account already exists", "other" => "Notice: account without a password",
        "unconfirmed" => "Notice: password cannot be reset by email", "test" => "Test email", _ => kind,
    };

    public static string StateName(MailLogRow row) => row.State switch
    {
        "sent" => "Accepted by the mail server", "failed" => "Failed", "limit" => "Not sent: daily limit reached",
        "refused" => row.Kind == "register" ? "Not sent: the address may not register" : "Not sent: no account with this address", _ => row.State,
    };
}
