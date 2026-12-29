using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Integrations.Passport;

namespace Xpay.Api.Services;

// Default closed. Lock ordering is global bank barrier -> account -> product ->
// row, before any application query. Do not disable the barrier while treasury
// commitments exist, even when the new-payment switch is paused.
public sealed class TesoreriaTransaccionControl(IConfiguration config, IPassportCustomerAccountClient client,
    TesoreriaEnforcementLatch? latch = null)
{
    public const string Recurso = "XPAY:TESORERIA:COBERTURA:COOPCENTRAL";
    private sealed class Estado { public bool Dirty; public TesoreriaExposicionCorte? Antes; public TesoreriaAdmision? Admision; }
    private readonly ConditionalWeakTable<DbTransaction, Estado> states = new();
    public bool Habilitado => config[TesoreriaCoberturaService.ClaveCobertura] == "true" || latch?.Active == true;

    internal async Task IniciarAsync(DbConnection connection, DbTransaction tx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client); // retained constructor contract; never called under a money lock
        if (!Habilitado) return;
        await using var cmd = connection.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000; SELECT @r;";
        var key = cmd.CreateParameter(); key.ParameterName = "@key"; key.Value = Recurso; cmd.Parameters.Add(key);
        var result = await cmd.ExecuteScalarAsync(ct);
        if (result is not int r || r < 0) throw new InvalidOperationException("Hay otra operación en curso. Actualiza el estado antes de confirmar.");
        var admission = TesoreriaAdmisiones.Obtener(connection);
        if (admission is not null)
        {
            var version = await TesoreriaCoberturaService.LeerVersionAsync(connection, tx, ct);
            if (version != admission.Version || admission.AccountFingerprint != Fingerprint.Compute(config[PassportOptions.EnvOperationalAccountId])
                || admission.Ambiente != PassportEnvironmentClassifier.Clasificar(config[PassportOptions.EnvBaseUrl]))
                throw new TesoreriaCorteCambiadoException();
        }
        states.Add(tx, new() { Admision = admission });
    }

    internal async Task AntesComandoAsync(DbCommand command, CancellationToken ct)
    {
        if (!EsEscrituraFinanciera(command.CommandText)) return;
        var tx = command.Transaction;
        // A transaction that entered the barrier cannot escape it because a
        // configuration refresh happens before commit. An unprotected write
        // remains unchanged only while the feature is closed.
        if (tx is null || !states.TryGetValue(tx, out var state))
        {
            if (!Habilitado) return;
            throw new InvalidOperationException("La escritura financiera requiere el control compartido de cobertura.");
        }
        state.Dirty = true;
        // Inbound evidence must survive even when it is incomplete. It shares
        // exclusion and generation, but never authorizes money on its own.
        if (!EsEscrituraMonetaria(command.CommandText) || state.Antes is not null) return;
        state.Antes = await TesoreriaExposicionConsulta.LeerAsync(command.Connection!, tx, config, ct);
    }

    internal async Task ConfirmarAsync(DbTransaction tx, CancellationToken ct)
    {
        if (!states.TryGetValue(tx, out var state))
        {
            if (!Habilitado) return;
            throw new InvalidOperationException("La transacción no tiene control de cobertura.");
        }
        if (state.Antes is not null)
        {
            var after = await TesoreriaExposicionConsulta.LeerAsync(tx.Connection!, tx, config, ct);
            if (state.Admision is { } admission)
            {
                var protectedObligations = await TesoreriaObligacionesConsulta.ObtenerAsync(tx.Connection!, tx,
                    PassportEnvironmentClassifier.Clasificar(config[PassportOptions.EnvBaseUrl]), ct);
                var unspent = await LeerPresupuestoNoConsumidoAsync(tx.Connection!, tx, ct);
                if (admission.SaldoBancario < checked(protectedObligations + unspent))
                    throw new InvalidOperationException("El saldo bancario no respalda las obligaciones y el presupuesto reservado de la empresa. La operación no se aplicó.");
            }
            else TesoreriaExposicionConsulta.ExigirFondeado(state.Antes, after);
        }
        if (!state.Dirty) return;
        await using var cmd = tx.Connection!.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "UPDATE dbo.tesoreria_control_cuenta SET version=version+1,fecha_actualizacion=SYSUTCDATETIME() WHERE id_control=1 AND version<9223372036854775807";
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("No se pudo confirmar el control de cobertura.");
    }

    // EF generated DML, ExecuteUpdate and reviewed raw DML all pass through this
    // guard. Merely mentioning a table in a SELECT does not count as a write.
    internal static bool EsEscrituraFinanciera(string sql) =>
        Regex.IsMatch(sql, @"\b(INSERT\s+(INTO\s+)?|UPDATE\s+|DELETE\s+(FROM\s+)?|MERGE\s+)", RegexOptions.IgnoreCase)
        && Regex.IsMatch(sql, @"\b(wallets|wallet_saldos|wallet_movimientos|ledger_cuentas|ledger_movimientos|ledger_transacciones|cuentas_operativas|unidades_negocio|passport_breb_retiros|retiros_comercio|ventas_qr|comercio_pasarela_pagos|wallet_recargas_breb|wallet_recargas_breb_inbox|passport_webhook_events|passport_inbound_asignaciones|libranza_lotes_recaudo|tesoreria_reservas|tesoreria_retenciones|tesoreria_presupuestos|tesoreria_intentos_pago|tesoreria_aportes)\b", RegexOptions.IgnoreCase);

    internal static bool EsEscrituraMonetaria(string sql) => EsEscrituraFinanciera(sql)
        && Regex.IsMatch(sql, @"\b(wallet_saldos|wallet_movimientos|ledger_movimientos|ledger_transacciones|passport_breb_retiros|retiros_comercio|ventas_qr|tesoreria_reservas|tesoreria_retenciones|tesoreria_presupuestos)\b", RegexOptions.IgnoreCase);

    internal static async Task<decimal> LeerPresupuestoNoConsumidoAsync(DbConnection c, DbTransaction tx, CancellationToken ct)
    {
        await using var command = c.CreateCommand(); command.Transaction = tx;
        command.CommandText = "SELECT COALESCE(SUM(x.amount),0) FROM (SELECT p.fondos_asignados-COALESCE((SELECT SUM(i.neto_proveedor) FROM dbo.tesoreria_intentos_pago i WHERE i.id_cuenta_operativa=p.id_cuenta_operativa AND i.estado='LIQUIDADO'),0)-COALESCE((SELECT SUM(r.bruto) FROM dbo.tesoreria_reservas r WHERE r.id_cuenta_operativa=p.id_cuenta_operativa AND r.estado='ACTIVA'),0)-COALESCE((SELECT SUM(h.valor) FROM dbo.tesoreria_retenciones h WHERE h.id_cuenta_operativa=p.id_cuenta_operativa AND h.estado='PENDIENTE'),0) AS amount FROM dbo.tesoreria_presupuestos p) x";
        var value = await command.ExecuteScalarAsync(ct);
        if (value is not decimal amount || amount < 0) throw new InvalidOperationException("El presupuesto requiere revisión.");
        return amount;
    }
}

