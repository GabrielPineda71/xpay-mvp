using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.DTOs;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;
using Fixture = Xpay.Api.Tests.Services.ContinuidadLibranzaAnticipoSqlTests.Fixture;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class ContinuidadNominaCortesSqlTests
{
    private const string Actual = "2026-12-02", Anterior = "2026-11-24";

    [Fact]
    public async Task Pendiente_anterior_se_muestra_y_bloquea_GET_y_POST_sin_descontar_cupo_base()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        await using (var db = f.Abrir()) await f.SolicitarAsync(db, Guid.NewGuid(), fecha: Anterior);
        await using (var db = f.Abrir())
        {
            var r = await f.Servicio(db).GetMiCupoAsync(f.Usuario, DateOnly.Parse(Actual));
            Assert.False(r.PuedeSolicitarAnticipo); Assert.Contains("cortes anteriores", r.MotivoBloqueo);
            Assert.Single(r.AnticiposPendientesAnteriores); Assert.Empty(r.AnticiposActivos);
            Assert.Equal(300_000m, r.CorteVigente!.CupoBase); Assert.Equal(0m, r.CorteVigente.CupoUsado);
            Assert.Equal(300_000m, r.CorteVigente.CupoDisponibleBase); Assert.Equal(0m, r.CorteVigente.CupoDisponible);
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.SolicitarAsync(db, Guid.NewGuid(), fecha: Actual));
        }
        await f.EfectosAsync(1, 101_000m);
    }

    [Theory]
    [InlineData("fechaNula")]
    [InlineData("PAGADO_sin_ledger")]
    public async Task Registro_anterior_incompleto_no_libera_operacion(string defecto)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        await using (var db = f.Abrir())
        {
            var a = (await f.SolicitarAsync(db, Guid.NewGuid(), fecha: Anterior)).Data;
            var row = await db.LibranzaAnticipos.SingleAsync(x => x.IdAnticipo == a.IdAnticipo);
            if (defecto == "fechaNula") row.FechaPagoProgramada = null; else row.Estado = "PAGADO";
            await db.SaveChangesAsync();
        }
        await using (var db = f.Abrir())
        {
            Assert.False((await f.Servicio(db).GetMiCupoAsync(f.Usuario, DateOnly.Parse(Actual))).PuedeSolicitarAnticipo);
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.SolicitarAsync(db, Guid.NewGuid(), fecha: Actual));
        }
        await f.EfectosAsync(1, 101_000m);
    }

    [Theory]
    [InlineData("PENDIENTE_PAGO")]
    [InlineData("CANCELADO")]
    [InlineData("PAGO_EN_PROCESO")]
    [InlineData("REQUIERE_REVISION")]
    public async Task Estado_de_lote_sin_pago_aplicado_no_libera_anticipo(string estado)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        await using (var db = f.Abrir())
        {
            var a = (await f.SolicitarAsync(db, Guid.NewGuid(), fecha: Anterior)).Data;
            await CrearLoteAsync(db, f, a, estado);
        }
        await using (var db = f.Abrir())
        {
            Assert.Single((await f.Servicio(db).GetMiCupoAsync(f.Usuario, DateOnly.Parse(Actual))).AnticiposPendientesAnteriores);
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.SolicitarAsync(db, Guid.NewGuid(), fecha: Actual));
        }
        await f.EfectosAsync(1, 101_000m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pago_aplicado_legacy_o_recaudo_real_habilita_varios_anticipos_del_mismo_corte(bool legado)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        await using (var db = f.Abrir())
        {
            var a = (await f.SolicitarAsync(db, Guid.NewGuid(), fecha: Anterior)).Data;
            if (legado) await PagarLegacyAsync(f, db);
            else
            {
                var lote = await CrearLoteAsync(db, f, a, "PENDIENTE_PAGO");
                var payment = Guid.NewGuid().ToString("D"); var account = Guid.NewGuid().ToString("D");
                var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [PassportOptions.EnvOperationalAccountId] = account }).Build();
                var service = new LibranzaRecaudoAplicacionService(db, config, NullLogger<LibranzaRecaudoAplicacionService>.Instance,
                    new(config, AmbienteXpayTests.Ambiente("QA")));
                var fake = new PagoSintetico(new() { Id = payment, AccountId = account, Direction = "INBOUND", Status = "SETTLED",
                    QrCodeReference = lote.ReferenciaPublica, Amount = new() { Value = a.ValorTotalACobrar, Currency = "COP" } });
                Assert.Equal(LibranzaRecaudoAplicacionService.ResAplicado,
                    (await service.ConciliarPagoAsync(lote.IdLote, payment, f.Usuario, fake)).Resultado);
                Assert.Equal(1, fake.Consultas);
            }
        }
        await using (var db = f.Abrir())
        {
            var r = await f.Servicio(db).GetMiCupoAsync(f.Usuario, DateOnly.Parse(Actual));
            Assert.True(r.PuedeSolicitarAnticipo); Assert.Null(r.MotivoBloqueo); Assert.Empty(r.AnticiposPendientesAnteriores);
            await f.SolicitarAsync(db, Guid.NewGuid(), fecha: Actual);
            await f.SolicitarAsync(db, Guid.NewGuid(), fecha: Actual);
            await f.SolicitarAsync(db, Guid.NewGuid(), fecha: Actual);
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.SolicitarAsync(db, Guid.NewGuid(), fecha: Actual));
        }
        await f.EfectosAsync(4, 401_000m);
    }

    [Fact]
    public async Task Replay_y_recibo_confirmados_preceden_bloqueo_por_otra_obligacion_anterior()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var key = Guid.NewGuid(); AnticipoResponse original;
        await using (var db = f.Abrir()) original = (await f.SolicitarAsync(db, key, fecha: Anterior)).Data;
        await using (var db = f.Abrir()) await f.SolicitarAsync(db, Guid.NewGuid(), fecha: "2026-10-24");
        await using (var db = f.Abrir())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.SolicitarAsync(db, Guid.NewGuid(), fecha: Anterior));
            var replay = await f.SolicitarAsync(db, key, fecha: Anterior); Assert.True(replay.Replayed);
            Igual(original, replay.Data);
            Igual(original, (await f.Servicio(db).ObtenerIntentoPropioAsync(f.Usuario, key))!);
        }
        await f.EfectosAsync(2, 201_000m);
    }

    [Fact]
    public async Task Bandera_convenio_bloquea_dia_pago_aunque_calendario_seleccione_siguiente_corte()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        await using var db = f.Abrir();
        await db.LibranzaEmpresasConvenio.Where(c => c.IdConvenio == f.Convenio).ExecuteUpdateAsync(s => s.SetProperty(c => c.PermiteAnticipodiaPago, false));
        var r = await f.Servicio(db).GetMiCupoAsync(f.Usuario, new(2026, 11, 30));
        Assert.Equal(new DateOnly(2026, 12, 30), r.CorteVigente!.FechaPago); Assert.True(r.CorteVigente.EsDiaPago);
        Assert.False(r.PuedeSolicitarAnticipo); Assert.Equal(0m, r.CorteVigente.CupoDisponible); Assert.Equal(300_000m, r.CorteVigente.CupoDisponibleBase);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.SolicitarAsync(db, Guid.NewGuid(), fecha: "2026-11-30"));
        await f.EfectosAsync(0, 1_000m);
    }

    [Fact]
    public async Task Desembolso_espera_pago_anterior_no_confirmado_y_relee_despues_del_commit()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        await using (var db = f.Abrir()) await f.SolicitarAsync(db, Guid.NewGuid(), fecha: Anterior);
        var guard = new PausaCommit(); var lectura = new ObservaConsulta();
        await using var cliente = f.Abrir(lectura);
        var pin = await PruebaPinTransaccional.AutenticarAsync(cliente, f.Usuario, "258013");
        Assert.Equal(ResultadoPin.Correcto, pin.Verificacion.Resultado);
        await using var pagador = f.Abrir(guard); var pago = PagarLegacyAsync(f, pagador);
        await guard.Llego.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var nuevo = f.Servicio(cliente).SolicitarAnticipoAsync(f.Usuario,
            new() { ValorSolicitado = 100_000m, FechaSimulada = Actual, AutorizaDescuentoNomina = true,
                VersionAutorizacionDescuento = AutorizacionDescuentoNomina.Version }, Guid.NewGuid(), pin.Prueba!);
        // El SUM del cupo también puede esperar la fila anterior según el plan
        // SQL. No se retiene el commit esperando una consulta posterior que
        // legítimamente aún no puede ejecutarse.
        try
        {
            var primero = await Task.WhenAny(lectura.Llego.Task, nuevo).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Same(lectura.Llego.Task, primero);
        }
        finally
        {
            guard.Seguir.TrySetResult();
            await Task.WhenAll(pago, nuevo);
        }
        Assert.Equal("DESEMBOLSADO", (await nuevo).Data.Estado);
        await f.EfectosAsync(2, 201_000m);
    }

    private static void Igual(AnticipoResponse esperado, AnticipoResponse actual)
    {
        Assert.NotNull(actual);
        foreach (var p in typeof(AnticipoResponse).GetProperties()) Assert.Equal(p.GetValue(esperado), p.GetValue(actual));
    }

    private static Task<AplicarPagoResult> PagarLegacyAsync(Fixture f, Xpay.Api.Data.XpayDbContext db) =>
        f.Servicio(db).AplicarPagoEmpresaAsync(f.Convenio, new() { FechaPago = "2026-11-30", ReferenciaPago = "SINT-" + Guid.NewGuid().ToString("N") }, f.Usuario);

    private static async Task<LibranzaLoteRecaudo> CrearLoteAsync(Xpay.Api.Data.XpayDbContext db, Fixture f, AnticipoResponse a, string estado)
    {
        var now = DateTime.UtcNow;
        var lote = new LibranzaLoteRecaudo { IdConvenio = f.Convenio, FechaCorte = DateOnly.Parse(a.FechaPagoProgramada!),
            Estado = estado, ReferenciaPublica = LibranzaRecaudoReferencia.Generar(), MontoTotal = a.ValorTotalACobrar,
            CantidadDetalles = 1, FechaCreacion = now, CreadoPorUsuario = f.Usuario,
            QrEstado = "GENERADO", PassportQrId = "qr-sintetico", QrCodeData = "qr-data-sintetica", FechaQrGenerado = now };
        db.LibranzaLotesRecaudo.Add(lote); await db.SaveChangesAsync();
        db.LibranzaLoteRecaudoDetalles.Add(new() { IdLote = lote.IdLote, IdAnticipo = a.IdAnticipo, IdEmpleado = f.Empleado,
            MontoCapital = a.ValorSolicitado, MontoComision = a.ValorComision, MontoIva = a.ValorIva, MontoTotal = a.ValorTotalACobrar,
            Estado = estado == "CANCELADO" ? "LIBERADO" : "VIGENTE", FechaCreacion = now }); await db.SaveChangesAsync();
        return lote;
    }
    private sealed class PagoSintetico(PassportPaymentResponse pago) : IPassportPaymentClient
    {
        public int Consultas;
        public Task<PassportPaymentResponse> CreateBrebPaymentAsync(PassportCreatePaymentRequest r, CancellationToken ct = default) => throw new InvalidOperationException("Nunca se crea un pago en esta prueba.");
        public Task<PassportPaymentResponse> RetrievePaymentAsync(string id, CancellationToken ct = default) { Consultas++; Assert.Equal(pago.Id, id); return Task.FromResult(pago); }
    }
    private sealed class PausaCommit : DbTransactionInterceptor
    {
        public TaskCompletionSource Llego = new(TaskCreationOptions.RunContinuationsAsynchronously), Seguir = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction t, TransactionEventData e, InterceptionResult r, CancellationToken ct = default)
        { Llego.TrySetResult(); await Seguir.Task.WaitAsync(TimeSpan.FromSeconds(30), ct); return r; }
    }
    private sealed class ObservaConsulta : DbCommandInterceptor
    {
        public TaskCompletionSource Llego = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r, CancellationToken ct = default)
        { if (c.CommandText.Contains("libranza_anticipos") && (c.CommandText.Contains("SUM(") || c.CommandText.Contains("UPDLOCK"))) Llego.TrySetResult(); return ValueTask.FromResult(r); }
    }
}
