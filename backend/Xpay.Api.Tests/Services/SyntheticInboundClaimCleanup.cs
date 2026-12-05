using Microsoft.EntityFrameworkCore;
using Xpay.Api.Data;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Cleanup only for exact payment/resource IDs registered by the SAME synthetic
// fixture. This never runs against a remote or non-disposable database.
internal static class SyntheticInboundClaimCleanup
{
    internal static void ExigirLocal(XpayDbContext db)
    {
        Assert.True(BrebContinuidadFixture.Conexion(out var allowed),"La limpieza requiere SQL sintético loopback.");
        Assert.True(string.Equals(db.Database.GetConnectionString(),allowed,StringComparison.Ordinal),
            "La limpieza debe usar la misma conexión sintética autorizada.");
    }
    internal static async Task EliminarAsync(XpayDbContext db,IEnumerable<string> paymentIds,
        IEnumerable<long>? wallets=null,IEnumerable<long>? lotes=null)
    {
        var payments=paymentIds.Distinct(StringComparer.Ordinal).ToArray();if(payments.Length==0)return;
        ExigirLocal(db);
        var ownedWallets=(wallets??[]).ToHashSet();var ownedLotes=(lotes??[]).ToHashSet();
        var rows=await db.PassportInboundAsignaciones.AsNoTracking().Where(x=>payments.Contains(x.PassportPaymentId)).ToListAsync();
        Assert.All(rows,row=>Assert.True(row.Producto==PassportInboundOwnershipService.Recarga&&ownedWallets.Contains(row.IdRecurso)
            ||row.Producto==PassportInboundOwnershipService.Libranza&&ownedLotes.Contains(row.IdRecurso),
            "El fixture no puede eliminar un propietario de pago ajeno."));
        var ids=rows.Select(x=>x.PassportPaymentId).ToArray();
        if(ids.Length>0)await db.PassportInboundAsignaciones.Where(x=>ids.Contains(x.PassportPaymentId)).ExecuteDeleteAsync();
        Assert.False(await db.PassportInboundAsignaciones.AnyAsync(x=>ids.Contains(x.PassportPaymentId)),
            "Los propietarios sintéticos del fixture deben quedar eliminados.");
    }
}
