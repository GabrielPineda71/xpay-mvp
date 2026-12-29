using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Real SQL Server exclusion and commit checks. All rows belong to an explicitly
// enabled disposable loopback database. Passport is a fake GET-only client.
[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class TesoreriaCoberturaConcurrenciaSqlTests
{
    private const string Account = "10000000-0000-4000-8000-000000000071";
    private const string Customer = "20000000-0000-4000-8000-000000000071";

    [TesoreriaSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reserva_gasto_y_nueva_obligacion_wallet_compiten_por_el_mismo_margen_sin_duplicarlo(bool gastoPrimero)
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var f = await Fixture.Crear(cs);
        await using var probe = f.AbrirSinGuard();
        await probe.Database.OpenConnectionAsync();
        var baseline = await TesoreriaObligacionesConsulta.ObtenerAsync(probe.Database.GetDbConnection(), null, "SANDBOX");
        var versionBefore = await TesoreriaCoberturaService.LeerVersionAsync(probe.Database.GetDbConnection(), null, default);
        f.Bank.Available = baseline + 100m;
        await using var first = f.AbrirConGuard();
        await using var firstTx = await first.Database.BeginTransactionAsync(IsolationLevel.Serializable);
        await f.Escribir(first, gastoPrimero);

        var attempting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = Task.Run(async () =>
        {
            await using var db = f.AbrirConGuard(); attempting.SetResult();
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            await f.Escribir(db, !gastoPrimero);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => tx.CommitAsync());
            Assert.Contains("no respalda", error.Message, StringComparison.Ordinal);
            await tx.RollbackAsync();
        });
        await attempting.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(150);
        Assert.False(second.IsCompleted, "La segunda conexión debe esperar la exclusión de la cuenta antes de leer o escribir.");
        await firstTx.CommitAsync();
        await second.WaitAsync(TimeSpan.FromSeconds(15));

        await using var read = f.AbrirSinGuard();
        Assert.Equal(gastoPrimero ? 1 : 0, await read.TesoreriaReservas.CountAsync(x => x.IdIntento == f.Intento));
        Assert.Equal(gastoPrimero ? 0m : 30m, await read.WalletSaldos.Where(x => x.IdWallet == f.Wallet).Select(x => x.SaldoDisponible).SingleAsync());
        await read.Database.OpenConnectionAsync();
        var after = await TesoreriaObligacionesConsulta.ObtenerAsync(read.Database.GetDbConnection(), null, "SANDBOX");
        var versionAfter = await TesoreriaCoberturaService.LeerVersionAsync(read.Database.GetDbConnection(), null, default);
        Assert.Equal(baseline + (gastoPrimero ? 80m : 30m), after);
        Assert.Equal(versionBefore + 1, versionAfter);
        Assert.Equal(2, f.Bank.Reads);
        Assert.Empty(await read.WalletMovimientos.Where(x => x.IdWallet == f.Wallet).ToListAsync());
        Assert.False(await read.LedgerTransacciones.AnyAsync(x => x.CreadoPor == f.Actor));
        // Intentionally append-only: this synthetic database is discarded by
        // the QA job. No history trigger is disabled for test cleanup.
    }

    private sealed class Fixture(string cs)
    {
        internal long Actor, Cuenta, Wallet;
        internal Guid Intento = Guid.NewGuid();
        internal Bank Bank = new();
        private IConfiguration Config { get; } = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            [TesoreriaCoberturaService.ClaveCobertura] = "true", [TesoreriaCoberturaService.ClavePagos] = "true",
            [PassportOptions.EnvBaseUrl] = "https://api.paas.sandbox.co.passportfintech.com/",
            [PassportOptions.EnvOperationalAccountId] = Account, [PassportOptions.EnvOperationalCustomerId] = Customer
        }).Build();
        internal XpayDbContext AbrirSinGuard() => new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs).Options);
        internal XpayDbContext AbrirConGuard()
        {
            var guard = new TesoreriaTransaccionControl(Config, Bank);
            return new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs).AddInterceptors(
                new TesoreriaGuardarInterceptor(guard), new TesoreriaTransaccionInterceptor(guard), new TesoreriaComandoInterceptor(guard)).Options);
        }
        internal async Task Escribir(XpayDbContext db, bool expense)
        {
            if (expense) db.TesoreriaReservas.Add(new() { IdIntento = Intento, IdCuentaOperativa = Cuenta,
                Bruto = 80m, Neto = 80m, Retenido = 0m, Estado = "ACTIVA", FechaCreacion = DateTime.UtcNow });
            else
            {
                var balance = await db.WalletSaldos.SingleAsync(x => x.IdWallet == Wallet);
                balance.SaldoDisponible += 30m; balance.FechaActualizacion = DateTime.UtcNow;
            }
            await db.SaveChangesAsync();
        }
        internal static async Task<Fixture> Crear(string cs)
        {
            var f = new Fixture(cs); await using var db = f.AbrirSinGuard();
            var now = DateTime.UtcNow; var suffix = Guid.NewGuid().ToString("N");
            var unit = await db.Database.SqlQueryRaw<long>("SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE codigo='XPAY_COL' AND estado='ACTIVA'").SingleAsync();
            var ledger = await db.LedgerCuentas.SingleAsync(x => x.IdUnidadNegocio == unit && x.Codigo == "110103" && x.Estado == "ACTIVA");
            var cuenta = await db.CuentasOperativas.SingleOrDefaultAsync(x => x.Proveedor == "PASSPORT" && x.Institucion == "COOPCENTRAL" && x.Moneda == "COP" && x.Ambiente == "SANDBOX");
            if (cuenta is null)
            {
                cuenta = new() { Proveedor = "PASSPORT", Institucion = "COOPCENTRAL", Moneda = "COP", Ambiente = "SANDBOX",
                    AccountIdFingerprint = Fingerprint.Compute(Account), ConfigKeyReference = PassportOptions.EnvOperationalAccountId,
                    IdCuentaLedger = ledger.IdCuenta, Estado = "ACTIVA", FechaCreacion = now };
                db.CuentasOperativas.Add(cuenta); await db.SaveChangesAsync();
            }
            Assert.Equal(Fingerprint.Compute(Account), cuenta.AccountIdFingerprint);
            Assert.Equal(ledger.IdCuenta, cuenta.IdCuentaLedger); Assert.Equal("ACTIVA", cuenta.Estado);
            f.Cuenta = cuenta.IdCuentaOperativa;
            var budget = await db.TesoreriaPresupuestos.SingleOrDefaultAsync(x => x.IdCuentaOperativa == f.Cuenta);
            if (budget is null)
            {
                budget = new() { IdCuentaOperativa = f.Cuenta, TopeSolicitado = 0, FondosAsignados = 0, Version = 0, FechaCreacion = now, FechaActualizacion = now };
                db.TesoreriaPresupuestos.Add(budget); await db.SaveChangesAsync();
            }
            budget.TopeSolicitado += 1000; budget.FondosAsignados += 1000; budget.Version++; budget.FechaActualizacion = now;
            var person = new Persona { IdUnidadNegocio = unit, PrimerNombre = "CARRERA SINTETICA", Estado = "ACTIVA", FechaCreacion = now };
            db.Personas.Add(person); await db.SaveChangesAsync();
            var actor = new Usuario { IdPersona = person.IdPersona, NombreUsuario = "tes_race_" + suffix, PasswordHash = "synthetic-no-login", Estado = "ACTIVO", FechaCreacion = now };
            db.Usuarios.Add(actor); await db.SaveChangesAsync(); f.Actor = actor.IdUsuario;
            var wallet = new Wallet { IdUnidadNegocio = unit, IdPersona = person.IdPersona, TipoWallet = "PERSONA", Estado = "ACTIVA", NombreWallet = "Carrera sintética", FechaCreacion = now };
            db.Wallets.Add(wallet); await db.SaveChangesAsync(); f.Wallet = wallet.IdWallet;
            db.WalletSaldos.Add(new() { IdWallet = wallet.IdWallet, FechaActualizacion = now });
            var gasto = Guid.NewGuid(); var prep = Guid.NewGuid(); var resolution = "synthetic-race-" + suffix;
            db.TesoreriaGastos.Add(new() { IdGasto = gasto, IdCuentaOperativa = f.Cuenta, IdUsuarioActor = f.Actor, RequestHash = new byte[32], Version = 1,
                Estado = "RESERVADO", Moneda = "COP", TotalBase = 80, TotalImpuestos = 0, TotalRetenciones = 0, NetoProveedor = 80, ReservaBruta = 80, FechaCreacion = now, FechaActualizacion = now });
            db.TesoreriaGastoLineas.Add(new() { IdGasto = gasto, Orden = 1, Concepto = "Gasto sintético de concurrencia", Base = 80, Bruto = 80, Neto = 80 });
            db.TesoreriaDestinos.Add(new() { IdPreparacion = prep, IdGasto = gasto, VersionGasto = 1, IdUsuarioActor = f.Actor, VersionSeguridadActor = 0,
                NetoProveedor = 80, Moneda = "COP", KeyType = "ALPHA", KeyValueHash = new string('A', 64), KeyValueMasked = "@s***", TitularNombreMasked = "S***",
                EntidadFinanciera = "SINTETICA", CuentaMasked = "***0000", PassportResolutionId = resolution, FechaCreacion = now, FechaExpiracion = now.AddMinutes(4), FechaConsumo = now });
            db.TesoreriaIntentosPago.Add(new() { IdIntento = f.Intento, IdOperacion = f.Intento, IdGasto = gasto, IdPreparacion = prep, IdCuentaOperativa = f.Cuenta,
                IdUsuarioActor = f.Actor, RequestHash = new byte[32], VersionGasto = 1, Estado = "PENDIENTE_ENVIO_PASSPORT", NetoProveedor = 80, Moneda = "COP",
                PassportResolutionId = resolution, PassportResolutionExpiresAtUtc = now.AddMinutes(4), AccountIdFingerprint = cuenta.AccountIdFingerprint,
                ConfigKeyReference = cuenta.ConfigKeyReference, Ambiente = "SANDBOX", FechaCreacion = now, FechaActualizacion = now });
            await db.SaveChangesAsync(); return f;
        }
    }
    private sealed class Bank : IPassportCustomerAccountClient
    {
        internal decimal Available; private int reads; internal int Reads => reads;
        public Task<PassportAccountResponse> RetrieveAccountAsync(string accountId, CancellationToken cancellationToken = default)
        {
            Assert.Equal(Account, accountId); Interlocked.Increment(ref reads);
            return Task.FromResult(new PassportAccountResponse { Id = Account, CustomerId = Customer, Status = "ACTIVE",
                AvailableBalance = new() { Value = Available, Currency = "COP" }, PendingBalance = new() { Value = 0, Currency = "COP" } });
        }
        public Task<PassportCustomerResponse> LinkMerchantAsync(PassportLinkMerchantRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PassportCustomerResponse> RetrieveCustomerAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PassportAccountResponse> LinkAccountAsync(PassportLinkAccountRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
