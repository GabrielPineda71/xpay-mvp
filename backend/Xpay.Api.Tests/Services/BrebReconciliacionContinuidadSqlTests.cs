using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Controllers;
using Xpay.Api.Data;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Sólo SQL loopback efímero + Passport fake, con los guards de continuidad.
// No instancia HTTP/token ni admite Azure. Recorre el lote de Background
// y la misma consulta de servicio usada por el botón manual.
[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class BrebReconciliacionContinuidadSqlTests
{
    [Theory]
    [InlineData("monto", "SETTLED")]
    [InlineData("moneda", "SETTLED")]
    [InlineData("resolucion", "SETTLED")]
    [InlineData("cuenta", "SETTLED")]
    [InlineData("payment", "SETTLED")]
    [InlineData("monto", "REJECTED")]
    [InlineData("moneda", "REJECTED")]
    [InlineData("resolucion", "REJECTED")]
    [InlineData("cuenta", "REJECTED")]
    [InlineData("payment", "REJECTED")]
    public async Task Lote_respuesta_contradictoria_conserva_reserva_sin_asientos(string campo, string estado)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var provider = new BrebContinuidadPaymentFake();
        var retiro = await f.CrearEnviadoAsync(provider);
        provider.Estado(retiro.PassportPaymentId!, estado);
        provider.AlterarRespuestaConsulta = respuesta =>
        {
            CompletarRespuestaValida(respuesta, retiro);
            switch (campo)
            {
                case "monto": respuesta.Amount!.Value = 200m; break;
                case "moneda": respuesta.Amount!.Currency = "USD"; break;
                case "resolucion": respuesta.ResolutionId = "synthetic-other-resolution"; break;
                case "cuenta": respuesta.AccountId = "synthetic-other-account"; break;
                case "payment": respuesta.Id = "synthetic-other-payment"; break;
            }
        };
        await using (var db = f.Abrir())
        {
            var resultado = Assert.Single(await BrebPaymentReconciliationBatch.ProcesarLoteAsync(
                new[] { retiro }, f.Servicio(db, provider), NullLogger.Instance, CancellationToken.None));
            Assert.False(resultado.Exitoso);
            Assert.Equal(nameof(InvalidOperationException), resultado.ErrorTipo);
        }
        await AssertReservaSinCambios(f, retiro.IdBrebRetiro);
        Assert.Equal(1, provider.Creates); Assert.Equal(1, provider.Payments); Assert.Equal(1, provider.Retrieves);

        // El siguiente barrido válido puede reconciliar el MISMO pago:
        // no hace otro Create y no queda bloqueado por un cierre prematuro.
        provider.AlterarRespuestaConsulta = respuesta => CompletarRespuestaValida(respuesta, retiro);
        await using (var db = f.Abrir())
            Assert.True(Assert.Single(await BrebPaymentReconciliationBatch.ProcesarLoteAsync(
                new[] { retiro }, f.Servicio(db, provider), NullLogger.Instance, CancellationToken.None)).Exitoso);
        var foto = await f.FotoAsync(retiro.IdBrebRetiro);
        Assert.Equal(estado == "SETTLED" ? 900m : 1000m, foto.Disponible);
        Assert.Equal(0m, foto.Retenido);
        Assert.Equal(estado == "SETTLED" ? 1 : 0, foto.Liquidaciones);
        Assert.Equal(estado == "REJECTED" ? 1 : 0, foto.Rechazos);
        Assert.Equal(1, provider.Creates); Assert.Equal(1, provider.Payments); Assert.Equal(2, provider.Retrieves);
    }

    [Theory]
    [InlineData("SETTLED", null)]
    [InlineData("REJECTED", "B101")]
    [InlineData("REJECTED", "U106")]
    public async Task Lote_terminal_genuino_consultas_y_replay_GUID_aplican_una_sola_vez(string estado, string? errorCode)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var provider = new BrebContinuidadPaymentFake(); var key = Guid.NewGuid(); PassportBrebRetiro retiro;
        await using (var db = f.Abrir())
        {
            var inicial = Datos(await Api(f, db, provider, key).SolicitarRetiroReal(new() { Monto = 100m }));
            var id = inicial.GetProperty("idBrebRetiro").GetInt64();
            retiro = await db.PassportBrebRetiros.AsNoTracking().SingleAsync(r => r.IdBrebRetiro == id);
        }
        provider.Estado(retiro.PassportPaymentId!, estado);
        provider.AlterarRespuestaConsulta = respuesta => CompletarRespuestaValida(respuesta, retiro, errorCode);
        for (var i = 0; i < 2; i++)
        {
            await using var db = f.Abrir();
            Assert.True(Assert.Single(await BrebPaymentReconciliationBatch.ProcesarLoteAsync(
                new[] { retiro }, f.Servicio(db, provider), NullLogger.Instance, CancellationToken.None)).Exitoso);
        }
        var foto = await f.FotoAsync(retiro.IdBrebRetiro);
        Assert.Equal(estado == "SETTLED" ? 900m : 1000m, foto.Disponible);
        Assert.Equal(0m, foto.Retenido);
        Assert.Equal(estado == "SETTLED" ? 1 : 0, foto.Liquidaciones);
        Assert.Equal(estado == "REJECTED" ? 1 : 0, foto.Rechazos);
        await using (var db = f.Abrir())
        {
            var api = Api(f, db, provider, key);
            var replay = Datos(await api.SolicitarRetiroReal(new() { Monto = 100m }));
            Assert.Equal("true", api.Response.Headers["Idempotent-Replayed"].ToString());
            Assert.Equal(retiro.IdBrebRetiro, replay.GetProperty("idBrebRetiro").GetInt64());
            Assert.Equal(estado == "SETTLED" ? "LIQUIDADO" : "RECHAZADO", replay.GetProperty("estado").GetString());
            var recuperado = Datos(await api.GetIntentoRetiroReal(key));
            Assert.Equal(retiro.IdBrebRetiro, recuperado.GetProperty("idBrebRetiro").GetInt64());
            Assert.Equal(replay.GetProperty("estado").GetString(), recuperado.GetProperty("estado").GetString());
        }
        Assert.Equal(foto, await f.FotoAsync(retiro.IdBrebRetiro));
        await using var check = f.Abrir();
        var final = await check.PassportBrebRetiros.AsNoTracking().SingleAsync(r => r.IdBrebRetiro == retiro.IdBrebRetiro);
        Assert.Equal(retiro.PassportPaymentId, final.PassportPaymentId);
        Assert.Equal(estado == "REJECTED" ? "Passport error_code=" + errorCode : null, final.MotivoRechazo);
        Assert.Equal(2, await check.LedgerTransacciones.CountAsync(t => t.CreadoPor == f.Usuario));
        Assert.Equal(2, await check.WalletMovimientos.CountAsync(m => m.IdWallet == f.Wallet));
        Assert.Equal(1, await check.PassportBrebRetiros.CountAsync(r => r.IdUsuario == f.Usuario));
        Assert.Equal(1, await check.WalletIdempotencias.CountAsync(i => i.IdUsuario == f.Usuario));
        var ledgers = await check.LedgerTransacciones.Where(t => t.CreadoPor == f.Usuario)
            .Select(t => t.IdTransaccionLedger).ToArrayAsync();
        foreach (var id in ledgers)
        {
            var dr = await check.LedgerMovimientos.Where(m => m.IdTransaccionLedger == id && m.Naturaleza == "D").SumAsync(m => m.Valor);
            var cr = await check.LedgerMovimientos.Where(m => m.IdTransaccionLedger == id && m.Naturaleza == "C").SumAsync(m => m.Valor);
            Assert.Equal(100m, dr); Assert.Equal(dr, cr);
        }
        Assert.Equal(1, provider.Creates); Assert.Equal(1, provider.Payments); Assert.Equal(2, provider.Retrieves);
    }

    [Fact]
    public async Task Lote_HTTP404_en_Retrieve_no_equivale_a_Payment_REJECTED_y_conserva_reserva()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var provider = new BrebContinuidadPaymentFake(); var retiro = await f.CrearEnviadoAsync(provider);
        provider.AntesResponderConsulta = _ => Task.FromException(
            new PassportTransportException("Consulta sintética HTTP 404.", 404, "not_found", null));
        for (var i = 0; i < 2; i++)
        {
            await using var db = f.Abrir();
            var resultado = Assert.Single(await BrebPaymentReconciliationBatch.ProcesarLoteAsync(
                new[] { retiro }, f.Servicio(db, provider), NullLogger.Instance, CancellationToken.None));
            Assert.False(resultado.Exitoso);
            Assert.Equal(nameof(PassportTransportException), resultado.ErrorTipo);
        }
        await AssertReservaSinCambios(f, retiro.IdBrebRetiro);
        Assert.Equal(1, provider.Creates); Assert.Equal(1, provider.Payments); Assert.Equal(2, provider.Retrieves);
    }

    private static void CompletarRespuestaValida(PassportPaymentResponse respuesta, PassportBrebRetiro retiro, string? errorCode = "B101")
    {
        respuesta.Amount = new() { Value = retiro.Valor, Currency = "COP" };
        respuesta.ResolutionId = retiro.PassportResolutionId;
        respuesta.AccountId = "synthetic-account-no-network";
        if (respuesta.Status == "REJECTED") respuesta.Error = new() { ErrorCode = errorCode };
    }

    private static async Task AssertReservaSinCambios(BrebContinuidadFixture f, long retiroId)
    {
        var foto = await f.FotoAsync(retiroId);
        Assert.Equal(900m, foto.Disponible); Assert.Equal(100m, foto.Retenido);
        Assert.Equal(0, foto.Liquidaciones); Assert.Equal(0, foto.Rechazos);
        await using var db = f.Abrir();
        var retiro = await db.PassportBrebRetiros.AsNoTracking().SingleAsync(r => r.IdBrebRetiro == retiroId);
        Assert.Equal("ENVIADO_PASSPORT", retiro.Estado);
        Assert.Null(retiro.FechaLiquidacion); Assert.Null(retiro.FechaRechazo);
        Assert.Null(retiro.MotivoRechazo);
        Assert.Equal(1, await db.LedgerTransacciones.CountAsync(t => t.CreadoPor == f.Usuario));
        Assert.Equal(1, await db.WalletMovimientos.CountAsync(m => m.IdWallet == f.Wallet));
        Assert.Equal(1, await db.WalletIdempotencias.CountAsync(i => i.IdUsuario == f.Usuario));
    }

    private static BrebController Api(BrebContinuidadFixture f, XpayDbContext db, BrebContinuidadPaymentFake provider, Guid key)
    {
        var config = new ConfigurationBuilder().Build();
        var api = new BrebController(null!, new(NullLogger<AuditLogService>.Instance, config), config, null!, null!, f.Servicio(db, provider));
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            { new Claim("idUsuario", f.Usuario.ToString()), new Claim("idPersona", f.Persona.ToString()) }, "synthetic")) };
        http.Request.Headers["Idempotency-Key"] = key.ToString(); api.ControllerContext = new() { HttpContext = http };
        return api;
    }

    private static JsonElement Datos(IActionResult resultado) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(resultado).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)).GetProperty("data");
}
