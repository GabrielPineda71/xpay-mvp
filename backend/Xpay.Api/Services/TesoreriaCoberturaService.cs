using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Integrations.Passport;

namespace Xpay.Api.Services;

public sealed record CoberturaSnapshot(long IdCuentaOperativa, long VersionCobertura,
    decimal SaldoBancario, decimal ObligacionesProtegidas)
{
    public void ExigirMargen(decimal reservaNuevaBruta)
    {
        if (IdCuentaOperativa <= 0 || VersionCobertura < 0 || SaldoBancario < 0 || ObligacionesProtegidas < 0
            || decimal.Round(SaldoBancario, 2) != SaldoBancario || decimal.Round(ObligacionesProtegidas, 2) != ObligacionesProtegidas
            || reservaNuevaBruta < 0 || decimal.Round(reservaNuevaBruta, 2) != reservaNuevaBruta
            || SaldoBancario < checked(ObligacionesProtegidas + reservaNuevaBruta))
            throw new InvalidOperationException("El saldo bancario no cubre este gasto y los fondos protegidos. Actualiza la cuenta antes de confirmar.");
    }
}

// A live liquidity cut, not a completed bank reconciliation. Financial writers
// share the transaction barrier; a changed generation invalidates a bank read.
public sealed class TesoreriaCoberturaService(XpayDbContext db, IConfiguration config,
    IPassportCustomerAccountClient client, TesoreriaAutorizacionService autorizacion,
    TesoreriaCuentaService cuentas, TesoreriaEnforcementLatch? latch = null)
{
    public const string ClaveCobertura = "XPAY_TESORERIA_COBERTURA_HABILITADA";
    public const string ClavePagos = "XPAY_TESORERIA_PAGOS_HABILITADOS";

    public async Task<TesoreriaCorteInformativoResponse> ObtenerCorteInformativoAsync(long actor, CancellationToken ct = default)
    {
        _ = await autorizacion.ExigirAsync(actor, ct);
        if (db.Database.CurrentTransaction is not null) throw new InvalidOperationException("La consulta necesita su propio corte.");
        var source = await cuentas.ExigirAsync(ct);
        for (var retry = 0; retry < 3; retry++)
        {
            await db.Database.OpenConnectionAsync(ct);
            var version = await LeerVersionAsync(db.Database.GetDbConnection(), null, ct);
            var balances = await LeerSaldosAsync(client, config, ct);
            using var admission = TesoreriaAdmisiones.Marcar(db.Database.GetDbConnection(),
                new(version, balances.Disponible, source.AccountIdFingerprint, source.Ambiente));
            IDbContextTransaction transaction;
            try { transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct); }
            catch (TesoreriaCorteCambiadoException) when (retry < 2) { continue; }
            await using var tx = transaction;
            var current = await LeerVersionAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), ct);
            if (current != version) { await tx.RollbackAsync(ct); continue; }
            _ = await autorizacion.ExigirAsync(actor, ct);
            var sourceNow = await cuentas.ExigirAsync(ct);
            if (sourceNow.IdCuentaOperativa != source.IdCuentaOperativa || sourceNow.AccountIdFingerprint != source.AccountIdFingerprint
                || sourceNow.Ambiente != source.Ambiente) throw new InvalidOperationException("La cuenta operativa cambió.");
            await using var cmd = db.Database.GetDbConnection().CreateCommand(); cmd.Transaction = tx.GetDbTransaction();
            cmd.CommandText = "SELECT COUNT_BIG(*),COALESCE(SUM(s.saldo_disponible),0),COALESCE(SUM(s.saldo_retenido),0),COALESCE(SUM(s.saldo_transito),0),COALESCE(SUM(s.saldo_contingencia),0) FROM dbo.wallets w JOIN dbo.wallet_saldos s ON s.id_wallet=w.id_wallet JOIN dbo.unidades_negocio u ON u.id_unidad_negocio=w.id_unidad_negocio WHERE u.codigo='XPAY_COL'";
            long count; decimal available, held, transit, contingency;
            await using (var reader = await cmd.ExecuteReaderAsync(ct))
            {
                if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("No se pudo consultar el respaldo de Wallets.");
                count = reader.GetInt64(0); available = reader.GetDecimal(1); held = reader.GetDecimal(2); transit = reader.GetDecimal(3); contingency = reader.GetDecimal(4);
            }
            decimal? obligations = null; string? reason = null;
            try { obligations = await TesoreriaObligacionesConsulta.ObtenerAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), source.Ambiente, ct); }
            catch (TesoreriaCoberturaDesconocidaException) { reason = "OBLIGACIONES_PENDIENTES_DE_CONCILIAR"; }
            var unspent = await TesoreriaTransaccionControl.LeerPresupuestoNoConsumidoAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), ct);
            var coherent = config[ClaveCobertura] == "true" || latch?.Active == true;
            decimal? margin = obligations.HasValue ? balances.Disponible - obligations.Value - unspent : null;
            if (!coherent) reason ??= "CONTROL_COMPARTIDO_AUN_NO_ACTIVADO";
            if (margin < 0) reason ??= "SALDO_INSUFICIENTE";
            await tx.CommitAsync(ct);
            return new(source.IdCuentaOperativa, version, "COP", balances.Disponible, balances.Pendiente,
                count, available, held, transit, contingency, obligations, unspent, margin,
                obligations.HasValue, coherent, reason, DateTime.UtcNow);
        }
        throw new TesoreriaCorteCambiadoException();
    }

    public Task<T> EjecutarCoherenteAsync<T>(long actor, long cuenta,
        Func<CoberturaSnapshot, Task<T>> action, CancellationToken ct = default) =>
        EjecutarConCorteAsync(actor, cuenta, action, asignacion: false, ct);

    // Only the budget-assignment controller uses this lane. It grants no send
    // capability: confirmation, dispatch and recovery retain the payment gate.
    internal Task<T> EjecutarAsignacionCoherenteAsync<T>(long actor, long cuenta,
        Func<CoberturaSnapshot, Task<T>> action, CancellationToken ct = default) =>
        EjecutarConCorteAsync(actor, cuenta, action, asignacion: true, ct);

    internal static bool AsignacionDisponible(IConfiguration config) =>
        config[TesoreriaControllerClavePreparacion] == "true" && config[ClaveCobertura] == "true"
        && config[ControlOperacionesFinancieras.ClaveInterruptor] == "true";
    private const string TesoreriaControllerClavePreparacion = "XPAY_TESORERIA_PREPARACION_HABILITADA";

    private void ExigirHabilitacion(bool asignacion)
    {
        if (asignacion ? !AsignacionDisponible(config) : config[ClaveCobertura] != "true" || config[ClavePagos] != "true")
            throw new InvalidOperationException(asignacion
                ? "La asignación requiere preparación y cobertura habilitadas; no autoriza envíos."
                : "Los pagos de Tesorería siguen pendientes de habilitación.");
    }

    private async Task<T> EjecutarConCorteAsync<T>(long actor, long cuenta,
        Func<CoberturaSnapshot, Task<T>> action, bool asignacion, CancellationToken ct)
    {
        ExigirHabilitacion(asignacion);
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("La cobertura necesita una transacción propia.");
        _ = await autorizacion.ExigirAsync(actor, ct);
        var source = await cuentas.ExigirAsync(ct);
        if (source.IdCuentaOperativa != cuenta) throw new UnauthorizedAccessException();
        for (var retry = 0; retry < 3; retry++)
        {
            ExigirHabilitacion(asignacion);
            await db.Database.OpenConnectionAsync(ct);
            var before = await LeerVersionAsync(db.Database.GetDbConnection(), null, ct);
            var available = await LeerBancoAsync(client, config, ct);
            ExigirHabilitacion(asignacion);
            using var admission = TesoreriaAdmisiones.Marcar(db.Database.GetDbConnection(),
                new(before, available, source.AccountIdFingerprint, source.Ambiente));
            Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction;
            try { transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct); }
            catch (TesoreriaCorteCambiadoException) when (retry < 2) { continue; }
            await using var tx = transaction;
            var current = await LeerVersionAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), ct);
            if (before != current) { await tx.RollbackAsync(ct); continue; }
            _ = await autorizacion.ExigirAsync(actor, ct);
            var sourceNow = await cuentas.ExigirAsync(ct);
            if (sourceNow.IdCuentaOperativa != cuenta || sourceNow.AccountIdFingerprint != source.AccountIdFingerprint
                || sourceNow.Ambiente != source.Ambiente || sourceNow.ConfigKeyReference != source.ConfigKeyReference)
                throw new InvalidOperationException("La cuenta operativa cambió.");
            AppLockHelper.ValidarResultado(await AppLockHelper.AdquirirAsync(db,
                TesoreriaRegistroStore.ClaveCuenta(cuenta), ct), "Tesorería");
            var obligations = await TesoreriaObligacionesConsulta.ObtenerAsync(db.Database.GetDbConnection(),
                tx.GetDbTransaction(), source.Ambiente, ct);
            var snapshot = new CoberturaSnapshot(cuenta, current, available, obligations);
            snapshot.ExigirMargen(0);
            ExigirHabilitacion(asignacion);
            var result = await action(snapshot);
            ExigirHabilitacion(asignacion);
            await tx.CommitAsync(ct);
            return result;
        }
        throw new InvalidOperationException("La cuenta cambió durante la comprobación. Actualiza el estado antes de confirmar.");
    }

    internal static async Task<long> LeerVersionAsync(DbConnection connection, DbTransaction? tx, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.Transaction = tx;
        command.CommandText = "SELECT version FROM dbo.tesoreria_control_cuenta WHERE id_control=1";
        var value = await command.ExecuteScalarAsync(ct);
        if (value is not long version || version < 0) throw new InvalidOperationException("El control de cobertura no está instalado.");
        return version;
    }

    internal static async Task<decimal> LeerBancoAsync(IPassportCustomerAccountClient client, IConfiguration config, CancellationToken ct)
        => (await LeerSaldosAsync(client, config, ct)).Disponible;

    internal static async Task<(decimal Disponible, decimal Pendiente)> LeerSaldosAsync(IPassportCustomerAccountClient client, IConfiguration config, CancellationToken ct)
    {
        var account = config[PassportOptions.EnvOperationalAccountId];
        var customer = config[PassportOptions.EnvOperationalCustomerId];
        if (!TesoreriaCuentaService.ConfiguracionValida(account, customer, config[PassportOptions.EnvBaseUrl]))
            throw new InvalidOperationException("La cuenta operativa requiere revisión.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var response = await client.RetrieveAccountAsync(account!, timeout.Token);
        var available = ValidarBanco(response, account!, customer!);
        return (available, response.PendingBalance!.Value!.Value);
    }

    internal static decimal ValidarBanco(PassportAccountResponse response, string account, string customer)
    {
        if (!Guid.TryParse(response.Id, out var id) || id != Guid.Parse(account)
            || !Guid.TryParse(response.CustomerId, out var owner) || owner != Guid.Parse(customer)
            || !string.Equals(response.Status, "ACTIVE", StringComparison.OrdinalIgnoreCase)
            || response.AvailableBalance?.Currency != "COP" || response.PendingBalance?.Currency != "COP"
            || response.AvailableBalance.Value is not decimal available || available < 0
            || response.PendingBalance.Value is not decimal pending || pending < 0
            || decimal.Round(available, 2) != available || decimal.Round(pending, 2) != pending)
            throw new InvalidOperationException("No se pudo confirmar el saldo disponible de la cuenta operativa.");
        return available; // Pending funds never become spendable.
    }
}
