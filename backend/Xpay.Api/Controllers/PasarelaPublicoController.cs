using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Xpay.Api.Services;

namespace Xpay.Api.Controllers;

[ApiController]
[EnableRateLimiting("PasarelaCheckoutPolicy")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/pasarela/publico")]
public sealed class PasarelaPublicoController(ComercioPasarelaCobrosService service) : ControllerBase
{
    [HttpGet("{token}")]
    [AllowAnonymous]
    public async Task<IActionResult> Obtener(string token,CancellationToken ct)
    {
        Response.Headers.CacheControl="no-store";
        Response.Headers["Referrer-Policy"]="no-referrer";
        try
        {
            var result=await service.PublicoAsync(token,ct);
            return result is null ? NotFound(new{success=false,codigo="COBRO_NO_ENCONTRADO",message="No se encontró el cobro."})
                : Ok(new{success=true,data=result});
        }
        catch(PasarelaNoDisponibleException ex){return StatusCode(503,new{success=false,codigo="PASARELA_NO_DISPONIBLE",message=ex.Message});}
    }
}
