using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Data;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class ComercioPasarelaTarifasSqlTests
{
    public static IEnumerable<object[]> Formulas()
    {
        yield return new object[] { "FIJO", 100m, 0m, "SIN_IVA", 0m, 100m, 0m, 4900m };
        yield return new object[] { "PORCENTAJE", 0m, 2m, "ADICIONAL", 19m, 100m, 19m, 4881m };
        yield return new object[] { "MIXTO", 100m, 2m, "ADICIONAL", 19m, 200m, 38m, 4762m };
        yield return new object[] { "FIJO", 119m, 0m, "INCLUIDO", 19m, 100m, 19m, 4881m };
        yield return new object[] { "MIXTO", 100m, 2m, "INCLUIDO", 19m, 168.07m, 31.93m, 4800m };
        yield return new object[] { "FIJO", 0m, 0m, "SIN_IVA", 0m, 0m, 0m, 5000m };
    }

    [Theory]
    [MemberData(nameof(Formulas))]
    public async Task Banco_y_pedido_brutos_Wallet_neta_y_ledger_balanceado_sin_doble_comision(
        string tipo, decimal fijo, decimal porcentaje, string modo, decimal iva,
        decimal comisionEsperada, decimal ivaEsperado, decimal netoEsperado)
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs); await f.SembrarAsync();
        await VersionAsync(f, tipo, fijo, porcentaje, modo, iva);
        var result = await f.CrearAsync(); Assert.Equal(5000m, result.Monto);
        Assert.Equal(netoEsperado, result.Liquidacion!.Neto);
        var inbox = await f.InboxAsync(result.IdPublico);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Apply() { await ready.Task; await using var db = f.Abrir(); await f.Aplicacion(db).ProcesarInboxAsync(inbox.IdInbox); }
        var first = Apply(); var second = Apply(); ready.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30));
        await using var verify = f.Abrir(); await f.Aplicacion(verify).ProcesarInboxAsync(inbox.IdInbox);
        var pago = await verify.PasarelaPagos.SingleAsync(x => x.IdComercio == f.Comercio);
        Assert.Equal("PAID", pago.Estado); Assert.Equal(5000m, pago.Monto);
        var snapshot = await verify.PasarelaTarifasAplicadas.SingleAsync(x => x.IdPago == pago.IdPago);
        Assert.Equal(comisionEsperada, snapshot.Comision); Assert.Equal(ivaEsperado, snapshot.ValorIva);
        Assert.Equal(netoEsperado, snapshot.Neto); Assert.NotNull(snapshot.IdCobro);
        await EfectosAsync(f, netoEsperado, comisionEsperada, ivaEsperado);
        var resumen = await f.Core(verify).ResumenAsync(f.Scope);
        Assert.Equal(5000m, resumen.TotalCobros); Assert.Equal(netoEsperado, resumen.TotalNeto);
        Assert.Equal(comisionEsperada, resumen.TotalComisiones); Assert.Equal(ivaEsperado, resumen.TotalIva);
        Assert.Equal(comisionEsperada + ivaEsperado, resumen.TotalDescuentos);
        var ingreso = Assert.Single(await f.Core(verify).IngresosAsync(f.Scope));
        Assert.Equal(netoEsperado, ingreso.Liquidacion!.Neto); Assert.Equal(5000m, ingreso.Monto);
    }

    [Fact]
    public async Task Cambiar_tarifa_no_recalcula_cobro_ni_replay_y_notificacion_conserva_bruto_para_Woo_y_universal()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs); await f.SembrarAsync();
        var version = await VersionAsync(f, "MIXTO", 100, 2, "ADICIONAL", 19);
        var integration = await IntegracionAsync(f); var key = Guid.NewGuid();
        var result = await f.CrearAsync(key: key, idIntegracion: integration);
        await VersionAsync(f, "FIJO", 999, 0, "SIN_IVA", 0);
        await using (var db = f.Abrir())
        {
            var original = await db.PasarelaCobros.SingleAsync(x => x.IdPublico == result.IdPublico);
            var replay = await f.Core(db).CrearAsync(f.Scope,
                new(5000, original.ReferenciaPedido, IdEstablecimiento: f.Sede), key, integration);
            Assert.Equal(result.IdPublico, replay.IdPublico); Assert.Equal(4762m, replay.Liquidacion!.Neto);
        }
        var inbox = await f.InboxAsync(result.IdPublico);
        await using (var db = f.Abrir()) await f.Aplicacion(db).ProcesarInboxAsync(inbox.IdInbox);
        await EfectosAsync(f, 4762, 200, 38);
        await using var verify = f.Abrir();
        var snapshot = await verify.PasarelaTarifasAplicadas.SingleAsync(x => x.IdPago != null
            && verify.PasarelaPagos.Any(p => p.IdPago == x.IdPago && p.IdComercio == f.Comercio));
        Assert.Equal(version, snapshot.IdVersion);
        var body = await verify.PasarelaNotificaciones.Where(x => x.IdIntegracion == integration).Select(x => x.CuerpoJson).SingleAsync();
        using var json = JsonDocument.Parse(body);
        Assert.Equal(5000m, json.RootElement.GetProperty("data").GetProperty("monto").GetDecimal());
        Assert.Equal("PAID", json.RootElement.GetProperty("data").GetProperty("estado").GetString());
        Assert.Single(f.QrFake.Requests);
    }

    [Fact]
    public async Task Falla_de_notificacion_revierte_comision_IVA_neto_y_vinculo_de_snapshot_antes_de_reintento_unico()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs); await f.SembrarAsync();
        await VersionAsync(f, "MIXTO", 100, 2, "ADICIONAL", 19);
        var integration = await IntegracionAsync(f); var result = await f.CrearAsync(idIntegracion: integration);
        var inbox = await f.InboxAsync(result.IdPublico);
        await using (var db = f.Abrir())
        {
            var app = new ComercioPasarelaAplicacionService(db, new(db), f.Control,
                new FallaNotificacion(), NullLogger<ComercioPasarelaAplicacionService>.Instance);
            await Assert.ThrowsAsync<InvalidOperationException>(() => app.ProcesarInboxAsync(inbox.IdInbox));
        }
        await using (var db = f.Abrir())
        {
            Assert.False(await db.PasarelaPagos.AnyAsync(x => x.IdComercio == f.Comercio));
            Assert.False(await db.WalletMovimientos.AnyAsync(x => x.IdWallet == f.Wallet));
            Assert.Equal(0m, await db.WalletSaldos.Where(x => x.IdWallet == f.Wallet).Select(x => x.SaldoDisponible).SingleAsync());
            var quote = await db.PasarelaTarifasAplicadas.SingleAsync(x => x.IdCobro != null
                && db.PasarelaCobros.Any(c => c.IdCobro == x.IdCobro && c.IdComercio == f.Comercio));
            Assert.Null(quote.IdPago); Assert.Equal(238m, quote.TotalDescuento);
            Assert.False(await db.PassportInboundAsignaciones.AnyAsync(x => x.PassportPaymentId == inbox.PassportPaymentId));
            await f.Aplicacion(db).ProcesarInboxAsync(inbox.IdInbox);
        }
        await EfectosAsync(f, 4762, 200, 38);
    }

    [Fact]
    public async Task QR_fijo_usa_vigencia_bancaria_y_no_fecha_de_llegada_del_aviso()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs); await f.SembrarAsync();
        var old = await VersionAsync(f, "FIJO", 100, 0, "SIN_IVA", 0);
        PasarelaQrFijo fijo;
        await using (var db = f.Abrir())
        {
            var response = await f.Core(db).CrearQrFijoAsync(f.Scope, new("Caja", f.Sede), Guid.NewGuid());
            fijo = await db.PasarelaQrsFijos.SingleAsync(x => x.IdPublico == response.IdPublico);
        }
        var primeraFecha = DateTime.UtcNow;
        var next = await VersionAsync(f, "FIJO", 200, 0, "ADICIONAL", 19);
        var segundaFecha = DateTime.UtcNow;
        var a = await InboxFijoAsync(f, fijo, 5000, primeraFecha);
        var b = await InboxFijoAsync(f, fijo, 5000, segundaFecha);
        foreach (var id in new[] { b, a, b, a })
        { await using var db = f.Abrir(); await f.Aplicacion(db).ProcesarInboxAsync(id); }
        await using var verify = f.Abrir();
        var pagos = await verify.PasarelaPagos.Where(x => x.IdComercio == f.Comercio).ToListAsync();
        Assert.Equal(2, pagos.Count); Assert.All(pagos, p => Assert.Equal("PAID", p.Estado));
        var quotes = await verify.PasarelaTarifasAplicadas.Where(x => x.IdPago != null
            && pagos.Select(p => p.IdPago).Contains(x.IdPago.Value)).ToListAsync();
        Assert.Contains(quotes, x => x.IdVersion == old && x.Neto == 4900);
        Assert.Contains(quotes, x => x.IdVersion == next && x.Neto == 4762);
        Assert.All(quotes, x => Assert.Null(x.IdCobro));
        Assert.Equal(9662m, await verify.WalletSaldos.Where(x => x.IdWallet == f.Wallet).Select(x => x.SaldoDisponible).SingleAsync());
        Assert.Equal(2, await verify.WalletMovimientos.CountAsync(x => x.IdWallet == f.Wallet));
    }

    [Fact]
    public async Task Sin_tarifa_no_emite_cobros_nuevos_ni_QR_fijos_y_no_llama_proveedor()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs); await f.SembrarAsync();
        await using var db = f.Abrir();
        await db.ComercioTarifaVersiones.Where(x => x.IdComercioAliado == f.Aliado).ExecuteDeleteAsync();
        await Assert.ThrowsAsync<ComercioTarifaNoConfiguradaException>(() => f.Core(db).CrearAsync(f.Scope, new(5000, "sin-tarifa", IdEstablecimiento: f.Sede), Guid.NewGuid()));
        db.ChangeTracker.Clear();
        await Assert.ThrowsAsync<ComercioTarifaNoConfiguradaException>(() => f.Core(db).CrearQrFijoAsync(f.Scope, new("sin-tarifa", f.Sede), Guid.NewGuid()));
        Assert.Empty(f.QrFake.Requests);
        Assert.False(await db.PasarelaCobros.AnyAsync(x => x.IdComercio == f.Comercio));
        Assert.False(await db.PasarelaQrsFijos.AnyAsync(x => x.IdComercio == f.Comercio));
    }

    [Fact]
    public async Task Snapshot_nuevo_faltante_no_omite_la_comision_y_pago_queda_en_revision_sin_abono()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs); await f.SembrarAsync();
        await VersionAsync(f, "FIJO", 100, 0, "SIN_IVA", 0); var result = await f.CrearAsync();
        await using (var db = f.Abrir())
        {
            var id = await db.PasarelaCobros.Where(x => x.IdPublico == result.IdPublico).Select(x => x.IdCobro).SingleAsync();
            await db.PasarelaTarifasAplicadas.Where(x => x.IdCobro == id).ExecuteDeleteAsync();
        }
        var inbox = await f.InboxAsync(result.IdPublico);
        await using var verify = f.Abrir(); await f.Aplicacion(verify).ProcesarInboxAsync(inbox.IdInbox);
        var payment = await verify.PasarelaPagos.SingleAsync(x => x.IdComercio == f.Comercio);
        Assert.Equal("REVIEW", payment.Estado); Assert.Equal("TARIFA_REQUIERE_REVISION", payment.Motivo);
        Assert.Null(payment.IdTransaccionLedger);
        Assert.Equal(0m, await verify.WalletSaldos.Where(x => x.IdWallet == f.Wallet).Select(x => x.SaldoDisponible).SingleAsync());
        Assert.False(await verify.WalletMovimientos.AnyAsync(x => x.IdWallet == f.Wallet));
        Assert.Null(Assert.Single(await f.Core(verify).IngresosAsync(f.Scope)).Liquidacion);
    }

    [Fact]
    public async Task Pago_previo_a_tarifas_conserva_bruto_sin_cobro_retroactivo()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs); await f.SembrarAsync(); var result = await f.CrearAsync();
        await using (var db = f.Abrir())
        {
            var id = await db.PasarelaCobros.Where(x => x.IdPublico == result.IdPublico).Select(x => x.IdCobro).SingleAsync();
            await db.PasarelaTarifasAplicadas.Where(x => x.IdCobro == id).ExecuteDeleteAsync();
            await db.PasarelaCobros.Where(x => x.IdCobro == id).ExecuteUpdateAsync(x => x.SetProperty(c => c.CreadoUtc, DateTime.UtcNow.AddMinutes(-5)));
        }
        await VersionAsync(f, "FIJO", 100, 0, "SIN_IVA", 0);
        var inbox = await f.InboxAsync(result.IdPublico);
        await using var verify = f.Abrir(); await f.Aplicacion(verify).ProcesarInboxAsync(inbox.IdInbox);
        var t = await verify.PasarelaTarifasAplicadas.SingleAsync(x => x.IdPago != null
            && verify.PasarelaPagos.Any(p => p.IdPago == x.IdPago && p.IdComercio == f.Comercio));
        Assert.Equal("LEGADO", t.Origen); Assert.Null(t.IdVersion); Assert.Equal(5000m, t.Neto);
        await EfectosAsync(f, 5000, 0, 0);
    }

    [Fact]
    public async Task Comision_mayor_al_pago_rechaza_QR_dinamico_y_deja_pago_fijo_en_revision_sin_saldo_negativo()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs); await f.SembrarAsync();
        await VersionAsync(f, "FIJO", 6000, 0, "SIN_IVA", 0);
        await Assert.ThrowsAsync<ArgumentException>(() => f.CrearAsync());
        Assert.Empty(f.QrFake.Requests);
        PasarelaQrFijo fijo;
        await using (var db = f.Abrir())
        {
            var qr = await f.Core(db).CrearQrFijoAsync(f.Scope, new("Caja", f.Sede), Guid.NewGuid());
            fijo = await db.PasarelaQrsFijos.SingleAsync(x => x.IdPublico == qr.IdPublico);
            Assert.False(await db.PasarelaCobros.AnyAsync(x => x.IdComercio == f.Comercio));
        }
        var inbox = await InboxFijoAsync(f, fijo, 5000, DateTime.UtcNow);
        await using var verify = f.Abrir(); await f.Aplicacion(verify).ProcesarInboxAsync(inbox);
        var p = await verify.PasarelaPagos.SingleAsync(x => x.IdComercio == f.Comercio);
        Assert.Equal("REVIEW", p.Estado); Assert.Equal("TARIFA_REQUIERE_REVISION", p.Motivo);
        Assert.Null(p.IdTransaccionLedger);
        Assert.False(await verify.WalletMovimientos.AnyAsync(x => x.IdWallet == f.Wallet));
        Assert.False(await verify.PasarelaTarifasAplicadas.AnyAsync(x => x.IdPago == p.IdPago));
        Assert.Equal(0m, await verify.WalletSaldos.Where(x => x.IdWallet == f.Wallet).Select(x => x.SaldoDisponible).SingleAsync());
    }

    [Fact]
    public async Task Formula_modificada_aunque_totales_cuadren_no_sustituye_la_version_capturada()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs); await f.SembrarAsync();
        await VersionAsync(f, "FIJO", 100, 0, "SIN_IVA", 0); var result = await f.CrearAsync();
        await using (var db = f.Abrir())
        {
            var id = await db.PasarelaCobros.Where(x => x.IdPublico == result.IdPublico).Select(x => x.IdCobro).SingleAsync();
            await db.PasarelaTarifasAplicadas.Where(x => x.IdCobro == id).ExecuteUpdateAsync(x => x
                .SetProperty(t => t.ValorFijo, 200m).SetProperty(t => t.Comision, 200m)
                .SetProperty(t => t.TotalDescuento, 200m).SetProperty(t => t.Neto, 4800m));
        }
        var inbox = await f.InboxAsync(result.IdPublico);
        await using var verify = f.Abrir(); await f.Aplicacion(verify).ProcesarInboxAsync(inbox.IdInbox);
        var p = await verify.PasarelaPagos.SingleAsync(x => x.IdComercio == f.Comercio);
        Assert.Equal("REVIEW", p.Estado); Assert.Equal("TARIFA_REQUIERE_REVISION", p.Motivo);
        Assert.Null(p.IdTransaccionLedger);
        Assert.False(await verify.WalletMovimientos.AnyAsync(x => x.IdWallet == f.Wallet));
    }

    [Fact]
    public async Task Historico_pagado_sin_snapshot_sigue_mostrando_neto_original_al_cambiar_tarifas()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs); await f.SembrarAsync(); var result = await f.CrearAsync();
        var inbox = await f.InboxAsync(result.IdPublico);
        await using (var db = f.Abrir())
        {
            await f.Aplicacion(db).ProcesarInboxAsync(inbox.IdInbox);
            var id = await db.PasarelaCobros.Where(x => x.IdPublico == result.IdPublico).Select(x => x.IdCobro).SingleAsync();
            await db.PasarelaTarifasAplicadas.Where(x => x.IdCobro == id).ExecuteDeleteAsync();
        }
        await VersionAsync(f, "FIJO", 100, 0, "ADICIONAL", 19);
        await using var verify = f.Abrir();
        var ingreso = Assert.Single(await f.Core(verify).IngresosAsync(f.Scope));
        Assert.Equal("PAID", ingreso.Estado); Assert.Equal(5000m, ingreso.Liquidacion!.Neto);
        Assert.Equal("LEGADO", ingreso.Liquidacion.Origen); Assert.Equal(0m, ingreso.Liquidacion.TotalDescuento);
        var summary = await f.Core(verify).ResumenAsync(f.Scope);
        Assert.Equal(5000m, summary.TotalNeto); Assert.Equal(0m, summary.TotalComisiones); Assert.Equal(0m, summary.TotalIva);
        Assert.Equal(5000m, await verify.WalletSaldos.Where(x => x.IdWallet == f.Wallet).Select(x => x.SaldoDisponible).SingleAsync());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("SIN_ZONA")]
    public async Task QR_fijo_sin_fecha_bancaria_no_cobra_hasta_GET_enriquecido_y_conserva_tarifa_historica(string? incompleta)
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs); await f.SembrarAsync();
        var original = await VersionAsync(f, "FIJO", 100, 0, "SIN_IVA", 0);
        PasarelaQrFijo fijo;
        await using (var db = f.Abrir())
        {
            var qr = await f.Core(db).CrearQrFijoAsync(f.Scope, new("Caja", f.Sede), Guid.NewGuid());
            fijo = await db.PasarelaQrsFijos.SingleAsync(x => x.IdPublico == qr.IdPublico);
        }
        var fechaBancaria = DateTime.UtcNow;
        var payment = new PassportPaymentResponse { Id = Guid.NewGuid().ToString("D"),
            AccountId = PasarelaSqlFixture.Account, Direction = "INBOUND", Status = "SETTLED",
            QrCodeReference = Xpay.Api.Common.LibranzaRecaudoReferencia.PrefijoPassportQr + fijo.ReferenciaQr,
            Amount = new() { Value = 5000, Currency = "COP" },
            SettledAt = incompleta is null ? null : fechaBancaria.ToString("yyyy-MM-ddTHH:mm:ss.fffffff") };
        var provider = new PagoConsultaFake(payment); f.TrackPaymentId(payment.Id);
        await using (var db = f.Abrir())
        {
            var motor = new WalletRecargaBrebInboxService(db, f.Config, f.Control, provider,
                NullLogger<WalletRecargaBrebInboxService>.Instance, f.Aplicacion(db));
            await motor.ConciliarPagoAutenticadoAsync(payment.Id);
        }
        await using (var db = f.Abrir())
        {
            var pending = await db.WalletRecargasBrebInbox.SingleAsync(x => x.PassportPaymentId == payment.Id);
            Assert.Equal("PENDIENTE", pending.Estado); Assert.Equal("PASARELA_FECHA_PENDIENTE", pending.Motivo);
            Assert.Null(pending.FechaLiquidacionPassport);
            Assert.False(await db.PassportInboundAsignaciones.AnyAsync(x => x.PassportPaymentId == payment.Id));
            Assert.False(await db.PasarelaPagos.AnyAsync(x => x.PassportPaymentId == payment.Id));
            Assert.False(await db.WalletMovimientos.AnyAsync(x => x.IdWallet == f.Wallet));
            Assert.Equal(0m, await db.WalletSaldos.Where(x => x.IdWallet == f.Wallet).Select(x => x.SaldoDisponible).SingleAsync());
        }
        await VersionAsync(f, "FIJO", 200, 0, "ADICIONAL", 19);
        payment.SettledAt = fechaBancaria.ToString("O");
        for (var replay = 0; replay < 2; replay++)
        {
            await using var db = f.Abrir();
            await new WalletRecargaBrebInboxService(db, f.Config, f.Control, provider,
                NullLogger<WalletRecargaBrebInboxService>.Instance, f.Aplicacion(db)).ConciliarPagoAutenticadoAsync(payment.Id);
        }
        await EfectosAsync(f, 4900, 100, 0);
        await using var verify = f.Abrir();
        var receipt = await verify.PasarelaPagos.SingleAsync(x => x.PassportPaymentId == payment.Id);
        var applied = await verify.PasarelaTarifasAplicadas.SingleAsync(x => x.IdPago == receipt.IdPago);
        Assert.Equal(original, applied.IdVersion); Assert.Equal(100m, applied.Comision);
        Assert.Equal(fechaBancaria, receipt.Fecha);
        Assert.Equal(3, provider.GetCalls);
    }

    private static async Task<long> VersionAsync(PasarelaSqlFixture f, string tipo, decimal fijo,
        decimal porcentaje, string modo, decimal iva)
    {
        await using var db = f.Abrir(); await using var tx = await db.Database.BeginTransactionAsync();
        var prior = await db.ComercioTarifaVersiones.SingleAsync(x => x.IdComercioAliado == f.Aliado && x.VigenteHastaUtc == null);
        var now = DateTime.UtcNow; if (now <= prior.VigenteDesdeUtc) now = prior.VigenteDesdeUtc.AddTicks(1);
        prior.VigenteHastaUtc = now; await db.SaveChangesAsync();
        var row = new ComercioTarifaVersion { IdUnidadNegocio = f.Unidad, IdComercioAliado = f.Aliado,
            VigenteDesdeUtc = now, TipoTarifa = tipo, ValorFijo = fijo, Porcentaje = porcentaje,
            ModoIva = modo, PorcentajeIva = iva, CreadoPorUsuario = f.Usuario, CreadoUtc = now };
        db.ComercioTarifaVersiones.Add(row); await db.SaveChangesAsync(); await tx.CommitAsync(); return row.IdVersion;
    }
    private static async Task<long> IntegracionAsync(PasarelaSqlFixture f)
    {
        await using var db = f.Abrir(); var svc = f.Integracion(db);
        var key = await svc.CrearAsync(f.Usuario, new("Tienda sintética", "https://merchant.example", "/callback", f.Sede), default);
        await svc.VerificarCallbackAsync(f.Usuario, key.IdIntegracion, default);
        return await db.PasarelaIntegraciones.Where(x => x.IdPublico == key.IdIntegracion).Select(x => x.IdIntegracion).SingleAsync();
    }
    private static async Task<long> InboxFijoAsync(PasarelaSqlFixture f, PasarelaQrFijo qr, decimal monto, DateTime fecha)
    {
        await using var db = f.Abrir(); var now = DateTime.UtcNow;
        var row = new WalletRecargaBrebInbox { PassportPaymentId = Guid.NewGuid().ToString("D"), PassportAccountId = PasarelaSqlFixture.Account,
            ReferenciaQr = qr.ReferenciaQr, Valor = monto, Moneda = "COP", Direccion = "INBOUND", EstadoPassport = "SETTLED",
            Fuente = WalletRecargaBrebInboxService.Consulta, Estado = "PENDIENTE", FechaCreacion = now,
            FechaActualizacion = now, FechaUltimaConsulta = now, FechaLiquidacionPassport = fecha };
        f.TrackPaymentId(row.PassportPaymentId); db.WalletRecargasBrebInbox.Add(row); await db.SaveChangesAsync(); return row.IdInbox;
    }
    private static async Task EfectosAsync(PasarelaSqlFixture f, decimal neto, decimal comision, decimal iva)
    {
        await using var db = f.Abrir();
        var payment = await db.PasarelaPagos.SingleAsync(x => x.IdComercio == f.Comercio && x.Estado == "PAID");
        Assert.Equal(5000m, payment.Monto);
        Assert.Equal(neto, await db.WalletSaldos.Where(x => x.IdWallet == f.Wallet).Select(x => x.SaldoDisponible).SingleAsync());
        Assert.Equal(neto, (await db.WalletMovimientos.SingleAsync(x => x.IdWallet == f.Wallet)).Valor);
        var ledger = await db.LedgerTransacciones.SingleAsync(x => x.IdTransaccionLedger == payment.IdTransaccionLedger);
        Assert.Equal(5000m, ledger.ValorTotal);
        var rows = await (from m in db.LedgerMovimientos join c in db.LedgerCuentas on m.IdCuenta equals c.IdCuenta
            where m.IdTransaccionLedger == ledger.IdTransaccionLedger select new { c.Codigo, m.Valor, m.Naturaleza }).ToListAsync();
        Assert.Equal(5000m, Assert.Single(rows, x => x.Naturaleza == "D" && x.Codigo == "110103").Valor);
        Assert.Equal(neto, Assert.Single(rows, x => x.Codigo == "210202").Valor);
        Assert.Equal(comision, rows.Where(x => x.Codigo == "410201").Sum(x => x.Valor));
        Assert.Equal(iva, rows.Where(x => x.Codigo == "240802").Sum(x => x.Valor));
        Assert.Equal(rows.Where(x => x.Naturaleza == "D").Sum(x => x.Valor), rows.Where(x => x.Naturaleza == "C").Sum(x => x.Valor));
    }
    private sealed class PagoConsultaFake(PassportPaymentResponse payment) : IPassportPaymentClient
    {
        internal int GetCalls { get; private set; }
        public Task<PassportPaymentResponse> RetrievePaymentAsync(string id, CancellationToken ct = default)
        { Assert.Equal(payment.Id, id); GetCalls++; return Task.FromResult(payment); }
        public Task<PassportPaymentResponse> CreateBrebPaymentAsync(PassportCreatePaymentRequest request, CancellationToken ct = default) =>
            throw new InvalidOperationException("No bank payment creation in synthetic tests.");
    }
    private sealed class FallaNotificacion : IPasarelaNotificacionWriter
    {
        public Task EncolarPagoAsync(PasarelaCobro c, PasarelaPago p, CancellationToken ct) =>
            throw new InvalidOperationException("Synthetic pre-commit notification failure.");
    }
}
