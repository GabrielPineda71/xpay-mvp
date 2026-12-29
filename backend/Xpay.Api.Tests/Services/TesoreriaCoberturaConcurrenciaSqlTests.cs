using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class TesoreriaCoberturaConcurrenciaSqlTests
{
    [TesoreriaSqlTheory]
    [InlineData(true)] [InlineData(false)]
    public async Task Asignar_presupuesto_y_crear_pasivo_wallet_no_consumen_el_mismo_margen(bool empresaPrimero)
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var f = await Fixture.Crear(cs);
        await using var probe = f.Abrir(false); await probe.Database.OpenConnectionAsync();
        var protectedBefore = await TesoreriaObligacionesConsulta.ObtenerAsync(probe.Database.GetDbConnection(), null, "SANDBOX");
        decimal unspent;
        await using (var readTx = await probe.Database.BeginTransactionAsync())
        { unspent = await TesoreriaTransaccionControl.LeerPresupuestoNoConsumidoAsync(probe.Database.GetDbConnection(), readTx.GetDbTransaction(), default); await readTx.CommitAsync(); }
        var generation = await TesoreriaCoberturaService.LeerVersionAsync(probe.Database.GetDbConnection(), null, default);
        f.Bank.Available = protectedBefore + unspent + 100m;
        var assignedBefore = await probe.TesoreriaPresupuestos.Where(x => x.IdCuentaOperativa == f.Cuenta).Select(x => x.FondosAsignados).SingleAsync();
        await using var first = f.Abrir(true);
        await using var firstTx = await f.Factory(first).ComenzarAsync();
        await f.Escribir(first, empresaPrimero);
        var attempting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var other = Task.Run(async () => {
            await using var db = f.Abrir(true); attempting.SetResult();
            await using var tx = await f.Factory(db).ComenzarAsync();
            await f.Escribir(db, !empresaPrimero);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => tx.CommitAsync());
            Assert.Contains("no respalda", error.Message, StringComparison.Ordinal);
            await tx.RollbackAsync();
        });
        await attempting.Task.WaitAsync(TimeSpan.FromSeconds(5)); await Task.Delay(150);
        Assert.False(other.IsCompleted, "El competidor debe esperar la exclusión de cuenta antes de cambiar obligaciones.");
        await firstTx.CommitAsync(); await other.WaitAsync(TimeSpan.FromSeconds(20));
        await using var result = f.Abrir(false);
        Assert.Equal(empresaPrimero ? assignedBefore + 80m : assignedBefore,
            await result.TesoreriaPresupuestos.Where(x => x.IdCuentaOperativa == f.Cuenta).Select(x => x.FondosAsignados).SingleAsync());
        Assert.Equal(empresaPrimero ? 0m : 30m, await result.WalletSaldos.Where(x => x.IdWallet == f.Wallet).Select(x => x.SaldoDisponible).SingleAsync());
        await result.Database.OpenConnectionAsync();
        Assert.Equal(generation + 1, await TesoreriaCoberturaService.LeerVersionAsync(result.Database.GetDbConnection(), null, default));
        Assert.True(f.Bank.Reads >= 2); Assert.Equal(0, f.Bank.UnderTransaction);
        Assert.False(await result.WalletMovimientos.AnyAsync(x => x.IdWallet == f.Wallet));
    }

    private sealed class Fixture(string cs)
    {
        internal const string Account = "10000000-0000-4000-8000-000000000071", Customer = "20000000-0000-4000-8000-000000000071";
        internal long Cuenta, Wallet; internal Bank Bank = new();
        internal IConfiguration Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
            [TesoreriaCoberturaService.ClaveCobertura]="true",[TesoreriaCoberturaService.ClavePagos]="true",
            [PassportOptions.EnvOperationalAccountId]=Account,[PassportOptions.EnvOperationalCustomerId]=Customer,
            [PassportOptions.EnvBaseUrl]="https://api.paas.sandbox.co.passportfintech.com/" }).Build();
        internal XpayDbContext Abrir(bool guarded)
        {
            var options = new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs);
            if (guarded)
            {
                var latch = new TesoreriaEnforcementLatch(); var guard = new TesoreriaTransaccionControl(Config,Bank,latch);
                options.AddInterceptors(new TesoreriaConexionInterceptor(Config,latch),new TesoreriaGuardarInterceptor(guard),new TesoreriaTransaccionInterceptor(guard),new TesoreriaComandoInterceptor(guard));
            }
            return new(options.Options);
        }
        internal TesoreriaExposicionService Factory(XpayDbContext db) => new(db,Config,new BoundBank(Bank,db),new(db,Config));
        internal async Task Escribir(XpayDbContext db,bool company)
        {
            if(company) { var p=await db.TesoreriaPresupuestos.SingleAsync(x=>x.IdCuentaOperativa==Cuenta);p.TopeSolicitado+=80;p.FondosAsignados+=80;p.Version++;p.FechaActualizacion=DateTime.UtcNow; }
            else { var s=await db.WalletSaldos.SingleAsync(x=>x.IdWallet==Wallet);s.SaldoDisponible+=30;s.FechaActualizacion=DateTime.UtcNow; }
            await db.SaveChangesAsync();
        }
        internal static async Task<Fixture> Crear(string cs)
        {
            var f=new Fixture(cs); await using var db=f.Abrir(false); var now=DateTime.UtcNow;var suffix=Guid.NewGuid().ToString("N");
            var unit=await db.Database.SqlQueryRaw<long>("SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE codigo='XPAY_COL'").SingleAsync();
            var ledger=await db.LedgerCuentas.SingleAsync(x=>x.IdUnidadNegocio==unit&&x.Codigo=="110103"&&x.Estado=="ACTIVA");
            var c=await db.CuentasOperativas.SingleOrDefaultAsync(x=>x.Proveedor=="PASSPORT"&&x.Institucion=="COOPCENTRAL"&&x.Moneda=="COP"&&x.Ambiente=="SANDBOX");
            if(c is null) {c=new(){Proveedor="PASSPORT",Institucion="COOPCENTRAL",Moneda="COP",Ambiente="SANDBOX",AccountIdFingerprint=Fingerprint.Compute(Account),ConfigKeyReference=PassportOptions.EnvOperationalAccountId,IdCuentaLedger=ledger.IdCuenta,Estado="ACTIVA",FechaCreacion=now};db.CuentasOperativas.Add(c);await db.SaveChangesAsync();}
            Assert.Equal(Fingerprint.Compute(Account),c.AccountIdFingerprint);f.Cuenta=c.IdCuentaOperativa;
            if(!await db.TesoreriaPresupuestos.AnyAsync(x=>x.IdCuentaOperativa==f.Cuenta)) {db.TesoreriaPresupuestos.Add(new(){IdCuentaOperativa=f.Cuenta,Version=0,FechaCreacion=now,FechaActualizacion=now});await db.SaveChangesAsync();}
            var person=new Persona{IdUnidadNegocio=unit,TipoDocumento="CC",NumeroDocumento="RACE"+suffix[..16],PrimerNombre="CARRERA",PrimerApellido="SINTETICA",Estado="ACTIVA",FechaCreacion=now};db.Personas.Add(person);await db.SaveChangesAsync();
            var wallet=new Wallet{IdUnidadNegocio=unit,IdPersona=person.IdPersona,TipoWallet="PERSONA",Estado="ACTIVA",NombreWallet="Carrera sintética",FechaCreacion=now};db.Wallets.Add(wallet);await db.SaveChangesAsync();f.Wallet=wallet.IdWallet;
            db.WalletSaldos.Add(new(){IdWallet=f.Wallet,FechaActualizacion=now});await db.SaveChangesAsync();return f;
        }
    }
    private class Bank : IPassportCustomerAccountClient
    {
        internal decimal Available; internal int Reads,UnderTransaction;
        public virtual Task<PassportAccountResponse> RetrieveAccountAsync(string id,CancellationToken cancellationToken=default)
        {Interlocked.Increment(ref Reads);return Task.FromResult(new PassportAccountResponse{Id=Fixture.Account,CustomerId=Fixture.Customer,Status="ACTIVE",AvailableBalance=new(){Currency="COP",Value=Available},PendingBalance=new(){Currency="COP",Value=0}});}
        public Task<PassportCustomerResponse> LinkMerchantAsync(PassportLinkMerchantRequest request,CancellationToken cancellationToken=default)=>throw new NotSupportedException();
        public Task<PassportCustomerResponse> RetrieveCustomerAsync(string id,CancellationToken cancellationToken=default)=>throw new NotSupportedException();
        public Task<PassportAccountResponse> LinkAccountAsync(PassportLinkAccountRequest request,CancellationToken cancellationToken=default)=>throw new NotSupportedException();
    }
    private sealed class BoundBank(Bank shared,XpayDbContext db) : Bank
    {
        public override Task<PassportAccountResponse> RetrieveAccountAsync(string id,CancellationToken cancellationToken=default)
        {if(db.Database.CurrentTransaction is not null)Interlocked.Increment(ref shared.UnderTransaction);Assert.Null(db.Database.CurrentTransaction);return shared.RetrieveAccountAsync(id,cancellationToken);}
    }
}
