using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Integrations.Passport;

namespace Xpay.Api.Services;

// Admission for new cash liabilities, never for ordinary funded transfers.
// No external request occurs while a SQL/application money lock is held.
public sealed class TesoreriaExposicionService(XpayDbContext db, IConfiguration config,
    IPassportCustomerAccountClient client, TesoreriaCuentaService cuentas,
    TesoreriaEnforcementLatch? latch = null)
{
    public async Task<IDbContextTransaction> ComenzarAsync(CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("La comprobación bancaria requiere una transacción propia.");
        await db.Database.OpenConnectionAsync(ct); // also reloads the persistent latch
        if (config[TesoreriaCoberturaService.ClaveCobertura] != "true" && latch?.Active != true)
            return await db.Database.BeginTransactionAsync(ct);
        for (var retry = 0; retry < 3; retry++)
        {
            var source = await cuentas.ExigirAsync(ct);
            var version = await TesoreriaCoberturaService.LeerVersionAsync(db.Database.GetDbConnection(), null, ct);
            var bank = await TesoreriaCoberturaService.LeerBancoAsync(client, config, ct);
            using var admission = TesoreriaAdmisiones.Marcar(db.Database.GetDbConnection(),
                new(version, bank, source.AccountIdFingerprint, source.Ambiente));
            try { return await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct); }
            catch (TesoreriaCorteCambiadoException) when (retry < 2) { }
        }
        throw new TesoreriaCorteCambiadoException();
    }
}
