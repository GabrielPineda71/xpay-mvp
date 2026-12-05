using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Controllers;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

// SQL is restricted by the continuity fixture to an explicitly enabled,
// disposable loopback database. The only provider is the in-memory fake below;
// its Create method always fails, and no HTTP client or credential is created.
[Collection("SqlIntegration")]
public sealed class ContinuidadRecargaBrebSqlTests
{
    private const string Cuenta = "11111111-1111-4111-8111-111111111111";
    private const string Cliente = "22222222-2222-4222-8222-222222222222";
    private const string Llave = "33333333-3333-4333-8333-333333333333";
    private const decimal Inicial = 1_000m;
    private const decimal Importe = 5_000m;

    [Fact]
    public async Task GET_autenticado_SETTLED_sin_webhook_abona_una_vez_y_deja_evidencia_durable()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var pago = f.NuevoPago(); var proveedor = f.Proveedor(pago);
        await using (var db = f.Abrir())
        {
            var resultado = await f.Servicio(db, proveedor).ConciliarPagoAutenticadoAsync(pago);
            Assert.Equal("APLICADA", resultado.Estado);
            Assert.True(resultado.IdCaso > 0); Assert.True(resultado.IdRecarga > 0);
            Assert.Equal(f.Primera.Wallet, resultado.IdWallet);
            var caso = await db.WalletRecargasBrebInbox.AsNoTracking().SingleAsync(i => i.PassportPaymentId == pago);
            Assert.Equal(resultado.IdCaso, caso.IdInbox); Assert.Equal("APLICADA", caso.Estado);
            Assert.Equal(resultado.IdRecarga, caso.IdRecarga);
            Assert.Equal("CONSULTA_PASSPORT", caso.Fuente); Assert.Null(caso.IdEventoFirmado);
            Assert.False(await db.PassportWebhookEvents.AnyAsync(e => e.PassportPaymentId == pago));
        }
        Assert.Single(proveedor.Consultas); Assert.Equal(pago, proveedor.Consultas.Single());
        Assert.Equal(0, proveedor.Creaciones);
        await f.EfectosAsync(1, Importe);
    }

    [Fact]
    public async Task Webhook_y_consulta_autenticada_concurrentes_acreditan_un_solo_pago()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var pago = f.NuevoPago(); var proveedor = f.Proveedor(pago);
        var salida = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Consultar()
        {
            await using var db = f.Abrir(); await salida.Task;
            await f.Servicio(db, proveedor).ConciliarPagoAutenticadoAsync(pago);
        }
        async Task Notificar()
        {
            await salida.Task; await f.WebhookAsync(pago, proveedor);
        }
        var consulta = Consultar(); var webhook = Notificar(); salida.SetResult();
        await Task.WhenAll(consulta, webhook).WaitAsync(TimeSpan.FromSeconds(30));
        await using (var db = f.Abrir())
            Assert.Equal("APLICADA", (await f.Servicio(db, proveedor).ConciliarPagoAutenticadoAsync(pago)).Estado);
        await f.WebhookAsync(pago, proveedor);
        await f.EfectosAsync(1, Importe);
        Assert.Equal(0, proveedor.Creaciones);
    }

    [Fact]
    public async Task Respuesta_perdida_replay_y_otro_pago_conservan_un_abono_por_payment_id()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var primero = f.NuevoPago(); var segundo = f.NuevoPago();
        var proveedor = f.Proveedor(primero);
        long caso, recarga;
        // Discard the first HTTP-level result after the database commit.
        await using (var db = f.Abrir())
        {
            await f.Servicio(db, proveedor).ConciliarPagoAutenticadoAsync(primero);
            var original = await db.WalletRecargasBrebInbox.AsNoTracking().SingleAsync(i => i.PassportPaymentId == primero);
            caso = original.IdInbox; recarga = original.IdRecarga!.Value;
        }
        await using (var db = f.Abrir())
            await f.Servicio(db, f.Proveedor(segundo)).ConciliarPagoAutenticadoAsync(segundo);
        await using (var db = f.Abrir())
        {
            var replay = await f.Servicio(db, proveedor).ConciliarPagoAutenticadoAsync(primero);
            Assert.Equal(caso, replay.IdCaso); Assert.Equal(recarga, replay.IdRecarga);
            Assert.Equal("APLICADA", replay.Estado);
        }
        await f.EfectosAsync(2, Importe * 2);
        Assert.Equal(0, proveedor.Creaciones);
    }

    [Fact]
    public async Task Pago_sin_referencia_conserva_caso_para_revision_y_nunca_adivina_wallet()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var pago = f.NuevoPago(); var proveedor = f.Proveedor(pago, referencia: false);
        long caso;
        await using (var db = f.Abrir())
        {
            var resultado = await f.Servicio(db, proveedor).ConciliarPagoAutenticadoAsync(pago);
            Assert.Equal("REQUIERE_REVISION", resultado.Estado); Assert.Null(resultado.IdRecarga); Assert.Null(resultado.IdWallet);
            caso = resultado.IdCaso;
        }
        await using (var db = f.Abrir())
        {
            var repetido = await f.Servicio(db, proveedor).ConciliarPagoAutenticadoAsync(pago);
            Assert.Equal(caso, repetido.IdCaso); Assert.Equal("REQUIERE_REVISION", repetido.Estado);
            Assert.Equal(1, await db.WalletRecargasBrebInbox.CountAsync(i => i.PassportPaymentId == pago));
        }
        await f.EfectosAsync(0, 0);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("cuenta")]
    [InlineData("direccion")]
    [InlineData("moneda")]
    [InlineData("montoCero")]
    [InlineData("montoNegativo")]
    [InlineData("montoFraccion")]
    [InlineData("montoAusente")]
    [InlineData("estadoPendiente")]
    [InlineData("estadoRechazado")]
    [InlineData("referenciaDesconocida")]
    [InlineData("referenciaAjena")]
    public async Task Consulta_con_datos_ajenos_o_no_liquidados_nunca_acredita(string campo)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var pago = f.NuevoPago(); var respuesta = f.Respuesta(pago);
        switch (campo)
        {
            case "id": respuesta.Id = f.NuevoPago(); break;
            case "cuenta": respuesta.AccountId = Guid.NewGuid().ToString("D"); break;
            case "direccion": respuesta.Direction = "OUTBOUND"; break;
            case "moneda": respuesta.Amount!.Currency = "USD"; break;
            case "montoCero": respuesta.Amount!.Value = 0m; break;
            case "montoNegativo": respuesta.Amount!.Value = -1m; break;
            case "montoFraccion": respuesta.Amount!.Value = 5000.001m; break;
            case "montoAusente": respuesta.Amount = null; break;
            case "estadoPendiente": respuesta.Status = "PROCESSING"; break;
            case "estadoRechazado": respuesta.Status = "REJECTED"; break;
            case "referenciaDesconocida": respuesta.QrCodeReference = LibranzaRecaudoReferencia.PrefijoPassportQr + "W" + LibranzaRecaudoReferencia.Generar(); break;
            case "referenciaAjena": respuesta.QrCodeReference = "REFERENCIA-AJENA-SINTETICA"; break;
        }
        var proveedor = new ClienteConsulta(pago, () => respuesta);
        await using (var db = f.Abrir())
        {
            // A defensive rejection may be an exception or a durable review
            // result; either way it must leave no financial effects.
            _ = await Record.ExceptionAsync(() => f.Servicio(db, proveedor).ConciliarPagoAutenticadoAsync(pago));
        }
        Assert.Single(proveedor.Consultas); Assert.Equal(0, proveedor.Creaciones);
        await f.EfectosAsync(0, 0);
    }

    [Fact]
    public async Task Asignacion_manual_auditada_consulta_de_nuevo_y_no_puede_abonar_a_otro_usuario_despues()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var pago = f.NuevoPago(); var proveedor = f.Proveedor(pago, referencia: false);
        var (caso, huella) = await f.CasoAsync(pago, proveedor);
        await using (var db = f.Abrir())
        {
            var resultado = await f.Servicio(db, proveedor).AsignarManualmenteAsync(
                caso, f.Primera.Usuario, "Soporte sintético conciliación bancaria QA", huella, f.Admin);
            Assert.Equal("APLICADA", resultado.Estado); Assert.Equal(f.Primera.Wallet, resultado.IdWallet);
            var evidencia = await db.WalletRecargasBrebInbox.AsNoTracking().SingleAsync(i => i.IdInbox == caso);
            Assert.Equal(f.Admin, evidencia.AsignadoPor); Assert.Equal(f.Primera.Usuario, evidencia.IdUsuarioAsignado);
            Assert.Equal("Soporte sintético conciliación bancaria QA", evidencia.ReferenciaSoporte);
            Assert.Equal(1, await db.Auditorias.CountAsync(a => a.IdUsuario == f.Admin
                && a.Accion == "RECARGA_BREB_ASIGNADA" && a.Entidad == "wallet_recargas_breb_inbox"
                && a.IdEntidad == caso.ToString(CultureInfo.InvariantCulture)));
        }
        Assert.True(proveedor.Consultas.Count >= 2, "La aprobación manual requiere una nueva consulta autenticada al proveedor.");
        await using (var db = f.Abrir())
            _ = await Record.ExceptionAsync(() => f.Servicio(db, proveedor).AsignarManualmenteAsync(
                caso, f.Segunda.Usuario, "No debe reasignar un pago ya acreditado", huella, f.Admin));
        await f.EfectosAsync(1, Importe);
    }

    [Theory]
    [InlineData("walletBloqueada")]
    [InlineData("actorSinRol")]
    [InlineData("rolRevocado")]
    [InlineData("huellaDistinta")]
    [InlineData("sinSoporte")]
    public async Task Asignacion_manual_sin_requisitos_no_deja_dinero(string campo)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var pago = f.NuevoPago(); var proveedor = f.Proveedor(pago, referencia: false);
        var (caso, huella) = await f.CasoAsync(pago, proveedor);
        await using (var db = f.Abrir())
        {
            if (campo == "walletBloqueada")
                await db.Wallets.Where(w => w.IdWallet == f.Primera.Wallet).ExecuteUpdateAsync(s => s.SetProperty(w => w.Estado, "BLOQUEADA"));
            if (campo == "rolRevocado")
                await db.UsuarioRoles.Where(r => r.IdUsuario == f.Admin).ExecuteUpdateAsync(s => s.SetProperty(r => r.Estado, "INACTIVO"));
        }
        await using (var db = f.Abrir())
        {
            var error = await Record.ExceptionAsync(() => f.Servicio(db, proveedor).AsignarManualmenteAsync(caso,
                f.Primera.Usuario, campo == "sinSoporte" ? "" : "Soporte sintético QA",
                campo == "huellaDistinta" ? "foto-distinta-sintetica" : huella,
                campo == "actorSinRol" ? f.Primera.Usuario : f.Admin));
            Assert.NotNull(error);
        }
        await f.EfectosAsync(0, 0);
    }

    [Theory]
    [InlineData("monto")]
    [InlineData("cuenta")]
    [InlineData("direccion")]
    [InlineData("estado")]
    public async Task Asignacion_manual_revalida_GET_fresco_y_no_usa_datos_antiguos(string campo)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var pago = f.NuevoPago(); var respuesta = f.Respuesta(pago, referencia: false);
        var proveedor = new ClienteConsulta(pago, () => respuesta);
        var (caso, huella) = await f.CasoAsync(pago, proveedor);
        switch (campo)
        {
            case "monto": respuesta.Amount!.Value = Importe + 1m; break;
            case "cuenta": respuesta.AccountId = Guid.NewGuid().ToString("D"); break;
            case "direccion": respuesta.Direction = "OUTBOUND"; break;
            case "estado": respuesta.Status = "PROCESSING"; break;
        }
        await using (var db = f.Abrir())
            _ = await Record.ExceptionAsync(() => f.Servicio(db, proveedor).AsignarManualmenteAsync(
                caso, f.Primera.Usuario, "Soporte sintético QA", huella, f.Admin));
        Assert.True(proveedor.Consultas.Count >= 2);
        await f.EfectosAsync(0, 0);
    }

    [Fact]
    public async Task Rollback_antes_commit_revierte_abono_ledger_y_recibo_y_permite_reconsultar()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var pago = f.NuevoPago(); var proveedor = f.Proveedor(pago);
        var fallo = new FallarCommit(pago);
        await using (var db = f.Abrir(fallo))
            Assert.NotNull(await Record.ExceptionAsync(() => f.Servicio(db, proveedor).ConciliarPagoAutenticadoAsync(pago)));
        Assert.True(fallo.Ejecutado, "El fallo debe ocurrir al confirmar el abono, después de persistir sus efectos dentro de la transacción.");
        await f.EfectosAsync(0, 0);
        await using (var db = f.Abrir())
            Assert.Equal("APLICADA", (await f.Servicio(db, proveedor).ConciliarPagoAutenticadoAsync(pago)).Estado);
        await f.EfectosAsync(1, Importe);
    }

    [Fact]
    public async Task Rollback_manual_no_confirma_el_abono_y_permite_revision_y_reintento()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var pago = f.NuevoPago(); var proveedor = f.Proveedor(pago, referencia: false);
        var (caso, huella) = await f.CasoAsync(pago, proveedor);
        var fallo = new FallarCommit(pago);
        await using (var db = f.Abrir(fallo))
            Assert.NotNull(await Record.ExceptionAsync(() => f.Servicio(db, proveedor).AsignarManualmenteAsync(
                caso, f.Primera.Usuario, "Soporte sintético QA", huella, f.Admin)));
        Assert.True(fallo.Ejecutado);
        await f.EfectosAsync(0, 0);
        await using (var db = f.Abrir())
        {
            var pendiente = await db.WalletRecargasBrebInbox.AsNoTracking().SingleAsync(i => i.IdInbox == caso);
            Assert.NotEqual("APLICADA", pendiente.Estado); Assert.Null(pendiente.IdRecarga);
            var actual = WalletRecargaBrebInboxService.CalcularHuellaRevision(pendiente);
            Assert.Equal("APLICADA", (await f.Servicio(db, proveedor).AsignarManualmenteAsync(
                caso, f.Primera.Usuario, "Soporte sintético QA", actual, f.Admin)).Estado);
        }
        await f.EfectosAsync(1, Importe);
    }

    [Theory]
    [InlineData("paymentId")]
    [InlineData("referencia")]
    public async Task Lote_de_otro_producto_identificado_en_base_no_se_abona_ni_se_asigna_a_Wallet(string coincidencia)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var pago = f.NuevoPago(); var proveedor = f.Proveedor(pago);
        await f.CrearLoteAsync(coincidencia == "paymentId" ? pago : f.NuevoPago(),
            coincidencia == "referencia" ? f.Primera.Referencia : LibranzaRecaudoReferencia.Generar());
        await using (var db = f.Abrir())
        {
            var resultado = await f.Servicio(db, proveedor).ConciliarPagoAutenticadoAsync(pago);
            Assert.Equal("REQUIERE_REVISION", resultado.Estado); Assert.Null(resultado.IdRecarga);
            var caso = await db.WalletRecargasBrebInbox.AsNoTracking().SingleAsync(i => i.IdInbox == resultado.IdCaso);
            Assert.Equal("OTRO_PRODUCTO", caso.Motivo);
            Assert.False(WalletRecargaBrebInboxService.PuedeAsignarManualmente(caso));
            Assert.NotNull(await Record.ExceptionAsync(() => f.Servicio(db, proveedor).AsignarManualmenteAsync(
                caso.IdInbox, f.Primera.Usuario, "Soporte sintético que no habilita otro producto",
                WalletRecargaBrebInboxService.CalcularHuellaRevision(caso), f.Admin)));
        }
        await f.EfectosAsync(0, 0);
    }

    [Fact]
    public async Task Referencia_existente_de_otra_Wallet_no_admite_asignacion_manual_al_usuario_elegido()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var pago = f.NuevoPago(); var proveedor = f.Proveedor(pago);
        // Temporarily unavailable destination preserves the correctly identified
        // payment for review; it must not redirect the funds to another user.
        await using (var db = f.Abrir())
            await db.Wallets.Where(w => w.IdWallet == f.Primera.Wallet).ExecuteUpdateAsync(s => s.SetProperty(w => w.Estado, "BLOQUEADA"));
        await using (var db = f.Abrir())
            Assert.NotNull(await Record.ExceptionAsync(() => f.Servicio(db, proveedor).ConciliarPagoAutenticadoAsync(pago)));
        await using (var db = f.Abrir())
        {
            var caso = await db.WalletRecargasBrebInbox.AsNoTracking().SingleAsync(i => i.PassportPaymentId == pago);
            Assert.Null(caso.IdRecarga);
            Assert.NotNull(await Record.ExceptionAsync(() => f.Servicio(db, proveedor).AsignarManualmenteAsync(
                caso.IdInbox, f.Segunda.Usuario, "Soporte sintético no cambia la referencia de destino",
                WalletRecargaBrebInboxService.CalcularHuellaRevision(caso), f.Admin)));
        }
        await f.EfectosAsync(0, 0);
    }

    [Fact]
    public async Task Controller_claim_ADMIN_sin_rol_vigente_en_base_no_lee_ni_asigna_ni_consulta_proveedor()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var pago = f.NuevoPago(); var proveedor = f.Proveedor(pago, referencia: false);
        long caso;
        await using (var db = f.Abrir())
            caso = (await f.Servicio(db, proveedor).RegistrarDescubiertoAsync(pago)).IdCaso;
        foreach (var actor in new[] { f.Primera.Usuario, f.Admin })
        {
            await using var db = f.Abrir();
            if (actor == f.Admin)
                await db.UsuarioRoles.Where(r => r.IdUsuario == f.Admin)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.Estado, "INACTIVO"));
            // Both principals falsely claim ADMIN_XPAY; the current SQL roles
            // must decide access even when the MVC authorization attribute is
            // bypassed by a direct controller call.
            var api = f.Controller(db, proveedor, actor);
            Assert.IsType<ForbidResult>(await api.Listar());
            Assert.IsType<ForbidResult>(await api.Obtener(caso, CancellationToken.None));
            Assert.IsType<ForbidResult>(await api.BuscarDestinatarios("Recarga", CancellationToken.None));
            Assert.IsType<ForbidResult>(await api.Asignar(caso,
                new(f.Primera.Usuario, "Soporte sintético QA", new string('0', 64), true), CancellationToken.None));
        }
        Assert.Empty(proveedor.Consultas); Assert.Equal(0, proveedor.Creaciones);
        await f.EfectosAsync(0, 0);
    }

    [Fact]
    public async Task Controller_confirmacion_soporte_o_huella_invalidos_devuelven_400_sin_GET_ni_abono()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var pago = f.NuevoPago(); var proveedor = f.Proveedor(pago, referencia: false);
        await using var db = f.Abrir();
        var caso = (await f.Servicio(db, proveedor).RegistrarDescubiertoAsync(pago)).IdCaso;
        var api = f.Controller(db, proveedor, f.Admin);
        AsignarRecargaBrebRequest[] solicitudes =
        [
            new(f.Primera.Usuario, "Soporte sintético QA", new string('0', 64), false),
            new(f.Primera.Usuario, "corto", new string('0', 64), true),
            new(f.Primera.Usuario, "Soporte sintético QA", "mal", true),
            new(f.Primera.Usuario, "Soporte sintético QA", new string('g', 64), true),
        ];
        foreach (var solicitud in solicitudes)
            Assert.IsType<BadRequestObjectResult>(await api.Asignar(caso, solicitud, CancellationToken.None));
        Assert.Empty(proveedor.Consultas); Assert.Equal(0, proveedor.Creaciones);
        await f.EfectosAsync(0, 0);
    }

    [Theory]
    [InlineData("pago")]
    [InlineData("inbox")]
    public async Task DDL_060_rechaza_garantia_de_unicidad_alterada_sin_reparar_ni_cambiar_el_abono(string garantia)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var pago = f.NuevoPago(); var proveedor = f.Proveedor(pago);
        long recarga;
        await using (var db = f.Abrir())
            recarga = (await f.Servicio(db, proveedor).ConciliarPagoAutenticadoAsync(pago)).IdRecarga!.Value;
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "database"))) root = root.Parent;
        Assert.NotNull(root);
        var ddl = await File.ReadAllTextAsync(Path.Combine(root!.FullName, "database", "060_wallet_recarga_breb_conciliacion.sql"));
        await using (var db = f.Abrir())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var cambio = garantia == "pago"
                ? "ALTER TABLE dbo.wallet_recargas_breb_inbox DROP CONSTRAINT uq_wrbi_pago"
                : "DROP INDEX uq_wrb_inbox ON dbo.wallet_recargas_breb";
            await db.Database.ExecuteSqlRawAsync(cambio);
            async Task Aplicar()
            {
                foreach (var batch in Regex.Split(ddl, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    if (!string.IsNullOrWhiteSpace(batch)) await db.Database.ExecuteSqlRawAsync(batch);
            }
            var ex = await Assert.ThrowsAsync<SqlException>(Aplicar);
            Assert.Equal(59601, ex.Number);
        }
        await using (var db = f.Abrir())
        {
            var original = await db.WalletRecargasBrebInbox.AsNoTracking().SingleAsync(x => x.PassportPaymentId == pago);
            Assert.Equal(recarga, original.IdRecarga); Assert.Equal("APLICADA", original.Estado);
        }
        await f.EfectosAsync(1, Importe);
    }

    [Fact]
    public async Task Controller_lista_y_destinatarios_enmascaran_datos_y_error_del_proveedor_no_se_expone()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var pago = f.NuevoPago(); var proveedor = f.Proveedor(pago, referencia: false);
        var (caso, _) = await f.CasoAsync(pago, proveedor);
        var texto = "RecargaGrupo" + Guid.NewGuid().ToString("N")[..10];
        string documento;
        await using (var db = f.Abrir())
        {
            documento = await db.Personas.Where(p => p.IdPersona == f.Primera.Persona).Select(p => p.NumeroDocumento).SingleAsync()
                ?? throw new InvalidOperationException("La fixture sintética requiere un documento.");
            await db.Personas.Where(p => p.IdPersona == f.Primera.Persona || p.IdPersona == f.Segunda.Persona)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.PrimerNombre, texto));
            await db.Wallets.Where(w => w.IdWallet == f.Segunda.Wallet).ExecuteUpdateAsync(s => s.SetProperty(w => w.Estado, "BLOQUEADA"));
        }
        var consultasAntes = proveedor.Consultas.Count;
        await using (var db = f.Abrir())
        {
            var api = f.Controller(db, proveedor, f.Admin);
            var bandeja = JsonRespuesta(await api.Listar());
            var fila = Assert.Single(bandeja.GetProperty("data").GetProperty("items").EnumerateArray(),
                e => e.GetProperty("idCaso").GetInt64() == caso);
            Assert.Equal("***" + pago[^4..], fila.GetProperty("pagoEnmascarado").GetString());
            Assert.DoesNotContain(pago, bandeja.GetRawText());
            Assert.DoesNotContain(Cuenta, bandeja.GetRawText());
            var destinatarios = JsonRespuesta(await api.BuscarDestinatarios(texto, CancellationToken.None));
            var persona = Assert.Single(destinatarios.GetProperty("data").EnumerateArray());
            Assert.Equal(f.Primera.Usuario, persona.GetProperty("idUsuario").GetInt64());
            Assert.Equal("***" + documento[^4..], persona.GetProperty("documentoEnmascarado").GetString());
            Assert.DoesNotContain(documento, destinatarios.GetRawText());
        }
        Assert.Equal(consultasAntes, proveedor.Consultas.Count);
        const string errorPrivado = "PROVIDER_RAW_CANARY_no_debe_aparecer_en_respuesta";
        var fallido = new ClienteConsulta(pago, () => throw new PassportTransportException(errorPrivado));
        await using (var db = f.Abrir())
        {
            var error = Assert.IsType<ObjectResult>(await f.Controller(db, fallido, f.Admin).ConsultarBanco(caso, CancellationToken.None));
            Assert.Equal(502, error.StatusCode);
            var json = JsonSerializer.Serialize(error.Value);
            Assert.DoesNotContain(errorPrivado, json); Assert.DoesNotContain(pago, json);
            Assert.DoesNotContain(documento, json);
        }
        Assert.Single(fallido.Consultas); Assert.Equal(0, fallido.Creaciones);
        await f.EfectosAsync(0, 0);
    }

    [Fact]
    public async Task Controller_POST_manual_y_GET_propio_devuelven_recibo_sin_repetir_abono_ni_GET_bancario()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var pago = f.NuevoPago(); var proveedor = f.Proveedor(pago, referencia: false);
        var (caso, huella) = await f.CasoAsync(pago, proveedor);
        var solicitud = new AsignarRecargaBrebRequest(f.Primera.Usuario, "Soporte sintético controller QA", huella, true);
        long recarga;
        await using (var db = f.Abrir())
        {
            var api = f.Controller(db, proveedor, f.Admin);
            var confirmado = JsonRespuesta(await api.Asignar(caso, solicitud, CancellationToken.None));
            var datos = confirmado.GetProperty("data");
            Assert.Equal("APLICADA", datos.GetProperty("estado").GetString());
            Assert.Equal(f.Primera.Usuario, datos.GetProperty("idUsuarioDestino").GetInt64());
            recarga = datos.GetProperty("idRecarga").GetInt64(); Assert.True(recarga > 0);
            Assert.DoesNotContain(pago, confirmado.GetRawText());
        }
        var consultasTrasAbono = proveedor.Consultas.Count;
        await using (var db = f.Abrir())
        {
            var api = f.Controller(db, proveedor, f.Admin);
            var lectura = JsonRespuesta(await api.Obtener(caso, CancellationToken.None));
            Assert.Equal(recarga, lectura.GetProperty("data").GetProperty("idRecarga").GetInt64());
            var replay = JsonRespuesta(await api.Asignar(caso, solicitud, CancellationToken.None));
            Assert.Equal(recarga, replay.GetProperty("data").GetProperty("idRecarga").GetInt64());
        }
        Assert.Equal(consultasTrasAbono, proveedor.Consultas.Count);
        Assert.Equal(0, proveedor.Creaciones); await f.EfectosAsync(1, Importe);
    }

    [Fact]
    public async Task Worker_rota_los_cinco_GET_fallidos_y_consulta_el_sexto_pago_sin_inanicion()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); await f.PrepararCursorAsync();
        var pagos = Enumerable.Range(0, 6).Select(_ => f.NuevoPago()).ToArray();
        var proveedor = new ClienteVarios(pagos, id => pagos.Take(5).Contains(id)
            ? throw new PassportTransportException("Fallo sintético permanente de los primeros cinco GET.")
            : f.Respuesta(id));
        var busqueda = new BusquedaVacia();
        await using (var db = f.Abrir())
        {
            foreach (var pago in pagos) await f.Servicio(db, proveedor).RegistrarDescubiertoAsync(pago);
            await f.Runner(db, proveedor, busqueda).EjecutarUnaPaginaAsync();
        }
        Assert.Equal(pagos.Take(5), proveedor.Consultas.ToArray());
        await f.EfectosAsync(0, 0);
        await using (var db = f.Abrir())
        {
            var casos = await db.WalletRecargasBrebInbox.AsNoTracking().Where(i => pagos.Contains(i.PassportPaymentId)).ToListAsync();
            Assert.Equal(6, casos.Count);
            Assert.All(casos.Where(i => pagos.Take(5).Contains(i.PassportPaymentId)), i => Assert.NotNull(i.FechaUltimoIntento));
            Assert.Null(casos.Single(i => i.PassportPaymentId == pagos[5]).FechaUltimoIntento);
            var cursor = await db.WalletRecargasBrebCursors.AsNoTracking().SingleAsync(c => c.PassportAccountId == Cuenta);
            Assert.Null(cursor.LeaseId); Assert.Null(cursor.LeaseHastaUtc);
            await db.WalletRecargasBrebCursors.Where(c => c.PassportAccountId == Cuenta)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.ProximaConsultaUtc, DateTime.UtcNow.AddSeconds(-1)));
        }
        await using (var db = f.Abrir()) await f.Runner(db, proveedor, busqueda).EjecutarUnaPaginaAsync();
        Assert.Equal(10, proveedor.Consultas.Count); Assert.Equal(pagos[5], proveedor.Consultas.ToArray()[5]);
        Assert.Equal(2, busqueda.Consultas); Assert.Equal(0, proveedor.Creaciones);
        await f.EfectosAsync(1, Importe);
    }

    [Fact]
    public async Task Worker_listado_caido_no_impide_recuperar_un_pago_ya_descubierto_y_libera_lease()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); await f.PrepararCursorAsync();
        var pago = f.NuevoPago(); var proveedor = f.Proveedor(pago);
        var busqueda = new BusquedaVacia(new PassportTransportException("Listado sintético temporalmente caído."));
        await using (var db = f.Abrir())
        {
            await f.Servicio(db, proveedor).RegistrarDescubiertoAsync(pago);
            await f.Runner(db, proveedor, busqueda).EjecutarUnaPaginaAsync();
        }
        Assert.Equal(1, busqueda.Consultas); Assert.Equal(pago, Assert.Single(proveedor.Consultas));
        await using (var db = f.Abrir())
        {
            var cursor = await db.WalletRecargasBrebCursors.AsNoTracking().SingleAsync(c => c.PassportAccountId == Cuenta);
            Assert.Null(cursor.LeaseId); Assert.Null(cursor.LeaseHastaUtc);
            Assert.Equal("CONSULTA_NO_DISPONIBLE", cursor.UltimoError);
            Assert.NotNull(cursor.ProximaConsultaUtc);
            var caso = await db.WalletRecargasBrebInbox.AsNoTracking().SingleAsync(i => i.PassportPaymentId == pago);
            Assert.Equal("APLICADA", caso.Estado); Assert.NotNull(caso.FechaUltimoIntento);
        }
        Assert.Equal(0, proveedor.Creaciones); await f.EfectosAsync(1, Importe);
    }

    private static JsonElement JsonRespuesta(IActionResult resultado)
    {
        var ok = Assert.IsType<OkObjectResult>(resultado);
        return JsonSerializer.SerializeToElement(ok.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    private sealed class FallarCommit(string pago) : DbTransactionInterceptor
    {
        public bool Ejecutado { get; private set; }
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.ChangeTracker.Entries<WalletRecargaBreb>()
                .Any(e => e.Entity.PassportPaymentId == pago) == true)
            {
                Ejecutado = true;
                throw new InvalidOperationException("Fallo sintético antes del commit de recarga.");
            }
            return new(result);
        }
    }

    private sealed class ClienteConsulta(string esperado, Func<PassportPaymentResponse> respuesta) : IPassportPaymentClient
    {
        public ConcurrentQueue<string> Consultas { get; } = new();
        private int creaciones;
        public int Creaciones => Volatile.Read(ref creaciones);
        public Task<PassportPaymentResponse> RetrievePaymentAsync(string paymentId, CancellationToken cancellationToken = default)
        {
            Assert.Equal(esperado, paymentId); Consultas.Enqueue(paymentId);
            // Each request receives its own DTO, as a real deserialization would.
            return Task.FromResult(JsonSerializer.Deserialize<PassportPaymentResponse>(JsonSerializer.Serialize(respuesta()))!);
        }
        public Task<PassportPaymentResponse> CreateBrebPaymentAsync(PassportCreatePaymentRequest request,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref creaciones);
            throw new InvalidOperationException("Una recarga entrante nunca inicia otro pago.");
        }
    }

    private sealed class ClienteVarios(IReadOnlyCollection<string> permitidos, Func<string, PassportPaymentResponse> respuesta)
        : IPassportPaymentClient
    {
        public ConcurrentQueue<string> Consultas { get; } = new();
        private int creaciones;
        public int Creaciones => Volatile.Read(ref creaciones);
        public Task<PassportPaymentResponse> RetrievePaymentAsync(string paymentId, CancellationToken cancellationToken = default)
        {
            Assert.Contains(paymentId, permitidos); Consultas.Enqueue(paymentId);
            return Task.FromResult(respuesta(paymentId));
        }
        public Task<PassportPaymentResponse> CreateBrebPaymentAsync(PassportCreatePaymentRequest request, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref creaciones);
            throw new InvalidOperationException("La conciliación entrante nunca inicia pagos.");
        }
    }

    private sealed class BusquedaVacia(Exception? error = null) : IPassportPaymentSearchClient
    {
        private int consultas;
        public int Consultas => Volatile.Read(ref consultas);
        public Task<PassportListPaymentsResponse> ListInboundSettledAsync(string accountId, DateTime desdeUtc, DateTime hastaUtc,
            int pagina, int tamano, string? primerTimestamp, CancellationToken ct = default)
        {
            Assert.Equal(Cuenta, accountId); Assert.Equal(DateTimeKind.Utc, desdeUtc.Kind); Assert.Equal(DateTimeKind.Utc, hastaUtc.Kind);
            Assert.True(hastaUtc > desdeUtc); Assert.Equal(1, pagina); Assert.InRange(tamano, 1, 25);
            Interlocked.Increment(ref consultas);
            if (error is not null) throw error;
            return Task.FromResult(new PassportListPaymentsResponse
            {
                Payments = [], PaginationInfo = new() { CurrentPage = 1, TotalPages = 1, TotalElements = 0 },
            });
        }
    }

    private sealed record CuentaSintetica(long Usuario, long Persona, long Wallet, string Referencia);

    private sealed class Fixture(string cs) : IAsyncDisposable
    {
        private readonly List<long> usuarios = [], personas = [], wallets = [];
        private readonly List<long> convenios = [], lotes = [];
        private readonly List<string> pagos = [];
        private int ledgerAntes;
        private bool cursorPropio;
        public CuentaSintetica Primera { get; private set; } = null!;
        public CuentaSintetica Segunda { get; private set; } = null!;
        public long Admin { get; private set; }
        private static IConfiguration Config => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [PassportOptions.EnvOperationalAccountId] = Cuenta,
            [PassportOptions.EnvOperationalCustomerId] = Cliente,
            [PassportOptions.EnvCollectionKeyId] = Llave,
        }).Build();

        public XpayDbContext Abrir(params IInterceptor[] interceptores)
        {
            var options = new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs);
            if (interceptores.Length > 0) options.AddInterceptors(interceptores);
            return new(options.Options);
        }

        public WalletRecargaBrebInboxService Servicio(XpayDbContext db, IPassportPaymentClient proveedor) =>
            new(db, Config, ControlesFinancierosPrueba.Habilitado(), proveedor,
                NullLogger<WalletRecargaBrebInboxService>.Instance);

        public WalletRecargaBrebConciliacionController Controller(XpayDbContext db, IPassportPaymentClient proveedor, long actor) =>
            new(Servicio(db, proveedor), db)
            {
                ControllerContext = new()
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new("idUsuario", actor.ToString(CultureInfo.InvariantCulture)), new(ClaimTypes.Role, "ADMIN_XPAY")], "synthetic-claims")),
                    },
                },
            };

        public WalletRecargaBrebReconciliationRunner Runner(XpayDbContext db, IPassportPaymentClient proveedor, IPassportPaymentSearchClient busqueda)
        {
            var config = new ConfigurationBuilder().AddConfiguration(Config).AddInMemoryCollection(new Dictionary<string, string?>
            {
                [WalletRecargaBrebReconciliationOptions.Enabled] = "true",
                [WalletRecargaBrebReconciliationOptions.Start] = "2026-01-01T00:00:00Z",
                [PassportOptions.EnvBaseUrl] = "https://offline.invalid",
                [PassportOptions.EnvClientId] = "synthetic-offline-only",
                [PassportOptions.EnvClientSecret] = "synthetic-offline-only",
                ["WALLET_RECARGA_RECONCILIATION_MAX_PAYMENTS"] = "5",
                ["WALLET_RECARGA_RECONCILIATION_REQUEST_DELAY_MS"] = "1000",
            }).Build();
            Assert.NotNull(WalletRecargaBrebReconciliationOptions.FromConfiguration(config));
            return new(db, config, busqueda, Servicio(db, proveedor), NullLogger<WalletRecargaBrebReconciliationRunner>.Instance);
        }

        public async Task PrepararCursorAsync()
        {
            await using var db = Abrir();
            Assert.False(await db.WalletRecargasBrebCursors.AnyAsync(c => c.PassportAccountId == Cuenta),
                "La fixture de worker requiere ser dueña de su cursor sintético.");
            cursorPropio = true;
        }

        public async Task CrearAsync()
        {
            Primera = await CuentaAsync(); Segunda = await CuentaAsync();
            var administrador = await CuentaAsync(); Admin = administrador.Usuario;
            await using var db = Abrir();
            var rol = await db.Roles.AsNoTracking().SingleAsync(r => r.Codigo == "ADMIN_XPAY" && r.Estado == "ACTIVO");
            db.UsuarioRoles.Add(new() { IdUsuario = Admin, IdRol = rol.IdRol, Estado = "ACTIVO", FechaAsignacion = DateTime.UtcNow });
            await db.SaveChangesAsync();
            ledgerAntes = await db.LedgerTransacciones.CountAsync(t => t.TipoTransaccion == "WALLET_RECARGA_BREB");
        }

        private async Task<CuentaSintetica> CuentaAsync()
        {
            await using var db = Abrir();
            var unidad = await db.Database.SqlQueryRaw<long>("SELECT id_unidad_negocio AS Value FROM unidades_negocio WHERE codigo = {0}", "XPAY_COL").SingleAsync();
            Assert.Equal(2, await db.LedgerCuentas.CountAsync(c => c.IdUnidadNegocio == unidad && c.Estado == "ACTIVA" && (c.Codigo == "110103" || c.Codigo == "210101")));
            var sufijo = Guid.NewGuid().ToString("N")[..12]; var ahora = DateTime.UtcNow;
            var persona = new Persona { IdUnidadNegocio = unidad, TipoDocumento = "CC", NumeroDocumento = "RECBREB-" + sufijo,
                PrimerNombre = "Recarga", PrimerApellido = "Sintetica", Pais = "Colombia", Estado = "ACTIVA", FechaCreacion = ahora };
            db.Personas.Add(persona); await db.SaveChangesAsync(); personas.Add(persona.IdPersona);
            var usuario = new Usuario { IdPersona = persona.IdPersona, NombreUsuario = "continuidad_recarga_" + sufijo,
                PasswordHash = "synthetic-not-a-credential", Estado = "ACTIVO", FechaCreacion = ahora };
            db.Usuarios.Add(usuario); await db.SaveChangesAsync(); usuarios.Add(usuario.IdUsuario);
            var wallet = new Wallet { IdPersona = persona.IdPersona, IdUnidadNegocio = unidad, TipoWallet = "PERSONA",
                NombreWallet = "Wallet sintética de recarga", Estado = "ACTIVA", FechaCreacion = ahora };
            db.Wallets.Add(wallet); await db.SaveChangesAsync(); wallets.Add(wallet.IdWallet);
            db.WalletSaldos.Add(new() { IdWallet = wallet.IdWallet, SaldoDisponible = Inicial, FechaActualizacion = ahora });
            var referencia = "W" + LibranzaRecaudoReferencia.Generar();
            db.WalletRecargaBrebQrs.Add(new() { IdWallet = wallet.IdWallet, IdUsuario = usuario.IdUsuario, Referencia = referencia,
                Estado = "ACTIVO", PassportAccountId = Cuenta, PassportCustomerId = Cliente, PassportKeyId = Llave,
                PassportQrId = "synthetic-qr-" + sufijo, QrCodeData = "000201010211" + sufijo,
                FechaCreacion = ahora, FechaGeneracion = ahora });
            await db.SaveChangesAsync();
            return new(usuario.IdUsuario, persona.IdPersona, wallet.IdWallet, referencia);
        }

        public string NuevoPago()
        {
            var pago = Guid.NewGuid().ToString("D"); pagos.Add(pago); return pago;
        }
        public async Task CrearLoteAsync(string pago, string referencia)
        {
            await using var db = Abrir(); var ahora = DateTime.UtcNow;
            var convenio = new LibranzaEmpresaConvenio
            {
                NombreEmpresa = "Convenio sintético de otro producto", Nit = Guid.NewGuid().ToString("N")[..15],
                Estado = "ACTIVO", PeriodicidadPago = "MENSUAL", PorcentajeMaximoCupo = 30m,
                FechaInicio = ahora.AddDays(-1), CreatedAt = ahora,
            };
            db.LibranzaEmpresasConvenio.Add(convenio); await db.SaveChangesAsync(); convenios.Add(convenio.IdConvenio);
            var lote = new LibranzaLoteRecaudo
            {
                IdConvenio = convenio.IdConvenio, FechaCorte = new(2026, 12, 15), Estado = LibranzaLoteEstados.PendientePago,
                ReferenciaPublica = referencia, PassportPaymentId = pago, MontoTotal = Importe, Moneda = "COP",
                CantidadDetalles = 1, FechaCreacion = ahora, CreadoPorUsuario = Admin,
            };
            db.LibranzaLotesRecaudo.Add(lote); await db.SaveChangesAsync(); lotes.Add(lote.IdLote);
        }
        public PassportPaymentResponse Respuesta(string pago, bool referencia = true) => new()
        {
            Id = pago, Status = "SETTLED", Direction = "INBOUND", AccountId = Cuenta,
            QrCodeReference = referencia ? LibranzaRecaudoReferencia.PrefijoPassportQr + Primera.Referencia : null,
            SettledAt = "2026-12-02T12:00:00Z",
            Amount = new() { Value = Importe, Currency = "COP" },
        };
        public ClienteConsulta Proveedor(string pago, bool referencia = true) => new(pago, () => Respuesta(pago, referencia));

        public async Task<(long Caso, string Huella)> CasoAsync(string pago, IPassportPaymentClient proveedor)
        {
            await using var db = Abrir();
            var resultado = await Servicio(db, proveedor).ConciliarPagoAutenticadoAsync(pago);
            Assert.Equal("REQUIERE_REVISION", resultado.Estado);
            var caso = await db.WalletRecargasBrebInbox.AsNoTracking().SingleAsync(i => i.IdInbox == resultado.IdCaso);
            return (caso.IdInbox, WalletRecargaBrebInboxService.CalcularHuellaRevision(caso));
        }

        public async Task WebhookAsync(string pago, IPassportPaymentClient proveedor)
        {
            var raw = JsonSerializer.Serialize(new { Event = "payment.inbound.settled", payment_id = pago,
                account_id = Cuenta, status = "SETTLED", qr_code_reference = LibranzaRecaudoReferencia.PrefijoPassportQr + Primera.Referencia,
                amount = new { value = Importe.ToString(CultureInfo.InvariantCulture), currency = "COP" } });
            Assert.True(PassportWebhookPayloadParser.TryParse(raw, out var payload));
            await using var db = Abrir(); var control = ControlesFinancierosPrueba.Habilitado();
            var recaudo = new LibranzaRecaudoAplicacionService(db, Config, NullLogger<LibranzaRecaudoAplicacionService>.Instance, control);
            var recarga = new WalletRecargaBrebService(db, Config, control, proveedor, NullLogger<WalletRecargaBrebService>.Instance);
            var webhook = new PassportWebhookService(db, TimeProvider.System, recaudo, NullLogger<PassportWebhookService>.Instance, recarga);
            await webhook.ProcessAsync(raw, payload, signatureValid: true);
        }

        public async Task EfectosAsync(int cantidad, decimal total)
        {
            await using var db = Abrir();
            var recargas = await db.WalletRecargasBreb.AsNoTracking().Where(r => wallets.Contains(r.IdWallet)).ToListAsync();
            Assert.Equal(cantidad, recargas.Count); Assert.Equal(total, recargas.Sum(r => r.Valor));
            Assert.All(recargas, r => Assert.Equal("APLICADA", r.Estado));
            Assert.Equal(Inicial + total, await db.WalletSaldos.Where(s => s.IdWallet == Primera.Wallet).Select(s => s.SaldoDisponible).SingleAsync());
            Assert.Equal(Inicial, await db.WalletSaldos.Where(s => s.IdWallet == Segunda.Wallet).Select(s => s.SaldoDisponible).SingleAsync());
            Assert.Equal(cantidad, await db.WalletMovimientos.CountAsync(m => wallets.Contains(m.IdWallet)));
            // SqlIntegration serializes this fixture. Count even a stray ledger
            // row that a faulty implementation failed to link to its recarga.
            Assert.Equal(ledgerAntes + cantidad, await db.LedgerTransacciones.CountAsync(t => t.TipoTransaccion == "WALLET_RECARGA_BREB"));
            var ids = recargas.Select(r => r.IdTransaccionLedger).ToList();
            Assert.Equal(cantidad, ids.Distinct().Count());
            Assert.Equal(cantidad, await db.LedgerTransacciones.CountAsync(t => ids.Contains(t.IdTransaccionLedger)));
            foreach (var id in ids)
            {
                var asientos = await db.LedgerMovimientos.AsNoTracking().Where(m => m.IdTransaccionLedger == id).ToListAsync();
                Assert.Equal(2, asientos.Count);
                Assert.Equal(asientos.Where(m => m.Naturaleza == "D").Sum(m => m.Valor), asientos.Where(m => m.Naturaleza == "C").Sum(m => m.Valor));
                Assert.Equal(recargas.Single(r => r.IdTransaccionLedger == id).Valor, asientos.Where(m => m.Naturaleza == "D").Sum(m => m.Valor));
            }
        }

        public async ValueTask DisposeAsync()
        {
            await using var db = Abrir();
            await SyntheticInboundClaimCleanup.EliminarAsync(db,pagos,wallets,lotes);
            var ledgerIds = await db.WalletRecargasBreb.Where(r => wallets.Contains(r.IdWallet)).Select(r => r.IdTransaccionLedger).ToListAsync();
            if (cursorPropio) await db.WalletRecargasBrebCursors.Where(c => c.PassportAccountId == Cuenta).ExecuteDeleteAsync();
            await db.WalletMovimientos.Where(m => wallets.Contains(m.IdWallet)).ExecuteDeleteAsync();
            await db.LedgerMovimientos.Where(m => ledgerIds.Contains(m.IdTransaccionLedger)).ExecuteDeleteAsync();
            await db.WalletRecargasBreb.Where(r => wallets.Contains(r.IdWallet)).ExecuteDeleteAsync();
            await db.WalletRecargasBrebInbox.Where(i => pagos.Contains(i.PassportPaymentId)).ExecuteDeleteAsync();
            await db.LibranzaLotesRecaudo.Where(l => lotes.Contains(l.IdLote)).ExecuteDeleteAsync();
            await db.LibranzaEmpresasConvenio.Where(c => convenios.Contains(c.IdConvenio)).ExecuteDeleteAsync();
            await db.WalletRecargaBrebQrs.Where(q => wallets.Contains(q.IdWallet)).ExecuteDeleteAsync();
            await db.PassportWebhookEvents.Where(e => e.PassportPaymentId != null && pagos.Contains(e.PassportPaymentId)).ExecuteDeleteAsync();
            await db.LedgerTransacciones.Where(t => ledgerIds.Contains(t.IdTransaccionLedger)).ExecuteDeleteAsync();
            await db.Auditorias.Where(a => a.IdUsuario != null && usuarios.Contains(a.IdUsuario.Value)).ExecuteDeleteAsync();
            await db.UsuarioRoles.Where(r => usuarios.Contains(r.IdUsuario)).ExecuteDeleteAsync();
            await db.WalletSaldos.Where(s => wallets.Contains(s.IdWallet)).ExecuteDeleteAsync();
            await db.Wallets.Where(w => wallets.Contains(w.IdWallet)).ExecuteDeleteAsync();
            await db.Usuarios.Where(u => usuarios.Contains(u.IdUsuario)).ExecuteDeleteAsync();
            await db.Personas.Where(p => personas.Contains(p.IdPersona)).ExecuteDeleteAsync();
        }
    }
}
