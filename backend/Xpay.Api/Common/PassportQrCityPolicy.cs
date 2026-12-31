using Xpay.Api.Integrations.Passport;

namespace Xpay.Api.Common;

/// <summary>
/// Reads public merchant metadata to retire QR images issued with the former
/// city value. It never rewrites QR data or inspects/verifies its signature.
/// Passport must issue the replacement using the corrected merchant profile.
/// This narrow compatibility policy is not a general QR-format validator.
/// </summary>
public static class PassportQrCityPolicy
{
    public static bool RequiereRenovacion(string? qrCodeData) =>
        TryObtenerCiudad(qrCodeData, out var city)
        && (string.Equals(city?.Trim(), "PEREIRA (RS)", StringComparison.OrdinalIgnoreCase)
            || string.Equals(city?.Trim(), "PEREIRA (RIS)", StringComparison.OrdinalIgnoreCase));

    public static void ExigirCiudadActualizada(string? qrCodeData)
    {
        if (RequiereRenovacion(qrCodeData))
            throw new PassportProtocolException(
                "Passport devolvió un QR con la ciudad anterior. Solicita la revisión de la ficha del comercio antes de emitirlo nuevamente.");
    }

    // Only top-level tag 60 is interpreted. All other values are skipped by
    // their declared length, so a city-like substring in another tag cannot
    // cause renewal. No field, checksum or opaque issuer data is modified.
    public static bool TryObtenerCiudad(string? qrCodeData, out string? city)
    {
        city = null;
        if (string.IsNullOrEmpty(qrCodeData) || qrCodeData.Length > 8192) return false;
        var position = 0;
        string? found = null;
        while (position < qrCodeData.Length)
        {
            if (qrCodeData.Length - position < 4) return false;
            var tag1 = qrCodeData[position];
            var tag2 = qrCodeData[position + 1];
            var length1 = qrCodeData[position + 2];
            var length2 = qrCodeData[position + 3];
            if (!Digit(tag1) || !Digit(tag2) || !Digit(length1) || !Digit(length2)) return false;
            var length = (length1 - '0') * 10 + length2 - '0';
            position += 4;
            if (length > qrCodeData.Length - position) return false;
            if (tag1 == '6' && tag2 == '0')
            {
                if (found is not null) return false;
                found = qrCodeData.Substring(position, length);
            }
            position += length;
        }
        city = found;
        return city is not null;
    }

    private static bool Digit(char value) => value is >= '0' and <= '9';
}
