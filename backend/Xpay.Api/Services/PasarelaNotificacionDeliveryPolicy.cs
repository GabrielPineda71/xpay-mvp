using Xpay.Api.Common;

namespace Xpay.Api.Services;

// Notification delivery is independent of QR issuance and settlement. In production,
// turning the worker on never releases notifications for unselected integrations.
public static class PasarelaNotificacionDeliveryPolicy
{
    public const string AllowedIntegrations = "XPAY_PASARELA_NOTIFICACIONES_INTEGRACIONES_HABILITADAS";

    internal static Guid[]? AllowedIds(IConfiguration configuration, IAmbienteXpay environment)
    {
        var raw = configuration[AllowedIntegrations];
        if (raw is null && environment.PermiteMecanismosNoProductivos) return null;
        if (string.IsNullOrWhiteSpace(raw)) return [];
        var parts = raw.Split(',');
        if (parts.Length > 20) return [];
        var ids = new HashSet<Guid>();
        foreach (var part in parts)
        {
            if (!Guid.TryParseExact(part.Trim(), "D", out var id) || id == Guid.Empty || !ids.Add(id)) return [];
        }
        return ids.ToArray();
    }
}
