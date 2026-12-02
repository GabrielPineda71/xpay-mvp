using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xpay.Api.Common;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Services;

namespace Xpay.Api.Controllers;

[ApiController]
[Authorize(Roles = "COMERCIO")]
[Route("api/comercio/wallet-recargas")]
public class WalletRecargaComercioController(WalletRecargaComercioService svc) : ControllerBase
{
    private bool TryGetUsuarioId(out long id) =>
        long.TryParse(User.FindFirst("idUsuario")?.Value, out id) && id > 0;

    [HttpGet("buscar-usuario")]
    public async Task<IActionResult> BuscarUsuario([FromQuery] string? query)
    {
        if (!TryGetUsuarioId(out var uid)) return Unauthorized(new { success = false, message = "Token inválido." });
        var data = await svc.BuscarUsuariosAsync(query, uid);
        return Ok(new { success = true, data });
    }

    [OperacionFinanciera]
    [HttpPost]
    public async Task<IActionResult> Recargar([FromBody] RecargarWalletComercioRequest req)
    {
        if (!TryGetUsuarioId(out var uid)) return Unauthorized(new { success = false, message = "Token inválido." });
        if (!Request.Headers.TryGetValue("Idempotency-Key", out var values) || values.Count != 1
            || !Guid.TryParse(values[0], out var key) || key == Guid.Empty)
            return BadRequest(new { success = false, message = "Idempotency-Key debe ser un identificador válido." });
        try
        {
            var result = await svc.RecargarWalletAsync(req, uid, key);
            if (result.Replayed) Response.Headers["Idempotent-Replayed"] = "true";
            return Ok(new { success = true, data = result.Data });
        }
        catch (RecargaEfectivoPinException ex) { return RespuestaPin(ex.Verificacion); }
        catch (IdempotencyConflictException ex) { return Conflict(new { success = false, message = ex.Message }); }
        catch (IdempotencyUnavailableException ex) { return StatusCode(503, new { success = false, message = ex.Message }); }
        catch (CajaNoAbiertaException ex) { return Conflict(new { success = false, message = ex.Message }); }
        catch (CajaVencidaException ex) { return Conflict(new { success = false, message = ex.Message, data = ex.CajaActual }); }
        catch (TransicionCajaInvalidaException ex) { return Conflict(new { success = false, message = ex.Message }); }
        catch (ScopeComercioAmbiguoException ex) { return Conflict(new { success = false, message = ex.Message }); }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (KeyNotFoundException ex) { return NotFound(new { success = false, message = ex.Message }); }
        catch (ArgumentException ex) { return BadRequest(new { success = false, message = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { success = false, message = ex.Message }); }
    }

    [HttpGet("intentos/{key:guid}")]
    public async Task<IActionResult> ObtenerIntento(Guid key)
    {
        if (!TryGetUsuarioId(out var uid)) return Unauthorized(new { success = false, message = "Token inválido." });
        try
        {
            var data = await svc.ObtenerIntentoPropioAsync(uid, key);
            return data is null ? NotFound(new { success = false, message = "Comprobante no encontrado." }) : Ok(new { success = true, data });
        }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (IdempotencyUnavailableException ex) { return StatusCode(503, new { success = false, message = ex.Message }); }
    }

    private IActionResult RespuestaPin(VerificacionPin v)
    {
        var (status, codigo, message) = v.Resultado switch
        {
            ResultadoPin.NoConfigurado => (428, "PIN_NO_CONFIGURADO", RequierePinTransaccionalAttribute.MensajeNoConfigurado),
            ResultadoPin.ActualizacionRequerida => (428, "PIN_ACTUALIZACION_REQUERIDA", RequierePinTransaccionalAttribute.MensajeActualizacion),
            ResultadoPin.Bloqueado => (423, "PIN_BLOQUEADO", RequierePinTransaccionalAttribute.MensajeBloqueado),
            ResultadoPin.CambiadoConcurrentemente => (400, "PIN_CAMBIADO", RequierePinTransaccionalAttribute.MensajeCambiado),
            ResultadoPin.FormatoInvalido => (400, "PIN_REQUERIDO", RequierePinTransaccionalAttribute.MensajeRequerido),
            _ => (400, "PIN_INCORRECTO", $"PIN incorrecto. Te quedan {v.IntentosRestantes} intento(s)."),
        };
        return StatusCode(status, new { success = false, codigo, message, intentosRestantes = v.IntentosRestantes });
    }

    [HttpGet("mis-recargas")]
    public async Task<IActionResult> MisRecargas([FromQuery] DateTime? fechaDesde, [FromQuery] DateTime? fechaHasta)
    {
        if (!TryGetUsuarioId(out var uid)) return Unauthorized(new { success = false, message = "Token inválido." });
        try
        {
            var data = await svc.GetMisRecargasAsync(uid, fechaDesde, fechaHasta);
            return Ok(new { success = true, data });
        }
        catch (UnauthorizedAccessException) { return Forbid(); }
    }
}
