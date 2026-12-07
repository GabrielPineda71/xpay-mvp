using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Xpay.Api.DTOs;
using Xpay.Api.Services;

namespace Xpay.Api.Controllers;

[ApiController]
[Route("api/accesos-negocio/invitacion")]
[EnableRateLimiting("IdentidadPublicaPolicy")]
[ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
[RequestSizeLimit(16_384)]
public sealed class AccesosNegocioController(AccesoNegocioInvitacionService servicio):ControllerBase
{
    private void Headers()
    {
        Response.Headers.CacheControl="no-store";
        Response.Headers.Pragma="no-cache";
        Response.Headers["Referrer-Policy"]="no-referrer";
    }
    [HttpPost("consultar")]
    [AllowAnonymous]
    public async Task<IActionResult> Consultar([FromBody]ConsultarInvitacionNegocioRequest? request,CancellationToken ct)
    {
        Headers();
        try{return Ok(new{success=true,data=await servicio.ConsultarInvitacionAsync(request?.Token,ct)});}
        catch(AccesoNegocioNoDisponibleException){return StatusCode(503,new{success=false,message="La activación del acceso no está disponible."});}
        catch{return StatusCode(503,new{success=false,message="No pudimos comprobar el enlace. Intenta nuevamente."});}
    }
    [HttpPost("aceptar")]
    [AllowAnonymous]
    public async Task<IActionResult> Aceptar([FromBody]AceptarInvitacionNegocioRequest? request,CancellationToken ct)
    {
        Headers();if(request is null)return BadRequest(new{success=false,message="Solicitud inválida."});
        try{return Ok(new{success=true,data=await servicio.AceptarInvitacionAsync(request,HttpContext.Connection.RemoteIpAddress?.ToString(),ct)});}
        catch(AccesoNegocioNoDisponibleException){return StatusCode(503,new{success=false,message="La activación del acceso no está disponible."});}
        catch(InvalidOperationException ex){return Conflict(new{success=false,message=ex.Message});}
        catch{return StatusCode(503,new{success=false,message="No pudimos confirmar el resultado. Consulta el enlace o intenta ingresar antes de repetir."});}
    }
}
