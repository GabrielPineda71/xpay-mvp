using Xpay.Api.Common;

namespace Xpay.Api.Services;

// Notification delivery is independent of QR issuance and settlement. Production
// requires explicit GUID selection or the opted-in, verified administrator policy.
public static class PasarelaNotificacionDeliveryPolicy
{
    public const string AllowedIntegrations = "XPAY_PASARELA_NOTIFICACIONES_INTEGRACIONES_HABILITADAS";

    internal static Guid[]? AllowedIds(IConfiguration configuration, IAmbienteXpay environment)
    {
        var raw = configuration[AllowedIntegrations];
        if (raw is null && environment.PermiteMecanismosNoProductivos) return null;
        if (string.IsNullOrWhiteSpace(raw)) return [];
        if (!ExplicitSelectionIsValid(configuration)) return [];
        return raw.Split(',').Select(part => Guid.ParseExact(part.Trim(), "D")).ToArray();
    }

    internal static bool ExplicitSelectionIsValid(IConfiguration configuration)
    {
        var raw=configuration[AllowedIntegrations];
        // Empty means no manually selected destination, never an unrestricted
        // production list. Only the separate approved-admin policy can add one.
        if(string.IsNullOrWhiteSpace(raw))return true;
        var parts=raw.Split(',');if(parts.Length>20)return false;
        var ids=new HashSet<Guid>();
        return parts.All(part=>Guid.TryParseExact(part.Trim(),"D",out var id)&&id!=Guid.Empty&&ids.Add(id));
    }
}
