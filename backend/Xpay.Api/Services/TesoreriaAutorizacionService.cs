using Microsoft.EntityFrameworkCore;
using Xpay.Api.Data;

namespace Xpay.Api.Services;

// A JWT role is only the first filter. Financial preparation and every send
// recheck the administrator against current account/role records.
public sealed class TesoreriaAutorizacionService(XpayDbContext db)
{
    public async Task<int> ExigirAsync(long actor, CancellationToken ct = default)
    {
        if (actor <= 0) throw new UnauthorizedAccessException();
        var user = await (from u in db.Usuarios.AsNoTracking()
                          join p in db.Personas.AsNoTracking() on u.IdPersona equals p.IdPersona
                          where u.IdUsuario == actor
                          select new { u.Estado, u.FechaBloqueo, u.RequiereCambioClave,
                              u.EmailVerificado, u.VersionSeguridad, p.IdUnidadNegocio,
                              PersonaEstado = p.Estado }).SingleOrDefaultAsync(ct);
        if (user is null || user.Estado != "ACTIVO" || user.FechaBloqueo.HasValue
            || user.RequiereCambioClave || !user.EmailVerificado || user.PersonaEstado != "ACTIVA"
            || await RegistroPublicoService.EsCuentaLimitadaAsync(db, actor))
            throw new UnauthorizedAccessException();
        var roles = await (from ur in db.UsuarioRoles.AsNoTracking()
                           join r in db.Roles.AsNoTracking() on ur.IdRol equals r.IdRol
                           where ur.IdUsuario == actor && ur.Estado == "ACTIVO" && r.Estado == "ACTIVO"
                           select r.Codigo).ToListAsync(ct);
        if (roles.Any(x => string.Equals(x.Trim(), "CONSULTA_CONTABLE_XPAY", StringComparison.OrdinalIgnoreCase))
            || !roles.Any(x => x is "SUPERUSUARIO" or "ADMIN_XPAY"))
            throw new UnauthorizedAccessException();
        if (!await db.Database.SqlQueryRaw<long>(
            "SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE codigo={0} AND estado='ACTIVA' AND id_unidad_negocio={1}",
            "XPAY_COL", user.IdUnidadNegocio).AnyAsync(ct))
            throw new UnauthorizedAccessException();
        return user.VersionSeguridad;
    }
}
