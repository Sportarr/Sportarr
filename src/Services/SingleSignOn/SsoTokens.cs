using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Sportarr.Api.Services.SingleSignOn;

/// <summary>
/// Random values and hashes for the sign-in flow.
/// </summary>
public static class SsoTokens
{
    /// <summary>
    /// 32 random bytes as 43 characters that are safe in an address.
    /// RFC 7636 4.1 recommends this form for the code verifier.
    /// </summary>
    public static string Random() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>
    /// The S256 code challenge of RFC 7636 4.2.
    /// </summary>
    public static string Challenge(string verifier) =>
        Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    public static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>
    /// Compares two values in a time that does not depend on where they differ.
    /// </summary>
    public static bool SameText(string? left, string? right) =>
        left != null && right != null &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
}
