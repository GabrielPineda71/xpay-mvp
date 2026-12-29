using Microsoft.Extensions.Configuration;
using Xpay.Api.Common;
using Xpay.Api.Exceptions;
using Xunit;

namespace Xpay.Api.Tests.Common;

public sealed class TesoreriaTopeDiarioTests
{
    private static readonly DateTime Ahora = new(2026, 12, 29, 15, 0, 0, DateTimeKind.Utc);

    private static ConfigurationRoot Config(string? treasury = null) => (ConfigurationRoot)new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            [ControlOperacionesFinancieras.ClaveInterruptor] = "true",
            [ControlOperacionesFinancieras.ClaveUvbValor] = "12110",
            [ControlOperacionesFinancieras.ClaveUvbAnio] = "2026",
            [ControlOperacionesFinancieras.ClaveTopeDiario] = "2000000",
            [ControlOperacionesFinancieras.ClaveTopeDiarioTesoreria] = treasury,
        }).Build();

    [Fact]
    public void Tope_empresa_permite_factura_sin_ampliar_retiros_de_usuarios()
    {
        using var config = Config("5000000");
        var control = new ControlOperacionesFinancieras(config, AmbienteXpayTests.Ambiente("Production"));
        control.ExigirPagoTesoreria(4_100_000m, 0m, Ahora);
        var denied = Assert.Throws<OperacionFinancieraBloqueadaException>(() => control.ExigirRetiro(4_100_000m, 0m, Ahora));
        Assert.Equal(MotivoBloqueoFinanciero.LimiteDiarioXpay, denied.Motivo);
        Assert.Equal("2000000", config[ControlOperacionesFinancieras.ClaveTopeDiario]);
    }

    [Fact]
    public void Clave_ausente_conserva_tope_global_y_no_es_un_limite_ilimitado()
    {
        using var config = Config();
        var control = new ControlOperacionesFinancieras(config, AmbienteXpayTests.Ambiente("Production"));
        control.ExigirPagoTesoreria(2_000_000m, 0m, Ahora);
        Assert.Equal(MotivoBloqueoFinanciero.LimiteDiarioXpay,
            Assert.Throws<OperacionFinancieraBloqueadaException>(() => control.ExigirPagoTesoreria(2_000_001m, 0m, Ahora)).Motivo);
        config[ControlOperacionesFinancieras.ClaveTopeDiario] = null;
        Assert.Equal(MotivoBloqueoFinanciero.ConfiguracionInvalida,
            Assert.Throws<OperacionFinancieraBloqueadaException>(() => control.ExigirPagoTesoreria(1m, 0m, Ahora)).Motivo);
    }

    [Theory]
    [InlineData("")] [InlineData(" ")] [InlineData("0")] [InlineData("-1")]
    [InlineData("5000000.00")] [InlineData("5.000.000")] [InlineData("five")]
    [InlineData("9223372036854775808")]
    public void Clave_presente_invalida_bloquea_en_produccion_y_QA_sin_usar_fallback(string value)
    {
        using var config = Config(value);
        foreach (var env in new[] { "Production", "QA" })
        {
            var control = new ControlOperacionesFinancieras(config, AmbienteXpayTests.Ambiente(env));
            Assert.Equal(MotivoBloqueoFinanciero.ConfiguracionInvalida,
                Assert.Throws<OperacionFinancieraBloqueadaException>(() => control.ExigirPagoTesoreria(1m, 0m, Ahora)).Motivo);
        }
    }

    [Fact]
    public void Acumulado_diario_y_cambios_de_configuracion_se_aplican_en_cada_llamada()
    {
        using var config = Config("5000000");
        var control = new ControlOperacionesFinancieras(config, AmbienteXpayTests.Ambiente("Production"));
        control.ExigirPagoTesoreria(4_100_000m, 900_000m, Ahora);
        Assert.Equal(MotivoBloqueoFinanciero.LimiteDiarioXpay,
            Assert.Throws<OperacionFinancieraBloqueadaException>(() => control.ExigirPagoTesoreria(4_100_000m, 900_001m, Ahora)).Motivo);
        config[ControlOperacionesFinancieras.ClaveTopeDiarioTesoreria] = "4000000";
        Assert.Equal(MotivoBloqueoFinanciero.LimiteDiarioXpay,
            Assert.Throws<OperacionFinancieraBloqueadaException>(() => control.ExigirPagoTesoreria(4_100_000m, 0m, Ahora)).Motivo);
    }

    [Fact]
    public void Tope_empresa_no_elimina_1000_UVB_anio_vigente_o_interruptor()
    {
        using var config = Config("50000000");
        var control = new ControlOperacionesFinancieras(config, AmbienteXpayTests.Ambiente("Production"));
        control.ExigirPagoTesoreria(12_110_000m, 0m, Ahora);
        Assert.Equal(MotivoBloqueoFinanciero.TopeOperacionUvb,
            Assert.Throws<OperacionFinancieraBloqueadaException>(() => control.ExigirPagoTesoreria(12_110_001m, 0m, Ahora)).Motivo);
        config[ControlOperacionesFinancieras.ClaveUvbAnio] = "2025";
        Assert.Equal(MotivoBloqueoFinanciero.ConfiguracionInvalida,
            Assert.Throws<OperacionFinancieraBloqueadaException>(() => control.ExigirPagoTesoreria(1m, 0m, Ahora)).Motivo);
        config[ControlOperacionesFinancieras.ClaveInterruptor] = "false";
        config[ControlOperacionesFinancieras.ClaveTopeDiarioTesoreria] = "-1";
        Assert.Equal(MotivoBloqueoFinanciero.Pausa,
            Assert.Throws<OperacionFinancieraBloqueadaException>(() => control.ExigirPagoTesoreria(1m, 0m, Ahora)).Motivo);
    }
}
