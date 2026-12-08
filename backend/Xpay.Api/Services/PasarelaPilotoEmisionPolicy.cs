using System.Globalization;
using Xpay.Api.DTOs;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

// Independent restriction switch: disabling the store never reopens general POS/API issuance.
// This policy is used only for new issuance and integration administration, never settlement/reads.
public static class PasarelaPilotoEmisionPolicy
{
    public const string Mode = "XPAY_PASARELA_PRIVATE_PILOT_ONLY";
    public const string Prefix = "XPAY_PROD_PILOT_STORE_";
    public const string Store = "https://api.xpaycol.com/piloto-tienda";
    public static bool EsPrivado(IConfiguration config)
    {
        var value = config[Mode];
        if (string.IsNullOrEmpty(value) || value == "false") return false;
        if (value == "true") return true;
        throw new PasarelaNoDisponibleException();
    }
    public static void ExigirActor(IConfiguration config, ComercioScope scope)
    {
        if (!EsPrivado(config)) return;
        if (config["ASPNETCORE_ENVIRONMENT"] != "Production"
            || config["DOTNET_ENVIRONMENT"] is string env && env != "Production") throw new PasarelaNoDisponibleException();
        if (!long.TryParse(config[Prefix + "OPERATOR_ID"], NumberStyles.None, CultureInfo.InvariantCulture, out var uid) || uid <= 0
            || !long.TryParse(config[Prefix + "MERCHANT_ID"], NumberStyles.None, CultureInfo.InvariantCulture, out var merchant) || merchant <= 0
            || scope.IdUsuario != uid || scope.IdComercioExistente != merchant || scope.RolComercio != "ADMIN_COMERCIO")
            throw new UnauthorizedAccessException("La emisión está restringida al operador autorizado.");
    }
    public static int ExigirSolicitud(IConfiguration config, ComercioScope scope,
        CrearCobroPasarelaRequest request, PasarelaIntegracion? integration, DateTimeOffset now)
    {
        if (!EsPrivado(config)) return 0;
        ExigirActor(config, scope);
        if (config[Prefix + "ENABLED"] != "true" || config[Prefix + "CREATION_ENABLED"] != "true"
            || !Guid.TryParseExact(config[Prefix + "RUN_ID"], "D", out var run) || run == Guid.Empty
            || !Guid.TryParseExact(config[Prefix + "INTEGRATION_ID"], "D", out var integrationId) || integrationId == Guid.Empty
            || !decimal.TryParse(config[Prefix + "AMOUNT"], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
            || amount <= 0 || amount > 5000 || decimal.Round(amount, 2) != amount
            || !int.TryParse(config[Prefix + "MAX_ORDERS"], NumberStyles.None, CultureInfo.InvariantCulture, out var maximum) || maximum is < 1 or > 3)
            throw new PasarelaNoDisponibleException();
        var deadline = config[Prefix + "CREATION_UNTIL_UTC"];
        if (deadline is null || !(deadline.EndsWith('Z') || deadline.EndsWith("+00:00", StringComparison.Ordinal))
            || !DateTimeOffset.TryParse(deadline, CultureInfo.InvariantCulture, DateTimeStyles.None, out var until) || until <= now)
            throw new PasarelaNoDisponibleException();
        if (integration is null || integration.IdPublico != integrationId || integration.IdComercio != scope.IdComercioExistente
            || integration.IdActorUsuario != scope.IdUsuario || integration.Estado != "ACTIVE" || integration.TiendaOrigen != Store
            || integration.CallbackPath != "/piloto-tienda/api/xpay/eventos" || request.Moneda != "COP" || request.Monto != amount)
            throw new UnauthorizedAccessException("El cobro no pertenece a la prueba autorizada.");
        if (!Uri.TryCreate(request.RetornoUrl, UriKind.Absolute, out var url) || url.Scheme != "https" || url.IdnHost != "api.xpaycol.com"
            || url.Port != 443 || url.UserInfo != "" || url.Query != "" || url.Fragment != ""
            || !url.AbsolutePath.StartsWith("/piloto-tienda/pedido/", StringComparison.Ordinal)
            || !Guid.TryParseExact(url.AbsolutePath["/piloto-tienda/pedido/".Length..], "D", out var order) || order == Guid.Empty
            || request.ReferenciaPedido != "PILOT-" + order.ToString("N"))
            throw new UnauthorizedAccessException("La devolución no pertenece al pedido autorizado.");
        return maximum;
    }
    public static void ExigirQrFijoPermitido(IConfiguration config)
    {
        if (EsPrivado(config)) throw new UnauthorizedAccessException("El QR fijo no está habilitado para esta prueba.");
    }
}
