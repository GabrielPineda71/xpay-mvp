using Microsoft.EntityFrameworkCore;
using Xpay.Api.Services;
using Xunit;
using Xunit.Abstractions;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class BrebContinuidadSqlTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("SETTLED")]
    [InlineData("REJECTED")]
    public async Task Poll_precargado_antes_de_otro_commit_no_reaplica_el_mismo_retiro(string estado)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var passport = new BrebContinuidadPaymentFake(); var retiro = await f.CrearEnviadoAsync(passport);
        passport.Estado(retiro.PassportPaymentId!, estado);
        var gate = new BrebContinuidadGate(); passport.AntesResponderConsulta = gate.Pausar;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var dbA = f.Abrir(); var a = f.Servicio(dbA, passport);
        var pendienteA = a.ConsultarEstadoPropioAsync(f.Persona, retiro.IdBrebRetiro, timeout.Token);
        try
        {
            await gate.Listos.WaitAsync(TimeSpan.FromSeconds(20));
            // A has already loaded/tracked the retiro before entering the fake GET.
            Assert.Equal("ENVIADO_PASSPORT", dbA.PassportBrebRetiros.Local.Single().Estado);
            passport.AntesResponderConsulta = null;
            await using var dbB = f.Abrir();
            await f.Servicio(dbB, passport).ConsultarEstadoPropioAsync(f.Persona, retiro.IdBrebRetiro, timeout.Token);
        }
        finally { gate.Abrir(); }
        await pendienteA;
        var foto = await f.FotoAsync(retiro.IdBrebRetiro);
        output.WriteLine("Synthetic final state: disponible={0}, retenido={1}, liquidaciones={2}, rechazos={3}", foto.Disponible, foto.Retenido, foto.Liquidaciones, foto.Rechazos);
        Assert.Equal(0m, foto.Retenido);
        Assert.Equal(estado == "SETTLED" ? 900m : 1_000m, foto.Disponible);
        Assert.Equal(estado == "SETTLED" ? 1 : 0, foto.Liquidaciones);
        Assert.Equal(estado == "REJECTED" ? 1 : 0, foto.Rechazos);
        Assert.Equal(1, passport.Creates); Assert.Equal(2, passport.Retrieves);
    }

    [Fact]
    public async Task Liquidar_respuesta_tardia_conserva_la_reserva_de_otro_retiro()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var gate = new BrebContinuidadGate();
        var passport = new BrebContinuidadPaymentFake { EstadoCreacion = "SETTLED", AntesResponderCreacion = gate.Pausar };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var dbA = f.Abrir(); var a = f.Servicio(dbA, passport);
        var primero = (await a.SolicitarRetiroRealAsync(f.Persona, f.Usuario, 100m, Guid.NewGuid(), timeout.Token)).Data;
        var envioA = a.EnviarPaymentAsync(primero.IdBrebRetiro, timeout.Token);
        try
        {
            await gate.Listos.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(100m, dbA.WalletSaldos.Local.Single().SaldoRetenido);
            await f.NuevaResolucionSinteticaAsync();
            await using var dbB = f.Abrir();
            var segundo = (await f.Servicio(dbB, passport).SolicitarRetiroRealAsync(f.Persona, f.Usuario, 200m, Guid.NewGuid(), timeout.Token)).Data;
            Assert.NotEqual(primero.PassportResolutionId, segundo.PassportResolutionId);
            Assert.Equal(300m, (await f.FotoAsync(primero.IdBrebRetiro)).Retenido);
        }
        finally { gate.Abrir(); }
        await envioA;
        var foto = await f.FotoAsync(primero.IdBrebRetiro);
        output.WriteLine("Synthetic balance after A SETTLED and B still reserved: disponible={0}, retenido={1}, liquidaciones={2}", foto.Disponible, foto.Retenido, foto.Liquidaciones);
        Assert.Equal(700m, foto.Disponible);
        Assert.Equal(200m, foto.Retenido);
        Assert.Equal(1, foto.Liquidaciones); Assert.Equal(1, passport.Creates);
    }

    [Theory]
    [InlineData("SETTLED")]
    [InlineData("REJECTED")]
    public async Task Dos_polls_concurrentes_del_mismo_retiro_finalizan_una_sola_vez(string estado)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var passport = new BrebContinuidadPaymentFake(); var retiro = await f.CrearEnviadoAsync(passport);
        passport.Estado(retiro.PassportPaymentId!, estado);
        var gate = new BrebContinuidadGate(2); passport.AntesResponderConsulta = gate.Pausar;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var dbA = f.Abrir(); await using var dbB = f.Abrir();
        var a = f.Servicio(dbA, passport).ConsultarEstadoPropioAsync(f.Persona, retiro.IdBrebRetiro, timeout.Token);
        var b = f.Servicio(dbB, passport).ConsultarEstadoPropioAsync(f.Persona, retiro.IdBrebRetiro, timeout.Token);
        try { await gate.Listos.WaitAsync(TimeSpan.FromSeconds(20)); }
        finally { gate.Abrir(); }
        await Task.WhenAll(a, b);
        var foto = await f.FotoAsync(retiro.IdBrebRetiro);
        output.WriteLine("Synthetic concurrent result: disponible={0}, retenido={1}, liquidaciones={2}, rechazos={3}", foto.Disponible, foto.Retenido, foto.Liquidaciones, foto.Rechazos);
        Assert.Equal(0m, foto.Retenido);
        Assert.Equal(estado == "SETTLED" ? 900m : 1_000m, foto.Disponible);
        Assert.Equal(estado == "SETTLED" ? 1 : 0, foto.Liquidaciones);
        Assert.Equal(estado == "REJECTED" ? 1 : 0, foto.Rechazos);
        Assert.Equal(1, passport.Creates); Assert.Equal(2, passport.Retrieves);
    }

    [Fact]
    public async Task Respuesta_Passport_perdida_retiene_fondos_y_no_reenvia_ni_libera_por_timeout()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var passport = new BrebContinuidadPaymentFake { EstadoCreacion = "SETTLED", PerderRespuestaCreacion = true };
        var retiro = await f.CrearEnviadoAsync(passport);
        Assert.Equal("ENVIADO_PASSPORT", retiro.Estado); Assert.Null(retiro.PassportPaymentId);
        Assert.Equal(1, passport.Payments); Assert.Equal(1, passport.Creates);
        Assert.False(BrebPaymentReconciliationSelector.EsCandidato(retiro));
        await using var db = f.Abrir(); var svc = f.Servicio(db, passport);
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.EnviarPaymentAsync(retiro.IdBrebRetiro));
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc.ConsultarEstadoPropioAsync(f.Persona, retiro.IdBrebRetiro));
        var foto = await f.FotoAsync(retiro.IdBrebRetiro);
        Assert.Equal(900m, foto.Disponible); Assert.Equal(100m, foto.Retenido);
        Assert.Equal(0, foto.Liquidaciones); Assert.Equal(0, foto.Rechazos);
        Assert.Equal(1, passport.Creates); Assert.Equal(0, passport.Retrieves);
    }

    [Fact]
    public async Task Respuesta_al_navegador_perdida_con_id_guardado_se_recupera_por_GET_sin_otro_pago()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var passport = new BrebContinuidadPaymentFake();
        // Execute the real server operation, then discard its response as a browser/network cut would.
        var creado = await f.CrearEnviadoAsync(passport);
        passport.Estado(creado.PassportPaymentId!, "SETTLED");
        await using (var nuevoContexto = f.Abrir())
            await f.Servicio(nuevoContexto, passport).ConsultarEstadoPropioAsync(f.Persona, creado.IdBrebRetiro);
        await using (var otroContexto = f.Abrir())
            await f.Servicio(otroContexto, passport).ConsultarEstadoPropioAsync(f.Persona, creado.IdBrebRetiro);
        var foto = await f.FotoAsync(creado.IdBrebRetiro);
        Assert.Equal(900m, foto.Disponible); Assert.Equal(0m, foto.Retenido);
        Assert.Equal(1, foto.Liquidaciones); Assert.Equal(0, foto.Rechazos);
        Assert.Equal(1, passport.Payments); Assert.Equal(1, passport.Creates); Assert.Equal(2, passport.Retrieves);
    }
}
