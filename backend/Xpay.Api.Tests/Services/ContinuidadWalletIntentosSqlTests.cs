using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Controllers;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Real operation services and disposable SQL, exclusively synthetic actors.
// Recovery must prove an already applied local operation. No bank or provider.
[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class ContinuidadWalletIntentosSqlTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("transferencia")]
    [InlineData("qr")]
    public async Task GET_propio_reproduce_el_recibo_del_servicio_real_sin_nuevos_efectos_y_otro_actor_no_accede(string tipo)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new ReceiptFixture(cs); await f.CrearAsync(tipo);
        await using var db = f.Abrir();
        var api = Controller(db, f.Usuario);
        var json = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(await api.Obtener(tipo, f.Key)).Value, Web);
        Assert.True(json.GetProperty("success").GetBoolean());
        Assert.Equal(JsonSerializer.Serialize(f.Recibo, Web), json.GetProperty("data").GetRawText());
        Assert.DoesNotContain("datoExtra", json.GetRawText());
        Assert.IsType<NotFoundObjectResult>(await Controller(db, f.OtroUsuario).Obtener(tipo, f.Key));
        Assert.IsType<NotFoundObjectResult>(await api.Obtener(tipo, Guid.NewGuid()));
        Assert.IsType<NotFoundObjectResult>(await api.Obtener("endpoint-no-permitido", f.Key));
        Assert.IsType<NotFoundObjectResult>(await api.Obtener(tipo == "qr" ? "transferencia" : "qr", f.Key));
        Assert.Equal(900m, await db.WalletSaldos.Where(s => s.IdWallet == f.Wallet).Select(s => s.SaldoDisponible).SingleAsync());
        Assert.Equal(1, await db.LedgerTransacciones.CountAsync(t => t.CreadoPor == f.Usuario));
        Assert.Equal(tipo == "qr" ? 1 : 2, await db.WalletMovimientos.CountAsync(m => m.IdTransaccionLedger == f.Ledger));
        Assert.Equal(IdempotencyStore.ExpiracionFinanciera,
            await db.WalletIdempotencias.Where(i => i.IdUsuario == f.Usuario && i.IdempotencyKey == f.Key).Select(i => i.FechaExpiracion).SingleAsync());
    }

    [Theory]
    [InlineData("transferencia", "recurso")]
    [InlineData("transferencia", "ledger")]
    [InlineData("transferencia", "json")]
    [InlineData("transferencia", "wallet")]
    [InlineData("transferencia", "ledgerInexistente")]
    [InlineData("transferencia", "movOrigen")]
    [InlineData("transferencia", "movDestino")]
    [InlineData("qr", "recurso")]
    [InlineData("qr", "ledger")]
    [InlineData("qr", "json")]
    [InlineData("qr", "wallet")]
    [InlineData("qr", "estado")]
    [InlineData("qr", "ledgerInexistente")]
    [InlineData("qr", "movOrigen")]
    [InlineData("qr", "ventaInexistente")]
    public async Task Recibo_corrupto_o_sin_efecto_financiero_congruente_devuelve_503(string tipo, string campo)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new ReceiptFixture(cs); await f.CrearAsync(tipo);
        await using var db = f.Abrir();
        var row = await db.WalletIdempotencias.SingleAsync(i => i.IdUsuario == f.Usuario && i.IdempotencyKey == f.Key);
        var node = JsonNode.Parse(row.RespuestaDataJson!)!.AsObject();
        const long inexistente = long.MaxValue - 50;
        switch (campo)
        {
            case "recurso": row.IdRecurso += 100; break;
            case "ledger": row.IdTransaccionLedger += 100; break;
            case "json": row.RespuestaDataJson = "{broken-synthetic-json"; break;
            case "wallet": node[tipo == "qr" ? "IdWalletUsuario" : "IdWalletOrigen"] = inexistente; break;
            case "estado": node["Estado"] = "RECHAZADA"; break;
            case "ledgerInexistente":
                row.IdTransaccionLedger = inexistente; node["IdTransaccion"] = inexistente;
                if (tipo == "transferencia") row.IdRecurso = inexistente;
                break;
            case "movOrigen":
            case "movDestino":
                var wallet = campo == "movOrigen" ? f.Wallet : f.WalletDestino;
                await db.WalletMovimientos.Where(m => m.IdTransaccionLedger == f.Ledger && m.IdWallet == wallet)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.Estado, "SYNTHETIC_OMITTED"));
                break;
            case "ventaInexistente": row.IdRecurso = inexistente; node["IdVentaQr"] = inexistente; break;
        }
        if (campo != "json") row.RespuestaDataJson = node.ToJsonString();
        await db.SaveChangesAsync();
        Assert.Equal(503, Assert.IsType<ObjectResult>(await Controller(db, f.Usuario).Obtener(tipo, f.Key)).StatusCode);
        Assert.Equal(900m, await db.WalletSaldos.Where(s => s.IdWallet == f.Wallet).Select(s => s.SaldoDisponible).SingleAsync());
        Assert.Equal(1, await db.LedgerTransacciones.CountAsync(t => t.CreadoPor == f.Usuario));
    }

    [Theory]
    [InlineData("transferencia")]
    [InlineData("qr")]
    public async Task Fila_EN_PROCESO_no_se_confunde_con_pago_confirmado(string tipo)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new ReceiptFixture(cs); await f.CrearAsync(tipo);
        await using var db = f.Abrir();
        await db.WalletIdempotencias.Where(i => i.IdUsuario == f.Usuario && i.IdempotencyKey == f.Key)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.Estado, "EN_PROCESO"));
        Assert.IsType<NotFoundObjectResult>(await Controller(db, f.Usuario).Obtener(tipo, f.Key));
    }

    [Fact]
    public void Ruta_de_recuperacion_exige_autenticacion_y_KYC_sin_PIN_ni_operacion_financiera()
    {
        var type = typeof(WalletIntentosController); var method = type.GetMethod(nameof(WalletIntentosController.Obtener))!;
        Assert.Contains(type.GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>(), a => a.Policy == "KycAprobado");
        Assert.NotEmpty(method.GetCustomAttributes(typeof(HttpGetAttribute), true));
        Assert.Empty(method.GetCustomAttributes(typeof(RequierePinTransaccionalAttribute), true));
        Assert.Empty(method.GetCustomAttributes(typeof(OperacionFinancieraAttribute), true));
    }

    [Theory]
    [InlineData("transferencia")]
    [InlineData("qr")]
    public async Task Contexto_ya_rastreado_no_sobrescribe_otra_operacion_confirmada(string tipo)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new ReceiptFixture(cs); await f.CrearAsync(tipo);
        await using var obsoleto = f.Abrir();
        await obsoleto.WalletSaldos.Where(s => s.IdWallet == f.Wallet || s.IdWallet == f.WalletDestino).LoadAsync();
        await using (var fresco = f.Abrir()) await f.OperarAsync(fresco, tipo, Guid.NewGuid(), 200m);
        await f.OperarAsync(obsoleto, tipo, Guid.NewGuid(), 100m);
        await using var lectura = f.Abrir();
        Assert.Equal(600m, await lectura.WalletSaldos.Where(s => s.IdWallet == f.Wallet).Select(s => s.SaldoDisponible).SingleAsync());
        if (tipo == "transferencia")
            Assert.Equal(1400m, await lectura.WalletSaldos.Where(s => s.IdWallet == f.WalletDestino).Select(s => s.SaldoDisponible).SingleAsync());
        Assert.Equal(3, await lectura.LedgerTransacciones.CountAsync(t => t.CreadoPor == f.Usuario));
    }

    [Theory]
    [InlineData("transferencia")]
    [InlineData("qr")]
    public async Task Otra_familia_reserva_BreB_sin_perder_retenido_al_pagar_con_contexto_viejo(string tipo)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new ReceiptFixture(cs); await f.CrearAsync(tipo);
        await using var obsoleto = f.Abrir();
        await obsoleto.WalletSaldos.Where(s => s.IdWallet == f.Wallet).LoadAsync();
        await using (var fresco = f.Abrir())
            await f.ReservarBrebAsync(fresco, 200m);
        await f.OperarAsync(obsoleto, tipo, Guid.NewGuid(), 100m);
        await using var lectura = f.Abrir();
        var saldo = await lectura.WalletSaldos.SingleAsync(s => s.IdWallet == f.Wallet);
        Assert.Equal(600m, saldo.SaldoDisponible); Assert.Equal(200m, saldo.SaldoRetenido);
        Assert.Equal(3, await lectura.LedgerTransacciones.CountAsync(t => t.CreadoPor == f.Usuario));
    }

    [Fact]
    public async Task P2P_y_QR_concurrentes_comparten_saldo_sin_perder_debito_y_replay_no_repite()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new ReceiptFixture(cs); await f.CrearAsync("qr");
        var p2p = Guid.NewGuid(); var qr = Guid.NewGuid();
        await using var a = f.Abrir(); await using var b = f.Abrir();
        await a.WalletSaldos.Where(s => s.IdWallet == f.Wallet).LoadAsync();
        await b.WalletSaldos.Where(s => s.IdWallet == f.Wallet).LoadAsync();
        await Task.WhenAll(f.OperarAsync(a, "transferencia", p2p, 100m), f.OperarAsync(b, "qr", qr, 100m));
        await using var lectura = f.Abrir();
        await f.OperarAsync(lectura, "transferencia", p2p, 100m);
        await f.OperarAsync(lectura, "qr", qr, 100m);
        Assert.Equal(700m, await lectura.WalletSaldos.Where(s => s.IdWallet == f.Wallet).Select(s => s.SaldoDisponible).SingleAsync());
        Assert.Equal(1100m, await lectura.WalletSaldos.Where(s => s.IdWallet == f.WalletDestino).Select(s => s.SaldoDisponible).SingleAsync());
        Assert.Equal(3, await lectura.LedgerTransacciones.CountAsync(t => t.CreadoPor == f.Usuario));
    }

    [Theory]
    [InlineData("transferencia")]
    [InlineData("qr")]
    public async Task POST_replay_no_confirma_recibo_con_ledger_corrupto_y_no_vuelve_a_operar(string tipo)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new ReceiptFixture(cs); await f.CrearAsync(tipo);
        await using var db = f.Abrir();
        await db.WalletIdempotencias.Where(i => i.IdUsuario == f.Usuario && i.IdempotencyKey == f.Key)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.IdTransaccionLedger, (long?)long.MaxValue));
        await Assert.ThrowsAsync<Xpay.Api.Exceptions.IdempotencyUnavailableException>(() => f.OperarAsync(db, tipo, f.Key, 100m));
        Assert.Equal(900m, await db.WalletSaldos.Where(s => s.IdWallet == f.Wallet).Select(s => s.SaldoDisponible).SingleAsync());
        Assert.Equal(1, await db.LedgerTransacciones.CountAsync(t => t.CreadoPor == f.Usuario));
    }

    [Theory]
    [InlineData("transferencia")]
    [InlineData("qr")]
    public async Task Fracciones_que_SQL_redondearia_no_crean_intencion_ni_movimiento(string tipo)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new ReceiptFixture(cs); await f.CrearAsync(tipo);
        await using var db = f.Abrir(); var key = Guid.NewGuid();
        await Assert.ThrowsAsync<ArgumentException>(() => f.OperarAsync(db, tipo, key, 0.001m));
        Assert.False(await db.WalletIdempotencias.AnyAsync(i => i.IdUsuario == f.Usuario && i.IdempotencyKey == key));
        Assert.Equal(900m, await db.WalletSaldos.Where(s => s.IdWallet == f.Wallet).Select(s => s.SaldoDisponible).SingleAsync());
        Assert.Equal(1, await db.LedgerTransacciones.CountAsync(t => t.CreadoPor == f.Usuario));
    }

    [Theory]
    [InlineData("transferencia")]
    [InlineData("qr")]
    public async Task Rechazo_precommit_no_deja_reserva_y_misma_clave_puede_completar_despues(string tipo)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new ReceiptFixture(cs); await f.CrearAsync(tipo); var key = Guid.NewGuid();
        await using (var prep = f.Abrir())
            await prep.WalletSaldos.Where(s => s.IdWallet == f.Wallet).ExecuteUpdateAsync(s => s.SetProperty(x => x.SaldoDisponible, 0m));
        await using (var fallo = f.Abrir())
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.OperarAsync(fallo, tipo, key, 100m));
        await using (var prep = f.Abrir())
        {
            Assert.False(await prep.WalletIdempotencias.AnyAsync(i => i.IdUsuario == f.Usuario && i.IdempotencyKey == key));
            Assert.Equal(1, await prep.LedgerTransacciones.CountAsync(t => t.CreadoPor == f.Usuario));
            // Restore this synthetic fixture's funds after the failed attempt.
            await prep.WalletSaldos.Where(s => s.IdWallet == f.Wallet).ExecuteUpdateAsync(s => s.SetProperty(x => x.SaldoDisponible, 900m));
        }
        await using var ok = f.Abrir(); await f.OperarAsync(ok, tipo, key, 100m);
        Assert.Equal(800m, await ok.WalletSaldos.Where(s => s.IdWallet == f.Wallet).Select(s => s.SaldoDisponible).SingleAsync());
        Assert.Equal(2, await ok.LedgerTransacciones.CountAsync(t => t.CreadoPor == f.Usuario));
    }

    private static WalletIntentosController Controller(XpayDbContext db, long usuario) => new(db)
    {
        ControllerContext = new() { HttpContext = new DefaultHttpContext
            { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("idUsuario", usuario.ToString()) }, "synthetic")) } },
    };

    private sealed class ReceiptFixture(string connection) : IAsyncDisposable
    {
        private readonly BrebContinuidadFixture origen = new(connection), destino = new(connection);
        private long comercio, tienda, qr;
        public long Usuario => origen.Usuario;
        public long OtroUsuario => destino.Usuario;
        public long Wallet => origen.Wallet;
        public long WalletDestino => destino.Wallet;
        public Guid Key { get; } = Guid.NewGuid();
        public long Ledger { get; private set; }
        public object Recibo { get; private set; } = null!;
        private string? qrCodigo;
        public XpayDbContext Abrir() => origen.Abrir();

        public async Task CrearAsync(string tipo)
        {
            await origen.SembrarAsync(); await destino.SembrarAsync();
            await using var db = Abrir();
            if (tipo == "transferencia")
            {
                var username = await db.Usuarios.Where(u => u.IdUsuario == destino.Usuario).Select(u => u.NombreUsuario).SingleAsync();
                var result = await new WalletOperacionService(db, new DestinatarioWalletService(db))
                    .TransferirWalletAsync(origen.Wallet, origen.Usuario, Key, new TransferenciaWalletRequest
                    { IdWalletDestino = destino.Wallet, UsuarioDestinoEsperado = username, Valor = 100m, Descripcion = "Transferencia sintética de continuidad" });
                Recibo = result.Data; Ledger = result.Data.IdTransaccion;
            }
            else
            {
                var unit = await db.Wallets.Where(w => w.IdWallet == origen.Wallet).Select(w => w.IdUnidadNegocio).SingleAsync();
                var now = DateTime.UtcNow;
                var merchant = new Comercio { IdUnidadNegocio = unit, NombreComercial = "Comercio sintético de continuidad", Estado = "ACTIVO", FechaCreacion = now };
                db.Comercios.Add(merchant); await db.SaveChangesAsync(); comercio = merchant.IdComercio;
                var shop = new ComercioTienda { IdComercio = comercio, NombreTienda = "Tienda sintética", Estado = "ACTIVO", FechaCreacion = now };
                db.ComercioTiendas.Add(shop); await db.SaveChangesAsync(); tienda = shop.IdTienda;
                var code = new QrComercio { IdComercio = comercio, IdTienda = tienda, CodigoQr = "CONT-QR-" + Guid.NewGuid().ToString("N"), Estado = "ACTIVO", FechaCreacion = now };
                db.QrComercios.Add(code); await db.SaveChangesAsync(); qr = code.IdQr;
                qrCodigo = code.CodigoQr;
                var result = await new PagoQrService(db, NullLogger<PagoQrService>.Instance).PagarQrAsync(origen.Wallet, origen.Usuario, Key,
                    new PagoQrRequest { CodigoQr = code.CodigoQr, Valor = 100m, Descripcion = "Pago QR sintético de continuidad" });
                Recibo = result.Data; Ledger = result.Data.IdTransaccion;
            }
            var row = await db.WalletIdempotencias.SingleAsync(i => i.IdUsuario == Usuario && i.IdempotencyKey == Key);
            var node = JsonNode.Parse(row.RespuestaDataJson!)!.AsObject(); node["datoExtra"] = "synthetic-not-public";
            row.RespuestaDataJson = node.ToJsonString(); await db.SaveChangesAsync();
        }

        public async Task OperarAsync(XpayDbContext db, string tipo, Guid key, decimal valor)
        {
            if (tipo == "transferencia")
            {
                var username = await db.Usuarios.Where(u => u.IdUsuario == destino.Usuario).Select(u => u.NombreUsuario).SingleAsync();
                await new WalletOperacionService(db, new DestinatarioWalletService(db)).TransferirWalletAsync(Wallet, Usuario, key,
                    new() { IdWalletDestino = WalletDestino, UsuarioDestinoEsperado = username, Valor = valor, Descripcion = "Transferencia sintética de continuidad" });
            }
            else await new PagoQrService(db, NullLogger<PagoQrService>.Instance).PagarQrAsync(Wallet, Usuario, key,
                new() { CodigoQr = qrCodigo!, Valor = valor, Descripcion = "Pago QR sintético de continuidad" });
        }

        public async Task ReservarBrebAsync(XpayDbContext db, decimal valor) =>
            await origen.Servicio(db, new BrebContinuidadPaymentFake()).SolicitarRetiroRealAsync(origen.Persona, Usuario, valor, Guid.NewGuid());

        public async ValueTask DisposeAsync()
        {
            await using (var db = Abrir())
            {
                if (origen.Wallet > 0) await db.VentasQr.Where(v => v.IdWalletUsuario == origen.Wallet).ExecuteDeleteAsync();
                if (qr > 0) await db.QrComercios.Where(q => q.IdQr == qr).ExecuteDeleteAsync();
                if (tienda > 0) await db.ComercioTiendas.Where(t => t.IdTienda == tienda).ExecuteDeleteAsync();
                if (comercio > 0) await db.Comercios.Where(c => c.IdComercio == comercio).ExecuteDeleteAsync();
            }
            // Incoming wallet movement must disappear before the origin ledger.
            await destino.DisposeAsync(); await origen.DisposeAsync();
        }
    }
}