public sealed class TesoreriaGuardarInterceptor(TesoreriaTransaccionControl control) : SaveChangesInterceptor
{
    private void Configurar(DbContext? context)
    {
        // Decide before opening the connection: a new process can discover the
        // persistent latch in ConnectionOpened, after EF has otherwise decided
        // that a single statement does not need a transaction. Keeping all EF
        // writes transactional avoids rejecting that first legitimate write.
        ArgumentNullException.ThrowIfNull(control);
        if (context is not null) context.Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;
    }
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    { Configurar(eventData.Context); return result; }
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    { Configurar(eventData.Context); return ValueTask.FromResult(result); }
}

public sealed class TesoreriaTransaccionInterceptor(TesoreriaTransaccionControl control) : DbTransactionInterceptor
{
    public override DbTransaction TransactionStarted(DbConnection connection, TransactionEndEventData eventData, DbTransaction result)
    { try { control.IniciarAsync(connection, result, default).GetAwaiter().GetResult(); return result; } catch { result.Rollback(); result.Dispose(); throw; } }
    public override async ValueTask<DbTransaction> TransactionStartedAsync(DbConnection connection, TransactionEndEventData eventData, DbTransaction result, CancellationToken ct = default)
    { try { await control.IniciarAsync(connection, result, ct); return result; } catch { await result.RollbackAsync(CancellationToken.None); await result.DisposeAsync(); throw; } }
    public override InterceptionResult TransactionCommitting(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result)
    { control.ConfirmarAsync(transaction, default).GetAwaiter().GetResult(); return result; }
    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken ct = default)
    { await control.ConfirmarAsync(transaction, ct); return result; }
}

public sealed class TesoreriaComandoInterceptor(TesoreriaTransaccionControl control) : DbCommandInterceptor
{
    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    { control.AntesComandoAsync(command, default).GetAwaiter().GetResult(); return result; }
    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
    { await control.AntesComandoAsync(command, ct); return result; }
    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    { control.AntesComandoAsync(command, default).GetAwaiter().GetResult(); return result; }
    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    { await control.AntesComandoAsync(command, ct); return result; }
    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    { control.AntesComandoAsync(command, default).GetAwaiter().GetResult(); return result; }
    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken ct = default)
    { await control.AntesComandoAsync(command, ct); return result; }
}
