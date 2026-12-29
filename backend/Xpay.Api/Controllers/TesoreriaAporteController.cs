using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Services;

namespace Xpay.Api.Controllers;

[ApiController]
[Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
[Route("api/admin/tesoreria/aportes")]
public sealed class TesoreriaAporteController(XpayDbContext db, IConfiguration config,
    TesoreriaAporteService servicio) : ControllerBase
{
    [HttpGet("casos")]
    public Task<IActionResult> Listar([FromQuery] int pagina = 1, [FromQuery] int tamanio = 20, CancellationToken ct = default) =>
        Ejecutar(async actor => await servicio.CasosAsync(actor, pagina, tamanio, ct));
    [HttpGet("casos/{id:long}")]
    public Task<IActionResult> Caso(long id, CancellationToken ct) => Ejecutar(async actor => await servicio.CasoAsync(actor, id, ct));
    [HttpGet("operaciones/{id:guid}")]
    public Task<IActionResult> Operacion(Guid id, CancellationToken ct) => Ejecutar(async actor =>
        await servicio.OperacionAsync(actor, id, ct) ?? throw new KeyNotFoundException());

    [HttpPost("registrar"), OperacionFinanciera, RequestSizeLimit(16384)]
    public Task<IActionResult> Registrar(RegistrarTesoreriaAporteRequest request, CancellationToken ct) => Ejecutar(async actor => {
        TesoreriaAporteService.ValidarSolicitud(request);
        var previous = await servicio.OperacionAsync(actor, request.IdOperacion, ct);
        PruebaPinTransaccional? proof = null;
        if (previous is null)
        {
            var result = await PruebaPinTransaccional.AutenticarAsync(db, actor, request.Pin, ct);
            proof = result.Prueba ?? throw new PruebaPinTransaccionalException(result.Verificacion.Resultado);
        }
        request.Pin = null;
        var respuesta = await servicio.RegistrarAsync(actor, request, proof, ct);
        Response.Headers["Idempotency-Replayed"] = respuesta.YaAplicado ? "true" : "false";
        return respuesta;
    });

    private async Task<IActionResult> Ejecutar(Func<long, Task<object>> action)
    {
        Response.Headers.CacheControl = "no-store";
        try
        {
            if (User.IsInRole("CONSULTA_CONTABLE_XPAY") || !long.TryParse(User.FindFirst("idUsuario")?.Value, out var actor) || actor <= 0)
                throw new UnauthorizedAccessException();
            if (config[TesoreriaController.ClavePreparacion] != "true") return NotFound(new { success = false, codigo = "TESORERIA_NO_DISPONIBLE", message = "Tesorería no está habilitada." });
            return Ok(new { success = true, data = await action(actor) });
        }
        catch (UnauthorizedAccessException) { return StatusCode(403, new { success = false, codigo = "SIN_PERMISO", message = "Se requiere un administrador activo de XPAY." }); }
        catch (KeyNotFoundException) { return NotFound(new { success = false, codigo = "NO_ENCONTRADO", message = "El registro no existe para este administrador y cuenta." }); }
        catch (PruebaPinTransaccionalException ex) { return BadRequest(new { success = false, codigo = "PIN_" + ex.Resultado.ToString().ToUpperInvariant(), message = "Verifica tu PIN transaccional antes de confirmar." }); }
        catch (IdempotencyConflictException) { return Conflict(new { success = false, codigo = "OPERACION_NO_COINCIDE", message = "Conserva la operación original y consulta su recibo." }); }
        catch (ArgumentException ex) { return BadRequest(new { success = false, codigo = "DATO_NO_VALIDO", message = ex.Message }); }
        catch (InvalidOperationException ex) { return Conflict(new { success = false, codigo = "APORTE_REQUIERE_REVISION", message = ex.Message }); }
        catch (PassportException) { return StatusCode(502, new { success = false, codigo = "BANCO_NO_DISPONIBLE", message = "No pudimos verificar el ingreso con Passport. Consulta este mismo registro antes de continuar." }); }
        catch { return StatusCode(503, new { success = false, codigo = "RESULTADO_PENDIENTE", message = "No pudimos confirmar el registro. Conserva su identificador y consulta el resultado." }); }
    }
}
