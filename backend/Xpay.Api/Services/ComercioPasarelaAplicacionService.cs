using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

// Shares the authenticated inbound inbox and scanner with personal reloads.
// There is no endpoint accepting a payment DTO, amount, bank receipt or success
// flag as financial proof. A store notification cannot credit a wallet.
public sealed class ComercioPasarelaAplicacionService(
    XpayDbContext db, PassportInboundOwnershipService ownership,
    ControlOperacionesFinancieras control, IPasarelaNotificacionWriter notifications,
    ILogger<ComercioPasarelaAplicacionService> logger)
{
    public async Task<bool> ProcesarInboxAsync(long idInbox, CancellationToken ct = default)
    {
        var evidence = await db.WalletRecargasBrebInbox.AsNoTracking().SingleAsync(x => x.IdInbox == idInbox, ct);
        if (evidence.ReferenciaQr is null) return false;
        var target = await db.PasarelaCobros.AsNoTracking().Where(x => x.ReferenciaQr == evidence.ReferenciaQr)
            .Select(x => new { Id = x.IdCobro, Fijo = false }).SingleOrDefaultAsync(ct);
        target ??= await db.PasarelaQrsFijos.AsNoTracking().Where(x => x.ReferenciaQr == evidence.ReferenciaQr)
            .Select(x => new { Id = x.IdQrFijo, Fijo = true }).SingleOrDefaultAsync(ct);
        if (target is null) return false;

        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await ownership.LockAsync(evidence.PassportPaymentId, ct);
        var inbox = await db.WalletRecargasBrebInbox.SingleAsync(x => x.IdInbox == idInbox, ct);
        var existing = await db.PasarelaPagos.SingleOrDefaultAsync(x => x.PassportPaymentId == inbox.PassportPaymentId, ct);
        if (existing is not null)
        {
            inbox.Motivo = "OTRO_PRODUCTO"; inbox.Estado = "REQUIERE_REVISION";
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return true;
        }
        var cobro = target.Fijo ? null : await db.PasarelaCobros.FromSqlInterpolated(
            $"SELECT * FROM comercio_pasarela_cobros WITH(UPDLOCK,ROWLOCK) WHERE id_cobro={target.Id}").SingleAsync(ct);
        var fijo = !target.Fijo ? null : await db.PasarelaQrsFijos.FromSqlInterpolated(
            $"SELECT * FROM comercio_pasarela_qrs_fijos WITH(UPDLOCK,ROWLOCK) WHERE id_qr_fijo={target.Id}").SingleAsync(ct);
        var referencia = cobro?.ReferenciaQr ?? fijo!.ReferenciaQr;
        var account = cobro?.PassportAccountId ?? fijo!.PassportAccountId;
        var comercioId = cobro?.IdComercio ?? fijo!.IdComercio;
        var aliadoId = cobro?.IdComercioAliado ?? fijo!.IdComercioAliado;
        var sedeId = cobro?.IdEstablecimiento ?? fijo!.IdEstablecimiento;
        var walletId = cobro?.IdWallet ?? fijo!.IdWallet;

        // Incomplete evidence remains durable and retryable. It must not be
        // transformed into an invented amount or a completed sale.
        if (inbox.Valor is not decimal monto || monto <= 0 || monto > ComercioPasarelaCobrosService.Maximo
            || decimal.Round(monto,2) != monto || inbox.PassportAccountId is null || inbox.Moneda is null)
        {
            inbox.Motivo = "PASARELA_DATOS_PENDIENTES"; inbox.Estado = "PENDIENTE";
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return true;
        }
        var sourceValid = inbox.Fuente == WalletRecargaBrebInboxService.Consulta && inbox.FechaUltimaConsulta.HasValue;
        if (inbox.Fuente == WalletRecargaBrebInboxService.Webhook && inbox.IdEventoFirmado is long eventId)
            sourceValid = await db.PassportWebhookEvents.AsNoTracking().AnyAsync(x => x.IdEvent == eventId
                && x.PassportPaymentId == inbox.PassportPaymentId && x.SignatureValid
                && x.EventType == PassportInboundEventClassifier.EventInboundSettled, ct);
        if (!sourceValid || inbox.EstadoPassport != "SETTLED")
        {
            inbox.Motivo = "PASARELA_LIQUIDACION_PENDIENTE"; inbox.Estado = "PENDIENTE";
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return true;
        }

        var fechaBancaria = inbox.FechaLiquidacionPassport ?? await FechaEventoAsync(inbox,ct);
        if (target.Fijo && !fechaBancaria.HasValue)
        {
            // A reusable QR has no frozen order quote. Wait for authenticated
            // enrichment instead of applying the tariff at webhook/worker time.
            inbox.Motivo = "PASARELA_FECHA_PENDIENTE"; inbox.Estado = "PENDIENTE";
            inbox.FechaActualizacion = DateTime.UtcNow;
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return true;
        }
        var fecha = fechaBancaria ?? DateTime.UtcNow;
        string? reason = inbox.Conflicto ? "DATOS_CONTRADICTORIOS" : null;
        if (inbox.ReferenciaQr != referencia) reason ??= "REFERENCIA_NO_COINCIDE";
        if (inbox.PassportAccountId != account) reason ??= "CUENTA_NO_COINCIDE";
        if (inbox.Direccion != "INBOUND" || inbox.Moneda != "COP") reason ??= "DIRECCION_O_MONEDA_NO_VALIDA";
        if (fecha > DateTime.UtcNow.AddMinutes(2)) reason ??= "FECHA_LIQUIDACION_NO_VALIDA";
        if (cobro is not null)
        {
            if (cobro.IdPago.HasValue || cobro.Estado == "PAID") reason ??= "PAGO_ADICIONAL";
            if (monto != cobro.Monto) reason ??= "MONTO_NO_COINCIDE";
            if (fecha > cobro.VenceUtc || fecha < cobro.CreadoUtc.AddMinutes(-2)) reason ??= "PAGO_FUERA_VIGENCIA";
            if (cobro.Estado is "CANCELLED" or "REVIEW") reason ??= "COBRO_REQUIERE_REVISION";
        }
        else
        {
            if (fijo!.Estado is not ("ACTIVE" or "CREATING" or "GENERATION_UNCERTAIN")) reason ??= "QR_FIJO_NO_ACTIVO";
            if (fecha < fijo.CreadoUtc.AddMinutes(-2)) reason ??= "PAGO_FUERA_VIGENCIA";
        }

        var claimed = await ownership.TryClaimAsync(inbox.PassportPaymentId,
            target.Fijo ? PassportInboundOwnershipService.Fijo : PassportInboundOwnershipService.Cobro, target.Id, ct);
        if (!claimed) reason ??= "PAGO_ASIGNADO_OTRO_PRODUCTO";
        var pago = new PasarelaPago
        {
            IdPublico = Guid.NewGuid(), PassportPaymentId = inbox.PassportPaymentId,
            IdCobro = cobro?.IdCobro, IdQrFijo = fijo?.IdQrFijo, IdComercio = comercioId,
            IdComercioAliado = aliadoId, IdEstablecimiento = sedeId, IdWallet = walletId,
            ReferenciaQr = referencia, PassportAccountId = inbox.PassportAccountId,
            Monto = monto, Moneda = inbox.Moneda, Fuente = inbox.Fuente,
            FondosRecibidosCop=claimed && !inbox.Conflicto && inbox.PassportAccountId==account
                && inbox.Direccion=="INBOUND" && inbox.Moneda=="COP" && fecha<=DateTime.UtcNow.AddMinutes(2),
            IdEventoFirmado = inbox.IdEventoFirmado, Fecha = fecha, CreadoUtc = DateTime.UtcNow
        };
        db.PasarelaPagos.Add(pago);
        var comercio = await db.Comercios.AsNoTracking().SingleOrDefaultAsync(x => x.IdComercio == comercioId, ct);
        var aliado = await db.ComerciosAliados.AsNoTracking().SingleOrDefaultAsync(x => x.IdComercioAliado == aliadoId, ct);
        if (comercio?.Estado != "ACTIVO" || comercio.IdWalletComercio != walletId || aliado?.Estado != "ACTIVO"
            || aliado.IdComercioExistente != comercioId
            || !await db.ComercioEstablecimientos.AsNoTracking().AnyAsync(x => x.IdEstablecimiento == sedeId
                && x.IdComercioAliado == aliadoId && x.Estado == "ACTIVO", ct)) reason ??= "COMERCIO_NO_DISPONIBLE";
        var wallet = await db.Wallets.FromSqlInterpolated($"SELECT * FROM wallets WITH(UPDLOCK,ROWLOCK) WHERE id_wallet={walletId}").SingleOrDefaultAsync(ct);
        if (wallet is null || wallet.Estado != "ACTIVA" || wallet.TipoWallet != "COMERCIO" || wallet.IdComercio != comercioId
            || wallet.IdUnidadNegocio != comercio?.IdUnidadNegocio)
            reason ??= "WALLET_NO_DISPONIBLE";

        PasarelaTarifaAplicada? tarifa = null;
        if (reason is null)
        {
            try
            {
                if (cobro is not null)
                {
                    tarifa = await db.PasarelaTarifasAplicadas.SingleOrDefaultAsync(x => x.IdCobro == cobro.IdCobro, ct);
                    var historica = await new ComercioTarifaService(db).ResolverAsync(aliadoId,
                        wallet!.IdUnidadNegocio, cobro.CreadoUtc, permitirLegado: true, ct: ct);
                    // Only a charge that really predates configured prices can
                    // lack a quote. Missing/corrupt snapshots on new charges do
                    // not silently waive a merchant fee or re-price the order.
                    if (tarifa is null && historica.Origen == "LEGADO")
                        tarifa = ComercioTarifaService.CrearAplicacion(historica, monto, idCobro: cobro.IdCobro);
                    if (tarifa is null || tarifa.IdPago.HasValue || tarifa.IdVersion != historica.IdVersion
                        || tarifa.Origen != historica.Origen
                        || new ComercioTarifaFormula(tarifa.TipoTarifa, tarifa.ValorFijo, tarifa.Porcentaje,
                            tarifa.ModoIva, tarifa.PorcentajeIva) != historica.Formula)
                        reason = "TARIFA_REQUIERE_REVISION";
                }
                else
                {
                    var resuelta = await new ComercioTarifaService(db).ResolverAsync(aliadoId,
                        wallet!.IdUnidadNegocio, fecha, permitirLegado: true, ct: ct);
                    // The payment identity is allocated only inside this same
                    // transaction; the side row is added after that identity exists.
                    tarifa = ComercioTarifaService.CrearAplicacion(resuelta, monto, idPago: null);
                }
                if (tarifa is not null && !TarifaConsistente(tarifa, monto)) reason = "TARIFA_REQUIERE_REVISION";
            }
            catch (ComercioTarifaNoConfiguradaException) { reason = "TARIFA_NO_CONFIGURADA"; }
            catch (ArgumentException) { reason = "TARIFA_REQUIERE_REVISION"; }
        }
        if (reason is null)
        {
            control.ExigirInterruptor();
            var saldo = await db.WalletSaldos.FromSqlInterpolated($"SELECT * FROM wallet_saldos WITH(UPDLOCK,ROWLOCK) WHERE id_wallet={walletId}").SingleOrDefaultAsync(ct);
            if (saldo is null || saldo.SaldoDisponible > ComercioPasarelaCobrosService.Maximo - tarifa!.Neto)
                reason = "SALDO_REQUIERE_REVISION";
            else
            {
                var plan = PlanContable(tarifa!);
                var codigos = plan.Select(x => x.Codigo).ToArray();
                var cuentas = await db.LedgerCuentas.Where(x => x.IdUnidadNegocio == wallet!.IdUnidadNegocio
                    && x.Estado == "ACTIVA" && codigos.Contains(x.Codigo)).ToListAsync(ct);
                if (codigos.Any(c => cuentas.Count(x => x.Codigo == c) != 1))
                    throw new InvalidOperationException("La liquidación del comercio requiere cuentas contables válidas.");
                var now = DateTime.UtcNow;
                var ledger = new LedgerTransaccion { IdUnidadNegocio = wallet!.IdUnidadNegocio,
                    TipoTransaccion = "PASARELA_QR_COBRO", ReferenciaTipo = "comercio_pasarela_pagos",
                    Descripcion = "Cobro QR bancario confirmado al comercio.", ValorTotal = monto, Estado = "REGISTRADA", FechaTransaccion = now };
                db.LedgerTransacciones.Add(ledger); await db.SaveChangesAsync(ct);
                pago.IdTransaccionLedger = ledger.IdTransaccionLedger; pago.Estado = "PAID";
                await db.SaveChangesAsync(ct); ledger.ReferenciaId = pago.IdPago;
                tarifa!.IdPago = pago.IdPago;
                if (tarifa.IdTarifaAplicada == 0) db.PasarelaTarifasAplicadas.Add(tarifa);
                foreach (var asiento in plan)
                    db.LedgerMovimientos.Add(new LedgerMovimiento {
                        IdCuenta = cuentas.Single(x => x.Codigo == asiento.Codigo).IdCuenta,
                        IdTransaccionLedger = ledger.IdTransaccionLedger, Naturaleza = asiento.Naturaleza,
                        Valor = asiento.Valor, Concepto = asiento.Codigo switch {
                            "410201" => "COMISION_PASARELA", "240802" => "IVA_COMISION_PASARELA", _ => "PASARELA_QR" },
                        ReferenciaTipo = "comercio_pasarela_pagos", ReferenciaId = pago.IdPago,
                        Descripcion = asiento.Codigo switch {
                            "110103" => "Ingreso bancario bruto por cobro QR.",
                            "210202" => "Abono neto de cobro QR a Wallet de comercio.",
                            "410201" => "Comisión XPAY del cobro QR.", _ => "IVA de la comisión XPAY." },
                        FechaMovimiento = now });
                db.WalletMovimientos.Add(new WalletMovimiento { IdWallet = walletId, IdTransaccionLedger = ledger.IdTransaccionLedger,
                    TipoMovimiento = "COBRO_QR_BANCARIO", Naturaleza = "C", Valor = tarifa.Neto, SaldoAntes = saldo.SaldoDisponible,
                    SaldoDespues = saldo.SaldoDisponible + tarifa.Neto, ReferenciaTipo = "comercio_pasarela_pagos", ReferenciaId = pago.IdPago,
                    Descripcion = "Cobro QR: abono neto de comisión e IVA.", Estado = "APLICADO", FechaMovimiento = now });
                saldo.SaldoDisponible += tarifa.Neto; saldo.FechaActualizacion = now;
                if (cobro is not null)
                {
                    cobro.Estado = "PAID"; cobro.IdPago = pago.IdPago; cobro.ActualizadoUtc = now;
                    await notifications.EncolarPagoAsync(cobro,pago,ct);
                }
            }
        }
        if (reason is not null)
        {
            pago.Estado = "REVIEW"; pago.Motivo = reason;
            if (cobro is not null && cobro.Estado != "PAID")
            { cobro.Estado = "REVIEW"; cobro.Motivo = reason; cobro.ActualizadoUtc = DateTime.UtcNow; }
        }
        inbox.Motivo = "OTRO_PRODUCTO"; inbox.Estado = "REQUIERE_REVISION"; inbox.FechaActualizacion = DateTime.UtcNow;
        db.Auditorias.Add(new Auditoria { Modulo = "PASARELA", Accion = reason is null ? "COBRO_ABONADO" : "PAGO_EN_REVISION",
            Entidad = "comercio_pasarela_pagos", IdEntidad = pago.IdPublico.ToString("D"),
            ValorNuevo = JsonSerializer.Serialize(new { pago.IdPublico, pago.Estado, pago.Motivo, pago.IdComercio, pago.IdCobro, pago.IdQrFijo }),
            FechaEvento = DateTime.UtcNow, Resultado = reason is null ? "EXITOSO" : "REVISION" });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        logger.LogInformation("PASARELA_PAGO_REGISTRADO pago={Pago} estado={Estado}",pago.IdPublico,pago.Estado);
        return true;
    }

    // Validate the stored quote, not the current merchant configuration. A
    // change to a tariff cannot change a pending dynamic charge or paid receipt.
    internal static bool TarifaConsistente(PasarelaTarifaAplicada tarifa, decimal monto)
    {
        if (tarifa.Origen is not ("GENERAL" or "COMERCIO" or "LEGADO")
            || (tarifa.Origen == "LEGADO" ? tarifa.IdVersion.HasValue : tarifa.IdVersion is null or <= 0)) return false;
        try
        {
            var esperado = ComercioTarifaCalculador.Calcular(monto, new(tarifa.TipoTarifa, tarifa.ValorFijo,
                tarifa.Porcentaje, tarifa.ModoIva, tarifa.PorcentajeIva));
            return tarifa.MontoBruto == monto && tarifa.Comision == esperado.Comision
                && tarifa.ValorIva == esperado.ValorIva && tarifa.TotalDescuento == esperado.TotalDescuento
                && tarifa.Neto == esperado.Neto
                && (tarifa.Origen != "LEGADO" || tarifa.TotalDescuento == 0);
        }
        catch (ArgumentException) { return false; }
    }

    internal static IReadOnlyList<(string Codigo, string Naturaleza, decimal Valor)> PlanContable(PasarelaTarifaAplicada tarifa)
    {
        if (!TarifaConsistente(tarifa, tarifa.MontoBruto)) throw new ArgumentException("La tarifa guardada no es consistente.");
        var rows = new List<(string, string, decimal)> {
            ("110103", "D", tarifa.MontoBruto), ("210202", "C", tarifa.Neto) };
        if (tarifa.Comision > 0) rows.Add(("410201", "C", tarifa.Comision));
        if (tarifa.ValorIva > 0) rows.Add(("240802", "C", tarifa.ValorIva));
        return rows;
    }

    private async Task<DateTime?> FechaEventoAsync(WalletRecargaBrebInbox inbox, CancellationToken ct)
    {
        if (inbox.IdEventoFirmado is not long id) return null;
        var raw = await db.PassportWebhookEvents.AsNoTracking().Where(x => x.IdEvent == id && x.SignatureValid
            && x.PassportPaymentId == inbox.PassportPaymentId).Select(x => x.PayloadSanitizedJson).SingleOrDefaultAsync(ct);
        if (raw is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.TryGetProperty("settled_at",out var value) && value.ValueKind == JsonValueKind.String
                && PassportSettlementTimestamp.TryParse(value.GetString(),out var parsed)
                ? parsed : null;
        }
        catch (JsonException) { return null; }
    }
}
