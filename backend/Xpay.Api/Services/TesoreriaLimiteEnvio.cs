using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

internal static class TesoreriaLimiteEnvio
{
    // Caller holds the operational-account lock. A delayed first dispatch may
    // cross midnight or encounter new limits; exclude its own already reserved
    // intent instead of counting the payment twice.
    internal static async Task ExigirAsync(XpayDbContext db, ControlOperacionesFinancieras control,
        TesoreriaIntentoPago row, DateTime now, CancellationToken ct)
    {
        var start = ControlOperacionesFinancieras.InicioDiaColombiaUtc(now); var end = start.AddDays(1);
        var daily = await db.TesoreriaIntentosPago.Where(x => x.IdCuentaOperativa == row.IdCuentaOperativa
                && x.IdUsuarioActor == row.IdUsuarioActor && x.IdIntento != row.IdIntento
                && x.FechaCreacion >= start && x.FechaCreacion < end
                && x.Estado != "RECHAZADO" && x.Estado != "ERROR")
            .SumAsync(x => (decimal?)x.NetoProveedor, ct) ?? 0m;
        control.ExigirPagoTesoreria(row.NetoProveedor, daily, now);
    }
}
