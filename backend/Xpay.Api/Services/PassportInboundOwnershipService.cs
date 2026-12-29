using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

// Every consumer takes this lock BEFORE its own row/wallet locks. The claim is
// written in the same transaction as the financial application or review receipt.
public sealed class PassportInboundOwnershipService(XpayDbContext db)
{
    public const string Recarga = "WALLET_PERSONA";
    public const string Libranza = "LIBRANZA";
    public const string Cobro = "PASARELA_COBRO";
    public const string Fijo = "PASARELA_FIJO";
    public const string TesoreriaAporte = "TESORERIA_APORTE";

    public static string Canonical(string value) => Guid.TryParse(value, out var id) && id != Guid.Empty
        ? id.ToString("D") : throw new ArgumentException("Identificador bancario inválido.");

    public async Task LockAsync(string paymentId, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("La propiedad del pago exige una transacción.");
        if (await AppLockHelper.AdquirirAsync(db, $"XPAY:INBOUND:{Canonical(paymentId)}", ct) < 0)
            throw new InvalidOperationException("El pago se está conciliando. Conserva la misma solicitud.");
    }

    public async Task<bool> TryClaimAsync(string paymentId, string producto, long idRecurso,
        CancellationToken ct = default)
    {
        paymentId = Canonical(paymentId);
        if (idRecurso <= 0 || producto is not (Recarga or Libranza or Cobro or Fijo or TesoreriaAporte))
            throw new ArgumentException("La propiedad del pago no es válida.");
        await LockAsync(paymentId, ct);
        var owner = await db.PassportInboundAsignaciones.SingleOrDefaultAsync(x => x.PassportPaymentId == paymentId, ct);
        if (owner is not null) return owner.Producto == producto && owner.IdRecurso == idRecurso;

        // Read historical receipts as well: migration never changes historical
        // money or silently claims a payment already used by another product.
        var recarga = await db.WalletRecargasBreb.AsNoTracking().SingleOrDefaultAsync(x => x.PassportPaymentId == paymentId, ct);
        if (recarga is not null && (producto != Recarga || recarga.IdWallet != idRecurso)) return false;
        var lote = await db.LibranzaLotesRecaudo.AsNoTracking().SingleOrDefaultAsync(x => x.PassportPaymentId == paymentId
            && x.IdTransaccionLedgerAplicacion != null, ct);
        if (lote is not null && (producto != Libranza || lote.IdLote != idRecurso)) return false;
        var pago = await db.PasarelaPagos.AsNoTracking().SingleOrDefaultAsync(x => x.PassportPaymentId == paymentId, ct);
        if (pago is not null && (pago.IdCobro is long c
                ? producto != Cobro || c != idRecurso : producto != Fijo || pago.IdQrFijo != idRecurso)) return false;
        db.PassportInboundAsignaciones.Add(new PassportInboundAsignacion
        {
            PassportPaymentId = paymentId, Producto = producto, IdRecurso = idRecurso, CreadoUtc = DateTime.UtcNow
        });
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> EsReferenciaPasarelaAsync(string? referencia, string paymentId, CancellationToken ct = default)
    {
        return await db.PasarelaCobros.AsNoTracking().AnyAsync(x => x.ReferenciaQr == referencia, ct)
            || await db.PasarelaQrsFijos.AsNoTracking().AnyAsync(x => x.ReferenciaQr == referencia, ct)
            || await db.PasarelaPagos.AsNoTracking().AnyAsync(x => x.PassportPaymentId == paymentId, ct)
            || await db.PassportInboundAsignaciones.AsNoTracking().AnyAsync(x => x.PassportPaymentId == paymentId
                && (x.Producto == Cobro || x.Producto == Fijo), ct);
    }
}
