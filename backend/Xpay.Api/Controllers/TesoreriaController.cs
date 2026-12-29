using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Services;

namespace Xpay.Api.Controllers;

// Configuration and preparation. Payment endpoints live in the separately
// guarded operation controller; the bank balance is never a Wallet opening.
[ApiController]
[Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
[Route("api/admin/tesoreria")]
public sealed class TesoreriaController(
    XpayDbContext db, IConfiguration config, CuentaOperativaService cuenta) : ControllerBase
{
    public const string ClavePreparacion = "XPAY_TESORERIA_PREPARACION_HABILITADA";

    [HttpGet("config")]
    public async Task<IActionResult> Configuracion(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!ActorPermitido(out var actor)) return SinPermiso();
        if (config[ClavePreparacion] != "true")
            return Ok(new { success = true, data = new { habilitada = false, asignacionHabilitada = false, pagosHabilitados = false } });
        try
        {
            await ExigirAdministradorActualAsync(actor, ct);
            var asignacion = TesoreriaCoberturaService.AsignacionDisponible(config);
            var pagos = config[TesoreriaCoberturaService.ClavePagos] == "true"
                && config[TesoreriaCoberturaService.ClaveCobertura] == "true";
            if (asignacion || pagos)
            {
                _ = await new TesoreriaAutorizacionService(db).ExigirAsync(actor, ct);
                var source = await new TesoreriaCuentaService(db, config).ExigirAsync(ct);
                var preparada = await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM dbo.tesoreria_control_cuenta WHERE id_control=1 AND version>=0").SingleAsync(ct) == 1;
                asignacion &= preparada; pagos &= preparada;
                _ = await db.TesoreriaPresupuestos.AsNoTracking().Where(x => x.IdCuentaOperativa == source.IdCuentaOperativa).Take(1).ToListAsync(ct);
            }
            return Ok(new { success = true, data = new { habilitada = true, asignacionHabilitada = asignacion, pagosHabilitados = pagos } });
        }
        catch (UnauthorizedAccessException) { return SinPermiso(); }
        catch { return NoDisponible(); }
    }

    [HttpGet("cuenta")]
    public Task<IActionResult> Cuenta(CancellationToken ct) => Ejecutar(async () =>
        (object)new
        {
            cuenta = await cuenta.ObtenerCuentaOperativaAsync(ct),
            disponibleParaGastos = (decimal?)null,
            estado = "CONCILIACION_PENDIENTE"
        }, ct);

    [HttpPost("calcular")]
    [RequestSizeLimit(131072)]
    public Task<IActionResult> Calcular(TesoreriaGastoCalculoRequest request, CancellationToken ct) =>
        Ejecutar(() => Task.FromResult<object>(TesoreriaGastoCalculadora.Calcular(request)), ct);

    private async Task<IActionResult> Ejecutar(Func<Task<object>> action, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!ActorPermitido(out var actor)) return SinPermiso();
        if (config[ClavePreparacion] != "true")
            return NotFound(new { success = false, codigo = "TESORERIA_NO_DISPONIBLE", message = "La preparación de gastos no está habilitada." });
        try
        {
            await ExigirAdministradorActualAsync(actor, ct);
            return Ok(new { success = true, data = await action() });
        }
        catch (UnauthorizedAccessException) { return SinPermiso(); }
        catch (ArgumentException ex)
        {
            return BadRequest(new { success = false, codigo = "GASTO_NO_VALIDO", message = ex.Message });
        }
        catch { return NoDisponible(); }
    }

    private bool ActorPermitido(out long actor)
    {
        actor = 0;
        return !User.IsInRole("CONSULTA_CONTABLE_XPAY")
            && (User.IsInRole("ADMIN_XPAY") || User.IsInRole("SUPERUSUARIO"))
            && long.TryParse(User.FindFirst("idUsuario")?.Value, out actor) && actor > 0;
    }

    private async Task ExigirAdministradorActualAsync(long actor, CancellationToken ct)
    {
        var user = await (from u in db.Usuarios.AsNoTracking()
                          join p in db.Personas.AsNoTracking() on u.IdPersona equals p.IdPersona
                          where u.IdUsuario == actor
                          select new { u.Estado, u.FechaBloqueo, u.RequiereCambioClave,
                              p.IdUnidadNegocio, PersonaEstado = p.Estado }).SingleOrDefaultAsync(ct);
        if (user is null || user.Estado != "ACTIVO" || user.FechaBloqueo.HasValue
            || user.RequiereCambioClave || user.PersonaEstado != "ACTIVA"
            || await RegistroPublicoService.EsCuentaLimitadaAsync(db, actor))
            throw new UnauthorizedAccessException();
        var roles = await (from ur in db.UsuarioRoles.AsNoTracking()
                           join r in db.Roles.AsNoTracking() on ur.IdRol equals r.IdRol
                           where ur.IdUsuario == actor && ur.Estado == "ACTIVO" && r.Estado == "ACTIVO"
                           select r.Codigo).ToListAsync(ct);
        if (roles.Any(r => string.Equals(r.Trim(), "CONSULTA_CONTABLE_XPAY", StringComparison.OrdinalIgnoreCase))
            || !roles.Any(r => r is "ADMIN_XPAY" or "SUPERUSUARIO"))
            throw new UnauthorizedAccessException();
        if (!await db.Database.SqlQueryRaw<long>(
            "SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE codigo={0} AND estado='ACTIVA' AND id_unidad_negocio={1}",
            "XPAY_COL", user.IdUnidadNegocio).AnyAsync(ct))
            throw new UnauthorizedAccessException();
    }

    private ObjectResult SinPermiso() => StatusCode(403,
        new { success = false, codigo = "SIN_PERMISO", message = "Se requiere un administrador activo de XPAY." });

    private ObjectResult NoDisponible() => StatusCode(503,
        new { success = false, codigo = "TESORERIA_NO_DISPONIBLE", message = "No pudimos consultar la preparación de gastos. Intenta nuevamente." });
}
