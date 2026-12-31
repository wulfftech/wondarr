using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Wondarr.Api.Authentication;

/// <summary>
/// The one format of the short-lived tokens the app hands out: the expiry in Unix seconds, a dot, and an
/// HMAC-SHA256 over the subject and that expiry.
/// </summary>
internal static class ExpiringToken
{
    /// <summary>Makes a token for <paramref name="subject"/> that ends at <paramref name="expires"/>.</summary>
    public static string Create(byte[] key, string subject, DateTimeOffset expires)
    {
        var expiry = expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        return $"{expiry}.{Base64Url.EncodeToString(Sign(key, subject, expiry))}";
    }

    /// <summary>
    /// When the token ends, or <see langword="null"/> when it was not made for <paramref name="subject"/>
    /// with this key or has already ended.
    /// </summary>
    public static DateTimeOffset? Validate(byte[] key, string subject, string? token, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(token))
        {
            return null;
        }

        var dot = token.IndexOf('.', StringComparison.Ordinal);

        if (dot <= 0 ||
            !long.TryParse(token.AsSpan(0, dot), NumberStyles.None, CultureInfo.InvariantCulture, out var expires) ||
            expires < now.ToUnixTimeSeconds())
        {
            return null;
        }

        byte[] provided;

        try
        {
            provided = Base64Url.DecodeFromChars(token.AsSpan(dot + 1));
        }
        catch (FormatException)
        {
            return null;
        }

        var expected = Sign(key, subject, expires.ToString(CultureInfo.InvariantCulture));

        // The signature is checked before the number becomes a date: an unsigned one may be out of range.
        return CryptographicOperations.FixedTimeEquals(expected, provided)
            ? DateTimeOffset.FromUnixTimeSeconds(expires)
            : null;
    }

    private static byte[] Sign(byte[] key, string subject, string expiry) =>
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{subject}\n{expiry}"));
}
