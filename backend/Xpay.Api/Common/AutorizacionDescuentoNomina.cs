using System.Security.Cryptography;
using System.Text;
using Xpay.Api.DTOs;

namespace Xpay.Api.Common;

public static class AutorizacionDescuentoNomina
{
    public const string Version = "ANTICIPO_DESCUENTO_NOMINA_20261210_V1";
    public const string Texto = "Autorizo de forma expresa e irrevocable el descuento del valor total de este anticipo del próximo pago de mi nómina o de mi liquidación si termina mi contrato antes del descuento, dentro de los límites legales aplicables.";
    public static string Sha256 { get; } = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Texto))).ToLowerInvariant();

    public static void Exigir(SolicitarAnticipoRequest solicitud)
    {
        if (!solicitud.AutorizaDescuentoNomina)
            throw new InvalidOperationException("Debes autorizar el descuento de este anticipo de tu próximo pago de nómina o liquidación.");
        if (!string.Equals(solicitud.VersionAutorizacionDescuento, Version, StringComparison.Ordinal))
            throw new InvalidOperationException("La autorización de descuento cambió. Actualiza tu cupo y revisa el texto antes de continuar.");
    }
}
