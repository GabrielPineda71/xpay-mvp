using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class TesoreriaPasarelaActivaSqlTests
{
    [TesoreriaSqlFact]
    public async Task Pasarela_externa_con_control_activo_comision_IVA_y_replays_abona_neto_y_notifica_una_vez()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        // The fixture seeds and cleans only its own synthetic merchant, actors
        // and provider evidence. Every service operation under test below uses
        // a separate DI scope with the actual persisted Treasury guard.
        await using var fixture = new PasarelaSqlFixture(cs);
        await fixture.SembrarAsync();
        fixture.ConfigOverride = new ConfigurationBuilder().AddConfiguration(fixture.Config)
            .AddInMemoryCollection(new Dictionary<string, string?> {
                [TesoreriaCoberturaService.ClaveCobertura] = "true",
                [PassportOptions.EnvBaseUrl] = "https://api.paas.sandbox.co.passportfintech.com/"
            }).Build();
        Assert.Equal(PasarelaSqlFixture.Account, fixture.Config[PassportOptions.EnvOperationalAccountId]);
        var bank = new BancoTesoreriaNoConsultable();
        var latch = new TesoreriaEnforcementLatch();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(fixture.Config);
        services.AddSingleton(fixture.Control);
        services.AddSingleton<IPassportCustomerAccountClient>(bank);
        services.AddSingleton(latch);
        services.AddSingleton<BloqueoFinancieroInterceptor>();
        services.AddScoped<TesoreriaTransaccionControl>();
        services.AddScoped<TesoreriaConexionInterceptor>();
        services.AddScoped<TesoreriaGuardarInterceptor>();
        services.AddScoped<TesoreriaTransaccionInterceptor>();
        services.AddScoped<TesoreriaComandoInterceptor>();
        services.AddDbContext<XpayDbContext>((sp, options) => options.UseSqlServer(cs).AddInterceptors(
            sp.GetRequiredService<BloqueoFinancieroInterceptor>(), sp.GetRequiredService<TesoreriaConexionInterceptor>(),
            sp.GetRequiredService<TesoreriaGuardarInterceptor>(), sp.GetRequiredService<TesoreriaTransaccionInterceptor>(),
            sp.GetRequiredService<TesoreriaComandoInterceptor>()));
        // Core's QR/account/key checks use the existing offline provider fakes;
        // this separate Treasury balance client must never be invoked.
        services.AddScoped(sp => fixture.Core(sp.GetRequiredService<XpayDbContext>()));
        services.AddScoped(sp => fixture.Integracion(sp.GetRequiredService<XpayDbContext>()));
        services.AddScoped(sp => fixture.Aplicacion(sp.GetRequiredService<XpayDbContext>()));
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        await TarifaSinteticaAsync(fixture);
        long integration;
        await using (var scope = provider.CreateAsyncScope())
        {
            var api = scope.ServiceProvider.GetRequiredService<PasarelaIntegracionService>();
            var created = await api.CrearAsync(fixture.Usuario,
                new("Integración sintética con protección", "https://merchant.example", "/xpay/callback", fixture.Sede), default);
            Assert.Equal("ACTIVE", (await api.VerificarCallbackAsync(fixture.Usuario, created.IdIntegracion, default)).Estado);
            integration = await scope.ServiceProvider.GetRequiredService<XpayDbContext>().PasarelaIntegraciones
                .Where(x => x.IdPublico == created.IdIntegracion).Select(x => x.IdIntegracion).SingleAsync();
        }
        var operation = Guid.NewGuid(); var order = "pedido-qa-" + operation.ToString("N");
        CobroPasarelaResponse charge;
        await using (var scope = provider.CreateAsyncScope())
        {
            var api = scope.ServiceProvider.GetRequiredService<ComercioPasarelaCobrosService>();
            charge = await api.CrearAsync(await api.ResolverScopeAsync(fixture.Usuario),
                new(5000m, order, IdEstablecimiento: fixture.Sede), operation, integration);
        }
        Assert.Equal(5000m, charge.Monto);
        Assert.Equal(4762m, charge.Liquidacion!.Neto);
        Assert.Single(fixture.QrFake.Requests);
        var inbox = await fixture.InboxAsync(charge.IdPublico);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Apply()
        {
            await ready.Task;
            await using var scope = provider.CreateAsyncScope();
            Assert.True(await scope.ServiceProvider.GetRequiredService<ComercioPasarelaAplicacionService>().ProcesarInboxAsync(inbox.IdInbox));
        }
        var first = Apply(); var second = Apply(); ready.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30));
        await Apply();

        await using var verifyScope = provider.CreateAsyncScope();
        var db = verifyScope.ServiceProvider.GetRequiredService<XpayDbContext>();
        var paid = await db.PasarelaPagos.SingleAsync(x => x.IdComercio == fixture.Comercio);
        Assert.Equal("PAID", paid.Estado); Assert.Equal(5000m, paid.Monto); Assert.True(paid.FondosRecibidosCop);
        Assert.Equal(PasarelaSqlFixture.Account, paid.PassportAccountId);
        var quote = await db.PasarelaTarifasAplicadas.SingleAsync(x => x.IdPago == paid.IdPago);
        Assert.Equal(200m, quote.Comision); Assert.Equal(38m, quote.ValorIva);
        Assert.Equal(238m, quote.TotalDescuento); Assert.Equal(4762m, quote.Neto);
        var balance = await db.WalletSaldos.SingleAsync(x => x.IdWallet == fixture.Wallet);
        Assert.Equal(4762m, balance.SaldoDisponible); Assert.Equal(0m, balance.SaldoRetenido);
        var movement = Assert.Single(await db.WalletMovimientos.Where(x => x.IdWallet == fixture.Wallet).ToListAsync());
        Assert.Equal(4762m, movement.Valor); Assert.Equal(0m, movement.SaldoAntes); Assert.Equal(4762m, movement.SaldoDespues);
        Assert.Equal(paid.IdTransaccionLedger, movement.IdTransaccionLedger);
        var ledger = await db.LedgerTransacciones.SingleAsync(x => x.IdTransaccionLedger == paid.IdTransaccionLedger);
        Assert.Equal("PASARELA_QR_COBRO", ledger.TipoTransaccion); Assert.Equal(5000m, ledger.ValorTotal);
        var entries = await (from entry in db.LedgerMovimientos
            join account in db.LedgerCuentas on entry.IdCuenta equals account.IdCuenta
            where entry.IdTransaccionLedger == ledger.IdTransaccionLedger
            select new { account.Codigo, entry.Naturaleza, entry.Valor }).ToListAsync();
        Assert.Equal(4, entries.Count);
        Assert.Equal(5000m, entries.Where(x => x.Naturaleza == "D").Sum(x => x.Valor));
        Assert.Equal(5000m, entries.Where(x => x.Naturaleza == "C").Sum(x => x.Valor));
        Assert.Contains(entries, x => x.Codigo == "110103" && x.Naturaleza == "D" && x.Valor == 5000m);
        Assert.Contains(entries, x => x.Codigo == "210202" && x.Naturaleza == "C" && x.Valor == 4762m);
        Assert.Contains(entries, x => x.Codigo == "410201" && x.Naturaleza == "C" && x.Valor == 200m);
        Assert.Contains(entries, x => x.Codigo == "240802" && x.Naturaleza == "C" && x.Valor == 38m);
        var receipt = await db.PasarelaCobros.SingleAsync(x => x.IdPublico == charge.IdPublico);
        Assert.Equal("PAID", receipt.Estado); Assert.Equal(paid.IdPago, receipt.IdPago);
        var claim = await db.PassportInboundAsignaciones.SingleAsync(x => x.PassportPaymentId == inbox.PassportPaymentId);
        Assert.Equal("PASARELA_COBRO", claim.Producto); Assert.Equal(receipt.IdCobro, claim.IdRecurso);
        var notification = Assert.Single(await db.PasarelaNotificaciones.Where(x => x.IdCobro == receipt.IdCobro).ToListAsync());
        Assert.Equal("PENDING", notification.Estado); Assert.Equal("payment.paid", notification.TipoEvento); Assert.Equal(0, notification.Intentos);
        using var body = JsonDocument.Parse(notification.CuerpoJson);
        var data = body.RootElement.GetProperty("data");
        Assert.Equal("PAID", data.GetProperty("estado").GetString());
        Assert.Equal(5000m, data.GetProperty("monto").GetDecimal()); Assert.Equal(order, data.GetProperty("referenciaPedido").GetString());
        Assert.Equal(charge.IdPublico, data.GetProperty("idCobro").GetGuid());
        Assert.True(latch.Active); Assert.Equal(0, bank.Reads);
    }

    private static async Task TarifaSinteticaAsync(PasarelaSqlFixture fixture)
    {
        await using var db = fixture.Abrir(); await using var tx = await db.Database.BeginTransactionAsync();
        var prior = await db.ComercioTarifaVersiones.SingleAsync(x => x.IdComercioAliado == fixture.Aliado && x.VigenteHastaUtc == null);
        var now = DateTime.UtcNow; if (now <= prior.VigenteDesdeUtc) now = prior.VigenteDesdeUtc.AddTicks(1);
        prior.VigenteHastaUtc = now; await db.SaveChangesAsync();
        db.ComercioTarifaVersiones.Add(new() { IdUnidadNegocio = fixture.Unidad, IdComercioAliado = fixture.Aliado,
            VigenteDesdeUtc = now, TipoTarifa = "MIXTO", ValorFijo = 100m, Porcentaje = 2m, ModoIva = "ADICIONAL",
            PorcentajeIva = 19m, CreadoPorUsuario = fixture.Usuario, CreadoUtc = now });
        await db.SaveChangesAsync(); await tx.CommitAsync();
    }

    private sealed class BancoTesoreriaNoConsultable : IPassportCustomerAccountClient
    {
        private int reads;
        internal int Reads => reads;
        public Task<PassportAccountResponse> RetrieveAccountAsync(string accountId, CancellationToken ct = default)
        { Interlocked.Increment(ref reads); throw new InvalidOperationException("No se consulta el saldo bancario al abonar un pago externo autenticado."); }
        public Task<PassportCustomerResponse> LinkMerchantAsync(PassportLinkMerchantRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PassportCustomerResponse> RetrieveCustomerAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PassportAccountResponse> LinkAccountAsync(PassportLinkAccountRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
