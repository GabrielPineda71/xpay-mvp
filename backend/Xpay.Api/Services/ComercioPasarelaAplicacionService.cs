using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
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

        var fecha = inbox.FechaLiquidacionPassport ?? await FechaEventoAsync(inbox,ct) ?? DateTime.UtcNow;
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
        else if (fijo!.Estado is not ("ACTIVE" or "CREATING" or "GENERATION_UNCERTAIN")) reason ??= "QR_FIJO_NO_ACTIVO";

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
        if (wallet is null || wallet.Estado != "ACTIVA" || wallet.TipoWallet != "COMERCIO" || wallet.IdComercio != comercioId)
            reason ??= "WALLET_NO_DISPONIBLE";

        if (reason is null)
        {
            control.ExigirInterruptor();
            var saldo = await db.WalletSaldos.FromSqlInterpolated($"SELECT * FROM wallet_saldos WITH(UPDLOCK,ROWLOCK) WHERE id_wallet={walletId}").SingleOrDefaultAsync(ct);
            if (saldo is null || saldo.SaldoDisponible > ComercioPasarelaCobrosService.Maximo - monto)
                reason = "SALDO_REQUIERE_REVISION";
            else
            {
                var banco = await db.LedgerCuentas.SingleAsync(x => x.IdUnidadNegocio == wallet!.IdUnidadNegocio && x.Codigo == "110103" && x.Estado == "ACTIVA", ct);
                var obligacion = await db.LedgerCuentas.SingleAsync(x => x.IdUnidadNegocio == wallet!.IdUnidadNegocio && x.Codigo == "210202" && x.Estado == "ACTIVA", ct);
                var now = DateTime.UtcNow;
                var ledger = new LedgerTransaccion { IdUnidadNegocio = wallet!.IdUnidadNegocio,
                    TipoTransaccion = "PASARELA_QR_COBRO", ReferenciaTipo = "comercio_pasarela_pagos",
                    Descripcion = "Cobro QR bancario confirmado al comercio.", ValorTotal = monto, Estado = "REGISTRADA", FechaTransaccion = now };
                db.LedgerTransacciones.Add(ledger); await db.SaveChangesAsync(ct);
                pago.IdTransaccionLedger = ledger.IdTransaccionLedger; pago.Estado = "PAID";
                await db.SaveChangesAsync(ct); ledger.ReferenciaId = pago.IdPago;
                db.LedgerMovimientos.AddRange(
                    new LedgerMovimiento { IdCuenta = banco.IdCuenta, IdTransaccionLedger = ledger.IdTransaccionLedger,
                        Naturaleza = "D", Valor = monto, Concepto = "PASARELA_QR", ReferenciaTipo = "comercio_pasarela_pagos", ReferenciaId = pago.IdPago,
                        Descripcion = "Ingreso bancario por cobro QR.", FechaMovimiento = now },
                    new LedgerMovimiento { IdCuenta = obligacion.IdCuenta, IdTransaccionLedger = ledger.IdTransaccionLedger,
                        Naturaleza = "C", Valor = monto, Concepto = "PASARELA_QR", ReferenciaTipo = "comercio_pasarela_pagos", ReferenciaId = pago.IdPago,
                        Descripcion = "Abono de cobro QR a Wallet de comercio.", FechaMovimiento = now });
                db.WalletMovimientos.Add(new WalletMovimiento { IdWallet = walletId, IdTransaccionLedger = ledger.IdTransaccionLedger,
                    TipoMovimiento = "COBRO_QR_BANCARIO", Naturaleza = "C", Valor = monto, SaldoAntes = saldo.SaldoDisponible,
                    SaldoDespues = saldo.SaldoDisponible + monto, ReferenciaTipo = "comercio_pasarela_pagos", ReferenciaId = pago.IdPago,
                    Descripcion = "Cobro QR desde un banco.", Estado = "APLICADO", FechaMovimiento = now });
                saldo.SaldoDisponible += monto; saldo.FechaActualizacion = now;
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
                && DateTimeOffset.TryParse(value.GetString(),CultureInfo.InvariantCulture,DateTimeStyles.None,out var parsed)
                ? parsed.UtcDateTime : null;
        }
        catch (JsonException) { return null; }
    }
}
