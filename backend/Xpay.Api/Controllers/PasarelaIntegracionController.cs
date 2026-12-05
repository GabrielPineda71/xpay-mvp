using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xpay.Api.Services;

namespace Xpay.Api.Controllers;

[ApiController]
[Authorize(Roles = "COMERCIO")]
[RequestSizeLimit(4 * 1024)]
[Route("api/comercio/pasarela/integraciones")]
public sealed class PasarelaIntegracionController(PasarelaIntegracionService service) : ControllerBase
{
    [HttpGet]
    public Task<IActionResult> Listar(CancellationToken ct) => Run(async uid => Ok(new { success = true, data = await service.ListarAsync(uid, ct) }));

    [HttpPost]
    public Task<IActionResult> Crear(CrearPasarelaIntegracionRequest request, CancellationToken ct) => Run(async uid =>
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.Pragma = "no-cache";
        return Ok(new { success = true, data = await service.CrearAsync(uid, request, ct) });
    });

    [HttpPost("{id:guid}/verificar-callback")]
    public Task<IActionResult> Verificar(Guid id, CancellationToken ct) => Run(async uid =>
        Ok(new { success = true, data = await service.VerificarCallbackAsync(uid, id, ct) }));

    [HttpDelete("{id:guid}")]
    public Task<IActionResult> Revocar(Guid id, CancellationToken ct) => Run(async uid =>
    {
        await service.RevocarAsync(uid, id, ct);
        return NoContent();
    });

    private async Task<IActionResult> Run(Func<long, Task<IActionResult>> action)
    {
        var ids = User.FindAll("idUsuario").ToArray();
        if (ids.Length != 1 || !long.TryParse(ids[0].Value, out var uid) || uid <= 0)
            return Unauthorized(new { success = false, message = "Token inválido." });
        try { return await action(uid); }
        catch (PasarelaNoHabilitadaException ex) { return StatusCode(503, new { success = false, message = ex.Message }); }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (KeyNotFoundException) { return NotFound(new { success = false, message = "La integración no existe." }); }
        catch (InvalidOperationException ex) { return Conflict(new { success = false, message = ex.Message }); }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested) { throw; }
        catch { return StatusCode(503, new { success = false, message = "No pudimos completar la configuración. Actualiza antes de intentarlo de nuevo." }); }
    }
}
