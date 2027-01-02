using System.Security.Cryptography;
using System.Text;

namespace Anchor;

/// <summary>
/// Canonical strings shared by the desktop loopback API and the browser extension.
/// Request:  METHOD\npath-and-query\ntimestamp-ms\nnonce\nsha256(body) base64url
/// Response: "response"\nrequest-nonce\nstatus\nsha256(body) base64url
/// Pairing success response: "pair"\nstatus\nsha256(body) base64url
/// All values are hashed/signed with HMAC-SHA256 using the pairing secret and base64url encoded.
/// </summary>
public static class LocalApiProtocol
{
    public static string Base64Url(byte[] data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Sha256Base64Url(byte[] data) => Base64Url(SHA256.HashData(data));

    public static string RandomToken(int byteCount)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteCount);
        return Base64Url(bytes);
    }

    public static string SignRequest(string secret, string method, string pathAndQuery, string timestamp, string nonce, byte[] body)
    {
        var canonical = string.Join("\n", method.ToUpperInvariant(), pathAndQuery, timestamp, nonce, Sha256Base64Url(body));
        return Hmac(secret, canonical);
    }

    public static string SignResponse(string secret, string requestNonce, int status, byte[] body)
        => Hmac(secret, string.Join("\n", "response", requestNonce, status.ToString(), Sha256Base64Url(body)));

    public static string SignPairingResponse(string secret, int status, byte[] body)
        => Hmac(secret, string.Join("\n", "pair", status.ToString(), Sha256Base64Url(body)));

    private static string Hmac(string secret, string canonical)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Base64Url(hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical)));
    }

    public static bool FixedTimeEquals(string? left, string? right)
    {
        if (left is null || right is null) return false;
        var a = Encoding.ASCII.GetBytes(left);
        var b = Encoding.ASCII.GetBytes(right);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }
}
