using Xpay.Api.Common;
using Xunit;

namespace Xpay.Api.Tests.Common;

public sealed class CorteNominaTests
{
    [Theory]
    [InlineData("2026-11-14", "2026-11-15", "2026-10-30", "2026-11-14", false)]
    [InlineData("2026-11-15", "2026-11-30", "2026-11-15", "2026-11-29", true)]
    [InlineData("2026-11-29", "2026-11-30", "2026-11-15", "2026-11-29", false)]
    [InlineData("2026-11-30", "2026-12-15", "2026-11-30", "2026-12-14", true)]
    [InlineData("2026-12-31", "2027-01-15", "2026-12-30", "2027-01-14", false)]
    [InlineData("2027-02-15", "2027-02-28", "2027-02-15", "2027-02-27", true)]
    [InlineData("2027-02-28", "2027-03-15", "2027-02-28", "2027-03-14", true)]
    [InlineData("2028-02-28", "2028-02-29", "2028-02-15", "2028-02-28", false)]
    [InlineData("2028-02-29", "2028-03-15", "2028-02-29", "2028-03-14", true)]
    public void Quincenal_elige_vencimiento_estrictamente_posterior(string fecha, string pago, string inicio, string fin, bool esPago)
    {
        var r = CorteNomina.Resolver(DateOnly.Parse(fecha), [15, 30]);
        Assert.Equal(DateOnly.Parse(pago), r.FechaPago);
        Assert.Equal(DateOnly.Parse(inicio), r.InicioPeriodo);
        Assert.Equal(DateOnly.Parse(fin), r.FinPeriodo);
        Assert.Equal(esPago, r.EsDiaPago);
        Assert.True(r.FechaPago > DateOnly.Parse(fecha));
    }

    [Theory]
    [InlineData("2026-04-29", "2026-04-30")]
    [InlineData("2026-04-30", "2026-05-31")]
    [InlineData("2027-02-27", "2027-02-28")]
    [InlineData("2028-02-28", "2028-02-29")]
    public void Mensual31_ajusta_mes_corto_sin_perder_identidad_de_configuracion(string fecha, string pago)
    {
        var r = CorteNomina.Resolver(DateOnly.Parse(fecha), [31]);
        Assert.Equal(DateOnly.Parse(pago), r.FechaPago); Assert.Equal(0, r.IndiceCorte);
    }

    [Theory]
    [InlineData("2026-02-01", 28, 30)]
    [InlineData("2026-04-01", 30, 31)]
    [InlineData("2026-12-01", 15, 15)]
    public void Configuracion_ambigua_falla_cerrada(string hoy, int a, int b) =>
        Assert.Throws<InvalidOperationException>(() => CorteNomina.Resolver(DateOnly.Parse(hoy), [a, b]));

    [Theory]
    [InlineData("2026-11-15T00:01:00Z", "2026-11-14", "2026-11-15")]
    [InlineData("2026-11-15T04:59:59Z", "2026-11-14", "2026-11-15")]
    [InlineData("2026-11-15T05:00:00Z", "2026-11-15", "2026-11-30")]
    public void Fecha_colombia_cambia_a_medianoche_local(string utc, string dia, string corte)
    {
        var fecha = DateOnly.FromDateTime(ColombiaTime.DesdeUtc(DateTime.Parse(utc).ToUniversalTime()));
        Assert.Equal(DateOnly.Parse(dia), fecha);
        Assert.Equal(DateOnly.Parse(corte), CorteNomina.Resolver(fecha, [15, 30]).FechaPago);
    }
}
