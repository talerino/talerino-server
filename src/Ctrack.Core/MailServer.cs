using System.Text.RegularExpressions;

namespace Ctrack.Core;

/// <summary>
/// A mail server as the console stores it and the app uses it. Where emails go and who gets the ones that come back: exactly this has to
/// be confirmed on the server (approve-mail), because the emails hold links that set people's passwords (docs/auth.md, "By email").
/// </summary>
public sealed partial record MailServer(string Host, int Port, string User, string Sender)
{
    public static readonly int[] Ports = [587, 465, 2525];

    /// <summary>What the stored password is sealed for: it opens for no other server and no other user name.</summary>
    public string SecretPurpose => $"mail\n{Host}\n{Port}\n{User}";

    /// <summary>What is wrong with it, or null.</summary>
    public string? Problem =>
        Host.Length > 253 || !HostName().IsMatch(Host) ? "Enter the server's name, for example smtp-relay.brevo.com."
        : !Ports.Contains(Port) ? "Select one of the ports."
        : User.Length > 320 || User.Any(char.IsControl) ? "The user name is not valid."
        : Sender.Length > 320 || !Address().IsMatch(Sender) ? "Enter a sender address, for example no-reply@example.com."
        : null;

    [GeneratedRegex(@"^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex HostName();
    [GeneratedRegex(@"^[a-z0-9._%+-]+@[a-z0-9-]+(\.[a-z0-9-]+)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex Address();
}
