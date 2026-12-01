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
                var result = await new PagoQrService(db, NullLogger<PagoQrService>.Instance).PagarQrAsync(origen.Wallet, origen.Usuario, Key,
                    new PagoQrRequest { CodigoQr = code.CodigoQr, Valor = 100m, Descripcion = "Pago QR sintético de continuidad" });
                Recibo = result.Data; Ledger = result.Data.IdTransaccion;
            }
            var row = await db.WalletIdempotencias.SingleAsync(i => i.IdUsuario == Usuario && i.IdempotencyKey == Key);
            var node = JsonNode.Parse(row.RespuestaDataJson!)!.AsObject(); node["datoExtra"] = "synthetic-not-public";
            row.RespuestaDataJson = node.ToJsonString(); await db.SaveChangesAsync();
        }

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
