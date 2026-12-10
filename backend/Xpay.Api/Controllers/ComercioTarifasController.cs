using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xpay.Api.DTOs;
using Xpay.Api.Services;

namespace Xpay.Api.Controllers;

[ApiController]
[Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
[Route("api/comercios-aliados/admin/tarifas-cobro")]
public sealed class ComercioTarifasController(ComercioTarifaService service) : ControllerBase
{
    [HttpGet]
    public Task<IActionResult> Obtener([FromQuery] long? idComercioAliado, CancellationToken ct)
        => Run(actor => service.ObtenerAsync(actor, idComercioAliado, ct));
    [HttpPut]
    public Task<IActionResult> Guardar([FromQuery] long? idComercioAliado,
        GuardarComercioTarifaRequest request, CancellationToken ct)
        => Run(actor => service.GuardarAsync(actor, idComercioAliado, request, ct));
    [HttpPost("simular")]
    public Task<IActionResult> Simular([FromQuery] long? idComercioAliado,
        SimularComercioTarifaRequest request, CancellationToken ct)
        => Run(actor => service.SimularAsync(actor, idComercioAliado, request, ct));

    private async Task<IActionResult> Run<T>(Func<long, Task<T>> action)
    {
        Response.Headers.CacheControl = "no-store";
        if (!long.TryParse(User.FindFirst("idUsuario")?.Value, out var actor) || actor <= 0)
            return Unauthorized(new { success = false, codigo = "SESION_NO_VALIDA", message = "Vuelve a ingresar a XPAY." });
        try { return Ok(new { success = true, data = await action(actor) }); }
        catch (UnauthorizedAccessException) { return StatusCode(403, new { success = false, codigo = "SIN_PERMISO", message = "Se requiere un administrador activo de XPAY." }); }
        catch (KeyNotFoundException) { return NotFound(new { success = false, codigo = "COMERCIO_NO_EXISTE", message = "El comercio no existe." }); }
        catch (ComercioTarifaNoConfiguradaException ex) { return Conflict(new { success = false, codigo = "TARIFA_NO_CONFIGURADA", message = ex.Message }); }
        catch (ComercioTarifaConflictoException ex) { return Conflict(new { success = false, codigo = "TARIFA_MODIFICADA", message = ex.Message }); }
        catch (ArgumentException ex) { return BadRequest(new { success = false, codigo = "TARIFA_NO_VALIDA", message = ex.Message }); }
        catch { return StatusCode(503, new { success = false, codigo = "TARIFA_NO_DISPONIBLE", message = "No pudimos confirmar la configuración. Consulta su estado antes de volver a guardar." }); }
    }
}
