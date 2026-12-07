using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xpay.Api.DTOs;
using Xpay.Api.Services;

namespace Xpay.Api.Controllers;

[ApiController]
[Authorize(Roles="ADMIN_XPAY,SUPERUSUARIO")]
[Route("api/admin/accesos-negocio")]
[ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
public sealed class AdminAccesosNegocioController(AccesoNegocioInvitacionService servicio):ControllerBase
{
    private bool Actor(out long actor)
    {
        var claims=User.FindAll("idUsuario").ToArray();actor=0;
        return claims.Length==1&&long.TryParse(claims[0].Value,NumberStyles.None,CultureInfo.InvariantCulture,out actor)
            &&actor>0&&actor.ToString(CultureInfo.InvariantCulture)==claims[0].Value;
    }
    private async Task<IActionResult> Run<T>(Func<long,Task<T>> action)
    {
        if(!Actor(out var id))return Unauthorized(new{success=false,message="Token inválido."});
        try{return Ok(new{success=true,data=await action(id)});}
        catch(UnauthorizedAccessException){return StatusCode(403,new{success=false,message="No tienes permiso para administrar este acceso."});}
        catch(KeyNotFoundException){return NotFound(new{success=false,message="No se encontró este acceso en el negocio."});}
        catch(AccesoNegocioNoDisponibleException){return StatusCode(503,new{success=false,message="La invitación de acceso no está disponible."});}
        catch(InvalidOperationException ex){return Conflict(new{success=false,message=ex.Message});}
        catch{return StatusCode(503,new{success=false,message="No pudimos confirmar el resultado. Consulta el estado antes de repetir."});}
    }
    [HttpGet("comercios/{ally:long}/solicitudes/{sol:long}")]
    public Task<IActionResult> Comercio(long ally,long sol,CancellationToken ct)=>Run(id=>servicio.ConsultarComercioAsync(ally,sol,id,ct));
    [HttpPost("comercios/{ally:long}/solicitudes/{sol:long}/invitar")]
    public Task<IActionResult> InvitarComercio(long ally,long sol,[FromBody]InvitarAdministradorComercioRequest body,CancellationToken ct)
        =>Run(id=>servicio.InvitarComercioAsync(ally,sol,id,body,ct));
    [HttpPost("comercios/{ally:long}/solicitudes/{sol:long}/reenviar")]
    public Task<IActionResult> ReenviarComercio(long ally,long sol,[FromBody]RevisionAccesoNegocioRequest body,CancellationToken ct)
        =>Run(id=>servicio.AccionComercioAsync(ally,sol,id,"reenviar",body,ct));
    [HttpPost("comercios/{ally:long}/solicitudes/{sol:long}/desactivar")]
    public Task<IActionResult> DesactivarComercio(long ally,long sol,[FromBody]RevisionAccesoNegocioRequest body,CancellationToken ct)
        =>Run(id=>servicio.AccionComercioAsync(ally,sol,id,"desactivar",body,ct));
    [HttpPost("comercios/{ally:long}/solicitudes/{sol:long}/reactivar")]
    public Task<IActionResult> ReactivarComercio(long ally,long sol,[FromBody]RevisionAccesoNegocioRequest body,CancellationToken ct)
        =>Run(id=>servicio.AccionComercioAsync(ally,sol,id,"reactivar",body,ct));
    [HttpGet("empresas/{convenio:long}")]
    public Task<IActionResult> Empresa(long convenio,CancellationToken ct)=>Run(id=>servicio.ConsultarEmpresaAsync(convenio,id,ct));
    [HttpGet("empresas/{convenio:long}/{access:long}")]
    public Task<IActionResult> CuentaEmpresa(long convenio,long access,CancellationToken ct)=>Run(id=>servicio.ConsultarAccesoEmpresaAsync(convenio,access,id,ct));
    [HttpPost("empresas/{convenio:long}/invitar")]
    public Task<IActionResult> InvitarEmpresa(long convenio,[FromBody]InvitarAdministradorEmpresaRequest body,CancellationToken ct)
        =>Run(id=>servicio.InvitarEmpresaAsync(convenio,id,body,ct));
    [HttpPost("empresas/{convenio:long}/{access:long}/reenviar")]
    public Task<IActionResult> ReenviarEmpresa(long convenio,long access,[FromBody]RevisionAccesoNegocioRequest body,CancellationToken ct)
        =>Run(id=>servicio.AccionEmpresaAsync(convenio,access,id,"reenviar",body,ct));
    [HttpPost("empresas/{convenio:long}/{access:long}/desactivar")]
    public Task<IActionResult> DesactivarEmpresa(long convenio,long access,[FromBody]RevisionAccesoNegocioRequest body,CancellationToken ct)
        =>Run(id=>servicio.AccionEmpresaAsync(convenio,access,id,"desactivar",body,ct));
    [HttpPost("empresas/{convenio:long}/{access:long}/reactivar")]
    public Task<IActionResult> ReactivarEmpresa(long convenio,long access,[FromBody]RevisionAccesoNegocioRequest body,CancellationToken ct)
        =>Run(id=>servicio.AccionEmpresaAsync(convenio,access,id,"reactivar",body,ct));
}
