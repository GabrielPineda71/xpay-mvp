using System.Data;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

public sealed class TesoreriaContabilidadPago(XpayDbContext db, TesoreriaCuentaService cuentas,
    ControlOperacionesFinancieras control, IConfiguration config, TimeProvider clock) : ITesoreriaContabilidadPago
{
    public async Task AplicarAsync(Guid idIntento, PassportPaymentResponse response, string estadoNormalizado, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (!Guid.TryParse(response.Id, out var providerId) || providerId == Guid.Empty
            || estadoNormalizado is not ("LIQUIDADO" or "RECHAZADO" or "ENVIADO_PASSPORT"))
            throw new InvalidOperationException("La respuesta del proveedor requiere revisión.");
        var canonical = providerId.ToString("D");
        if (db.Database.CurrentTransaction is not null) throw new InvalidOperationException("La respuesta necesita una transacción propia.");
        if (System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("La respuesta necesita una confirmación independiente.");
        // This immutable scope lookup happens before the SERIALIZABLE section.
        // Reading the intent first inside it could hold shared row locks while
        // another contender holds the account application lock: lock inversion.
        var scope = await db.TesoreriaIntentosPago.AsNoTracking().Where(x => x.IdIntento == idIntento)
            .Select(x => (long?)x.IdCuentaOperativa).SingleOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException("Intención de pago no encontrada.");
        // Persist the verified identity first. If terminal accounting fails, a
        // later GET can recover the same payment; it must never repeat a POST.
        await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct))
        {
            var row = await LeerBloqueado(idIntento, scope, ct);
            _ = await ExigirOrigenAsync(row, ct);
            if (TesoreriaPaymentResponseValidator.Validar(row, response, config[PassportOptions.EnvOperationalAccountId]!) != estadoNormalizado)
                throw new InvalidOperationException("El estado del proveedor no coincide.");
            if (EsResultadoYaAplicado(row.Estado, estadoNormalizado))
            { await tx.CommitAsync(ct); return; }
            if (row.Estado != "ENVIADO_PASSPORT" || row.FechaEnvioPassport is null)
                throw new InvalidOperationException("El intento no está pendiente del proveedor.");
            row.PassportPaymentId = canonical; row.FechaActualizacion = clock.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        }
        if (estadoNormalizado == "ENVIADO_PASSPORT") return;
        await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct))
        {
            var row = await LeerBloqueado(idIntento, scope, ct);
            if (TesoreriaPaymentResponseValidator.Validar(row, response, config[PassportOptions.EnvOperationalAccountId]!) != estadoNormalizado)
                throw new InvalidOperationException("El estado del proveedor no coincide.");
            if (EsResultadoYaAplicado(row.Estado, estadoNormalizado))
            { await tx.CommitAsync(ct); return; }
            if (row.Estado != "ENVIADO_PASSPORT") throw new InvalidOperationException("El intento no está pendiente del proveedor.");
            control.ExigirInterruptor();
            var account = await ExigirOrigenAsync(row, ct);
            var expense = await db.TesoreriaGastos.SingleAsync(x => x.IdGasto == row.IdGasto, ct);
            await db.Entry(expense).ReloadAsync(ct);
            var reserve = await db.TesoreriaReservas.SingleAsync(x => x.IdIntento == idIntento, ct);
            await db.Entry(reserve).ReloadAsync(ct);
            ExigirReserva(row, expense, reserve);
            var now = clock.GetUtcNow().UtcDateTime;
            if (estadoNormalizado == "LIQUIDADO")
            {
                var bank = await db.LedgerCuentas.SingleAsync(x => x.IdCuenta == account.IdCuentaLedger
                    && x.Codigo == "110103" && x.Estado == "ACTIVA" && x.PermiteMovimiento && x.Naturaleza == "D", ct);
                var cost = await db.LedgerCuentas.SingleAsync(x => x.IdUnidadNegocio == bank.IdUnidadNegocio && x.Codigo == "410106" && x.Estado == "ACTIVA" && x.PermiteMovimiento && x.TipoCuenta == "GASTO" && x.Naturaleza == "D", ct);
                var tax = reserve.Retenido > 0 ? await db.LedgerCuentas.SingleAsync(x => x.IdUnidadNegocio == bank.IdUnidadNegocio && x.Codigo == "230104" && x.Estado == "ACTIVA" && x.PermiteMovimiento && x.TipoCuenta == "PASIVO" && x.Naturaleza == "C", ct) : null;
                var ledger = new LedgerTransaccion { IdUnidadNegocio = bank.IdUnidadNegocio, TipoTransaccion = "TESORERIA_GASTO", ReferenciaTipo = "TESORERIA_GASTO", Descripcion = $"Gasto {expense.IdGasto:D}", ValorTotal = reserve.Bruto, Estado = "REGISTRADA", CreadoPor = row.IdUsuarioActor, FechaTransaccion = now };
                db.LedgerTransacciones.Add(ledger); await db.SaveChangesAsync(ct);
                db.LedgerMovimientos.Add(new() { IdTransaccionLedger = ledger.IdTransaccionLedger, IdCuenta = cost.IdCuenta, Naturaleza = "D", Valor = reserve.Bruto, Concepto = "Gasto operativo; impuestos según soporte", ReferenciaTipo = "TESORERIA_GASTO", FechaMovimiento = now });
                db.LedgerMovimientos.Add(new() { IdTransaccionLedger = ledger.IdTransaccionLedger, IdCuenta = bank.IdCuenta, Naturaleza = "C", Valor = reserve.Neto, Concepto = "Pago neto al proveedor", ReferenciaTipo = "TESORERIA_GASTO", FechaMovimiento = now });
                if (reserve.Retenido > 0)
                {
                    db.LedgerMovimientos.Add(new() { IdTransaccionLedger = ledger.IdTransaccionLedger, IdCuenta = tax!.IdCuenta, Naturaleza = "C", Valor = reserve.Retenido, Concepto = "Retenciones pendientes de pagar", ReferenciaTipo = "TESORERIA_GASTO", FechaMovimiento = now });
                    db.TesoreriaRetenciones.Add(new() { IdIntento = idIntento, IdCuentaOperativa = row.IdCuentaOperativa, Valor = reserve.Retenido, Estado = "PENDIENTE", FechaCreacion = now });
                }
                row.IdTransaccionLedger = ledger.IdTransaccionLedger; reserve.Estado = "CONSUMIDA";
            }
            else reserve.Estado = "LIBERADA";
            reserve.FechaFinalizacion = now; row.Estado = estadoNormalizado; expense.Estado = estadoNormalizado;
            row.FechaFinalizacion = now; row.FechaActualizacion = now; expense.FechaActualizacion = now;
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        }
    }

    private async Task<TesoreriaIntentoPago> LeerBloqueado(Guid id, long cuenta, CancellationToken ct)
    {
        AppLockHelper.ValidarResultado(await AppLockHelper.AdquirirAsync(db, TesoreriaRegistroStore.ClaveCuenta(cuenta), ct), "Tesorería");
        var row = await db.TesoreriaIntentosPago.FromSqlInterpolated($"SELECT * FROM dbo.tesoreria_intentos_pago WITH(UPDLOCK,HOLDLOCK) WHERE id_intento={id}")
            .SingleAsync(ct);
        await db.Entry(row).ReloadAsync(ct);
        if (row.IdCuentaOperativa != cuenta) throw new InvalidOperationException("La cuenta del intento cambió.");
        return row;
    }

    private async Task<CuentaOperativa> ExigirOrigenAsync(TesoreriaIntentoPago row, CancellationToken ct)
    {
        TesoreriaPaymentRequestBuilder.ExigirOrigen(row, config[PassportOptions.EnvOperationalAccountId], config[PassportOptions.EnvBaseUrl]);
        var account = await cuentas.ExigirAsync(ct);
        if (account.IdCuentaOperativa != row.IdCuentaOperativa || account.Ambiente != row.Ambiente
            || account.ConfigKeyReference != row.ConfigKeyReference || account.AccountIdFingerprint != row.AccountIdFingerprint)
            throw new InvalidOperationException("La cuenta del pago requiere revisión.");
        return account;
    }

    // A delayed transient observation cannot reopen a final result. An opposite
    // final result is a contradiction and must retain the existing accounting.
    internal static bool EsResultadoYaAplicado(string guardado, string recibido)
    {
        if (guardado is not ("LIQUIDADO" or "RECHAZADO" or "ERROR")) return false;
        if (guardado == recibido || recibido == "ENVIADO_PASSPORT") return true;
        throw new InvalidOperationException("El estado final contradice el resultado aplicado.");
    }

    internal static void ExigirReserva(TesoreriaIntentoPago row, TesoreriaGasto expense, TesoreriaReserva reserve)
    {
        if (row.IdIntento == Guid.Empty || row.IdCuentaOperativa <= 0 || row.IdTransaccionLedger.HasValue || row.FechaFinalizacion.HasValue
            || expense.IdGasto != row.IdGasto || expense.IdCuentaOperativa != row.IdCuentaOperativa
            || expense.Version != row.VersionGasto || expense.Estado is not ("ENVIADO_PASSPORT" or "REVISION")
            || row.Moneda != "COP" || expense.Moneda != "COP" || reserve.IdIntento != row.IdIntento
            || reserve.Estado != "ACTIVA" || reserve.FechaFinalizacion.HasValue || reserve.IdCuentaOperativa != row.IdCuentaOperativa
            || reserve.Bruto != expense.ReservaBruta || reserve.Neto != row.NetoProveedor || reserve.Neto != expense.NetoProveedor
            || expense.TotalBase <= 0 || expense.TotalImpuestos < 0 || expense.TotalRetenciones < 0
            || reserve.Bruto != checked(expense.TotalBase + expense.TotalImpuestos)
            || reserve.Neto <= 0 || reserve.Retenido < 0 || decimal.Round(reserve.Bruto, 2) != reserve.Bruto
            || decimal.Round(reserve.Neto, 2) != reserve.Neto || decimal.Round(reserve.Retenido, 2) != reserve.Retenido
            || reserve.Retenido != expense.TotalRetenciones || reserve.Bruto != checked(reserve.Neto + reserve.Retenido))
            throw new InvalidOperationException("La reserva del gasto requiere revisión.");
    }
}
