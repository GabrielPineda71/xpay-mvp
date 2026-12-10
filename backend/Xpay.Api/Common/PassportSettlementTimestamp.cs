using System.Globalization;

namespace Xpay.Api.Common;

// A bank settlement timestamp must name its timezone. An unzoned value must
// not acquire the server's local timezone and silently select another tariff.
public static class PassportSettlementTimestamp
{
    public static bool TryParse(string? raw, out DateTime utc)
    {
        utc = default;
        if (string.IsNullOrEmpty(raw) || raw.Length > 64 || raw != raw.Trim()
            || raw.IndexOf('T') < 0) return false;
        var offset = raw.Length >= 6 && raw[^6] is '+' or '-' && raw[^3] == ':'
            && char.IsAsciiDigit(raw[^5]) && char.IsAsciiDigit(raw[^4])
            && char.IsAsciiDigit(raw[^2]) && char.IsAsciiDigit(raw[^1]);
        if (!raw.EndsWith("Z", StringComparison.OrdinalIgnoreCase) && !offset) return false;
        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) return false;
        utc = parsed.UtcDateTime; return true;
    }
}
