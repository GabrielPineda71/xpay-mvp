using Microsoft.EntityFrameworkCore;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class PasarelaCiudadQrSqlTests
{
    [Fact]
    public async Task QR_anterior_no_se_expone_ni_se_recrea_al_consultar_repetir_o_pagar_el_mismo_pedido()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs); await f.SembrarAsync();
        var key = Guid.NewGuid();
        // Keep the original request for the replay. Rebuilding it from SQL
        // would also rebuild decimal scale (5000m -> 5000.00m), so it would no
        // longer prove that exactly the same creation request was retried.
        var request = new CrearCobroPasarelaRequest(5000m, "pedido-ciudad-" + key.ToString("N"),
            Descripcion: "Compra sintética", IdEstablecimiento: f.Sede,
            CompradorNombre: "Comprador sintético", CompradorEmail: "comprador@example.invalid");
        CobroPasarelaResponse initial;
        await using (var create = f.Abrir()) initial = await f.Core(create).CrearAsync(f.Scope, request, key);
        PasarelaCobro before;
        await using (var seed = f.Abrir())
        {
            var stored = await seed.PasarelaCobros.SingleAsync(x => x.IdPublico == initial.IdPublico);
            stored.QrData = PasarelaCiudadQrTests.Anterior;
            await seed.SaveChangesAsync(); before = stored;
        }
        await using (var read = f.Abrir())
        {
            var core = f.Core(read);
            var byId = await core.ObtenerAsync(f.Scope, initial.IdPublico);
            var byIntent = await core.ObtenerIntentoAsync(f.Scope, key);
            var replay = await core.CrearAsync(f.Scope, request, key);
            await Assert.ThrowsAsync<IdempotencyConflictException>(() => core.CrearAsync(f.Scope, request with { Monto = 5001m }, key));
            await Assert.ThrowsAsync<IdempotencyConflictException>(() => core.CrearAsync(f.Scope, request with { Descripcion = "Otro concepto" }, key));
            foreach (var result in new[] { byId, byIntent, replay })
            {
                Assert.NotNull(result); Assert.Equal(initial.IdPublico, result.IdPublico);
                Assert.Equal("PENDING", result.Estado); Assert.Equal(5000m, result.Monto);
                Assert.Equal(initial.CheckoutUrl, result.CheckoutUrl);
                Assert.True(result.QrRequiereRenovacion); Assert.Null(result.QrData);
            }
            var checkout = await core.PublicoAsync(new Uri(initial.CheckoutUrl).Segments.Last());
            Assert.NotNull(checkout); Assert.True(checkout.QrRequiereRenovacion); Assert.Null(checkout.QrData);
            var stored = await read.PasarelaCobros.AsNoTracking().SingleAsync(x => x.IdPublico == initial.IdPublico);
            Assert.Equal(before.ReferenciaQr, stored.ReferenciaQr); Assert.Equal(before.PassportQrId, stored.PassportQrId);
            Assert.Equal(before.VenceUtc, stored.VenceUtc); Assert.Equal(key, stored.IdempotencyKey);
            Assert.Equal(PasarelaCiudadQrTests.Anterior, stored.QrData); Assert.Single(f.QrFake.Requests);
        }
        // A real, authenticated settlement remains reconcilable even though
        // the legacy image is hidden. Duplicate notifications never re-credit.
        var inbox = await f.InboxAsync(initial.IdPublico);
        await using (var apply = f.Abrir()) Assert.True(await f.Aplicacion(apply).ProcesarInboxAsync(inbox.IdInbox));
        await using (var repeat = f.Abrir()) Assert.True(await f.Aplicacion(repeat).ProcesarInboxAsync(inbox.IdInbox));
        await using var final = f.Abrir(); var paid = await f.Core(final).ObtenerAsync(f.Scope, initial.IdPublico);
        Assert.NotNull(paid); Assert.Equal("PAID", paid.Estado); Assert.False(paid.QrRequiereRenovacion); Assert.Null(paid.QrData);
        Assert.Single(f.QrFake.Requests);
        Assert.Equal(5000m, await final.WalletSaldos.Where(x => x.IdWallet == f.Wallet).Select(x => x.SaldoDisponible).SingleAsync());
        Assert.Equal(1, await final.PasarelaPagos.CountAsync(x => x.IdCobro == before.IdCobro));
    }

    [Fact]
    public async Task QR_fijo_nuevo_conserva_el_anterior_y_los_ingresos_tardios_se_aplican_solo_una_vez()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs); await f.SembrarAsync();
        Guid oldId, newId;
        await using (var create = f.Abrir())
        {
            oldId = (await f.Core(create).CrearQrFijoAsync(f.Scope, new("Mostrador sintético", f.Sede), Guid.NewGuid())).IdPublico;
            var old = await create.PasarelaQrsFijos.SingleAsync(x => x.IdPublico == oldId);
            old.QrData = PasarelaCiudadQrTests.Anterior; await create.SaveChangesAsync();
            newId = (await f.Core(create).CrearQrFijoAsync(f.Scope, new("Mostrador sintético", f.Sede), Guid.NewGuid())).IdPublico;
            var shown = await f.Core(create).ListarQrsFijosAsync(f.Scope);
            Assert.True(shown.Single(x => x.IdPublico == oldId).QrRequiereRenovacion);
            Assert.Null(shown.Single(x => x.IdPublico == oldId).QrData);
            Assert.False(shown.Single(x => x.IdPublico == newId).QrRequiereRenovacion);
            Assert.NotNull(shown.Single(x => x.IdPublico == newId).QrData);
        }
        var inboxIds = new List<long>();
        await using (var seed = f.Abrir())
        {
            var fixedRows = await seed.PasarelaQrsFijos.Where(x => x.IdPublico == oldId || x.IdPublico == newId).ToListAsync();
            Assert.Equal(2, fixedRows.Count); Assert.Equal(2, fixedRows.Select(x => x.ReferenciaQr).Distinct().Count());
            foreach (var row in fixedRows)
            {
                var now = DateTime.UtcNow;
                var inbox = new WalletRecargaBrebInbox { PassportPaymentId = Guid.NewGuid().ToString("D"),
                    PassportAccountId = PasarelaSqlFixture.Account, ReferenciaQr = row.ReferenciaQr,
                    Valor = 5000m, Moneda = "COP", Direccion = "INBOUND", EstadoPassport = "SETTLED",
                    Fuente = WalletRecargaBrebInboxService.Consulta, Estado = "PENDIENTE", FechaCreacion = now,
                    FechaActualizacion = now, FechaUltimaConsulta = now, FechaLiquidacionPassport = now };
                f.TrackPaymentId(inbox.PassportPaymentId); seed.WalletRecargasBrebInbox.Add(inbox);
                await seed.SaveChangesAsync(); inboxIds.Add(inbox.IdInbox);
            }
        }
        foreach (var inbox in inboxIds)
        {
            await using (var apply = f.Abrir()) Assert.True(await f.Aplicacion(apply).ProcesarInboxAsync(inbox));
            await using (var repeat = f.Abrir()) Assert.True(await f.Aplicacion(repeat).ProcesarInboxAsync(inbox));
        }
        await using var final = f.Abrir(); Assert.Equal(2, f.QrFake.Requests.Count);
        Assert.Equal(2, await final.PasarelaPagos.CountAsync(x => x.IdComercio == f.Comercio));
        Assert.Equal(10000m, await final.WalletSaldos.Where(x => x.IdWallet == f.Wallet).Select(x => x.SaldoDisponible).SingleAsync());
        Assert.Equal(PasarelaCiudadQrTests.Anterior, await final.PasarelaQrsFijos.Where(x => x.IdPublico == oldId).Select(x => x.QrData).SingleAsync());
    }
}
