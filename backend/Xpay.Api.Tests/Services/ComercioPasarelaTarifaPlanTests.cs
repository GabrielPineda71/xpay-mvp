using Xpay.Api.DTOs;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class ComercioPasarelaTarifaPlanTests
{
    public static IEnumerable<object[]> Casos()
    {
        yield return new object[] { "FIJO", 100m, 0m, "ADICIONAL", 19m, 100m, 19m, 9881m };
        yield return new object[] { "PORCENTAJE", 0m, 2.5m, "ADICIONAL", 19m, 250m, 47.5m, 9702.5m };
        yield return new object[] { "MIXTO", 100m, 2.5m, "ADICIONAL", 19m, 350m, 66.5m, 9583.5m };
        yield return new object[] { "FIJO", 119m, 0m, "INCLUIDO", 19m, 100m, 19m, 9881m };
        yield return new object[] { "MIXTO", 100m, 2.5m, "SIN_IVA", 0m, 350m, 0m, 9650m };
        yield return new object[] { "FIJO", 0m, 0m, "SIN_IVA", 0m, 0m, 0m, 10000m };
    }

    [Theory]
    [MemberData(nameof(Casos))]
    public void Banco_y_pedido_conservan_bruto_y_creditos_separan_neto_comision_e_IVA(
        string tipo, decimal fijo, decimal porcentaje, string iva, decimal tasa,
        decimal comisionEsperada, decimal ivaEsperado, decimal netoEsperado)
    {
        var snapshot = ComercioTarifaService.CrearAplicacion(new(7, "COMERCIO",
            new(tipo, fijo, porcentaje, iva, tasa)), 10000, idCobro: 123);
        var plan = ComercioPasarelaAplicacionService.PlanContable(snapshot);
        Assert.Equal(10000m, Assert.Single(plan, x => x.Naturaleza == "D").Valor);
        Assert.Equal("110103", Assert.Single(plan, x => x.Naturaleza == "D").Codigo);
        Assert.Equal(netoEsperado, Assert.Single(plan, x => x.Codigo == "210202").Valor);
        Assert.Equal(comisionEsperada, plan.Where(x => x.Codigo == "410201").Sum(x => x.Valor));
        Assert.Equal(ivaEsperado, plan.Where(x => x.Codigo == "240802").Sum(x => x.Valor));
        Assert.Equal(10000m, plan.Where(x => x.Naturaleza == "C").Sum(x => x.Valor));
        Assert.All(plan, x => Assert.True(x.Valor > 0));
        Assert.Equal(10000m, snapshot.MontoBruto);
        Assert.Equal(comisionEsperada + ivaEsperado, snapshot.TotalDescuento);
    }

    [Theory]
    [InlineData("comision")]
    [InlineData("iva")]
    [InlineData("neto")]
    [InlineData("total")]
    [InlineData("bruto")]
    [InlineData("version")]
    [InlineData("origen")]
    public void Snapshot_inconsistente_no_puede_convertirse_en_asiento(string campo)
    {
        var snapshot = ComercioTarifaService.CrearAplicacion(new(7, "GENERAL",
            new("MIXTO", 100, 2, "ADICIONAL", 19)), 10000, idCobro: 123);
        switch (campo)
        {
            case "comision": snapshot.Comision += 0.01m; break;
            case "iva": snapshot.ValorIva += 0.01m; break;
            case "neto": snapshot.Neto += 0.01m; break;
            case "total": snapshot.TotalDescuento += 0.01m; break;
            case "bruto": snapshot.MontoBruto += 0.01m; break;
            case "version": snapshot.IdVersion = null; break;
            case "origen": snapshot.Origen = "DESCONOCIDO"; break;
        }
        Assert.False(ComercioPasarelaAplicacionService.TarifaConsistente(snapshot, 10000));
        Assert.Throws<ArgumentException>(() => ComercioPasarelaAplicacionService.PlanContable(snapshot));
    }

    [Fact]
    public void Legado_exige_comision_cero_y_no_inventa_una_version()
    {
        var snapshot = ComercioTarifaService.CrearAplicacion(new(null, "LEGADO",
            new("FIJO", 0, 0, "SIN_IVA", 0)), 5000, idCobro: 123);
        Assert.True(ComercioPasarelaAplicacionService.TarifaConsistente(snapshot, 5000));
        Assert.Equal(2, ComercioPasarelaAplicacionService.PlanContable(snapshot).Count);
        snapshot.IdVersion = 8;
        Assert.False(ComercioPasarelaAplicacionService.TarifaConsistente(snapshot, 5000));
        snapshot.IdVersion = null; snapshot.ValorFijo = 100; snapshot.Comision = 100;
        snapshot.TotalDescuento = 100; snapshot.Neto = 4900;
        Assert.False(ComercioPasarelaAplicacionService.TarifaConsistente(snapshot, 5000));
    }
}
