using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Controllers;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class ContinuidadLiquidacionComercioSqlTests
{
    [Theory]
    [InlineData("normal", "normal")]
    [InlineData("anticipada", "anticipada")]
    [InlineData("legacy", "legacy")]
    [InlineData("automatica", "automatica")]
    [InlineData("normal", "anticipada")]
    [InlineData("normal", "legacy")]
    [InlineData("normal", "automatica")]
    [InlineData("anticipada", "legacy")]
    [InlineData("anticipada", "automatica")]
    [InlineData("legacy", "automatica")]
    public async Task Misma_venta_concurrente_todas_las_vias_recuperan_una_sola_liquidacion(string primera, string segunda)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var v = await f.VentaAsync();
        var pausa = new PausarCommit();
        await using var db1 = f.Abrir(pausa); await using var db2 = f.Abrir();
        var a = f.EjecutarAsync(db1, v, primera);
        await pausa.Llego.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var b = f.EjecutarAsync(db2, v, segunda);
        try { await Task.WhenAny(b, Task.Delay(50)); Assert.False(b.IsCompleted); }
        finally { pausa.Continuar.TrySetResult(); }
        var resultados = await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(resultados[0], resultados[1]);
        Assert.Equal(primera == "anticipada" ? 940.5m : 964.3m, resultados[0].ValorNetoLiberado);
        await f.AssertAplicacionesAsync(1, resultados[0].ValorNetoLiberado);
    }

    [Theory]
    [InlineData("normal", "anticipada")]
    [InlineData("legacy", "automatica")]
    [InlineData("automatica", "anticipada")]
    public async Task Ventas_distintas_misma_wallet_suman_sin_perder_abonos(string modo1, string modo2)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var a = await f.VentaAsync(); var b = await f.VentaAsync();
        await using var db1 = f.Abrir(); await using var db2 = f.Abrir();
        var r = await Task.WhenAll(f.EjecutarAsync(db1, a, modo1), f.EjecutarAsync(db2, b, modo2));
        await f.AssertAplicacionesAsync(2, r.Sum(x => x.ValorNetoLiberado));
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("anticipada")]
    [InlineData("legacy")]
    [InlineData("automatica")]
    public async Task Tracking_antiguo_relee_estado_y_saldo_y_no_desliquida_ni_pierde_otro_abono(string modo)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var a = await f.VentaAsync(); var b = await f.VentaAsync();
        await using var viejo = f.Abrir();
        await viejo.VentasQr.Where(x => x.IdVentaQr == a.Venta).LoadAsync();
        await viejo.ComercioVentasQrDisponibilidad.Where(x => x.IdDisponibilidad == a.Disponibilidad).LoadAsync();
        await viejo.WalletSaldos.Where(x => x.IdWallet == f.Wallet).LoadAsync();
        LiquidarAhoraResponse original;
        await using (var db = f.Abrir()) original = await f.EjecutarAsync(db, a, modo);
        var replay = await f.EjecutarAsync(viejo, a, modo); Assert.Equal(original, replay);
        var otro = await f.EjecutarAsync(viejo, b, modo);
        await f.AssertAplicacionesAsync(2, original.ValorNetoLiberado + otro.ValorNetoLiberado);
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("anticipada")]
    [InlineData("legacy")]
    [InlineData("automatica")]
    public async Task Respuesta_perdida_replay_y_GET_conservan_recibo_original_tras_otro_abono(string modo)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var a = await f.VentaAsync(); var b = await f.VentaAsync();
        LiquidarAhoraResponse original, otro;
        await using (var db = f.Abrir()) original = await f.EjecutarAsync(db, a, modo); // response deliberately discarded by the caller
        await using (var db = f.Abrir()) otro = await f.EjecutarAsync(db, b, "normal");
        await using (var db = f.Abrir())
        {
            Assert.Equal(original, await f.EjecutarAsync(db, a, modo));
            Assert.Equal(original, await f.Disponibilidad(db).ObtenerLiquidacionAsync(a.Disponibilidad, f.Comercio));
            Assert.Equal(original, await f.Disponibilidad(db).ObtenerLiquidacionAsync(a.Disponibilidad));
            var legacy = await new LiquidacionComercioService(db).ObtenerLiquidacionAsync(a.Venta);
            Assert.Equal(original.IdTransaccionLedger, legacy!.IdTransaccionLedger);
            Assert.Equal(original.ValorNetoLiberado, legacy.ValorNeto);
        }
        await f.AssertAplicacionesAsync(2, original.ValorNetoLiberado + otro.ValorNetoLiberado);
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("anticipada")]
    [InlineData("legacy")]
    [InlineData("automatica")]
    public async Task Rollback_antes_commit_revierte_venta_saldo_ledger_y_recibo_permite_reintento(string modo)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var a = await f.VentaAsync();
        await using (var db = f.Abrir(new FallarCommit()))
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.EjecutarAsync(db, a, modo));
        await f.AssertAplicacionesAsync(0, 0m);
        await using (var db = f.Abrir())
        {
            Assert.Null(await f.Disponibilidad(db).ObtenerLiquidacionAsync(a.Disponibilidad));
            Assert.Equal("CONTINGENCIA", await db.VentasQr.Where(x => x.IdVentaQr == a.Venta).Select(x => x.Estado).SingleAsync());
            Assert.Equal("NO_DISPONIBLE", await db.ComercioVentasQrDisponibilidad.Where(x => x.IdDisponibilidad == a.Disponibilidad).Select(x => x.Estado).SingleAsync());
            var r = await f.EjecutarAsync(db, a, modo);
            await f.AssertAplicacionesAsync(1, r.ValorNetoLiberado);
        }
    }

    [Theory]
    [InlineData("legacy", true)]
    [InlineData("legacy", false)]
    [InlineData("automatica", true)]
    [InlineData("automatica", false)]
    public async Task Fallo_SaveChanges_no_contamina_la_siguiente_venta_del_mismo_contexto_y_permite_reintento(
        string modo, bool antesDelPrimerLedger)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var ventas = new[] { await f.VentaAsync(), await f.VentaAsync() };
        var fallo = new FallarSaveUnaVez(antesDelPrimerLedger);
        VentaPrueba fallida;
        decimal abonoConfirmado;
        await using (var db = f.Abrir(fallo))
        {
            if (modo == "automatica")
            {
                var lote = new ComercioLiquidacionAutomaticaService(db, f.Disponibilidad(db),
                    NullLogger<ComercioLiquidacionAutomaticaService>.Instance);
                var resultado = await lote.LiquidarVentasVencidasAsync(
                    DateTime.UtcNow.AddDays(4), f.Aliado, actorId: f.Usuario);
                var error = Assert.Single(resultado.Errores);
                fallida = Assert.Single(ventas, venta => venta.Venta == error.IdVentaQr);
                Assert.Equal(fallida.Disponibilidad, error.IdDisponibilidad);
                Assert.Equal(1, resultado.CantidadProcesadas);
                var confirmada = Assert.Single(resultado.Procesadas);
                Assert.Contains(ventas, venta => venta.Venta == confirmada.IdVentaQr
                    && venta.Disponibilidad == confirmada.IdDisponibilidad);
                Assert.NotEqual(fallida.Venta, confirmada.IdVentaQr);
                abonoConfirmado = confirmada.ValorNeto;
            }
            else
            {
                fallida = ventas[0];
                await Assert.ThrowsAsync<InvalidOperationException>(() => f.EjecutarAsync(db, fallida, modo));
                var confirmada = await f.EjecutarAsync(db, ventas[1], modo);
                Assert.Equal(ventas[1].Venta, confirmada.IdVentaQr);
                abonoConfirmado = confirmada.ValorNetoLiberado;
            }
            Assert.True(fallo.Ejecutado);
            Assert.Equal(antesDelPrimerLedger ? 1 : 0, fallo.HeadersAddedAlFallar);
            Assert.Equal(antesDelPrimerLedger ? 0 : 1, fallo.WalletMovimientosAddedAlFallar);
        }
        await f.AssertVentaPendienteSinAplicacionAsync(fallida);
        await f.AssertAplicacionesAsync(1, abonoConfirmado);
        await using (var nuevo = f.Abrir())
        {
            var recuperada = await f.EjecutarAsync(nuevo, fallida, modo);
            Assert.Equal(fallida.Venta, recuperada.IdVentaQr);
            await f.AssertAplicacionesAsync(2, abonoConfirmado + recuperada.ValorNetoLiberado);
        }
    }

    [Fact]
    public async Task GET_exige_scope_vigente_y_titular_admin_recupera_sin_repetir_dinero()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var a = await f.VentaAsync();
        await using var db = f.Abrir(); var original = await f.EjecutarAsync(db, a, "anticipada");
        var controller = new ComercioDisponibilidadController(f.Disponibilidad(db), new(db, NullLogger<ComercioScopeService>.Instance));
        Identificar(controller, f.Usuario, "COMERCIO");
        Assert.IsType<OkObjectResult>(await controller.ObtenerLiquidacion(a.Disponibilidad, f.Comercio));
        Assert.IsType<ForbidResult>(await controller.ObtenerLiquidacion(a.Disponibilidad, f.Comercio + 1_000_000));
        Assert.IsType<NotFoundObjectResult>(await controller.ObtenerLiquidacion(a.Disponibilidad + 1_000_000, f.Comercio));
        var vinculo = await db.ComercioUsuarios.SingleAsync(x => x.IdUsuario == f.Usuario); vinculo.Estado = "INACTIVO"; await db.SaveChangesAsync(); db.ChangeTracker.Clear();
        Assert.IsType<ForbidResult>(await controller.ObtenerLiquidacion(a.Disponibilidad, f.Comercio));
        var admin = new ComerciosAliadosController(null!, f.Disponibilidad(db), null!, null!);
        Identificar(admin, f.Usuario, "ADMIN_XPAY");
        var result = Assert.IsType<OkObjectResult>(await admin.ObtenerLiquidacionDisponibilidad(a.Disponibilidad));
        var data = JsonSerializer.SerializeToElement(result.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web)).GetProperty("data");
        Assert.Equal(original.IdTransaccionLedger, data.GetProperty("idTransaccionLedger").GetInt64());
        Assert.Contains("ADMIN_XPAY", typeof(ComerciosAliadosController).GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>().Single().Roles!);
        Assert.Contains("ADMIN_XPAY", typeof(ComerciosController).GetMethod(nameof(ComerciosController.ObtenerLiquidacionVenta))!.GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>().Single().Roles!);
        await f.AssertAplicacionesAsync(1, original.ValorNetoLiberado);
    }

    [Fact]
    public async Task Lote_automatico_y_repeticion_no_reliquidan_ventas_ya_confirmadas()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var a = await f.VentaAsync(); var b = await f.VentaAsync();
        await using var db = f.Abrir(); var auto = new ComercioLiquidacionAutomaticaService(db, f.Disponibilidad(db), NullLogger<ComercioLiquidacionAutomaticaService>.Instance);
        var r = await auto.LiquidarVentasVencidasAsync(DateTime.UtcNow.AddDays(4), f.Aliado, actorId: f.Usuario);
        Assert.Equal(2, r.CantidadProcesadas); Assert.Empty(r.Errores);
        var retry = await auto.LiquidarVentasVencidasAsync(DateTime.UtcNow.AddDays(4), f.Aliado, actorId: f.Usuario);
        Assert.Equal(0, retry.CantidadProcesadas); Assert.Empty(retry.Errores);
        await f.AssertAplicacionesAsync(2, 1928.6m);
    }

    [Fact]
    public async Task Historial_sin_recibo_o_comprobante_corrupto_falla_cerrado_sin_reabono()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var a = await f.VentaAsync();
        await using var db = f.Abrir(); var original = await f.EjecutarAsync(db, a, "normal");
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.comercio_liquidaciones_venta SET comprobante_json=N'{{}}' WHERE id_venta_qr={a.Venta}");
        await Assert.ThrowsAsync<ComercioLiquidacionNoDisponibleException>(() => f.Disponibilidad(db).ObtenerLiquidacionAsync(a.Disponibilidad));
        await Assert.ThrowsAsync<ComercioLiquidacionNoDisponibleException>(() => f.EjecutarAsync(db, a, "legacy"));
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE dbo.comercio_liquidaciones_venta WHERE id_venta_qr={a.Venta}");
        await Assert.ThrowsAsync<ComercioLiquidacionNoDisponibleException>(() => f.EjecutarAsync(db, a, "normal"));
        Assert.Equal(1000m + original.ValorNetoLiberado, await db.WalletSaldos.AsNoTracking().Where(x => x.IdWallet == f.Wallet).Select(x => x.SaldoDisponible).SingleAsync());
        Assert.Equal(1, await db.WalletMovimientos.CountAsync(x => x.IdWallet == f.Wallet));
    }

    [Fact]
    public async Task DDL_061_repetible_conserva_recibo_y_rechaza_ledger_historico_duplicado_sin_repararlo()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var a = await f.VentaAsync();
        await using var db = f.Abrir(); var original = await f.EjecutarAsync(db, a, "normal");
        var root = new DirectoryInfo(AppContext.BaseDirectory); while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "database"))) root = root.Parent;
        Assert.NotNull(root); var ddl = await File.ReadAllTextAsync(Path.Combine(root!.FullName, "database", "061_comercio_liquidacion_continuidad.sql"));
        async Task Aplicar() { foreach (var batch in Regex.Split(ddl, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)) if (!string.IsNullOrWhiteSpace(batch)) await db.Database.ExecuteSqlRawAsync(batch); }
        await Aplicar(); Assert.Equal(original, await f.Disponibilidad(db).ObtenerLiquidacionAsync(a.Disponibilidad));
        // Simulates irreconcilable pre-existing accounting, without modifying a real sale or dropping a guard.
        db.LedgerTransacciones.Add(new() { IdUnidadNegocio = 1, TipoTransaccion = "LIQUIDACION_QR", ReferenciaTipo = "ventas_qr",
            ReferenciaId = a.Venta, ValorTotal = 964.3m, Estado = "REGISTRADA", CreadoPor = f.Usuario, FechaTransaccion = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var ex = await Assert.ThrowsAsync<SqlException>(Aplicar); Assert.Equal(51061, ex.Number);
        Assert.Equal(2, await db.LedgerTransacciones.CountAsync(x => x.CreadoPor == f.Usuario));
        await Assert.ThrowsAsync<ComercioLiquidacionNoDisponibleException>(() => f.Disponibilidad(db).ObtenerLiquidacionAsync(a.Disponibilidad));
        Assert.Equal(1964.3m, await db.WalletSaldos.AsNoTracking().Where(x => x.IdWallet == f.Wallet).Select(x => x.SaldoDisponible).SingleAsync());
    }

    [Fact]
    public async Task Legacy_sin_disponibilidad_replay_y_GET_retornan_liquidacion_original_sin_otro_abono()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var a = await f.VentaAsync();
        LiquidacionComercio original;
        await using (var db = f.Abrir())
        {
            await db.ComercioVentasQrDisponibilidad.Where(x => x.IdDisponibilidad == a.Disponibilidad).ExecuteDeleteAsync();
            original = await new LiquidacionComercioService(db).LiquidarVentaQrAsync(new() { IdVentaQr = a.Venta, CreadoPor = f.Usuario });
        }
        await using (var db = f.Abrir())
        {
            var svc = new LiquidacionComercioService(db);
            var replay = await svc.LiquidarVentaQrAsync(new() { IdVentaQr = a.Venta, CreadoPor = f.Usuario, Observacion = "reintento" });
            Assert.Equal(JsonSerializer.Serialize(original), JsonSerializer.Serialize(replay));
            Assert.Equal(JsonSerializer.Serialize(original), JsonSerializer.Serialize(await svc.ObtenerLiquidacionAsync(a.Venta)));
        }
        await f.AssertAplicacionesAsync(1, original.ValorNeto);
    }

    [Fact]
    public async Task Unicidad_durable_por_venta_rechaza_segundo_registro_incluso_fuera_del_helper()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var a = await f.VentaAsync();
        await using var db = f.Abrir(); var original = await f.EjecutarAsync(db, a, "normal");
        var ex = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT dbo.comercio_liquidaciones_venta
              (id_venta_qr,id_comercio,id_wallet,id_disponibilidad,id_transaccion_ledger,comprobante_json,fecha_aplicacion)
            SELECT id_venta_qr,id_comercio,id_wallet,id_disponibilidad,id_transaccion_ledger,comprobante_json,fecha_aplicacion
            FROM dbo.comercio_liquidaciones_venta WHERE id_venta_qr={a.Venta}
            """));
        Assert.Contains(ex.Number, new[] { 2601, 2627 });
        await f.AssertAplicacionesAsync(1, original.ValorNetoLiberado);
    }

    [Theory]
    [InlineData("detalle")]
    [InlineData("ledger")]
    [InlineData("pk")]
    public async Task DDL_061_no_repara_indice_ausente_en_esquema_existente_y_no_modifica_dinero(string garantia)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var a = await f.VentaAsync();
        LiquidarAhoraResponse original;
        await using (var db = f.Abrir()) original = await f.EjecutarAsync(db, a, "normal");
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "database"))) root = root.Parent;
        Assert.NotNull(root);
        var ddl = await File.ReadAllTextAsync(Path.Combine(root!.FullName, "database", "061_comercio_liquidacion_continuidad.sql"));
        await using (var db = f.Abrir())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            // Only this ephemeral transaction sees the missing index. XACT_ABORT
            // restores the original schema as well as all data after rejection.
            var cambio = garantia switch
            {
                "detalle" => "DROP INDEX uq_liqdet_venta_continuidad ON dbo.liquidacion_comercio_detalle",
                "ledger" => "ALTER TABLE dbo.comercio_liquidaciones_venta DROP CONSTRAINT uq_comercio_liquidacion_ledger",
                _ => "ALTER TABLE dbo.comercio_liquidaciones_venta DROP CONSTRAINT pk_comercio_liquidacion_venta"
            };
            await db.Database.ExecuteSqlRawAsync(cambio);
            async Task Aplicar()
            {
                foreach (var batch in Regex.Split(ddl, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    if (!string.IsNullOrWhiteSpace(batch)) await db.Database.ExecuteSqlRawAsync(batch);
            }
            var ex = await Assert.ThrowsAsync<SqlException>(Aplicar); Assert.Equal(51062, ex.Number);
        }
        await using (var db = f.Abrir())
            Assert.Equal(original, await f.Disponibilidad(db).ObtenerLiquidacionAsync(a.Disponibilidad));
        await f.AssertAplicacionesAsync(1, original.ValorNetoLiberado);
    }

    private static void Identificar(ControllerBase c, long user, string role) => c.ControllerContext = new()
    { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("idUsuario", user.ToString()), new Claim(ClaimTypes.Role, role) }, "synthetic")) } };

    private sealed class PausarCommit : DbTransactionInterceptor
    {
        public TaskCompletionSource Llego { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continuar { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken ct = default)
        { Llego.TrySetResult(); await Continuar.Task.WaitAsync(ct); return result; }
    }
    private sealed class FallarCommit : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken ct = default) => throw new InvalidOperationException("Falla sintética anterior al COMMIT.");
    }
    private sealed class FallarSaveUnaVez(bool antesDelPrimerLedger) : SaveChangesInterceptor
    {
        public bool Ejecutado { get; private set; }
        public int HeadersAddedAlFallar { get; private set; }
        public int WalletMovimientosAddedAlFallar { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (Ejecutado || eventData.Context is not XpayDbContext db) return new(result);
            var headers = db.ChangeTracker.Entries<LedgerTransaccion>()
                .Count(entry => entry.State == EntityState.Added
                    && entry.Entity.TipoTransaccion is "LIQUIDACION_QR" or "LIBERACION_DISPONIBILIDAD_QR");
            var movimientos = db.ChangeTracker.Entries<WalletMovimiento>()
                .Count(entry => entry.State == EntityState.Added
                    && entry.Entity.TipoMovimiento is "LIQUIDACION_QR_ENTRADA" or "LIBERACION_QR_ENTRADA");
            if (antesDelPrimerLedger ? headers == 0 : movimientos == 0) return new(result);
            Ejecutado = true;
            HeadersAddedAlFallar = headers;
            WalletMovimientosAddedAlFallar = movimientos;
            throw new InvalidOperationException("Falla sintética única antes de guardar la liquidación.");
        }
    }
    private sealed record VentaPrueba(long Venta, long Disponibilidad);
    private sealed class Fixture(string connection) : IAsyncDisposable
    {
        private readonly BrebContinuidadFixture actor = new(connection);
        public long Usuario => actor.Usuario;
        public long Comercio { get; private set; }
        public long Wallet { get; private set; }
        public long Aliado { get; private set; }
        private long tienda, qr;
        public XpayDbContext Abrir(params IInterceptor[] interceptors) => new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(connection).AddInterceptors(interceptors).Options);
        public ComercioDisponibilidadService Disponibilidad(XpayDbContext db) => new(db, NullLogger<ComercioDisponibilidadService>.Instance);
        public async Task CrearAsync()
        {
            await actor.SembrarAsync(); await using var db = Abrir(); var now = DateTime.UtcNow;
            var c = new Comercio { IdUnidadNegocio = 1, NombreComercial = "Liquidación sintética COM01", Estado = "ACTIVO", FechaCreacion = now }; db.Comercios.Add(c); await db.SaveChangesAsync(); Comercio = c.IdComercio;
            var w = new Wallet { IdUnidadNegocio = 1, IdComercio = Comercio, TipoWallet = "COMERCIO", NombreWallet = "COM01 sintética", Estado = "ACTIVA", FechaCreacion = now }; db.Wallets.Add(w); await db.SaveChangesAsync(); Wallet = w.IdWallet;
            c.IdWalletComercio = Wallet; db.WalletSaldos.Add(new() { IdWallet = Wallet, SaldoDisponible = 1000m, FechaActualizacion = now });
            var a = new ComercioAliado { IdComercioExistente = Comercio, RazonSocial = "COM01 sintética", NombreComercial = "COM01", Nit = "COM01-" + Guid.NewGuid().ToString("N"), TipoPersona = "JURIDICA", Estado = "ACTIVO", FechaSolicitud = now, CreatedAt = now }; db.ComerciosAliados.Add(a); await db.SaveChangesAsync(); Aliado = a.IdComercioAliado;
            db.ComercioUsuarios.Add(new() { IdComercioAliado = Aliado, IdComercioExistente = Comercio, IdUsuario = Usuario, RolComercio = "ADMIN_COMERCIO", Estado = "ACTIVO", CreatedAt = now });
            var t = new ComercioTienda { IdComercio = Comercio, NombreTienda = "Tienda sintética", Estado = "ACTIVO", FechaCreacion = now }; db.ComercioTiendas.Add(t); await db.SaveChangesAsync(); tienda = t.IdTienda;
            var q = new QrComercio { IdComercio = Comercio, IdTienda = tienda, CodigoQr = "COM01-" + Guid.NewGuid().ToString("N"), Estado = "ACTIVO", FechaCreacion = now }; db.QrComercios.Add(q); await db.SaveChangesAsync(); qr = q.IdQr;
            db.XpayParametrosLiquidacionAnticipada.Add(new() { IdComercioAliado = Aliado, DiasFaltantes = 0, PorcentajeDescuento = 2m, AplicaIva = true, PorcentajeIva = 19m, Estado = "ACTIVO", CreatedAt = now }); await db.SaveChangesAsync();
        }
        public async Task<VentaPrueba> VentaAsync()
        {
            await using var db = Abrir(); var now = DateTime.UtcNow;
            var v = new VentaQr { IdUnidadNegocio = 1, IdComercio = Comercio, IdTienda = tienda, IdQr = qr, IdWalletUsuario = actor.Wallet,
                ValorBruto = 1000m, ValorComision = 30m, ValorIvaComision = 5.7m, ValorNetoComercio = 964.3m, Estado = "CONTINGENCIA", FechaVenta = now };
            db.VentasQr.Add(v); await db.SaveChangesAsync();
            var d = new ComercioVentaQrDisponibilidad { IdVentaQr = v.IdVentaQr, IdComercioAliado = Aliado, IdComercioExistente = Comercio, IdWalletComercio = Wallet,
                ValorBruto = 1000m, DiasDisponibilidad = 2, PorcentajeDescuento = 3m, ValorDescuento = 30m, AplicaIvaConvenio = true, PorcentajeIvaConvenio = 19m,
                ValorIvaConvenio = 5.7m, ValorNetoProgramado = 964.3m, FechaVenta = now, FechaDisponibleProgramada = now.AddDays(2), Estado = "NO_DISPONIBLE", CreatedAt = now };
            db.ComercioVentasQrDisponibilidad.Add(d); await db.SaveChangesAsync(); return new(v.IdVentaQr, d.IdDisponibilidad);
        }
        public async Task<LiquidarAhoraResponse> EjecutarAsync(XpayDbContext db, VentaPrueba v, string modo)
        {
            var svc = Disponibilidad(db);
            if (modo == "legacy")
            {
                var r = await new LiquidacionComercioService(db).LiquidarVentaQrAsync(new() { IdVentaQr = v.Venta, CreadoPor = Usuario });
                Assert.True(r.IdLiquidacion > 0);
                var d = await svc.ObtenerLiquidacionAsync(v.Disponibilidad, Comercio); Assert.NotNull(d);
                Assert.Equal(r.IdTransaccionLedger, d!.IdTransaccionLedger); return d;
            }
            return modo switch { "normal" => await svc.LiberarManualAsync(v.Disponibilidad, Usuario),
                "anticipada" => await svc.LiquidarAhoraAsync(v.Disponibilidad, Comercio, Usuario),
                "automatica" => await svc.LiquidarAutomaticaAsync(v.Disponibilidad, Usuario), _ => throw new ArgumentException(modo) };
        }
        public async Task AssertAplicacionesAsync(int count, decimal abono)
        {
            await using var db = Abrir(); Assert.Equal(1000m + abono, await db.WalletSaldos.AsNoTracking().Where(x => x.IdWallet == Wallet).Select(x => x.SaldoDisponible).SingleAsync());
            Assert.Equal(count, await db.WalletMovimientos.CountAsync(x => x.IdWallet == Wallet));
            Assert.Equal(count, await db.LiquidacionesComercios.CountAsync(x => x.IdComercio == Comercio));
            Assert.Equal(count, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM dbo.comercio_liquidaciones_venta WHERE id_comercio={0}", Comercio).SingleAsync());
            var ventas = await db.VentasQr.Where(venta => venta.IdComercio == Comercio).Select(venta => venta.IdVentaQr).ToArrayAsync();
            var disponibilidades = await db.ComercioVentasQrDisponibilidad.Where(d => d.IdComercioExistente == Comercio)
                .Select(d => d.IdDisponibilidad).ToArrayAsync();
            Assert.Equal(count, await db.LedgerTransacciones.CountAsync(t => t.ReferenciaId.HasValue
                && (t.TipoTransaccion == "LIQUIDACION_QR" && t.ReferenciaTipo == "ventas_qr" && ventas.Contains(t.ReferenciaId.Value)
                    || t.TipoTransaccion == "LIBERACION_DISPONIBILIDAD_QR" && t.ReferenciaTipo == "comercio_ventas_qr_disponibilidad"
                        && disponibilidades.Contains(t.ReferenciaId.Value))));
            Assert.Equal(count, await db.LiquidacionComercioDetalles.CountAsync(detalle => ventas.Contains(detalle.IdVentaQr)));
            var ids = await db.LiquidacionesComercios.Where(x => x.IdComercio == Comercio).Select(x => x.IdTransaccionLedger).ToArrayAsync();
            foreach (var id in ids)
            {
                var mov = await db.LedgerMovimientos.Where(x => x.IdTransaccionLedger == id).ToListAsync();
                Assert.NotEmpty(mov);
                Assert.Equal(mov.Where(x => x.Naturaleza == "D").Sum(x => x.Valor), mov.Where(x => x.Naturaleza == "C").Sum(x => x.Valor));
            }
        }
        public async Task AssertVentaPendienteSinAplicacionAsync(VentaPrueba venta)
        {
            await using var db = Abrir();
            var pendiente = await db.VentasQr.AsNoTracking().SingleAsync(x => x.IdVentaQr == venta.Venta);
            Assert.Equal("CONTINGENCIA", pendiente.Estado); Assert.Null(pendiente.IdTransaccionLiquidacion);
            var disponibilidad = await db.ComercioVentasQrDisponibilidad.AsNoTracking()
                .SingleAsync(x => x.IdDisponibilidad == venta.Disponibilidad);
            Assert.Equal("NO_DISPONIBLE", disponibilidad.Estado); Assert.Null(disponibilidad.IdTransaccionLedgerLiberacion);
            Assert.Null(disponibilidad.ValorNetoLiberado);
            Assert.Equal(0, await db.LedgerTransacciones.CountAsync(t =>
                t.TipoTransaccion == "LIQUIDACION_QR" && t.ReferenciaTipo == "ventas_qr" && t.ReferenciaId == venta.Venta
                || t.TipoTransaccion == "LIBERACION_DISPONIBILIDAD_QR" && t.ReferenciaTipo == "comercio_ventas_qr_disponibilidad"
                    && t.ReferenciaId == venta.Disponibilidad));
            Assert.Equal(0, await db.LedgerMovimientos.CountAsync(m => m.ReferenciaTipo == "ventas_qr" && m.ReferenciaId == venta.Venta));
            Assert.Equal(0, await db.WalletMovimientos.CountAsync(m => m.ReferenciaTipo == "ventas_qr" && m.ReferenciaId == venta.Venta));
            Assert.Equal(0, await db.LiquidacionComercioDetalles.CountAsync(d => d.IdVentaQr == venta.Venta));
            Assert.Equal(0, await db.Database.SqlQueryRaw<int>(
                "SELECT COUNT(*) AS Value FROM dbo.comercio_liquidaciones_venta WHERE id_venta_qr={0}", venta.Venta).SingleAsync());
            Assert.Null(await Disponibilidad(db).ObtenerLiquidacionAsync(venta.Disponibilidad));
        }
        public async ValueTask DisposeAsync()
        {
            await using (var db = Abrir())
            {
                if (Comercio > 0)
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"DELETE dbo.comercio_liquidaciones_venta WHERE id_comercio={Comercio}");
                    var ventas = await db.VentasQr.Where(v => v.IdComercio == Comercio).Select(v => v.IdVentaQr).ToArrayAsync();
                    await db.LiquidacionComercioDetalles.Where(x => ventas.Contains(x.IdVentaQr)).ExecuteDeleteAsync();
                    await db.LiquidacionesComercios.Where(x => x.IdComercio == Comercio).ExecuteDeleteAsync();
                    await db.ComercioVentasQrDisponibilidad.Where(x => x.IdComercioExistente == Comercio).ExecuteDeleteAsync();
                    await db.WalletMovimientos.Where(x => x.IdWallet == Wallet).ExecuteDeleteAsync();
                    await db.VentasQr.Where(x => x.IdComercio == Comercio).ExecuteDeleteAsync();
                    await db.QrComercios.Where(x => x.IdQr == qr).ExecuteDeleteAsync(); await db.ComercioTiendas.Where(x => x.IdTienda == tienda).ExecuteDeleteAsync();
                    await db.XpayParametrosLiquidacionAnticipada.Where(x => x.IdComercioAliado == Aliado).ExecuteDeleteAsync();
                    await db.ComercioUsuarios.Where(x => x.IdUsuario == Usuario).ExecuteDeleteAsync();
                    await db.ComerciosAliados.Where(x => x.IdComercioAliado == Aliado).ExecuteDeleteAsync();
                    await db.Comercios.Where(x => x.IdComercio == Comercio).ExecuteUpdateAsync(s => s.SetProperty(x => x.IdWalletComercio, (long?)null));
                    await db.WalletSaldos.Where(x => x.IdWallet == Wallet).ExecuteDeleteAsync(); await db.Wallets.Where(x => x.IdWallet == Wallet).ExecuteDeleteAsync();
                    await db.Comercios.Where(x => x.IdComercio == Comercio).ExecuteDeleteAsync();
                }
            }
            await actor.DisposeAsync();
        }
    }
}
