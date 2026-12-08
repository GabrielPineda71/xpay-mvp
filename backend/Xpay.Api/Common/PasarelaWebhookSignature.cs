using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Xpay.Api.Common;

/// <summary>XPAY callbacks use the exact UTF-8 body, independently of Passport's signature format.</summary>
public static class PasarelaWebhookSignature
{
    public const int MaximumAgeSeconds = 300;

    public static string Sign(string secret, long timestamp, Guid eventId, string rawBody)
    {
        if (string.IsNullOrWhiteSpace(secret) || secret.Length < 32 || eventId == Guid.Empty)
            throw new ArgumentException("Credencial de firma inválida.");
        var bytes = Encoding.UTF8.GetBytes($"{timestamp.ToString(CultureInfo.InvariantCulture)}.{eventId:D}.{rawBody}");
        return Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), bytes)).ToLowerInvariant();
    }

    public static bool Verify(string secret, string? timestamp, string? eventId, string rawBody,
        string? signature, DateTimeOffset now)
    {
        if (!long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var ts)
            || !Guid.TryParseExact(eventId, "D", out var id) || id == Guid.Empty
            || signature is null || signature.Length != 64
            || ts < now.ToUnixTimeSeconds() - MaximumAgeSeconds
            || ts > now.ToUnixTimeSeconds() + MaximumAgeSeconds
            || string.IsNullOrWhiteSpace(secret) || secret.Length < 32) return false;
        try
        {
            var received = Convert.FromHexString(signature);
            var expected = Convert.FromHexString(Sign(secret, ts, id, rawBody));
            return CryptographicOperations.FixedTimeEquals(received, expected);
        }
        catch (FormatException) { return false; }
    }
}
