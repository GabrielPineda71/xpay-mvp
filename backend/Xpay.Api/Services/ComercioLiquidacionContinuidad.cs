using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

// All settlement entry points share this transaction-owned sale lock and receipt.
// A receipt is written in the SAME transaction as the money, never as a follow-up.
internal static class ComercioLiquidacionContinuidad
{
    internal sealed record Recibo(int Version, long IdVentaQr, long IdComercio, long IdWallet,
        long? IdDisponibilidad, decimal SaldoAntes, decimal ValorLedger,
        LiquidacionComercio Liquidacion, LiquidarAhoraResponse? Disponibilidad);

    internal static async Task<VentaQr> BloquearVentaAsync(XpayDbContext db, long ventaId)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("La liquidación requiere una transacción.");
        var resultado = await AppLockHelper.AdquirirAsync(db, $"XPAY:LIQUIDACION_VENTA:{ventaId}");
        if (resultado < 0) throw new InvalidOperationException("Otra liquidación sigue en curso. Consulta su resultado antes de repetirla.");
        var venta = await db.VentasQr.FromSqlInterpolated(
            $"SELECT * FROM dbo.ventas_qr WITH (UPDLOCK, ROWLOCK) WHERE id_venta_qr={ventaId}")
            .SingleOrDefaultAsync() ?? throw new KeyNotFoundException("Venta QR no encontrada.");
        await db.Entry(venta).ReloadAsync();
        return venta;
    }

    internal static async Task<ComercioVentaQrDisponibilidad?> BloquearDisponibilidadAsync(XpayDbContext db, long ventaId)
    {
        var disp = await db.ComercioVentasQrDisponibilidad.FromSqlInterpolated(
            $"SELECT * FROM dbo.comercio_ventas_qr_disponibilidad WITH (UPDLOCK, ROWLOCK) WHERE id_venta_qr={ventaId}")
            .SingleOrDefaultAsync();
        if (disp is not null) await db.Entry(disp).ReloadAsync();
        return disp;
    }

    internal static async Task<WalletSaldo> BloquearSaldoAsync(XpayDbContext db, long walletId)
    {
        var saldo = await db.WalletSaldos.FromSqlInterpolated(
            $"SELECT * FROM dbo.wallet_saldos WITH (UPDLOCK, ROWLOCK) WHERE id_wallet={walletId}")
            .SingleOrDefaultAsync() ?? throw new InvalidOperationException("La wallet del comercio no tiene saldo.");
        await db.Entry(saldo).ReloadAsync();
        return saldo;
    }

    internal static async Task<Recibo?> LeerAsync(XpayDbContext db, long ventaId, long? comercioId = null)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        if (command.Connection!.State != ConnectionState.Open) await db.Database.OpenConnectionAsync();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = "SELECT comprobante_json,id_comercio,id_wallet,id_disponibilidad,id_transaccion_ledger FROM dbo.comercio_liquidaciones_venta WHERE id_venta_qr=@venta AND (@comercio IS NULL OR id_comercio=@comercio)";
        command.Parameters.Add(new SqlParameter("@venta", SqlDbType.BigInt) { Value = ventaId });
        command.Parameters.Add(new SqlParameter("@comercio", SqlDbType.BigInt) { Value = (object?)comercioId ?? DBNull.Value });
        string value; long comercioGuardado, walletGuardado, ledgerGuardado; long? disponibilidadGuardada;
        await using (var reader = await command.ExecuteReaderAsync())
        {
            if (!await reader.ReadAsync()) return null;
            value = reader.GetString(0); comercioGuardado = reader.GetInt64(1); walletGuardado = reader.GetInt64(2);
            disponibilidadGuardada = reader.IsDBNull(3) ? null : reader.GetInt64(3); ledgerGuardado = reader.GetInt64(4);
        }
        Recibo? r;
        try { r = JsonSerializer.Deserialize<Recibo>(value); }
        catch (JsonException) { throw Incompleto(); }
        if (r is null || r.Version != 1 || r.IdVentaQr != ventaId || r.IdComercio <= 0
            || r.IdComercio != comercioGuardado || r.IdWallet != walletGuardado || r.IdDisponibilidad != disponibilidadGuardada
            || r.Liquidacion is null || r.Liquidacion.IdLiquidacion <= 0 || r.Liquidacion.IdTransaccionLedger is not > 0
            || r.Liquidacion.IdTransaccionLedger != ledgerGuardado || r.Liquidacion.IdComercio != r.IdComercio || r.Liquidacion.IdWalletComercio != r.IdWallet
            || r.Liquidacion.ValorNeto <= 0 || r.ValorLedger <= 0 || (comercioId.HasValue && r.IdComercio != comercioId))
            throw Incompleto();
        var liq = r.Liquidacion;
        if (await AplicacionesLedgerAsync(db, ventaId, r.IdDisponibilidad).CountAsync() != 1)
            throw Incompleto();
        if (!await db.VentasQr.AsNoTracking().AnyAsync(v => v.IdVentaQr == ventaId && v.IdComercio == r.IdComercio
                && v.Estado == "LIQUIDADA" && v.IdTransaccionLiquidacion == liq.IdTransaccionLedger)
            || !await db.LiquidacionesComercios.AsNoTracking().AnyAsync(l => l.IdLiquidacion == liq.IdLiquidacion
                && l.IdComercio == r.IdComercio && l.IdWalletComercio == r.IdWallet
                && l.IdTransaccionLedger == liq.IdTransaccionLedger && l.ValorBruto == liq.ValorBruto
                && l.ValorComision == liq.ValorComision && l.ValorIvaComision == liq.ValorIvaComision
                && l.ValorNeto == liq.ValorNeto && l.FechaLiquidacion == liq.FechaLiquidacion && l.CreadoPor == liq.CreadoPor
                && l.Estado == "APLICADA")
            || !await db.WalletMovimientos.AsNoTracking().AnyAsync(m => m.IdWallet == r.IdWallet
                && m.IdTransaccionLedger == liq.IdTransaccionLedger && m.ReferenciaTipo == "ventas_qr" && m.ReferenciaId == ventaId
                && m.Naturaleza == "C" && m.Valor == liq.ValorNeto && m.SaldoAntes == r.SaldoAntes
                && m.SaldoDespues == r.SaldoAntes + liq.ValorNeto && m.Estado == "APLICADO"))
            throw Incompleto();
        var mov = await db.LedgerMovimientos.AsNoTracking().Where(m => m.IdTransaccionLedger == liq.IdTransaccionLedger).ToListAsync();
        if (mov.Any(m => m.Valor < 0 || m.Naturaleza is not ("D" or "C"))
            || mov.Where(m => m.Naturaleza == "D").Sum(m => m.Valor) != r.ValorLedger
            || mov.Where(m => m.Naturaleza == "C").Sum(m => m.Valor) != r.ValorLedger)
            throw Incompleto();
        if (r.Disponibilidad is { } d && (d.IdVentaQr != ventaId || d.IdDisponibilidad != r.IdDisponibilidad
                || d.IdTransaccionLedger != liq.IdTransaccionLedger || d.ValorNetoLiberado != liq.ValorNeto
                || d.NuevoSaldoDisponible != r.SaldoAntes + liq.ValorNeto || d.ValorBruto != liq.ValorBruto
                || d.ValorDescuentoConvenio + d.ValorDescuentoAnticipado != liq.ValorComision
                || d.ValorIvaConvenio + d.ValorIvaAnticipado != liq.ValorIvaComision))
            throw Incompleto();
        if (r.Disponibilidad is { } original && !await db.ComercioVentasQrDisponibilidad.AsNoTracking()
                .AnyAsync(d => d.IdDisponibilidad == r.IdDisponibilidad && d.IdVentaQr == ventaId
                    && d.IdComercioExistente == r.IdComercio && d.IdWalletComercio == r.IdWallet
                    && d.Estado == original.Estado && d.TipoLiberacion == original.TipoLiberacion
                    && d.IdTransaccionLedgerLiberacion == liq.IdTransaccionLedger && d.ValorNetoLiberado == liq.ValorNeto))
            throw Incompleto();
        return r;
    }

    private static IQueryable<LedgerTransaccion> AplicacionesLedgerAsync(XpayDbContext db, long venta, long? disponibilidad) =>
        db.LedgerTransacciones.AsNoTracking().Where(t =>
            (t.TipoTransaccion == "LIQUIDACION_QR" && t.ReferenciaTipo == "ventas_qr" && t.ReferenciaId == venta)
            || (disponibilidad.HasValue && t.TipoTransaccion == "LIBERACION_DISPONIBILIDAD_QR"
                && t.ReferenciaTipo == "comercio_ventas_qr_disponibilidad" && t.ReferenciaId == disponibilidad));

    internal static async Task ExigirVentaSinAplicacionAsync(XpayDbContext db, long venta, long? disponibilidad)
    {
        if (await AplicacionesLedgerAsync(db, venta, disponibilidad).AnyAsync()
            || await db.LiquidacionComercioDetalles.AsNoTracking().AnyAsync(d => d.IdVentaQr == venta))
            throw Incompleto();
    }

    internal static async Task GuardarAsync(XpayDbContext db, Recibo recibo)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("El comprobante requiere la transacción de liquidación.");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO dbo.comercio_liquidaciones_venta
              (id_venta_qr,id_comercio,id_wallet,id_disponibilidad,id_transaccion_ledger,comprobante_json,fecha_aplicacion)
            VALUES ({recibo.IdVentaQr},{recibo.IdComercio},{recibo.IdWallet},{recibo.IdDisponibilidad},
              {recibo.Liquidacion.IdTransaccionLedger},{JsonSerializer.Serialize(recibo)},{recibo.Liquidacion.FechaLiquidacion})
            """);
    }

    internal static async Task<Recibo> CrearReciboAsync(XpayDbContext db, VentaQr venta,
        long wallet, long? actor, long ledger, decimal saldoAntes, decimal valorLedger,
        decimal comision, decimal iva, decimal neto, DateTime now, LiquidarAhoraResponse? disponibilidad,
        LiquidacionComercio? existente = null)
    {
        var liq = existente ?? new LiquidacionComercio { IdUnidadNegocio = venta.IdUnidadNegocio,
            IdComercio = venta.IdComercio, IdWalletComercio = wallet, IdTransaccionLedger = ledger,
            ValorBruto = venta.ValorBruto, ValorComision = comision, ValorIvaComision = iva,
            ValorNeto = neto, Estado = "APLICADA", FechaLiquidacion = now, CreadoPor = actor };
        if (existente is null)
        {
            db.LiquidacionesComercios.Add(liq); await db.SaveChangesAsync();
            db.LiquidacionComercioDetalles.Add(new() { IdLiquidacion = liq.IdLiquidacion, IdVentaQr = venta.IdVentaQr,
                ValorBruto = venta.ValorBruto, ValorComision = comision, ValorIvaComision = iva, ValorNeto = neto });
            await db.SaveChangesAsync();
        }
        var recibo = new Recibo(1, venta.IdVentaQr, venta.IdComercio, wallet, disponibilidad?.IdDisponibilidad,
            saldoAntes, valorLedger, liq, disponibilidad);
        await GuardarAsync(db, recibo);
        return recibo;
    }

    internal static ComercioLiquidacionNoDisponibleException Incompleto() => new(
        "La venta ya fue liquidada o su comprobante requiere revisión de XPAY. No se repetirá el abono.");
}

public sealed class ComercioLiquidacionNoDisponibleException(string mensaje) : InvalidOperationException(mensaje);
