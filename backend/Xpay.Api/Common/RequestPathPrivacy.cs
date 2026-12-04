namespace Xpay.Api.Common;

public static class RequestPathPrivacy
{
    // A public checkout token is a read capability, not an identifier to log.
    public static string ForLogging(PathString path) =>
        path.StartsWithSegments("/api/pasarela/publico", StringComparison.OrdinalIgnoreCase)
            ? "/api/pasarela/publico/[REDACTED]"
            : path.Value ?? string.Empty;
}
