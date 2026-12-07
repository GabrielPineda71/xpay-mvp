using System.Data.Common;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Controllers;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class BrebDestinoOperacionSqlTests
{
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Preparar_no_reserva_ni_registra_llave_propia_y_solo_expone_beneficiario_enmascarado(bool merchant)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, merchant); await f.Start(); var before = await f.Photo();
        int ownedKeys;
        await using (var db = f.Open()) ownedKeys = await db.PassportBrebLlaves.CountAsync(l => l.IdWallet == f.Wallet);
        var d = await f.Prepare();
        Assert.Equal(before, await f.Photo()); Assert.Equal(1, f.Keys.Calls); Assert.Equal(0, f.Payments.Core.Creates);
        Assert.NotEqual(Guid.Empty, d.IdPreparacion); Assert.Equal(100m, d.Monto); Assert.Equal("COP", d.Moneda);
        Assert.InRange(d.VigenteHasta, f.Clock.GetUtcNow().UtcDateTime, f.Clock.GetUtcNow().UtcDateTime.AddMinutes(5));
        var publicJson = JsonSerializer.Serialize(d);
        foreach (var raw in new[] { "SYNTHETICKEY001", "SYNTHETIC-BENEFICIARY", "000000123456789", "synthetic-destination-" })
            Assert.DoesNotContain(raw, publicJson);
        await using (var db = f.Open())
        {
            var stored = await db.PassportBrebDestinosOperacion.AsNoTracking().SingleAsync(x => x.IdDestinoOperacion == d.IdPreparacion);
            Assert.Equal(f.Actor, stored.IdUsuarioActor); Assert.Equal(f.Wallet, stored.IdWallet); Assert.Null(stored.FechaConsumo);
            Assert.Equal(ownedKeys, await db.PassportBrebLlaves.CountAsync(l => l.IdWallet == f.Wallet));
            Assert.DoesNotContain("SYNTHETICKEY001", JsonSerializer.Serialize(stored));
            if (merchant)
            {
                Assert.False(await db.KycVerificaciones.AnyAsync(x => x.IdUsuario == f.Actor));
                Assert.False(await db.Wallets.AnyAsync(x => x.IdPersona == f.Persona));
            }
        }
    }

    [Theory]
    [InlineData(false, "210101", "210204")] [InlineData(true, "210202", "210203")]
    public async Task Confirmar_consume_destino_y_reserva_una_vez_en_las_cuentas_del_origen(bool merchant, string obligation, string pending)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, merchant); await f.Start(); var p = await f.Prepare(123.45m);
        var key = Guid.NewGuid(); var first = await f.Confirm(p.IdPreparacion, key); var replay = await f.Confirm(p.IdPreparacion, key);
        Assert.False(first.Replayed); Assert.True(replay.Replayed); Assert.Equal(first.Data.IdBrebRetiro, replay.Data.IdBrebRetiro);
        Assert.Null(first.Data.IdBrebLlave); Assert.Equal(p.IdPreparacion, first.Data.IdDestinoOperacion);
        Assert.Equal((876.55m, 123.45m, 1, 1, 1), await f.Photo()); Assert.Equal(0, f.Payments.Core.Creates);
        await f.AssertPosting(first.Data.IdTransaccionLedger!.Value, (obligation, "D", 123.45m), (pending, "C", 123.45m));
        await using var db = f.Open();
        Assert.NotNull((await db.PassportBrebDestinosOperacion.SingleAsync(x => x.IdDestinoOperacion == p.IdPreparacion)).FechaConsumo);
        Assert.Equal(1, await db.WalletIdempotencias.CountAsync(x => x.IdUsuario == f.Actor));
    }

    [Theory]
    [InlineData(false, "SETTLED", "210204", "110102", 900)] [InlineData(true, "SETTLED", "210203", "110102", 900)]
    [InlineData(false, "REJECTED", "210204", "210101", 1000)] [InlineData(true, "REJECTED", "210203", "210202", 1000)]
    public async Task Resultado_final_usa_origen_correcto_y_poll_repetido_no_duplica_ledger(bool merchant, string state, string debit, string credit, int available)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, merchant); await f.Start(); var p = await f.Prepare();
        f.Payments.Core.EstadoCreacion = state; var r = await f.Confirm(p.IdPreparacion, Guid.NewGuid(), send: true);
        await using var db = f.Open();
        var current = await f.Service(db).ActualizarEstadoAsync(f.Actor, f.Merchant, r.Data.IdBrebRetiro);
        await f.Service(db).ActualizarEstadoAsync(f.Actor, f.Merchant, r.Data.IdBrebRetiro);
        Assert.Equal(state == "SETTLED" ? "LIQUIDADO" : "RECHAZADO", current.Estado);
        var photo = await f.Photo(); Assert.Equal(available, photo.Available); Assert.Equal(0m, photo.Held); Assert.Equal(2, photo.Ledgers);
        await f.AssertPosting(current.IdTransaccionLedger!.Value, (debit, "D", 100m), (credit, "C", 100m));
        Assert.Equal(1, f.Payments.Core.Creates); Assert.Equal(1, f.Payments.Core.Payments);
        Assert.Equal(1, await db.WalletMovimientos.CountAsync(x => x.IdWallet == f.Wallet && x.TipoMovimiento == (state == "SETTLED" ? "RETIRO_BREB_REAL_LIQUIDADO" : "RETIRO_BREB_REAL_RECHAZADO")));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Otro_actor_no_consulta_ni_confirma_un_destino_ajeno(bool merchant)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, merchant); await f.Start();
        await using var other = new BrebDestinoOperacionFixture(cs, merchant); await other.Start();
        var p = await f.Prepare(); var before = await f.Photo(); var otherBefore = await other.Photo(); var proof = await other.Proof();
        await using var db = other.Open(); var s = other.Service(db);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => s.ObtenerPreparacionAsync(other.Actor, other.Merchant, p.IdPreparacion));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => s.ConfirmarAsync(other.Actor, other.Merchant, p.IdPreparacion, Guid.NewGuid(), proof));
        if (merchant) await Assert.ThrowsAsync<UnauthorizedAccessException>(() => s.ObtenerPreparacionAsync(other.Actor, f.Merchant, p.IdPreparacion));
        Assert.Equal(before, await f.Photo()); Assert.Equal(otherBefore, await other.Photo()); Assert.Equal(0, other.Payments.Core.Creates);
    }

    [Fact]
    public async Task Otro_administrador_del_mismo_comercio_no_puede_usar_preparacion_del_primero()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, true); await f.Start();
        await using var other = new BrebDestinoOperacionFixture(cs, true); await other.Start();
        await using (var seed = other.Open()) await seed.ComercioUsuarios.Where(x => x.IdUsuario == other.Actor)
            .ExecuteUpdateAsync(x => x.SetProperty(m => m.IdComercioAliado, f.Ally!.Value).SetProperty(m => m.IdComercioExistente, f.Merchant));
        var p = await f.Prepare(); var proof = await other.Proof();
        await using var db = other.Open();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => other.Service(db).ConfirmarAsync(other.Actor, f.Merchant, p.IdPreparacion, Guid.NewGuid(), proof));
        Assert.Equal((1000m, 0m, 0, 0, 0), await f.Photo()); Assert.Equal(0, other.Payments.Core.Creates);
    }

    [Theory]
    [InlineData("0")] [InlineData("-1")] [InlineData("1.001")]
    public async Task Monto_invalido_se_rechaza_antes_de_consultar_banco_o_crear_intento(string raw)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, false); await f.Start();
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Prepare(decimal.Parse(raw, CultureInfo.InvariantCulture)));
        Assert.Equal(0, f.Keys.Calls); Assert.Equal((1000m, 0m, 0, 0, 0), await f.Photo());
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Misma_intencion_con_otro_destino_o_destino_consumido_con_otro_GUID_es_conflicto(bool merchant)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, merchant); await f.Start();
        var a = await f.Prepare(100m); var b = await f.Prepare(200m, "SYNTHETICKEY002"); var key = Guid.NewGuid();
        await f.Confirm(a.IdPreparacion, key);
        await Assert.ThrowsAsync<IdempotencyConflictException>(() => f.Confirm(b.IdPreparacion, key));
        await Assert.ThrowsAsync<IdempotencyConflictException>(() => f.Confirm(a.IdPreparacion, Guid.NewGuid()));
        f.Clock.Advance(TimeSpan.FromMinutes(6));
        Assert.True((await f.Confirm(a.IdPreparacion, key)).Replayed);
        await Assert.ThrowsAsync<IdempotencyConflictException>(() => f.Confirm(a.IdPreparacion, Guid.NewGuid()));
        Assert.Equal((900m, 100m, 1, 1, 1), await f.Photo()); Assert.Equal(0, f.Payments.Core.Creates);
        await using var db = f.Open(); Assert.Null((await db.PassportBrebDestinosOperacion.SingleAsync(x => x.IdDestinoOperacion == b.IdPreparacion)).FechaConsumo);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Destino_caducado_no_consume_saldo_ni_intencion(bool merchant)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, merchant); await f.Start(); var p = await f.Prepare();
        f.Clock.Advance(TimeSpan.FromMinutes(6));
        await Assert.ThrowsAsync<BrebPaymentRequestBuilder.ResolutionExpiradaException>(() => f.Confirm(p.IdPreparacion, Guid.NewGuid()));
        Assert.Equal((1000m, 0m, 0, 0, 0), await f.Photo()); Assert.Equal(0, f.Payments.Core.Creates);
    }

    [Theory]
    [InlineData("monto=monto+1")] [InlineData("passport_resolution_id='synthetic-manipulated'")] [InlineData("titular_nombre_masked='OTRO ***'")]
    [InlineData("passport_resolution_id=UPPER(passport_resolution_id)")] [InlineData("passport_resolution_id=passport_resolution_id+' '")]
    public async Task Snapshot_persistido_rechaza_mutacion_y_no_permuta_el_destinatario(string change)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, false); await f.Start(); var p = await f.Prepare();
        await using var db = f.Open(); var before = JsonSerializer.Serialize(await db.PassportBrebDestinosOperacion.AsNoTracking().SingleAsync(x => x.IdDestinoOperacion == p.IdPreparacion));
        await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync("UPDATE dbo.passport_breb_destinos_operacion SET " + change + " WHERE id_destino_operacion={0}", p.IdPreparacion));
        Assert.Equal(before, JsonSerializer.Serialize(await db.PassportBrebDestinosOperacion.AsNoTracking().SingleAsync(x => x.IdDestinoOperacion == p.IdPreparacion)));
        Assert.Equal((1000m, 0m, 0, 0, 0), await f.Photo());
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Doble_confirmacion_mientras_banco_tarda_genera_un_solo_payment(bool merchant)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, merchant); await f.Start(); var p = await f.Prepare(); var key = Guid.NewGuid();
        var gate = new BrebContinuidadGate(); f.Payments.Core.AntesResponderCreacion = gate.Pausar;
        var first = f.Confirm(p.IdPreparacion, key, send: true);
        IdempotentOperationResult<PassportBrebRetiro>? replay = null;
        try { await gate.Listos.WaitAsync(TimeSpan.FromSeconds(20)); replay = await f.Confirm(p.IdPreparacion, key, send: true); Assert.True(replay.Replayed); Assert.Equal(1, f.Payments.Core.Creates); }
        finally { gate.Abrir(); }
        var original = await first; Assert.Equal(original.Data.IdBrebRetiro, replay!.Data.IdBrebRetiro);
        Assert.Equal((900m, 100m, 1, 1, 1), await f.Photo()); Assert.Equal(1, f.Payments.Core.Creates);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Dos_GUID_concurrentes_sobre_mismo_destino_tienen_un_solo_ganador(bool merchant)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, merchant); await f.Start(); var p = await f.Prepare();
        var results = await Task.WhenAll(Record.ExceptionAsync(() => f.Confirm(p.IdPreparacion, Guid.NewGuid())), Record.ExceptionAsync(() => f.Confirm(p.IdPreparacion, Guid.NewGuid())));
        Assert.Single(results, x => x is null); Assert.IsType<IdempotencyConflictException>(Assert.Single(results, x => x is not null));
        Assert.Equal((900m, 100m, 1, 1, 1), await f.Photo()); Assert.Equal(0, f.Payments.Core.Creates);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Mismo_GUID_y_destino_concurrentes_devuelven_un_created_y_un_replay(bool merchant)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, merchant); await f.Start(); var p = await f.Prepare(); var key = Guid.NewGuid();
        var responses = await Task.WhenAll(f.Confirm(p.IdPreparacion, key), f.Confirm(p.IdPreparacion, key));
        Assert.Single(responses, x => !x.Replayed); Assert.Single(responses, x => x.Replayed);
        Assert.Equal(responses[0].Data.IdBrebRetiro, responses[1].Data.IdBrebRetiro);
        await using var db = f.Open(); await f.PaymentService(db).EnviarPaymentAsync(responses[0].Data.IdBrebRetiro);
        Assert.Equal((900m, 100m, 1, 1, 1), await f.Photo()); Assert.Equal(1, f.Payments.Core.Creates);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Mismo_GUID_y_dos_preparaciones_concurrentes_rechaza_perdedora_con_conflicto_controlado(bool merchant)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, merchant); await f.Start(); var a = await f.Prepare(100m); var b = await f.Prepare(200m); var key = Guid.NewGuid();
        var outcomes = await Task.WhenAll(Record.ExceptionAsync(() => f.Confirm(a.IdPreparacion, key)), Record.ExceptionAsync(() => f.Confirm(b.IdPreparacion, key)));
        Assert.Single(outcomes, x => x is null); Assert.IsType<IdempotencyConflictException>(Assert.Single(outcomes, x => x is not null));
        var photo = await f.Photo(); Assert.Equal(1000m, photo.Available + photo.Held); Assert.Contains(photo.Held, new[] { 100m, 200m });
        Assert.Equal(1, photo.Withdrawals); Assert.Equal(1, photo.Reserves); Assert.Equal(1, photo.Ledgers); Assert.Equal(0, f.Payments.Core.Creates);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Respuesta_bancaria_perdida_nunca_libera_fondos_ni_hace_segundo_payment(bool merchant)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, merchant); await f.Start(); var p = await f.Prepare(); var key = Guid.NewGuid();
        f.Payments.Core.PerderRespuestaCreacion = true; f.Payments.Core.EstadoCreacion = "SETTLED";
        var r = await f.Confirm(p.IdPreparacion, key, send: true); await f.Confirm(p.IdPreparacion, key, send: true);
        await using var db = f.Open(); var recovered = await f.Service(db).ActualizarEstadoAsync(f.Actor, f.Merchant, r.Data.IdBrebRetiro);
        Assert.Equal("ENVIADO_PASSPORT", recovered.Estado); Assert.Null(recovered.PassportPaymentId);
        Assert.Equal((900m, 100m, 1, 1, 1), await f.Photo()); Assert.Equal(1, f.Payments.Core.Creates); Assert.Equal(1, f.Payments.Core.Payments); Assert.Equal(0, f.Payments.Core.Retrieves);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Cancelacion_del_cliente_tras_aceptacion_fake_conserva_intento_y_no_reenvia(bool merchant)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, merchant); await f.Start(); var p = await f.Prepare(); var key = Guid.NewGuid();
        var gate = new BrebContinuidadGate(); f.Payments.Core.AntesResponderCreacion = gate.Pausar;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(45)); var pending = f.Confirm(p.IdPreparacion, key, send: true, cancellation.Token);
        try
        {
            await gate.Listos.WaitAsync(TimeSpan.FromSeconds(20)); cancellation.Cancel();
            try { await pending; } catch (OperationCanceledException) { }
        }
        finally { gate.Abrir(); }
        Assert.True((await f.Confirm(p.IdPreparacion, key, send: true)).Replayed);
        Assert.Equal((900m, 100m, 1, 1, 1), await f.Photo()); Assert.Equal(1, f.Payments.Core.Creates); Assert.Equal(1, f.Payments.Core.Payments);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Desconexion_antes_commit_revierte_reserva_ledger_consumo_e_intencion(bool merchant)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, merchant); await f.Start(); var p = await f.Prepare(); var key = Guid.NewGuid(); var proof = await f.Proof();
        await using (var db = f.Open(new FailCommit())) await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service(db).ConfirmarAsync(f.Actor, f.Merchant, p.IdPreparacion, key, proof));
        Assert.Equal((1000m, 0m, 0, 0, 0), await f.Photo());
        await using (var db = f.Open()) { Assert.Null((await db.PassportBrebDestinosOperacion.SingleAsync(x => x.IdDestinoOperacion == p.IdPreparacion)).FechaConsumo); Assert.False(await db.WalletIdempotencias.AnyAsync(x => x.IdUsuario == f.Actor)); }
        Assert.False((await f.Confirm(p.IdPreparacion, key)).Replayed); Assert.Equal((900m, 100m, 1, 1, 1), await f.Photo());
    }

    [Fact]
    public async Task Scope_revocado_durante_resolucion_externa_no_persiste_destino_ni_mueve_dinero()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, true); await f.Start(); var gate = new BrebContinuidadGate(); f.Keys.BeforeReturn = gate.Pausar;
        var pending = f.Prepare();
        try { await gate.Listos.WaitAsync(TimeSpan.FromSeconds(20)); await using var db = f.Open(); await db.ComercioUsuarios.Where(x => x.IdUsuario == f.Actor).ExecuteUpdateAsync(s => s.SetProperty(x => x.Estado, "INACTIVO")); }
        finally { gate.Abrir(); }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => pending);
        await using var read = f.Open(); Assert.False(await read.PassportBrebDestinosOperacion.AnyAsync(x => x.IdUsuarioActor == f.Actor));
        Assert.Equal((1000m, 0m, 0, 0, 0), await f.Photo()); Assert.Equal(0, f.Payments.Core.Creates);
    }

    [Fact]
    public async Task Scope_revocado_despues_preview_no_autoriza_confirmacion()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, true); await f.Start(); var p = await f.Prepare();
        await using (var db = f.Open()) await db.ComercioUsuarios.Where(x => x.IdUsuario == f.Actor).ExecuteUpdateAsync(s => s.SetProperty(x => x.Estado, "INACTIVO"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Confirm(p.IdPreparacion, Guid.NewGuid()));
        Assert.Equal((1000m, 0m, 0, 0, 0), await f.Photo()); Assert.Equal(0, f.Payments.Core.Creates);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Circuito_cerrado_impide_nueva_reserva_pero_permite_recuperar_recibo_sin_otro_pago(bool merchant)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, merchant); await f.Start(); var a = await f.Prepare(); var b = await f.Prepare(); var key = Guid.NewGuid();
        var r = await f.Confirm(a.IdPreparacion, key, send: true); f.Config[ControlOperacionesFinancieras.ClaveInterruptor] = "false";
        await Assert.ThrowsAsync<OperacionFinancieraBloqueadaException>(() => f.Confirm(b.IdPreparacion, Guid.NewGuid()));
        await using var db = f.Open(); Assert.Equal(r.Data.IdBrebRetiro, (await f.Service(db).ObtenerIntentoAsync(f.Actor, f.Merchant, key))!.IdBrebRetiro);
        // A global pause only permits local receipt recovery. Turning off this
        // feature alone still allows replay while the global control is open.
        f.Config[ControlOperacionesFinancieras.ClaveInterruptor] = "true"; f.Config[BrebEnvioService.Flag] = "false";
        Assert.True((await f.Confirm(a.IdPreparacion, key, send: true)).Replayed);
        Assert.Equal((900m, 100m, 1, 1, 1), await f.Photo()); Assert.Equal(1, f.Payments.Core.Creates);
    }

    [Fact]
    public async Task PIN_restablecido_entre_autenticacion_y_reserva_no_autoriza_dinero()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, false); await f.Start(); var p = await f.Prepare(); var proof = await f.Proof();
        await using (var reset = f.Open()) await reset.PinesTransaccionales.Where(x => x.IdUsuario == f.Actor).ExecuteUpdateAsync(s => s.SetProperty(x => x.Estado, EstadosPin.Restablecido));
        await using var db = f.Open();
        await Assert.ThrowsAsync<PruebaPinTransaccionalException>(() => f.Service(db).ConfirmarAsync(f.Actor, f.Merchant, p.IdPreparacion, Guid.NewGuid(), proof));
        Assert.Equal((1000m, 0m, 0, 0, 0), await f.Photo()); Assert.Equal(0, f.Payments.Core.Creates);
    }

    [Fact]
    public async Task Saldo_insuficiente_no_quema_destino_y_no_deja_intencion_completada()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, false); await f.Start(); var p = await f.Prepare(2000m); var key = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Confirm(p.IdPreparacion, key));
        await using (var db = f.Open()) { Assert.Null((await db.PassportBrebDestinosOperacion.SingleAsync(x => x.IdDestinoOperacion == p.IdPreparacion)).FechaConsumo); Assert.False(await db.WalletIdempotencias.AnyAsync(x => x.IdUsuario == f.Actor)); }
        Assert.Equal((1000m, 0m, 0, 0, 0), await f.Photo());
        var corrected = await f.Prepare(); Assert.False((await f.Confirm(corrected.IdPreparacion, key)).Replayed);
        Assert.Equal((900m, 100m, 1, 1, 1), await f.Photo());
    }

    [Theory]
    [InlineData("owner_missing")] [InlineData("bank_missing")] [InlineData("different_key")] [InlineData("provider_expired")]
    public async Task Respuesta_resolve_incompleta_ajena_o_vencida_nunca_habilita_confirmacion(string mode)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, false); await f.Start();
        f.Keys.Alter = response =>
        {
            if (mode == "owner_missing") response.Owner = null;
            if (mode == "bank_missing") response.Participant = null;
            if (mode == "different_key") response.Key!.KeyValue = "SYNTHETICOTHERKEY";
            if (mode == "provider_expired") response.ExpiresAt = f.Clock.GetUtcNow().AddSeconds(-1).ToString("O");
            return response;
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Prepare());
        await using var db = f.Open(); Assert.False(await db.PassportBrebDestinosOperacion.AnyAsync(x => x.IdUsuarioActor == f.Actor));
        Assert.Equal((1000m, 0m, 0, 0, 0), await f.Photo()); Assert.Equal(0, f.Payments.Core.Creates);
    }

    [Fact]
    public async Task Feature_apagada_no_consulta_Passport_ni_crea_preparacion()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, true); await f.Start(); f.Config[BrebEnvioService.Flag] = "false";
        await Assert.ThrowsAsync<BrebEnviosNoDisponiblesException>(() => f.Prepare());
        Assert.Equal(0, f.Keys.Calls); Assert.Equal((1000m, 0m, 0, 0, 0), await f.Photo());
    }

    [Fact]
    public async Task Consultas_fallidas_tambien_consumen_presupuesto_durable_y_la_onceava_no_llega_al_proveedor()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, false); await f.Start(); f.Keys.Fail = true;
        for (var i = 0; i < 10; i++) await Assert.ThrowsAsync<PassportTransportException>(() => f.Prepare(key: "SYNTHETICLOOKUP" + i));
        await Assert.ThrowsAsync<BrebConsultaLimitadaException>(() => f.Prepare(key: "SYNTHETICLOOKUP11"));
        Assert.Equal(10, f.Keys.Calls); Assert.Equal((1000m, 0m, 0, 0, 0), await f.Photo());
        await using var db = f.Open(); Assert.Equal(10, await db.Auditorias.CountAsync(x => x.IdUsuario == f.Actor && x.Modulo == "BREB_DESTINO" && x.Accion == "PREPARAR_INTENTO"));
        Assert.False(await db.PassportBrebDestinosOperacion.AnyAsync(x => x.IdUsuarioActor == f.Actor));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Correo_no_verificado_no_consulta_banco_aunque_wallet_y_scope_sigan_activos(bool merchant)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, merchant); await f.Start();
        await using (var db = f.Open()) await db.Usuarios.Where(x => x.IdUsuario == f.Actor).ExecuteUpdateAsync(s => s.SetProperty(x => x.EmailVerificado, false));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Prepare());
        Assert.Equal(0, f.Keys.Calls); Assert.Equal((1000m, 0m, 0, 0, 0), await f.Photo());
    }

    [Fact]
    public async Task PIN_autenticado_de_otro_usuario_no_sirve_para_confirmar_destino_propio()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, false); await f.Start();
        await using var other = new BrebDestinoOperacionFixture(cs, false); await other.Start(); var p = await f.Prepare(); var foreignProof = await other.Proof();
        await using var db = f.Open();
        await Assert.ThrowsAsync<PruebaPinTransaccionalException>(() => f.Service(db).ConfirmarAsync(f.Actor, null, p.IdPreparacion, Guid.NewGuid(), foreignProof));
        Assert.Equal((1000m, 0m, 0, 0, 0), await f.Photo()); Assert.Equal(0, f.Payments.Core.Creates);
    }

    [Fact]
    public async Task FK_compuesta_impide_asociar_destino_de_otro_actor_a_la_misma_wallet()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, true); await f.Start();
        await using var other = new BrebDestinoOperacionFixture(cs, true); await other.Start(); var p = await f.Prepare();
        await using (var db = f.Open())
        {
            db.PassportBrebRetiros.Add(new() { TipoSujeto = "COMERCIO", IdComercio = f.Merchant, IdWallet = f.Wallet,
                IdDestinoOperacion = p.IdPreparacion, CreatedByUsuario = other.Actor, Valor = p.Monto, Moneda = "COP", Estado = "CREADO",
                ReferenciaInterna = Guid.NewGuid().ToString("N"), IdempotencyKey = "SYN-ACTOR-" + Guid.NewGuid().ToString("N"), FechaSolicitud = DateTime.UtcNow });
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(547, Assert.IsType<SqlException>(failure.InnerException).Number);
        }
        Assert.Equal((1000m, 0m, 0, 0, 0), await f.Photo()); Assert.Equal(0, f.Payments.Core.Creates);
    }

    [Fact]
    public async Task Operador_tipado_solo_correo_y_PIN_envia_desde_comercio_sin_adquirir_wallet_o_KYC_personales()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, true); await f.Start(); await f.MakeTypedBusiness();
        var p = await f.Prepare(); f.Payments.Core.EstadoCreacion = "SETTLED"; var key = Guid.NewGuid(); var sent = await f.Confirm(p.IdPreparacion, key, send: true);
        await using var db = f.Open(); var receipt = await f.Service(db).ObtenerIntentoAsync(f.Actor, f.Merchant, key);
        Assert.Equal(sent.Data.IdBrebRetiro, receipt!.IdBrebRetiro); Assert.Equal("LIQUIDADO", receipt.Estado);
        Assert.False(await db.Wallets.AnyAsync(x => x.IdPersona == f.Persona)); Assert.False(await db.KycVerificaciones.AnyAsync(x => x.IdUsuario == f.Actor));
        var persona = await db.Personas.SingleAsync(x => x.IdPersona == f.Persona); Assert.Null(persona.NumeroDocumento); Assert.False(persona.IdentidadVerificada);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Service(db).ObtenerIntentoAsync(f.Actor, null, key));
        Assert.Equal((900m, 0m, 1, 1, 2), await f.Photo()); Assert.Equal(1, f.Payments.Core.Creates);
    }

    [Theory]
    [InlineData(false, false)] [InlineData(true, false)] [InlineData(false, true)]
    public async Task Fallo_commit_tras_SETTLED_no_devuelve_terminal_no_persistido_y_mismo_GUID_no_reenvia(bool merchant, bool legacy)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebDestinoOperacionFixture(cs, merchant); await f.Start();
        if (merchant) await f.MakeTypedBusiness();
        Guid? preparation = legacy ? null : (await f.Prepare()).IdPreparacion;
        var key = Guid.NewGuid(); var proof = await f.Proof();
        f.Payments.Core.EstadoCreacion = "SETTLED";
        var disconnect = new FailSettlementCommit(f.Wallet);
        RetiroRealResponse response;
        await using (var db = f.Open(disconnect))
        {
            // Authenticate the real persisted PIN before the action, as the
            // filter does; the private capability never comes from JSON.
            IActionResult action;
            if (legacy) action = await LegacyController(f, db, proof, key).SolicitarRetiroReal(new() { Monto = 100m });
            else
            {
                var controller = Controller(f, db, proof, key);
                var request = new ConfirmarEnvioBrebRequest { IdPreparacion = preparation!.Value };
                action = merchant
                    ? await controller.ConfirmarComercio(f.Merchant!.Value, request, default)
                    : await controller.ConfirmarUsuario(request, default);
            }
            response = Response(action);
        }
        Assert.Equal(1, disconnect.Failures);
        Assert.Contains(response.Estado, new[] { "PENDIENTE_ENVIO_PASSPORT", "ENVIADO_PASSPORT" });
        Assert.Equal(preparation, response.IdPreparacion);
        Assert.Equal((900m, 100m, 1, 1, 1), await f.Photo());
        Assert.Equal(1, f.Payments.Core.Creates); Assert.Equal(1, f.Payments.Core.Payments);

        await using (var persisted = f.Open())
        {
            var receipt = legacy
                ? await f.PaymentService(persisted).ObtenerIntentoPropioAsync(f.Persona, f.Actor, key)
                : await f.Service(persisted).ObtenerIntentoAsync(f.Actor, f.Merchant, key);
            Assert.NotNull(receipt); Assert.Equal(response.IdBrebRetiro, receipt.IdBrebRetiro);
            Assert.Equal("ENVIADO_PASSPORT", receipt.Estado); Assert.Null(receipt.FechaLiquidacion);
            Assert.Equal(preparation, receipt.IdDestinoOperacion);
            Assert.Single(await persisted.WalletIdempotencias.Where(x => x.IdUsuario == f.Actor && x.IdempotencyKey == key).ToListAsync());
            Assert.False(await persisted.WalletMovimientos.AnyAsync(x => x.IdWallet == f.Wallet && x.TipoMovimiento == "RETIRO_BREB_REAL_LIQUIDADO"));
        }

        // A new HTTP scope has the same durable GUID. It must return the
        // committed reservation and must never create a second bank Payment.
        var retryProof = await f.Proof();
        await using (var retryDb = f.Open())
        {
            ControllerBase retry; IActionResult action;
            if (legacy)
            {
                var old = LegacyController(f, retryDb, retryProof, key); retry = old;
                action = await old.SolicitarRetiroReal(new() { Monto = 100m });
            }
            else
            {
                var current = Controller(f, retryDb, retryProof, key); retry = current;
                var request = new ConfirmarEnvioBrebRequest { IdPreparacion = preparation!.Value };
                action = merchant
                    ? await current.ConfirmarComercio(f.Merchant!.Value, request, default)
                    : await current.ConfirmarUsuario(request, default);
            }
            Assert.Equal("true", retry.Response.Headers["Idempotent-Replayed"].ToString());
            var replay = Response(action); Assert.Equal(response.IdBrebRetiro, replay.IdBrebRetiro);
            Assert.Equal("ENVIADO_PASSPORT", replay.Estado);
        }
        Assert.Equal((900m, 100m, 1, 1, 1), await f.Photo());
        Assert.Equal(1, f.Payments.Core.Creates); Assert.Equal(1, f.Payments.Core.Payments);
    }

    private static BrebEnviosController Controller(BrebDestinoOperacionFixture f, Xpay.Api.Data.XpayDbContext db,
        PruebaPinTransaccional proof, Guid key)
        => new(f.Service(db), f.PaymentService(db)) { ControllerContext = new() { HttpContext = HttpContext(f, proof, key) } };

    private static BrebController LegacyController(BrebDestinoOperacionFixture f, Xpay.Api.Data.XpayDbContext db,
        PruebaPinTransaccional proof, Guid key)
        => new(null!, new AuditLogService(NullLogger<AuditLogService>.Instance, f.Config), f.Config, null!, null!, f.PaymentService(db))
        { ControllerContext = new() { HttpContext = HttpContext(f, proof, key) } };

    private static DefaultHttpContext HttpContext(BrebDestinoOperacionFixture f, PruebaPinTransaccional proof, Guid key)
    {
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim("idUsuario", f.Actor.ToString(CultureInfo.InvariantCulture)),
            new Claim("idPersona", f.Persona.ToString(CultureInfo.InvariantCulture)),
            new Claim(ClaimTypes.Role, f.Merchant.HasValue ? "COMERCIO" : "USUARIO_FINAL")
        }, "SyntheticOnly")) };
        http.Request.Headers["Idempotency-Key"] = key.ToString("D"); proof.Guardar(http);
        return http;
    }

    private static RetiroRealResponse Response(IActionResult action)
    {
        var ok = Assert.IsType<OkObjectResult>(action);
        var envelope = JsonSerializer.SerializeToElement(ok.Value);
        Assert.True(envelope.GetProperty("success").GetBoolean());
        return Assert.IsType<RetiroRealResponse>(envelope.GetProperty("data").Deserialize<RetiroRealResponse>());
    }

    private sealed class FailSettlementCommit(long wallet) : DbTransactionInterceptor
    {
        internal int Failures { get; private set; }
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken ct = default)
        {
            if (eventData.Context?.ChangeTracker.Entries<PassportBrebRetiro>()
                .Any(e => e.Entity.IdWallet == wallet && e.Entity.Estado == "LIQUIDADO" && e.Entity.FechaLiquidacion.HasValue) == true)
            {
                ++Failures;
                throw new InvalidOperationException("Synthetic disconnect before committing settlement; bank accepted once.");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FailCommit : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken ct = default)
            => throw new InvalidOperationException("Synthetic disconnect immediately before financial commit.");
    }
}
