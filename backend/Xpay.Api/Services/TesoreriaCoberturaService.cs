using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xpay.Api.Common;
using Xpay.Api.Data;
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
    TesoreriaCuentaService cuentas)
{
    public const string ClaveCobertura = "XPAY_TESORERIA_COBERTURA_HABILITADA";
    public const string ClavePagos = "XPAY_TESORERIA_PAGOS_HABILITADOS";

    public async Task<T> EjecutarCoherenteAsync<T>(long actor, long cuenta,
        Func<CoberturaSnapshot, Task<T>> action, CancellationToken ct = default)
    {
        if (config[ClaveCobertura] != "true" || config[ClavePagos] != "true")
            throw new InvalidOperationException("La asignación y los pagos de Tesorería siguen pendientes de habilitación.");
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("La cobertura necesita una transacción propia.");
        _ = await autorizacion.ExigirAsync(actor, ct);
        var source = await cuentas.ExigirAsync(ct);
        if (source.IdCuentaOperativa != cuenta) throw new UnauthorizedAccessException();
        for (var retry = 0; retry < 3; retry++)
        {
            await db.Database.OpenConnectionAsync(ct);
            var before = await LeerVersionAsync(db.Database.GetDbConnection(), null, ct);
            var available = await LeerBancoAsync(client, config, ct);
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var current = await LeerVersionAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), ct);
            if (before != current) { await tx.RollbackAsync(ct); continue; }
            _ = await autorizacion.ExigirAsync(actor, ct);
            var sourceNow = await cuentas.ExigirAsync(ct);
            if (sourceNow.IdCuentaOperativa != cuenta) throw new InvalidOperationException("La cuenta operativa cambió.");
            AppLockHelper.ValidarResultado(await AppLockHelper.AdquirirAsync(db,
                TesoreriaRegistroStore.ClaveCuenta(cuenta), ct), "Tesorería");
            var obligations = await TesoreriaObligacionesConsulta.ObtenerAsync(db.Database.GetDbConnection(),
                tx.GetDbTransaction(), source.Ambiente, ct);
            var snapshot = new CoberturaSnapshot(cuenta, current, available, obligations);
            snapshot.ExigirMargen(0);
            var result = await action(snapshot);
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
    {
        var account = config[PassportOptions.EnvOperationalAccountId];
        var customer = config[PassportOptions.EnvOperationalCustomerId];
        if (!TesoreriaCuentaService.ConfiguracionValida(account, customer, config[PassportOptions.EnvBaseUrl]))
            throw new InvalidOperationException("La cuenta operativa requiere revisión.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var response = await client.RetrieveAccountAsync(account!, timeout.Token);
        return ValidarBanco(response, account!, customer!);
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
