using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Controllers;
using Xpay.Api.DTOs;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class BrebContinuidadIdempotenciaSqlTests
{
    [Fact]
    public async Task Respuesta_perdida_replay_en_otro_contexto_devuelve_estado_actual_sin_reservar_ni_enviar()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var provider = new BrebContinuidadPaymentFake(); var key = Guid.NewGuid(); long id;
        await using (var db = f.Abrir())
            id = Datos(Assert.IsType<OkObjectResult>(await Controller(f, db, provider, key)
                .SolicitarRetiroReal(new() { Monto = 100m }))).GetProperty("idBrebRetiro").GetInt64();
        await using (var db = f.Abrir())
        {
            var original = await db.PassportBrebRetiros.AsNoTracking().SingleAsync(r => r.IdBrebRetiro == id);
            provider.Estado(original.PassportPaymentId!, "SETTLED");
            await f.Servicio(db, provider).ConsultarEstadoPropioAsync(f.Persona, id);
        }
        // A later replay must not rely on today's key or a cached PROCESSING response.
        await using (var db = f.Abrir())
        {
            var expired = DateTime.UtcNow.AddHours(-1);
            await db.PassportBrebLlaves.Where(l => l.IdBrebLlave == f.Llave)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.PassportResolutionExpiresAtUtc, expired));
        }
        await using (var db = f.Abrir())
        {
            var api = Controller(f, db, provider, key);
            var data = Datos(Assert.IsType<OkObjectResult>(await api.SolicitarRetiroReal(new() { Monto = 100m })));
            Assert.Equal(id, data.GetProperty("idBrebRetiro").GetInt64());
            Assert.Equal("LIQUIDADO", data.GetProperty("estado").GetString());
            Assert.Equal("true", api.Response.Headers["Idempotent-Replayed"].ToString());
            var get = Datos(Assert.IsType<OkObjectResult>(await api.GetIntentoRetiroReal(key)));
            Assert.Equal("LIQUIDADO", get.GetProperty("estado").GetString());
        }
        await AssertUnaReservaAsync(f, key, id);
        var photo = await f.FotoAsync(id);
        Assert.Equal(900m, photo.Disponible); Assert.Equal(0m, photo.Retenido); Assert.Equal(1, photo.Liquidaciones);
        Assert.Equal(1, provider.Creates); Assert.Equal(1, provider.Retrieves);
    }

    [Fact]
    public async Task Dos_requests_mismo_GUID_mientras_Passport_tarda_crean_una_sola_reserva_y_un_solo_payment()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var gate = new BrebContinuidadGate(); var provider = new BrebContinuidadPaymentFake { AntesResponderCreacion = gate.Pausar };
        var key = Guid.NewGuid();
        await using var a = f.Abrir(); await using var b = f.Abrir();
        var first = Controller(f, a, provider, key).SolicitarRetiroReal(new() { Monto = 100m });
        JsonElement second;
        try
        {
            await gate.Listos.WaitAsync(TimeSpan.FromSeconds(20));
            var api = Controller(f, b, provider, key);
            second = Datos(Assert.IsType<OkObjectResult>(await api.SolicitarRetiroReal(new() { Monto = 100m })));
            Assert.Equal("ENVIADO_PASSPORT", second.GetProperty("estado").GetString());
            Assert.Equal("true", api.Response.Headers["Idempotent-Replayed"].ToString());
            Assert.Equal(1, provider.Creates);
        }
        finally { gate.Abrir(); }
        var original = Datos(Assert.IsType<OkObjectResult>(await first));
        Assert.Equal(original.GetProperty("idBrebRetiro").GetInt64(), second.GetProperty("idBrebRetiro").GetInt64());
        await AssertUnaReservaAsync(f, key, original.GetProperty("idBrebRetiro").GetInt64());
        Assert.Equal(1, provider.Creates); Assert.Equal(1, provider.Payments);
        var photo = await f.FotoAsync(original.GetProperty("idBrebRetiro").GetInt64());
        Assert.Equal(900m, photo.Disponible); Assert.Equal(100m, photo.Retenido);
    }

    [Fact]
    public async Task Reservas_concurrentes_misma_GUID_tienen_un_ganador_y_un_replay()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var provider = new BrebContinuidadPaymentFake(); var key = Guid.NewGuid();
        await using var a = f.Abrir(); await using var b = f.Abrir();
        var results = await Task.WhenAll(
            f.Servicio(a, provider).SolicitarRetiroRealAsync(f.Persona, f.Usuario, 100m, key),
            f.Servicio(b, provider).SolicitarRetiroRealAsync(f.Persona, f.Usuario, 100m, key));
        Assert.Single(results, r => !r.Replayed); Assert.Single(results, r => r.Replayed);
        Assert.Equal(results[0].Data.IdBrebRetiro, results[1].Data.IdBrebRetiro);
        await AssertUnaReservaAsync(f, key, results[0].Data.IdBrebRetiro);
        Assert.Equal(0, provider.Creates);
    }

    [Fact]
    public async Task Misma_GUID_otro_monto_es_409_y_no_crea_segunda_reserva()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var provider = new BrebContinuidadPaymentFake(); var key = Guid.NewGuid(); long id;
        await using (var db = f.Abrir()) id = (await f.Servicio(db, provider).SolicitarRetiroRealAsync(f.Persona, f.Usuario, 100m, key)).Data.IdBrebRetiro;
        await using (var db = f.Abrir())
            Assert.IsType<ConflictObjectResult>(await Controller(f, db, provider, key).SolicitarRetiroReal(new() { Monto = 200m }));
        await AssertUnaReservaAsync(f, key, id);
        Assert.Equal(0, provider.Creates); Assert.Equal(100m, (await f.FotoAsync(id)).Retenido);
    }

    [Fact]
    public async Task Otra_GUID_no_puede_reutilizar_resolucion_pero_otra_resolucion_permite_retiro_nuevo()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var provider = new BrebContinuidadPaymentFake(); var original = Guid.NewGuid();
        await using (var db = f.Abrir()) await f.Servicio(db, provider).SolicitarRetiroRealAsync(f.Persona, f.Usuario, 100m, original);
        await using (var db = f.Abrir())
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Servicio(db, provider)
                .SolicitarRetiroRealAsync(f.Persona, f.Usuario, 200m, Guid.NewGuid()));
        await using (var db = f.Abrir())
        {
            Assert.Equal(1, await db.PassportBrebRetiros.CountAsync(r => r.IdUsuario == f.Usuario));
            Assert.Equal(1, await db.WalletIdempotencias.CountAsync(i => i.IdUsuario == f.Usuario));
        }
        await f.NuevaResolucionSinteticaAsync();
        await using (var db = f.Abrir())
        {
            var next = await f.Servicio(db, provider).SolicitarRetiroRealAsync(f.Persona, f.Usuario, 200m, Guid.NewGuid());
            Assert.False(next.Replayed);
            var photo = await f.FotoAsync(next.Data.IdBrebRetiro);
            Assert.Equal(700m, photo.Disponible); Assert.Equal(300m, photo.Retenido);
            Assert.Equal(2, await db.PassportBrebRetiros.CountAsync(r => r.IdUsuario == f.Usuario));
        }
        Assert.Equal(0, provider.Creates);
    }

    [Fact]
    public async Task Corte_Passport_sin_paymentId_replay_y_GET_no_reenvian_ni_liberan_y_otro_actor_no_ve_intento()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        await using var other = new BrebContinuidadFixture(cs); await other.SembrarAsync();
        var provider = new BrebContinuidadPaymentFake { PerderRespuestaCreacion = true }; var key = Guid.NewGuid(); long id;
        await using (var db = f.Abrir()) id = Datos(Assert.IsType<OkObjectResult>(await Controller(f, db, provider, key)
            .SolicitarRetiroReal(new() { Monto = 100m }))).GetProperty("idBrebRetiro").GetInt64();
        await using (var db = f.Abrir())
        {
            var api = Controller(f, db, provider, key);
            Assert.Equal("ENVIADO_PASSPORT", Datos(Assert.IsType<OkObjectResult>(await api.SolicitarRetiroReal(new() { Monto = 100m }))).GetProperty("estado").GetString());
            Assert.IsType<OkObjectResult>(await api.GetIntentoRetiroReal(key));
        }
        await using (var db = other.Abrir())
            Assert.IsType<NotFoundObjectResult>(await Controller(other, db, provider, key).GetIntentoRetiroReal(key));
        var photo = await f.FotoAsync(id);
        Assert.Equal(900m, photo.Disponible); Assert.Equal(100m, photo.Retenido);
        Assert.Equal(1, provider.Creates); Assert.Equal(0, provider.Retrieves);
        await AssertUnaReservaAsync(f, key, id);
    }

    [Fact]
    public async Task Saldo_insuficiente_revierte_intento_y_asientos_y_no_bloquea_correccion_tras_error_definitivo()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var provider = new BrebContinuidadPaymentFake(); var key = Guid.NewGuid();
        await using (var db = f.Abrir())
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Servicio(db, provider).SolicitarRetiroRealAsync(f.Persona, f.Usuario, 2000m, key));
        await using (var db = f.Abrir())
        {
            Assert.False(await db.WalletIdempotencias.AnyAsync(i => i.IdUsuario == f.Usuario));
            Assert.False(await db.PassportBrebRetiros.AnyAsync(r => r.IdUsuario == f.Usuario));
            Assert.False(await db.LedgerTransacciones.AnyAsync(t => t.CreadoPor == f.Usuario));
            Assert.False((await f.Servicio(db, provider).SolicitarRetiroRealAsync(f.Persona, f.Usuario, 100m, key)).Replayed);
        }
        Assert.Equal(0, provider.Creates);
    }

    [Theory]
    [InlineData("SETTLED", "REJECTED", 900)]
    [InlineData("REJECTED", "SETTLED", 1000)]
    public async Task Estado_terminal_se_conserva_ante_estado_contradictorio_del_mismo_payment(string first, string second, decimal available)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var provider = new BrebContinuidadPaymentFake(); var withdrawal = await f.CrearEnviadoAsync(provider);
        await using (var db = f.Abrir()) await f.Servicio(db, provider).ApplyPassportPaymentStatusAsync(withdrawal.IdBrebRetiro, withdrawal.PassportPaymentId, first, null);
        await using (var db = f.Abrir()) await f.Servicio(db, provider).ApplyPassportPaymentStatusAsync(withdrawal.IdBrebRetiro, withdrawal.PassportPaymentId, second, null);
        var photo = await f.FotoAsync(withdrawal.IdBrebRetiro);
        Assert.Equal(available, photo.Disponible); Assert.Equal(0m, photo.Retenido);
        Assert.Equal(1, photo.Liquidaciones + photo.Rechazos); Assert.Equal(1, provider.Creates);
    }

    [Fact]
    public async Task Comprobante_con_recurso_o_ledger_corrupto_no_reproduce_otro_retiro_ni_envia()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var provider = new BrebContinuidadPaymentFake(); var key = Guid.NewGuid(); long id, ledger;
        await using (var db = f.Abrir())
        {
            var created = await f.Servicio(db, provider).SolicitarRetiroRealAsync(f.Persona, f.Usuario, 100m, key);
            id = created.Data.IdBrebRetiro; ledger = created.Data.IdTransaccionLedger!.Value;
        }
        foreach (var corruptResource in new[] { true, false })
        {
            await using (var db = f.Abrir())
            {
                var row = await db.WalletIdempotencias.SingleAsync(i => i.IdUsuario == f.Usuario && i.IdempotencyKey == key);
                row.IdRecurso = corruptResource ? id + 1_000_000 : id;
                row.IdTransaccionLedger = corruptResource ? ledger : ledger + 1_000_000;
                await db.SaveChangesAsync();
            }
            await using (var db = f.Abrir())
            {
                var api = Controller(f, db, provider, key);
                Assert.Equal(503, Assert.IsType<ObjectResult>(await api.GetIntentoRetiroReal(key)).StatusCode);
                Assert.Equal(503, Assert.IsType<ObjectResult>(await api.SolicitarRetiroReal(new() { Monto = 100m })).StatusCode);
                Assert.Equal(1, await db.PassportBrebRetiros.CountAsync(r => r.IdUsuario == f.Usuario));
            }
        }
        Assert.Equal(0, provider.Creates); Assert.Equal(100m, (await f.FotoAsync(id)).Retenido);
    }

    [Fact]
    public async Task Resolucion_vencida_devuelve_codigo_y_renovarla_permite_la_misma_GUID_sin_duplicar_reservas()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var provider = new BrebContinuidadPaymentFake(); var key = Guid.NewGuid();
        await using (var db = f.Abrir())
        {
            var expired = DateTime.UtcNow.AddHours(-1);
            await db.PassportBrebLlaves.Where(l => l.IdBrebLlave == f.Llave)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.PassportResolutionExpiresAtUtc, expired));
            var response = Assert.IsType<BadRequestObjectResult>(await Controller(f, db, provider, key).SolicitarRetiroReal(new() { Monto = 100m }));
            Assert.Equal("RESOLUCION_VENCIDA", JsonSerializer.SerializeToElement(response.Value).GetProperty("codigo").GetString());
            Assert.False(await db.PassportBrebRetiros.AnyAsync(r => r.IdUsuario == f.Usuario));
            Assert.False(await db.WalletIdempotencias.AnyAsync(i => i.IdUsuario == f.Usuario));
        }
        await f.NuevaResolucionSinteticaAsync();
        await using (var db = f.Abrir())
        {
            var result = Datos(Assert.IsType<OkObjectResult>(await Controller(f, db, provider, key).SolicitarRetiroReal(new() { Monto = 100m })));
            await AssertUnaReservaAsync(f, key, result.GetProperty("idBrebRetiro").GetInt64());
        }
        Assert.Equal(1, provider.Creates); Assert.Equal(1, provider.Payments);
    }

    [Fact]
    public async Task Header_GUID_ausente_vacio_invalido_o_multiple_no_crea_retiro()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var provider = new BrebContinuidadPaymentFake();
        foreach (var headers in new[] { Array.Empty<string>(), new[] { Guid.Empty.ToString() },
            new[] { "synthetic-invalid-guid" }, new[] { Guid.NewGuid().ToString(), Guid.NewGuid().ToString() } })
        {
            await using var db = f.Abrir(); var api = Controller(f, db, provider, Guid.NewGuid());
            api.Request.Headers.Remove("Idempotency-Key");
            if (headers.Length > 0) api.Request.Headers["Idempotency-Key"] = headers;
            Assert.IsType<BadRequestObjectResult>(await api.SolicitarRetiroReal(new() { Monto = 100m }));
            Assert.False(await db.PassportBrebRetiros.AnyAsync(r => r.IdUsuario == f.Usuario));
            Assert.False(await db.WalletIdempotencias.AnyAsync(i => i.IdUsuario == f.Usuario));
        }
        Assert.Equal(0, provider.Creates);
    }

    [Theory]
    [InlineData("monto")]
    [InlineData("moneda")]
    [InlineData("resolucion")]
    [InlineData("cuenta")]
    [InlineData("payment")]
    public async Task Consulta_Passport_con_datos_contradictorios_conserva_la_reserva(string field)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var provider = new BrebContinuidadPaymentFake(); var withdrawal = await f.CrearEnviadoAsync(provider);
        provider.Estado(withdrawal.PassportPaymentId!, "SETTLED");
        provider.AlterarRespuestaConsulta = r =>
        {
            switch (field)
            {
                case "monto": r.Amount = new() { Value = 200m, Currency = "COP" }; break;
                case "moneda": r.Amount = new() { Value = 100m, Currency = "USD" }; break;
                case "resolucion": r.ResolutionId = "synthetic-other-resolution"; break;
                case "cuenta": r.AccountId = "synthetic-other-account"; break;
                case "payment": r.Id = "synthetic-other-payment"; break;
            }
        };
        await using (var db = f.Abrir())
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Servicio(db, provider).ConsultarEstadoPropioAsync(f.Persona, withdrawal.IdBrebRetiro));
        var photo = await f.FotoAsync(withdrawal.IdBrebRetiro);
        Assert.Equal(900m, photo.Disponible); Assert.Equal(100m, photo.Retenido);
        Assert.Equal(0, photo.Liquidaciones + photo.Rechazos); Assert.Equal(1, provider.Creates); Assert.Equal(1, provider.Retrieves);
    }

    [Fact]
    public async Task PaymentId_ajeno_o_reserva_insuficiente_no_liquidan_ni_liberan()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var provider = new BrebContinuidadPaymentFake(); var withdrawal = await f.CrearEnviadoAsync(provider);
        await using (var db = f.Abrir())
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Servicio(db, provider).ApplyPassportPaymentStatusAsync(withdrawal.IdBrebRetiro, "synthetic-other-payment", "SETTLED", null));
        Assert.Equal(100m, (await f.FotoAsync(withdrawal.IdBrebRetiro)).Retenido);
        await using (var db = f.Abrir()) await db.WalletSaldos.Where(s => s.IdWallet == f.Wallet).ExecuteUpdateAsync(s => s.SetProperty(s => s.SaldoRetenido, 0m));
        await using (var db = f.Abrir())
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.Servicio(db, provider).ApplyPassportPaymentStatusAsync(withdrawal.IdBrebRetiro, withdrawal.PassportPaymentId, "SETTLED", null));
        var photo = await f.FotoAsync(withdrawal.IdBrebRetiro);
        Assert.Equal(900m, photo.Disponible); Assert.Equal(0m, photo.Retenido); Assert.Equal(0, photo.Liquidaciones + photo.Rechazos);
        await using var check = f.Abrir();
        Assert.Equal("ENVIADO_PASSPORT", (await check.PassportBrebRetiros.AsNoTracking().SingleAsync(r => r.IdBrebRetiro == withdrawal.IdBrebRetiro)).Estado);
    }

    private static async Task AssertUnaReservaAsync(BrebContinuidadFixture f, Guid key, long id)
    {
        await using var db = f.Abrir();
        Assert.Equal(1, await db.PassportBrebRetiros.CountAsync(r => r.IdUsuario == f.Usuario));
        Assert.Equal(1, await db.WalletMovimientos.CountAsync(m => m.IdWallet == f.Wallet && m.TipoMovimiento == "RETIRO_BREB_REAL_RESERVA"));
        var idem = await db.WalletIdempotencias.AsNoTracking().SingleAsync(i => i.IdUsuario == f.Usuario
            && i.Endpoint == IdempotencyEndpoints.BrebRetiroReal && i.IdempotencyKey == key);
        Assert.Equal("COMPLETADA", idem.Estado); Assert.Equal(id, idem.IdRecurso);
        Assert.Equal(new DateTime(9999, 12, 31, 23, 59, 59).AddMilliseconds(999), idem.FechaExpiracion);
        var json = JsonSerializer.Deserialize<JsonElement>(idem.RespuestaDataJson!);
        Assert.Single(json.EnumerateObject()); Assert.Equal(id, json.GetProperty("IdBrebRetiro").GetInt64());
    }

    private static BrebController Controller(BrebContinuidadFixture f, Xpay.Api.Data.XpayDbContext db, BrebContinuidadPaymentFake provider, Guid key)
    {
        var config = new ConfigurationBuilder().Build();
        var api = new BrebController(null!, new(NullLogger<Xpay.Api.Services.AuditLogService>.Instance, config), config, null!, null!, f.Servicio(db, provider));
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            { new Claim("idUsuario", f.Usuario.ToString()), new Claim("idPersona", f.Persona.ToString()) }, "synthetic")) };
        http.Request.Headers["Idempotency-Key"] = key.ToString(); api.ControllerContext = new() { HttpContext = http };
        return api;
    }
    private static JsonElement Datos(OkObjectResult result) =>
        JsonSerializer.SerializeToElement(result.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web)).GetProperty("data");
}
