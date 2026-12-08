namespace Xpay.Api.Common;

public static class RequestPathPrivacy
{
    // A public checkout token is a read capability, not an identifier to log.
    public static string ForLogging(PathString path) =>
        path.StartsWithSegments("/api/pasarela/publico", StringComparison.OrdinalIgnoreCase)
            ? "/api/pasarela/publico/[REDACTED]"
            : path.StartsWithSegments("/qa-demo-tienda/pedido",StringComparison.OrdinalIgnoreCase)
                ? "/qa-demo-tienda/pedido/[REDACTED]"
            : path.StartsWithSegments("/qa-demo-tienda/api/pedidos",StringComparison.OrdinalIgnoreCase)
                ? "/qa-demo-tienda/api/pedidos/[REDACTED]"
            : path.StartsWithSegments("/qa-demo-tienda/api/intentos",StringComparison.OrdinalIgnoreCase)
                ? "/qa-demo-tienda/api/intentos/[REDACTED]"
            : path.StartsWithSegments("/piloto-tienda/pedido",StringComparison.OrdinalIgnoreCase)
                ? "/piloto-tienda/pedido/[REDACTED]"
            : path.StartsWithSegments("/piloto-tienda/api/pedidos",StringComparison.OrdinalIgnoreCase)
                ? "/piloto-tienda/api/pedidos/[REDACTED]"
            : path.StartsWithSegments("/piloto-tienda/api/intentos",StringComparison.OrdinalIgnoreCase)
                ? "/piloto-tienda/api/intentos/[REDACTED]"
            : path.Value ?? string.Empty;
}
