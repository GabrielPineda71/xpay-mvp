using Microsoft.Extensions.Configuration;
using Xpay.Api.Common;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class TesoreriaAsignacionHabilitacionTests
{
    private static IConfiguration Config(string? prep = "true", string? coverage = "true",
        string? money = "true", string? payments = "false") => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["XPAY_TESORERIA_PREPARACION_HABILITADA"] = prep,
            [TesoreriaCoberturaService.ClaveCobertura] = coverage,
            [ControlOperacionesFinancieras.ClaveInterruptor] = money,
            [TesoreriaCoberturaService.ClavePagos] = payments,
        }).Build();

    [Theory]
    [InlineData(null)] [InlineData("false")] [InlineData("true")]
    public void Asignacion_tiene_habilitacion_independiente_de_envios(string? payments) =>
        Assert.True(TesoreriaCoberturaService.AsignacionDisponible(Config(payments: payments)));

    [Theory]
    [InlineData(null, "true", "true")] [InlineData("false", "true", "true")]
    [InlineData("true", null, "true")] [InlineData("true", "false", "true")]
    [InlineData("true", "true", null)] [InlineData("true", "true", "false")]
    [InlineData("TRUE", "true", "true")] [InlineData("true", " true", "true")]
    public async Task Asignacion_sin_preparacion_cobertura_o_interruptor_no_consulta_banco_ni_ejecuta_accion(
        string? prep, string? coverage, string? money)
    {
        var config = Config(prep, coverage, money); var called = false;
        Assert.False(TesoreriaCoberturaService.AsignacionDisponible(config));
        var service = new TesoreriaCoberturaService(null!, config, null!, null!, null!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.EjecutarAsignacionCoherenteAsync(1, 1,
            _ => { called = true; return Task.FromResult(1); }));
        Assert.False(called);
    }

    [Theory]
    [InlineData(null)] [InlineData("false")] [InlineData("TRUE")]
    public async Task Carril_de_pago_sigue_cerrado_sin_flag_exacto_aunque_asignacion_este_habilitada(string? payments)
    {
        var config = Config(payments: payments); var called = false;
        Assert.True(TesoreriaCoberturaService.AsignacionDisponible(config));
        var service = new TesoreriaCoberturaService(null!, config, null!, null!, null!);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.EjecutarCoherenteAsync(1, 1,
            _ => { called = true; return Task.FromResult(1); }));
        Assert.False(called);
    }
}
