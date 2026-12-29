using System.Data;
using System.Data.Common;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Integrations.Passport;

namespace Xpay.Api.Services;

// Default closed. Lock ordering is global bank barrier -> account -> product ->
// row, before any application query. Do not disable the barrier while treasury
// commitments exist, even when the new-payment switch is paused.
public sealed class TesoreriaTransaccionControl(IConfiguration config, IPassportCustomerAccountClient client)
{
    public const string Recurso = "XPAY:TESORERIA:COBERTURA:COOPCENTRAL";
    private sealed class Estado { public bool EscrituraMonetaria; public decimal? Antes; }
    private readonly ConditionalWeakTable<DbTransaction, Estado> states = new();
    public bool Habilitado => config[TesoreriaCoberturaService.ClaveCobertura] == "true";

    internal async Task IniciarAsync(DbConnection connection, DbTransaction tx, CancellationToken ct)
    {
        if (!Habilitado) return;
        await using var cmd = connection.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000; SELECT @r;";
        var key = cmd.CreateParameter(); key.ParameterName = "@key"; key.Value = Recurso; cmd.Parameters.Add(key);
        var result = await cmd.ExecuteScalarAsync(ct);
        if (result is not int r || r < 0) throw new InvalidOperationException("Hay otra operación en curso. Actualiza el estado antes de confirmar.");
        _ = await TesoreriaCoberturaService.LeerVersionAsync(connection, tx, ct);
        states.Add(tx, new());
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
        // Inbound evidence must survive even when it is incomplete. It shares
        // exclusion and generation, but never authorizes money on its own.
        if (!EsEscrituraMonetaria(command.CommandText) || state.EscrituraMonetaria) return;
        state.EscrituraMonetaria = true;
        try
        {
            state.Antes = await TesoreriaObligacionesConsulta.ObtenerAsync(command.Connection!, tx,
                PassportEnvironmentClassifier.Clasificar(config[PassportOptions.EnvBaseUrl]), ct);
        }
        catch (TesoreriaCoberturaDesconocidaException)
        {
            // Applying a verified receipt may resolve the unknown case. The
            // post-write cut must be complete and fully covered before commit.
            state.Antes = null;
        }
    }

    internal async Task ConfirmarAsync(DbTransaction tx, CancellationToken ct)
    {
        if (!states.TryGetValue(tx, out var state))
        {
            if (!Habilitado) return;
            throw new InvalidOperationException("La transacción no tiene control de cobertura.");
        }
        if (state.EscrituraMonetaria)
        {
            var after = await TesoreriaObligacionesConsulta.ObtenerAsync(tx.Connection!, tx,
                PassportEnvironmentClassifier.Clasificar(config[PassportOptions.EnvBaseUrl]), ct);
            if (!state.Antes.HasValue || after > state.Antes.Value)
            {
                var bank = await TesoreriaCoberturaService.LeerBancoAsync(client, config, ct);
                if (bank < after) throw new InvalidOperationException("El saldo bancario no respalda las obligaciones resultantes. La operación no se aplicó.");
            }
        }
        await using var cmd = tx.Connection!.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "UPDATE dbo.tesoreria_control_cuenta SET version=version+1,fecha_actualizacion=SYSUTCDATETIME() WHERE id_control=1 AND version<9223372036854775807";
        if (await cmd.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("No se pudo confirmar el control de cobertura.");
    }

    // EF generated DML, ExecuteUpdate and reviewed raw DML all pass through this
    // guard. Merely mentioning a table in a SELECT does not count as a write.
    internal static bool EsEscrituraFinanciera(string sql) =>
        Regex.IsMatch(sql, @"\b(INSERT\s+(INTO\s+)?|UPDATE\s+|DELETE\s+(FROM\s+)?|MERGE\s+)", RegexOptions.IgnoreCase)
        && Regex.IsMatch(sql, @"\b(wallets|wallet_saldos|wallet_movimientos|ledger_cuentas|ledger_movimientos|ledger_transacciones|cuentas_operativas|unidades_negocio|passport_breb_retiros|retiros_comercio|ventas_qr|comercio_pasarela_pagos|wallet_recargas_breb|wallet_recargas_breb_inbox|passport_webhook_events|passport_inbound_asignaciones|libranza_lotes_recaudo|tesoreria_reservas|tesoreria_retenciones)\b", RegexOptions.IgnoreCase);

    internal static bool EsEscrituraMonetaria(string sql) => EsEscrituraFinanciera(sql)
        && Regex.IsMatch(sql, @"\b(wallet_saldos|wallet_movimientos|ledger_movimientos|ledger_transacciones|passport_breb_retiros|retiros_comercio|ventas_qr|tesoreria_reservas|tesoreria_retenciones)\b", RegexOptions.IgnoreCase);
}

public sealed class TesoreriaGuardarInterceptor(TesoreriaTransaccionControl control) : SaveChangesInterceptor
{
    private void Configurar(DbContext? context)
    {
        // Even a single INSERT of an inbound receipt must enter the barrier.
        if (control.Habilitado && context is not null)
            context.Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;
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
