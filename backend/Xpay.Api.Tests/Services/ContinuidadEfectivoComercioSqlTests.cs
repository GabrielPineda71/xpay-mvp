using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class ContinuidadEfectivoComercioSqlTests
{
    private const string Password = "Continuidad-Efectivo-Sintetica-2026!", Pin = "258013", Incorrecto = "999999";

    [Fact]
    public async Task Recarga_unica_usa_PIN_real_y_confirma_wallet_caja_ledger_y_recibo_sin_saldos_para_cajero()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var key = Guid.NewGuid();
        await using var db = f.Abrir(); var r = await f.Service(db).RecargarWalletAsync(f.Request(), f.Cajero, key);
        Assert.False(r.Replayed); Assert.Null(r.Data.SaldoWalletAntes); Assert.Null(r.Data.SaldoWalletDespues);
        Assert.Contains(f.Username, r.Data.ComprobanteTexto); Assert.DoesNotContain("Saldo anterior", r.Data.ComprobanteTexto);
        await f.AssertEfectosAsync(1, 1_000m);
        var row = await db.WalletIdempotencias.AsNoTracking().SingleAsync(i => i.IdUsuario == f.Cajero && i.IdempotencyKey == key);
        Assert.Equal(IdempotencyStore.ExpiracionFinanciera, row.FechaExpiracion);
        Assert.True(row.RespuestaDataJson!.Length < 1000); Assert.DoesNotContain(Pin, row.RespuestaDataJson); Assert.DoesNotContain("Hash", row.RespuestaDataJson);
    }

    [Fact]
    public async Task Respuesta_perdida_replay_y_GET_recuperan_comprobante_original_despues_de_otra_recarga()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var key = Guid.NewGuid(); RecargarWalletComercioResultDto original;
        await using (var db = f.Abrir()) original = (await f.Service(db).RecargarWalletAsync(f.Request(), f.Cajero, key)).Data;
        await using (var db = f.Abrir()) await f.Service(db).RecargarWalletAsync(f.Request(2_000), f.Cajero, Guid.NewGuid());
        await using (var db = f.Abrir())
        {
            await f.CajaService(db).IniciarCuadreAsync(f.Cajero, f.Caja);
            await f.CajaService(db).CerrarAsync(f.Cajero, f.Caja, new(3_000m));
        }
        await using (var db = f.Abrir())
        {
            var replay = await f.Service(db).RecargarWalletAsync(f.Request(), f.Cajero, key);
            Assert.True(replay.Replayed); AssertRecibo(original, replay.Data);
            AssertRecibo(original, (await f.Service(db).ObtenerIntentoPropioAsync(f.Cajero, key))!);
            Assert.Null(await f.Service(db).ObtenerIntentoPropioAsync(f.Destino, key));
            Assert.Null(await f.Service(db).ObtenerIntentoPropioAsync(f.Cajero, Guid.NewGuid()));
        }
        await f.AssertEfectosAsync(2, 3_000m);
    }

    [Fact]
    public async Task Mismo_GUID_concurrente_confirma_una_sola_recarga_y_otro_GUID_permite_otra_legitima()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var key = Guid.NewGuid();
        async Task<bool> Ejecutar() { await using var db = f.Abrir(); return (await f.Service(db).RecargarWalletAsync(f.Request(), f.Cajero, key)).Replayed; }
        var results = await Task.WhenAll(Ejecutar(), Ejecutar()); Assert.Single(results, r => r); Assert.Single(results, r => !r);
        await f.AssertEfectosAsync(1, 1_000m);
        await using (var db = f.Abrir()) Assert.False((await f.Service(db).RecargarWalletAsync(f.Request(), f.Cajero, Guid.NewGuid())).Replayed);
        await f.AssertEfectosAsync(2, 2_000m);
    }

    [Theory]
    [InlineData("monto")]
    [InlineData("destino")]
    [InlineData("observaciones")]
    public async Task GUID_con_payload_distinto_es_conflicto_sin_otra_recarga(string campo)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var key = Guid.NewGuid();
        await using (var db = f.Abrir()) await f.Service(db).RecargarWalletAsync(f.Request(), f.Cajero, key);
        var request = campo switch { "monto" => f.Request(2_000), "destino" => f.Request() with { IdUsuarioWallet = f.Cajero }, _ => f.Request() with { Observaciones = "otra observación sintética" } };
        await using (var db = f.Abrir()) await Assert.ThrowsAsync<IdempotencyConflictException>(() => f.Service(db).RecargarWalletAsync(request, f.Cajero, key));
        await f.AssertEfectosAsync(1, 1_000m);
    }

    [Fact]
    public async Task PIN_incorrecto_cuenta_cinco_intentos_y_bloquea_incluso_el_correcto_sin_dinero()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        for (var i = 0; i < 5; i++) { await using var db = f.Abrir(); await Assert.ThrowsAsync<RecargaEfectivoPinException>(() => f.Service(db).RecargarWalletAsync(f.Request() with { Pin = Incorrecto }, f.Cajero, Guid.NewGuid())); }
        await using (var db = f.Abrir())
        {
            var ex = await Assert.ThrowsAsync<RecargaEfectivoPinException>(() => f.Service(db).RecargarWalletAsync(f.Request(), f.Cajero, Guid.NewGuid()));
            Assert.Equal(ResultadoPin.Bloqueado, ex.Verificacion.Resultado);
            var pin = await db.PinesTransaccionales.AsNoTracking().SingleAsync(p => p.IdUsuario == f.Cajero);
            Assert.True(pin.Bloqueado); Assert.Equal(5, pin.IntentosFallidos);
            Assert.False(await db.WalletIdempotencias.AnyAsync(i => i.IdUsuario == f.Cajero));
        }
        await f.AssertEfectosAsync(0, 0m);
    }

    [Fact]
    public async Task Tracking_viejo_relee_saldo_y_caja_y_no_pierde_otra_recarga()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        await using var old = f.Abrir();
        await old.WalletSaldos.Where(s => s.IdWallet == f.Wallet).LoadAsync();
        await old.WalletCajasComercio.Where(c => c.IdCaja == f.Caja).LoadAsync();
        await using (var db = f.Abrir()) await f.Service(db).RecargarWalletAsync(f.Request(2_000), f.Cajero, Guid.NewGuid());
        await f.Service(old).RecargarWalletAsync(f.Request(), f.Cajero, Guid.NewGuid());
        await f.AssertEfectosAsync(2, 3_000m);
        await using (var db = f.Abrir()) await f.CajaService(db).IniciarCuadreAsync(f.Cajero, f.Caja);
        await Assert.ThrowsAsync<TransicionCajaInvalidaException>(() => f.Service(old).RecargarWalletAsync(f.Request(), f.Cajero, Guid.NewGuid()));
        await f.AssertEfectosAsync(2, 3_000m);
    }

    [Fact]
    public async Task Caja_pasa_a_cuadre_entre_precheck_y_reserva_no_aplica_dinero_con_tracking_antiguo()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var close = new AntesReserva(async () => { await using var other = f.Abrir(); await f.CajaService(other).IniciarCuadreAsync(f.Cajero, f.Caja); });
        await using (var db = f.Abrir(close))
        {
            await db.WalletCajasComercio.Where(c => c.IdCaja == f.Caja).LoadAsync();
            await Assert.ThrowsAsync<TransicionCajaInvalidaException>(() => f.Service(db).RecargarWalletAsync(f.Request(), f.Cajero, Guid.NewGuid()));
            Assert.True(close.Done);
        }
        await f.AssertEfectosAsync(0, 0m);
    }

    [Fact]
    public async Task Scope_revocado_antes_de_reserva_no_aplica_dinero()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var revoke = new AntesReserva(async () => { await using var other = f.Abrir(); await other.ComercioUsuarios.Where(c => c.IdUsuario == f.Cajero).ExecuteUpdateAsync(s => s.SetProperty(c => c.Estado, "INACTIVO")); });
        await using (var db = f.Abrir(revoke))
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Service(db).RecargarWalletAsync(f.Request(), f.Cajero, Guid.NewGuid()));
        Assert.True(revoke.Done); await f.AssertEfectosAsync(0, 0m);
    }

    [Theory]
    [InlineData("CAJERO", "ADMIN_SEDE_COMERCIO")]
    [InlineData("ADMIN_SEDE_COMERCIO", "CAJERO")]
    public async Task Recibo_nunca_revela_saldos_si_rol_original_o_actual_es_cajero(string inicial, string actual)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(inicial); var key = Guid.NewGuid();
        await using (var db = f.Abrir())
        {
            var r = await f.Service(db).RecargarWalletAsync(f.Request(), f.Cajero, key);
            Assert.Equal(inicial == "CAJERO", r.Data.SaldoWalletAntes is null);
        }
        await using (var db = f.Abrir()) await db.ComercioUsuarios.Where(c => c.IdUsuario == f.Cajero).ExecuteUpdateAsync(s => s.SetProperty(c => c.RolComercio, actual));
        await using (var db = f.Abrir())
        {
            var recovered = await f.Service(db).ObtenerIntentoPropioAsync(f.Cajero, key);
            Assert.NotNull(recovered); Assert.Null(recovered.SaldoWalletAntes); Assert.Null(recovered.SaldoWalletDespues);
            Assert.DoesNotContain("Saldo anterior", recovered.ComprobanteTexto);
        }
    }

    [Fact]
    public async Task Fallo_antes_commit_revierte_caja_wallet_ledger_recarga_e_intento_y_misma_GUID_puede_confirmarse()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var key = Guid.NewGuid();
        await using (var db = f.Abrir(new FallarCommit())) await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service(db).RecargarWalletAsync(f.Request(), f.Cajero, key));
        await f.AssertEfectosAsync(0, 0m);
        await using (var db = f.Abrir())
        {
            Assert.Null(await f.Service(db).ObtenerIntentoPropioAsync(f.Cajero, key));
            Assert.False((await f.Service(db).RecargarWalletAsync(f.Request(), f.Cajero, key)).Replayed);
        }
        await f.AssertEfectosAsync(1, 1_000m);
    }

    [Fact]
    public async Task PIN_cambia_despues_de_autenticar_y_antes_de_reservar_no_se_autoriza_con_prueba_antigua()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var interceptor = new AntesReserva(async () => { await using var db = f.Abrir(); Assert.Equal(ResultadoPin.Correcto, (await new PinTransaccionalService(db).CambiarAsync(f.Cajero, new() { PinActual = Pin, PinNuevo = "369148", ConfirmacionPinNuevo = "369148" })).Resultado); });
        await using (var db = f.Abrir(interceptor))
        {
            var ex = await Assert.ThrowsAsync<RecargaEfectivoPinException>(() => f.Service(db).RecargarWalletAsync(f.Request(), f.Cajero, Guid.NewGuid()));
            Assert.Equal(ResultadoPin.CambiadoConcurrentemente, ex.Verificacion.Resultado); Assert.True(interceptor.Done);
        }
        await f.AssertEfectosAsync(0, 0m);
    }

    [Theory]
    [InlineData("recurso")]
    [InlineData("ledger")]
    [InlineData("caja")]
    public async Task Recibo_incongruente_es_503_logico_y_no_hace_otra_recarga(string campo)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var key = Guid.NewGuid();
        await using (var db = f.Abrir()) await f.Service(db).RecargarWalletAsync(f.Request(), f.Cajero, key);
        await using (var db = f.Abrir())
        {
            var row = await db.WalletIdempotencias.SingleAsync(i => i.IdUsuario == f.Cajero && i.IdempotencyKey == key);
            if (campo == "recurso") row.IdRecurso += 100000;
            else if (campo == "ledger") row.IdTransaccionLedger += 100000;
            else await db.WalletCajaMovimientos.Where(m => m.IdCaja == f.Caja && m.IdRecarga != null).ExecuteDeleteAsync();
            await db.SaveChangesAsync();
            await Assert.ThrowsAsync<IdempotencyUnavailableException>(() => f.Service(db).ObtenerIntentoPropioAsync(f.Cajero, key));
            await Assert.ThrowsAsync<IdempotencyUnavailableException>(() => f.Service(db).RecargarWalletAsync(f.Request(), f.Cajero, key));
        }
    }

    private static void AssertRecibo(RecargarWalletComercioResultDto expected, RecargarWalletComercioResultDto actual)
    {
        Assert.Equal(expected.IdRecarga, actual.IdRecarga); Assert.Equal(expected.IdTransaccionLedger, actual.IdTransaccionLedger);
        Assert.Equal(expected.Valor, actual.Valor); Assert.Equal(expected.FechaRecarga, actual.FechaRecarga);
        Assert.Equal(expected.ComprobanteTexto, actual.ComprobanteTexto); Assert.Equal(expected.SaldoWalletAntes, actual.SaldoWalletAntes); Assert.Equal(expected.SaldoWalletDespues, actual.SaldoWalletDespues);
    }
    private sealed class FallarCommit : DbTransactionInterceptor
    { public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction t, TransactionEventData e, InterceptionResult r, CancellationToken ct = default) => throw new InvalidOperationException("Fallo sintético previo al commit."); }
    private sealed class AntesReserva(Func<Task> action) : DbCommandInterceptor
    {
        public bool Done;
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r, CancellationToken ct = default)
        { if (!Done && c.CommandText.Contains("INSERT", StringComparison.Ordinal) && c.CommandText.Contains("[wallet_idempotencia]", StringComparison.Ordinal)) { Done = true; await action(); } return r; }
    }

    private sealed class Fixture(string cs) : IAsyncDisposable
    {
        private readonly BrebContinuidadFixture cajero = new(cs), destino = new(cs);
        private long comercio, aliado, sede;
        public long Cajero => cajero.Usuario; public long Destino => destino.Usuario; public long Wallet => destino.Wallet;
        public long Caja { get; private set; } public string Username { get; private set; } = "";
        public XpayDbContext Abrir(params IInterceptor[] interceptors) => new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs).AddInterceptors(interceptors).Options);
        public WalletCajaComercioService CajaService(XpayDbContext db) => new(db, new(db, NullLogger<ComercioScopeService>.Instance), NullLogger<WalletCajaComercioService>.Instance);
        public WalletRecargaComercioService Service(XpayDbContext db) => new(db, new(db, NullLogger<ComercioScopeService>.Instance), CajaService(db), NullLogger<WalletRecargaComercioService>.Instance);
        public RecargarWalletComercioRequest Request(decimal valor = 1000m) => new(Destino, valor, Pin, "Observación sintética de continuidad");
        public async Task CrearAsync(string rol = "CAJERO")
        {
            await cajero.SembrarAsync(); await destino.SembrarAsync(); await using var db = Abrir(); var now = DateTime.UtcNow;
            var user = await db.Usuarios.SingleAsync(u => u.IdUsuario == Cajero); user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(Password);
            Username = await db.Usuarios.Where(u => u.IdUsuario == Destino).Select(u => u.NombreUsuario).SingleAsync(); await db.SaveChangesAsync();
            await new PinTransaccionalService(db).CrearAsync(Cajero, new() { ClaveActual = Password, Pin = Pin, ConfirmacionPin = Pin });
            var c = new Comercio { IdUnidadNegocio = 1, NombreComercial = "Comercio efectivo sintético", Estado = "ACTIVO", FechaCreacion = now }; db.Comercios.Add(c); await db.SaveChangesAsync(); comercio = c.IdComercio;
            var a = new ComercioAliado { IdComercioExistente = comercio, RazonSocial = "Comercio sintético", NombreComercial = "Continuidad", Nit = "CONT-" + Guid.NewGuid().ToString("N"), TipoPersona = "JURIDICA", Estado = "ACTIVO", FechaSolicitud = now, CreatedAt = now }; db.ComerciosAliados.Add(a); await db.SaveChangesAsync(); aliado = a.IdComercioAliado;
            var s = new ComercioEstablecimiento { IdComercioAliado = aliado, NombreEstablecimiento = "Sede sintética", Estado = "ACTIVO", CreatedAt = now }; db.ComercioEstablecimientos.Add(s); await db.SaveChangesAsync(); sede = s.IdEstablecimiento;
            db.ComercioUsuarios.Add(new() { IdComercioAliado = aliado, IdComercioExistente = comercio, IdEstablecimiento = sede, IdUsuario = Cajero, RolComercio = rol, Estado = "ACTIVO", CreatedAt = now }); await db.SaveChangesAsync();
            Caja = (await CajaService(db).AbrirAsync(Cajero, new(0))).IdCaja;
        }
        public async Task AssertEfectosAsync(int count, decimal total)
        {
            await using var db = Abrir(); Assert.Equal(1000m + total, await db.WalletSaldos.Where(s => s.IdWallet == Wallet).Select(s => s.SaldoDisponible).SingleAsync());
            Assert.Equal(count, await db.WalletRecargasComercio.CountAsync(r => r.IdUsuarioCajero == Cajero));
            Assert.Equal(count, await db.LedgerTransacciones.CountAsync(t => t.CreadoPor == Cajero));
            Assert.Equal(count, await db.WalletCajaMovimientos.CountAsync(m => m.IdCaja == Caja && m.TipoMovimiento == "RECARGA_EFECTIVO"));
            var ids = await db.LedgerTransacciones.Where(t => t.CreadoPor == Cajero).Select(t => t.IdTransaccionLedger).ToArrayAsync();
            var movements = await db.LedgerMovimientos.Where(m => ids.Contains(m.IdTransaccionLedger)).ToListAsync();
            Assert.Equal(movements.Where(m => m.Naturaleza == "D").Sum(m => m.Valor), movements.Where(m => m.Naturaleza == "C").Sum(m => m.Valor));
        }
        public async ValueTask DisposeAsync()
        {
            await using (var db = Abrir())
            {
                if (Caja > 0) { await db.WalletCajaMovimientos.Where(m => m.IdCaja == Caja).ExecuteDeleteAsync(); await db.WalletCajasComercio.Where(c => c.IdCaja == Caja).ExecuteDeleteAsync(); }
                if (Cajero > 0) { await db.WalletRecargasComercio.Where(r => r.IdUsuarioCajero == Cajero).ExecuteDeleteAsync(); await db.ComercioUsuarios.Where(c => c.IdUsuario == Cajero).ExecuteDeleteAsync(); await db.PinesTransaccionales.Where(p => p.IdUsuario == Cajero).ExecuteDeleteAsync(); }
                if (sede > 0) await db.ComercioEstablecimientos.Where(s => s.IdEstablecimiento == sede).ExecuteDeleteAsync();
                if (aliado > 0) await db.ComerciosAliados.Where(a => a.IdComercioAliado == aliado).ExecuteDeleteAsync();
                if (comercio > 0) await db.Comercios.Where(c => c.IdComercio == comercio).ExecuteDeleteAsync();
            }
            await destino.DisposeAsync(); await cajero.DisposeAsync();
        }
    }
}
