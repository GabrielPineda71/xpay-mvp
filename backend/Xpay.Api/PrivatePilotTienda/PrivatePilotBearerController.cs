using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Xpay.Api.Common;

namespace Xpay.Api.PrivatePilotTienda;

// Human operator access uses the existing bearer session. No cross-site cookie,
// login relay, public payment authority or browser-held integration credential.
[ApiController,PrivatePilotAvailable,ApiExplorerSettings(IgnoreApi=true)]
[Authorize(AuthenticationSchemes=JwtBearerDefaults.AuthenticationScheme,Roles="COMERCIO")]
[ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
[Route("api/comercio/tienda-demo")]
[EnableRateLimiting("PasarelaCheckoutPolicy")]
public sealed class PrivatePilotBearerController(PrivatePilotStore service,PrivatePilotPolicy policy,
    IPrivatePilotAccess access):ControllerBase
{
    [HttpGet("configuracion")]
    public Task<IActionResult> Configuracion(CancellationToken ct)=>Run(async actor=>
    {
        var config=policy.Require();var count=await service.CantidadPedidosAsync(actor,ct);
        return new {disponible=true,producto=PrivatePilotPolicy.Product,monto=config.Amount,moneda="COP",
            comercio=actor.MerchantName,idEstablecimiento=actor.IdEstablecimiento,nombreEstablecimiento=actor.NombreEstablecimiento,
            puedeCrear=PrivatePilotPolicy.CanCreate(config)&&count<config.MaxOrders,maxPedidos=config.MaxOrders,pedidosCreados=count};
    },ct);

    [HttpPost("pedidos"),RequestSizeLimit(1024),OperacionFinanciera,EnableRateLimiting("PrivatePilotCreatePolicy")]
    public Task<IActionResult> Crear(CreatePrivatePilotOrder request,CancellationToken ct)=>
        Run(async actor=>View(await service.CrearAsync(request.Intento,actor,ct),actor),ct);
    [HttpGet("intentos/{intento:guid}")]
    public Task<IActionResult> Intento(Guid intento,CancellationToken ct)=>Run(async actor=>
        View(await service.IntentoAsync(intento,actor,ct),actor),ct);
    [HttpGet("pedidos/{id:guid}")]
    public Task<IActionResult> Pedido(Guid id,CancellationToken ct)=>Run(async actor=>
        View(await service.ObtenerAsync(id,actor,ct),actor),ct);
    [HttpGet("pedido-actual")]
    public Task<IActionResult> Actual(CancellationToken ct)=>Run(async actor=>
        View(await service.ActualAsync(actor,ct),actor),ct);

    internal static object? View(PrivatePilotOrderView? p,PrivatePilotActor actor)
    {
        if(p is null)return null;
        var expired=p.Estado=="PENDING"&&p.VenceUtc<=DateTime.UtcNow;
        var state=expired?"EXPIRED":p.Estado;
        return new {p.Id,p.Producto,p.Monto,p.Moneda,p.Referencia,p.Comercio,estado=state,
            qrData=state=="PENDING"?p.QrData:null,p.VenceUtc,p.Completado,
            idEstablecimiento=actor.IdEstablecimiento,nombreEstablecimiento=actor.NombreEstablecimiento};
    }
    private async Task<IActionResult> Run(Func<PrivatePilotActor,Task<object?>> operation,CancellationToken ct)
    {
        Response.Headers.CacheControl="no-store";
        try
        {
            if(!policy.Require().InlineDemo)return NotFound();
            var actor=await access.RequireAsync(User,false,ct);
            var data=await operation(actor);
            return data is null?NotFound(new {success=false,codigo="PEDIDO_NO_ENCONTRADO",message="No se encontró el pedido."})
                :Ok(new {success=true,data});
        }
        catch(PrivatePilotUnavailableException){return NotFound();}
        catch(UnauthorizedAccessException){return Forbid();}
        catch(ArgumentException){return BadRequest(new {success=false,message="Solicitud inválida."});}
        catch(InvalidOperationException){return Conflict(new {success=false,message="Conserva el mismo pedido y consulta su estado. La demostración tiene un límite de pedidos."});}
        catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
        catch{return StatusCode(503,new {success=false,message="No pudimos confirmar el resultado. Consulta el mismo pedido; no repitas el pago."});}
    }
}
