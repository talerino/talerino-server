using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace Ctrack.Api;

/// <summary>
/// Messages to a browser (RFC 8030), sealed so that the browser's maker who passes them on can't read them (RFC 8291), and signed so that
/// nobody but this server can send any (RFC 8292). docs/notifications.md
/// </summary>
public static class WebPush
{
    /// <summary>What all services take: 4096 bytes with everything around it.</summary>
    public const int MostBytes = 3000;

    /// <summary>
    /// The browsers' own services. The address comes from the browser, that is from whoever is signed in: without this list the server would
    /// send requests wherever they like, also into its own network.
    /// </summary>
    private static readonly string[] Hosts = ["fcm.googleapis.com", ".push.services.mozilla.com", ".push.apple.com", ".notify.windows.com"];

    public static bool IsKnown(string? endpoint) => Uri.TryCreate(endpoint, UriKind.Absolute, out var u) && u is { Scheme: "https", IsDefaultPort: true, UserInfo: "" }
        && Hosts.Any(h => h[0] == '.' ? u.Host.EndsWith(h, StringComparison.OrdinalIgnoreCase) : u.Host.Equals(h, StringComparison.OrdinalIgnoreCase));

    /// <summary>The 65 bytes a P-256 public key is written as.</summary>
    public static byte[] Bytes(ECParameters key) => [4, .. key.Q.X!, .. key.Q.Y!];

    private static ECParameters Point(ReadOnlySpan<byte> key) => key.Length == 65 && key[0] == 4
        ? new() { Curve = ECCurve.NamedCurves.nistP256, Q = new() { X = key[1..33].ToArray(), Y = key[33..].ToArray() } } : throw new CryptographicException("Not a P-256 public key");

    /// <summary>Whether it is a point of the curve at all, before it is stored.</summary>
    public static bool IsKey(byte[] key)
    {
        try { using var k = ECDiffieHellman.Create(Point(key)); return true; }
        catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException) { return false; }
    }

    public static byte[] Seal(ReadOnlySpan<byte> text, byte[] browserKey, byte[] browserSecret)
    {
        using var own = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return Seal(text, browserKey, browserSecret, own, RandomNumberGenerator.GetBytes(16));
    }

    /// <summary>One record of aes128gcm: salt, record size, this message's own public key, and the sealed text with its closing mark.</summary>
    public static byte[] Seal(ReadOnlySpan<byte> text, byte[] browserKey, byte[] browserSecret, ECDiffieHellman own, byte[] salt)
    {
        var ownKey = Bytes(own.ExportParameters(false));
        using var theirs = ECDiffieHellman.Create(Point(browserKey));
        var shared = own.DeriveRawSecretAgreement(theirs.PublicKey);
        var secret = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, browserSecret, [.. "WebPush: info\0"u8, .. browserKey, .. ownKey]);
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 16, salt, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 12, salt, "Content-Encoding: nonce\0"u8.ToArray());
        byte[] plain = [.. text, 2];
        var message = new byte[86 + plain.Length + 16];
        salt.CopyTo(message, 0);
        BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(16), 4096);
        message[20] = 65;
        ownKey.CopyTo(message, 21);
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plain, message.AsSpan(86, plain.Length), message.AsSpan(86 + plain.Length));
        return message;
    }

    /// <summary>The Authorization header: who sends, for this one service and a few hours.</summary>
    public static string Sign(ECDsa key, byte[] publicKey, Uri endpoint, DateTimeOffset now)
    {
        static string Part(object o) => WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(o));
        var text = Part(new { typ = "JWT", alg = "ES256" }) + "." + Part(new { aud = endpoint.GetLeftPart(UriPartial.Authority), exp = now.AddHours(12).ToUnixTimeSeconds(), sub = "https://github.com/talerino/talerino-server" });
        return $"vapid t={text}.{WebEncoders.Base64UrlEncode(key.SignData(Encoding.ASCII.GetBytes(text), HashAlgorithmName.SHA256))}, k={WebEncoders.Base64UrlEncode(publicKey)}";
    }
}
