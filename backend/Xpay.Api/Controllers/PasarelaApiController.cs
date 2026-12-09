using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xpay.Api.DTOs;
using Xpay.Api.Common;
using Xpay.Api.Exceptions;
using Xpay.Api.Integrations.Pasarela;
using Xpay.Api.Services;

namespace Xpay.Api.Controllers;

// The merchant server uses a scoped integration key. A browser/JWT cannot authenticate this API.
[ApiController]
[RequestSizeLimit(16 * 1024)]
[Route("api/pasarela/v1")]
public sealed class PasarelaApiController(PasarelaIntegracionService integrations,
    ComercioPasarelaCobrosService cobros) : ControllerBase
{
    [HttpPost("cobros")]
    [AllowAnonymous]
    [OperacionFinanciera]
    public Task<IActionResult> Crear(CrearCobroPasarelaRequest request, CancellationToken ct) => Run(async (integration, scope) =>
    {
        if (!Request.Headers.TryGetValue("Idempotency-Key", out var keys) || keys.Count != 1
            || !Guid.TryParseExact(keys[0], "D", out var key) || key == Guid.Empty)
            return BadRequest(new { success = false, message = "Se requiere una clave de idempotencia UUID válida." });
        if (request.IdEstablecimiento.HasValue && request.IdEstablecimiento != integration.IdEstablecimiento)
            return StatusCode(403, new { success = false, message = "La sede no pertenece a esta integración." });
        if (!PasarelaCallbackPolicy.ValidReturnUrl(integration.TiendaOrigen, request.RetornoUrl))
            return BadRequest(new { success = false, message = "La URL de retorno no pertenece a la tienda registrada." });
        var data = await cobros.CrearAsync(scope, request with { IdEstablecimiento = integration.IdEstablecimiento }, key, integration.IdIntegracion, ct);
        return Ok(Wrap(integration, data));
    }, ct);

    [HttpGet("cobros/intentos/{key:guid}")]
    [AllowAnonymous]
    public Task<IActionResult> Intento(Guid key, CancellationToken ct) => Run(async (integration, scope) =>
    {
        var data = await cobros.ObtenerIntentoAsync(scope, key, integration.IdIntegracion, ct);
        return data is null ? NotFound(new { success = false, message = "El intento no existe." }) : Ok(Wrap(integration, data));
    }, ct);

    [HttpGet("cobros/{id:guid}")]
    [AllowAnonymous]
    public Task<IActionResult> Obtener(Guid id, CancellationToken ct) => Run(async (integration, scope) =>
    {
        var data = await cobros.ObtenerAsync(scope, id, integration.IdIntegracion, ct);
        return data is null ? NotFound(new { success = false, message = "El cobro no existe." }) : Ok(Wrap(integration, data));
    }, ct);

    private static object Wrap(Models.PasarelaIntegracion i, object cobro) => new
    { success = true, data = new { idIntegracion = i.IdPublico, idComercio = i.IdComercio, tiendaOrigen = i.TiendaOrigen, cobro } };

    private async Task<IActionResult> Run(Func<Models.PasarelaIntegracion, ComercioScope, Task<IActionResult>> action, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Request.Headers.TryGetValue("X-XPAY-Api-Key", out var values) || values.Count != 1)
            return Unauthorized(new { success = false, message = "Se requiere una credencial de integración del servidor." });
        try
        {
            var (integration, scope) = await integrations.AutenticarAsync(values[0], ct);
            return await action(integration, scope);
        }
        catch (PasarelaNoHabilitadaException ex) { return StatusCode(503, new { success = false, message = ex.Message }); }
        catch (ComercioTarifaNoConfiguradaException ex) { return StatusCode(503, new { success = false, codigo = "TARIFA_NO_CONFIGURADA", message = ex.Message }); }
        catch (UnauthorizedAccessException) { return Unauthorized(new { success = false, message = "La integración no está habilitada." }); }
        catch (KeyNotFoundException) { return NotFound(new { success = false, message = "El cobro no existe." }); }
        catch (PasarelaPedidoExistenteException ex) { return Conflict(new { success = false, codigo = "PEDIDO_YA_EXISTE", message = ex.Message }); }
        catch (IdempotencyConflictException) { return Conflict(new { success = false, message = "La clave del intento ya se usó con otros datos." }); }
        catch (ArgumentException) { return BadRequest(new { success = false, message = "Revisa el monto, la referencia y los datos del cobro." }); }
        catch (InvalidOperationException) { return Conflict(new { success = false, message = "Revisa la solicitud o recupera el intento antes de volver a enviarlo." }); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return StatusCode(503, new { success = false, message = "No pudimos confirmar el resultado. Conserva la clave del intento y consulta su estado." }); }
    }
}
