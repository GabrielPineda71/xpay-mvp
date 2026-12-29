using Xpay.Api.DTOs;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class TesoreriaDisponibilidadPoliticaTests
{
    private static readonly DateTimeOffset Ahora = new(2026, 11, 11, 12, 0, 0, TimeSpan.Zero);
    private static TesoreriaFondosSnapshot Verificado() => new()
    {
        Version = 7, Moneda = "COP", ConciliacionVerificada = true, ConciliadaEnUtc = Ahora.AddMinutes(-1),
        CoberturaCompletaVerificada = true, FondosPropiosAutorizadosVerificados = true,
        SaldoBancarioConciliado = 1_000m, FondosPropiosAutorizados = 200m, ObligacionesProtegidas = 700m,
        ReservasGastosBrutas = 40m, RetencionesProtegidas = 10m
    };

    [Fact]
    public void Residual_bancario_no_se_convierte_en_fondos_propios()
    {
        var resultado = TesoreriaDisponibilidadPolitica.Evaluar(Verificado(), Ahora);
        Assert.True(resultado.Evaluada);
        Assert.Equal(150m, resultado.FondosDisponibles);
        Assert.Null(resultado.MotivoBloqueo);
    }

    [Fact]
    public void Liquidez_bancaria_limita_autorizacion_aunque_presupuesto_propio_sea_mayor()
    {
        var snapshot = Verificado() with { FondosPropiosAutorizados = 800m };
        Assert.Equal(250m, TesoreriaDisponibilidadPolitica.Evaluar(snapshot, Ahora).FondosDisponibles);
    }

    [Theory]
    [InlineData("conciliacion", "CONCILIACION_NO_VERIFICADA")]
    [InlineData("cobertura", "COBERTURA_NO_VERIFICADA")]
    [InlineData("autorizacion", "FONDOS_PROPIOS_NO_AUTORIZADOS")]
    [InlineData("moneda", "MONEDA_NO_ADMITIDA")]
    [InlineData("version", "VERSION_INVALIDA")]
    [InlineData("fecha", "CONCILIACION_NO_VIGENTE")]
    public void Evidencia_incompleta_no_entrega_disponible(string campo, string codigo)
    {
        var snapshot = campo switch
        {
            "conciliacion" => Verificado() with { ConciliacionVerificada = false },
            "cobertura" => Verificado() with { CoberturaCompletaVerificada = false },
            "autorizacion" => Verificado() with { FondosPropiosAutorizadosVerificados = false },
            "moneda" => Verificado() with { Moneda = "USD" },
            "version" => Verificado() with { Version = -1 },
            _ => Verificado() with { ConciliadaEnUtc = null }
        };
        var resultado = TesoreriaDisponibilidadPolitica.Evaluar(snapshot, Ahora);
        Assert.False(resultado.Evaluada);
        Assert.Null(resultado.FondosDisponibles);
        Assert.Equal(codigo, resultado.MotivoBloqueo);
    }

    [Theory]
    [InlineData(-301)]
    [InlineData(1)]
    public void Conciliacion_vencida_o_futura_no_habilita_reserva(int segundos)
    {
        var snapshot = Verificado() with { ConciliadaEnUtc = Ahora.AddSeconds(segundos) };
        Assert.Equal("CONCILIACION_NO_VIGENTE", TesoreriaDisponibilidadPolitica.Evaluar(snapshot, Ahora).MotivoBloqueo);
        Assert.Throws<InvalidOperationException>(() => TesoreriaDisponibilidadPolitica.PrepararReserva(snapshot, 7, 1m, Ahora));
    }

    [Fact]
    public void Conciliacion_en_limite_de_vigencia_es_aceptada()
    {
        Assert.True(TesoreriaDisponibilidadPolitica.Evaluar(Verificado() with { ConciliadaEnUtc = Ahora.AddMinutes(-5) }, Ahora).Evaluada);
    }

    [Theory]
    [InlineData("banco")]
    [InlineData("propios")]
    [InlineData("obligaciones")]
    [InlineData("reservas")]
    [InlineData("retenciones")]
    public void Cada_importe_desconocido_bloquea_en_lugar_de_tratarse_como_cero(string campo)
    {
        var snapshot = campo switch
        {
            "banco" => Verificado() with { SaldoBancarioConciliado = null },
            "propios" => Verificado() with { FondosPropiosAutorizados = null },
            "obligaciones" => Verificado() with { ObligacionesProtegidas = null },
            "reservas" => Verificado() with { ReservasGastosBrutas = null },
            _ => Verificado() with { RetencionesProtegidas = null }
        };
        var resultado = TesoreriaDisponibilidadPolitica.Evaluar(snapshot, Ahora);
        Assert.False(resultado.Evaluada);
        Assert.Null(resultado.FondosDisponibles);
        Assert.Equal("IMPORTES_DESCONOCIDOS", resultado.MotivoBloqueo);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0.001)]
    [InlineData(10000000000000000)]
    public void Valores_no_monetarios_o_negativos_no_autorizan_reserva(decimal importe)
    {
        var resultado = TesoreriaDisponibilidadPolitica.Evaluar(Verificado() with { ObligacionesProtegidas = importe }, Ahora);
        Assert.Equal("IMPORTES_INVALIDOS", resultado.MotivoBloqueo);
        Assert.Null(resultado.FondosDisponibles);
    }

    [Fact]
    public void Deficit_de_cobertura_y_compromisos_sin_presupuesto_bloquean()
    {
        Assert.Equal("COBERTURA_INSUFICIENTE", TesoreriaDisponibilidadPolitica.Evaluar(Verificado() with { SaldoBancarioConciliado = 749.99m }, Ahora).MotivoBloqueo);
        Assert.Equal("COMPROMISOS_SUPERAN_FONDOS_AUTORIZADOS", TesoreriaDisponibilidadPolitica.Evaluar(Verificado() with { FondosPropiosAutorizados = 49.99m }, Ahora).MotivoBloqueo);
    }

    [Fact]
    public void Pago_neto_no_libera_retencion_para_otro_gasto()
    {
        var pendiente = Verificado() with { SaldoBancarioConciliado = 1_000m, FondosPropiosAutorizados = 300m,
            ObligacionesProtegidas = 600m, ReservasGastosBrutas = 119m, RetencionesProtegidas = 0m };
        // At settlement the net 115 leaves the bank and own-funds budget;
        // the withholding 4 moves to the separate protected tax obligation.
        var liquidado = pendiente with { Version = 8, SaldoBancarioConciliado = 885m, FondosPropiosAutorizados = 185m,
            ReservasGastosBrutas = 0m, RetencionesProtegidas = 4m };
        Assert.Equal(181m, TesoreriaDisponibilidadPolitica.Evaluar(pendiente, Ahora).FondosDisponibles);
        Assert.Equal(181m, TesoreriaDisponibilidadPolitica.Evaluar(liquidado, Ahora).FondosDisponibles);
    }

    [Fact]
    public void Plan_reserva_bruto_y_exige_version_al_releer_snapshot()
    {
        var snapshot = Verificado();
        var plan = TesoreriaDisponibilidadPolitica.PrepararReserva(snapshot, 7, 119m, Ahora);
        Assert.Equal(7, plan.VersionEsperada);
        Assert.Equal(8, plan.SiguienteVersion);
        Assert.Equal(159m, plan.ReservasGastosBrutasResultantes);
        Assert.Equal(31m, plan.FondosDisponiblesResultantes);
        Assert.Equal(40m, snapshot.ReservasGastosBrutas);
        var actualizado = snapshot with { Version = plan.SiguienteVersion, ReservasGastosBrutas = plan.ReservasGastosBrutasResultantes };
        Assert.Throws<InvalidOperationException>(() => TesoreriaDisponibilidadPolitica.PrepararReserva(actualizado, 7, 50m, Ahora));
        Assert.Throws<InvalidOperationException>(() => TesoreriaDisponibilidadPolitica.PrepararReserva(actualizado, 8, 50m, Ahora));
    }

    [Fact]
    public void Dos_planes_del_mismo_snapshot_comparten_precondicion_y_no_prometen_exclusion_mutua()
    {
        var snapshot = Verificado();
        var primero = TesoreriaDisponibilidadPolitica.PrepararReserva(snapshot, 7, 100m, Ahora);
        var segundo = TesoreriaDisponibilidadPolitica.PrepararReserva(snapshot, 7, 100m, Ahora);
        // The database writer must reject one atomic commit against version 7.
        // This test documents the pure model boundary; it is not a SQL race test.
        Assert.Equal(primero.VersionEsperada, segundo.VersionEsperada);
        Assert.Equal(8, primero.SiguienteVersion);
        Assert.Equal(7, snapshot.Version);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(0.001)]
    public void Reserva_invalida_no_produce_plan(decimal reserva)
    {
        Assert.Throws<ArgumentException>(() => TesoreriaDisponibilidadPolitica.PrepararReserva(Verificado(), 7, reserva, Ahora));
    }

    [Fact]
    public void Reserva_exacta_agota_disponible_sin_tocar_obligaciones()
    {
        var plan = TesoreriaDisponibilidadPolitica.PrepararReserva(Verificado(), 7, 150m, Ahora);
        Assert.Equal(0m, plan.FondosDisponiblesResultantes);
        Assert.Equal(190m, plan.ReservasGastosBrutasResultantes);
        Assert.Throws<InvalidOperationException>(() => TesoreriaDisponibilidadPolitica.PrepararReserva(Verificado(), 7, 150.01m, Ahora));
    }

    [Fact]
    public void Version_agotada_y_snapshot_nulo_no_producen_plan()
    {
        Assert.Throws<InvalidOperationException>(() => TesoreriaDisponibilidadPolitica.PrepararReserva(Verificado() with { Version = long.MaxValue }, long.MaxValue, 1m, Ahora));
        Assert.Throws<ArgumentNullException>(() => TesoreriaDisponibilidadPolitica.Evaluar(null!, Ahora));
        Assert.Throws<ArgumentNullException>(() => TesoreriaDisponibilidadPolitica.PrepararReserva(null!, 0, 1m, Ahora));
    }
}
