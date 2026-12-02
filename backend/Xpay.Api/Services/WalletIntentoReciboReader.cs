using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;

namespace Xpay.Api.Services;

// Recover an already committed public receipt. No payload, PIN, balance,
// provider or operation service is reconstructed or executed from this reader.
public static class WalletIntentoReciboReader
{
    public static async Task<object?> ObtenerAsync(XpayDbContext db, long idUsuario, string tipo, Guid key, CancellationToken ct = default)
    {
        var endpoint = tipo switch
        {
            "transferencia" => IdempotencyEndpoints.WalletsTransferencia,
            "qr" => IdempotencyEndpoints.QrPagar,
            _ => null,
        };
        if (endpoint is null || key == Guid.Empty) return null;
        var row = await db.WalletIdempotencias.AsNoTracking().SingleOrDefaultAsync(i => i.IdUsuario == idUsuario
            && i.Endpoint == endpoint && i.IdempotencyKey == key, ct);
        if (row is null || row.Estado != "COMPLETADA") return null;
        try
        {
            if (row.HttpStatus != 200 || row.FechaCompletado is null || row.RequestHash.Length != 32
                || string.IsNullOrWhiteSpace(row.RespuestaDataJson) || row.RespuestaDataJson.Length > 1000)
                throw new InvalidOperationException();
            if (tipo == "transferencia")
            {
                var data = JsonSerializer.Deserialize<TransferenciaResultadoDto>(row.RespuestaDataJson)
                    ?? throw new InvalidOperationException();
                if (data.IdTransaccion <= 0 || data.IdTransaccion != row.IdRecurso || data.IdTransaccion != row.IdTransaccionLedger
                    || data.IdWalletOrigen <= 0 || data.IdWalletDestino <= 0 || data.IdWalletOrigen == data.IdWalletDestino
                    || data.Valor <= 0 || !await WalletPropiaAsync(db, idUsuario, data.IdWalletOrigen, ct)
                    || !await LedgerValidoAsync(db, idUsuario, data.IdTransaccion, data.Valor, "TRANSFERENCIA_WALLET", ct)
                    || !await MovimientoValidoAsync(db, idUsuario, data.IdTransaccion, data.IdWalletOrigen, data.Valor, "TRANSFERENCIA_SALIDA", "D", ct)
                    || !await MovimientoValidoAsync(db, idUsuario, data.IdTransaccion, data.IdWalletDestino, data.Valor, "TRANSFERENCIA_ENTRADA", "C", ct))
                    throw new InvalidOperationException();
                return data;
            }
            var qr = JsonSerializer.Deserialize<PagoQrResultadoDto>(row.RespuestaDataJson)
                ?? throw new InvalidOperationException();
            if (qr.IdVentaQr <= 0 || qr.IdVentaQr != row.IdRecurso || qr.IdTransaccion <= 0 || qr.IdTransaccion != row.IdTransaccionLedger
                || qr.IdComercio <= 0 || qr.IdTienda <= 0 || qr.IdWalletUsuario <= 0 || qr.Valor <= 0
                || qr.Estado != "CONTINGENCIA"
                || !await WalletPropiaAsync(db, idUsuario, qr.IdWalletUsuario, ct)
                || !await LedgerValidoAsync(db, idUsuario, qr.IdTransaccion, qr.Valor, "PAGO_QR", ct)
                || !await MovimientoValidoAsync(db, idUsuario, qr.IdTransaccion, qr.IdWalletUsuario, qr.Valor, "PAGO_QR", "D", ct)
                || !await db.VentasQr.AsNoTracking().AnyAsync(v => v.IdVentaQr == qr.IdVentaQr && v.IdWalletUsuario == qr.IdWalletUsuario
                    && v.IdTransaccionLedger == qr.IdTransaccion && v.IdComercio == qr.IdComercio && v.IdTienda == qr.IdTienda
                    && v.ValorBruto == qr.Valor, ct))
                throw new InvalidOperationException();
            return qr;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        { throw new IdempotencyUnavailableException("No pudimos recuperar el comprobante. Conserva la misma operación y consulta de nuevo."); }
    }

    private static Task<bool> WalletPropiaAsync(XpayDbContext db, long idUsuario, long idWallet, CancellationToken ct) =>
        (from user in db.Usuarios.AsNoTracking()
         join wallet in db.Wallets.AsNoTracking() on (long?)user.IdPersona equals wallet.IdPersona
         where user.IdUsuario == idUsuario && wallet.IdWallet == idWallet && wallet.TipoWallet == "PERSONA"
         select wallet.IdWallet).AnyAsync(ct);

    private static Task<bool> LedgerValidoAsync(XpayDbContext db, long idUsuario, long id, decimal valor, string tipo, CancellationToken ct) =>
        db.LedgerTransacciones.AsNoTracking().AnyAsync(t => t.IdTransaccionLedger == id && t.CreadoPor == idUsuario
            && t.TipoTransaccion == tipo && t.ValorTotal == valor && t.Estado == "REGISTRADA", ct);

    private static Task<bool> MovimientoValidoAsync(XpayDbContext db, long idUsuario, long ledger, long wallet, decimal valor,
        string tipo, string naturaleza, CancellationToken ct) =>
        db.WalletMovimientos.AsNoTracking().AnyAsync(m => m.IdTransaccionLedger == ledger && m.IdWallet == wallet && m.Valor == valor
            && m.CreadoPor == idUsuario && m.TipoMovimiento == tipo && m.Naturaleza == naturaleza && m.Estado == "APLICADO", ct);
}
