using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

// An account binding is supplied by server configuration and the operating
// account catalog. No browser account ID, Wallet or snapshot can replace it.
public sealed class TesoreriaCuentaService(XpayDbContext db, IConfiguration config)
{
    public async Task<CuentaOperativa> ExigirAsync(CancellationToken ct = default)
    {
        var account = config[PassportOptions.EnvOperationalAccountId];
        var customer = config[PassportOptions.EnvOperationalCustomerId];
        var url = config[PassportOptions.EnvBaseUrl];
        if (!ConfiguracionValida(account, customer, url))
            throw new InvalidOperationException("La cuenta operativa de Tesorería requiere revisión.");
        var fingerprint = Fingerprint.Compute(account);
        var ambiente = PassportEnvironmentClassifier.Clasificar(url);
        var cuentas = await (from c in db.CuentasOperativas.AsNoTracking()
                             join l in db.LedgerCuentas.AsNoTracking() on c.IdCuentaLedger equals l.IdCuenta
                             where c.Proveedor == "PASSPORT" && c.Institucion == "COOPCENTRAL"
                                 && c.Moneda == "COP" && c.Ambiente == ambiente && c.Estado == "ACTIVA"
                                 && c.AccountIdFingerprint == fingerprint
                                 && c.ConfigKeyReference == PassportOptions.EnvOperationalAccountId
                                 && l.Codigo == "110103" && l.Estado == "ACTIVA"
                             select new { Cuenta = c, l.IdUnidadNegocio }).Take(2).ToListAsync(ct);
        if (cuentas.Count != 1 || !await db.Database.SqlQueryRaw<long>(
            "SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE codigo={0} AND estado='ACTIVA' AND id_unidad_negocio={1}",
            "XPAY_COL", cuentas[0].IdUnidadNegocio).AnyAsync(ct))
            throw new InvalidOperationException("La cuenta operativa de Tesorería requiere revisión.");
        return cuentas[0].Cuenta;
    }

    internal static bool ConfiguracionValida(string? account, string? customer, string? url)
        => Guid.TryParse(account, out var accountId) && accountId != Guid.Empty
            && Guid.TryParse(customer, out var customerId) && customerId != Guid.Empty
            && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo)
            && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment)
            && uri.AbsolutePath == "/"
            && uri.Host is "api.paas.co.passportfintech.com" or "api.paas.sandbox.co.passportfintech.com";
}
