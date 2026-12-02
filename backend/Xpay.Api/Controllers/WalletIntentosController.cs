using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xpay.Api.Data;
using Xpay.Api.Exceptions;
using Xpay.Api.Services;

namespace Xpay.Api.Controllers;

[ApiController]
[Authorize]
[Authorize(Policy = "KycAprobado")]
[Route("api/wallets/intentos")]
public sealed class WalletIntentosController(XpayDbContext db) : ControllerBase
{
    // Reading a committed receipt works without PIN or the financial switch.
    // The route selects a fixed operation type, never an arbitrary endpoint.
    [HttpGet("{tipo}/{key:guid}")]
    public async Task<IActionResult> Obtener(string tipo, Guid key)
    {
        if (!long.TryParse(User.FindFirst("idUsuario")?.Value, out var idUsuario) || idUsuario <= 0)
            return Unauthorized(new { success = false, message = "Token inválido." });
        try
        {
            var data = await WalletIntentoReciboReader.ObtenerAsync(db, idUsuario, tipo, key, HttpContext.RequestAborted);
            return data is null ? NotFound(new { success = false, message = "Comprobante no encontrado." })
                : Ok(new { success = true, data });
        }
        catch (IdempotencyUnavailableException ex)
        { return StatusCode(503, new { success = false, message = ex.Message }); }
    }
}
