using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xpay.Api.Common;
using Xpay.Api.DTOs;
using Xunit;

namespace Xpay.Api.Tests.Common;

public sealed class AutorizacionDescuentoNominaTests
{
    [Fact]
    public void El_consentimiento_no_se_presupone_al_omitir_el_campo()
    {
        var req = JsonSerializer.Deserialize<SolicitarAnticipoRequest>("{\"valorSolicitado\":100000}", new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.False(req.AutorizaDescuentoNomina);
        Assert.Null(req.VersionAutorizacionDescuento);
        Assert.Throws<InvalidOperationException>(() => AutorizacionDescuentoNomina.Exigir(req));
    }

    [Theory]
    [InlineData(false, AutorizacionDescuentoNomina.Version)]
    [InlineData(true, null)]
    [InlineData(true, "")]
    [InlineData(true, "ANTICIPO_DESCUENTO_NOMINA_ANTERIOR")]
    [InlineData(true, "anticipo_descuento_nomina_20261210_v1")]
    [InlineData(true, " ANTICIPO_DESCUENTO_NOMINA_20261210_V1 ")]
    public void Solo_acepta_una_decision_explicita_sobre_la_version_exacta(bool autoriza, string? version)
    {
        var req = new SolicitarAnticipoRequest { AutorizaDescuentoNomina = autoriza, VersionAutorizacionDescuento = version };
        Assert.Throws<InvalidOperationException>(() => AutorizacionDescuentoNomina.Exigir(req));
    }

    [Fact]
    public void La_version_vigente_con_aceptacion_explicita_es_valida_y_no_modifica_el_monto()
    {
        var req = new SolicitarAnticipoRequest { ValorSolicitado = 123000m, AutorizaDescuentoNomina = true,
            VersionAutorizacionDescuento = AutorizacionDescuentoNomina.Version };
        AutorizacionDescuentoNomina.Exigir(req);
        Assert.Equal(123000m, req.ValorSolicitado);
        Assert.True(req.AutorizaDescuentoNomina);
    }

    [Fact]
    public void El_cupo_expone_el_mismo_texto_version_y_huella_auditable_del_servidor()
    {
        var cupo = new MiCupoResponse();
        Assert.Equal(AutorizacionDescuentoNomina.Version, cupo.VersionAutorizacionDescuento);
        Assert.Equal(AutorizacionDescuentoNomina.Texto, cupo.TextoAutorizacionDescuento);
        Assert.Contains("irrevocable", cupo.TextoAutorizacionDescuento);
        Assert.Contains("próximo pago de mi nómina", cupo.TextoAutorizacionDescuento);
        Assert.Contains("liquidación", cupo.TextoAutorizacionDescuento);
        Assert.Contains("límites legales aplicables", cupo.TextoAutorizacionDescuento);
        var expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cupo.TextoAutorizacionDescuento))).ToLowerInvariant();
        Assert.Equal(expected, AutorizacionDescuentoNomina.Sha256);
        Assert.Matches("^[0-9a-f]{64}$", AutorizacionDescuentoNomina.Sha256);
    }
}
