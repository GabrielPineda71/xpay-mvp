using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.RateLimiting;
using Xpay.Api.Common;

namespace Xpay.Api.PrivatePilotTienda;

[AttributeUsage(AttributeTargets.Class)]
public sealed class PrivatePilotAvailableAttribute:Attribute,IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        if(!context.HttpContext.RequestServices.GetRequiredService<PrivatePilotPolicy>().Permits(context.HttpContext.Request))
        {context.Result=new NotFoundResult();return;}
        var h=context.HttpContext.Response.Headers;
        h.CacheControl="no-store";h["Referrer-Policy"]="no-referrer";h["X-Content-Type-Options"]="nosniff";
        h["X-Frame-Options"]="DENY";h["X-Robots-Tag"]="noindex, nofollow, noarchive";
        h["Content-Security-Policy"]="default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
    }
    public void OnResourceExecuted(ResourceExecutedContext context) { }
}

[ApiController,PrivatePilotAvailable,ApiExplorerSettings(IgnoreApi=true)]
[Authorize(AuthenticationSchemes=JwtBearerDefaults.AuthenticationScheme,Roles="COMERCIO")]
[Route("api/piloto-tienda/acceso")]
public sealed class PrivatePilotAccessController(PrivatePilotPolicy policy,IPrivatePilotAccess access):ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Capability(CancellationToken ct)
    {
        try{if(policy.Require().InlineDemo)return NotFound();await access.RequireAsync(User,false,ct);return Ok(new{success=true,data=new{disponible=true,url=PrivatePilotPolicy.Store}});}
        catch(PrivatePilotUnavailableException){return NotFound();}
        catch(UnauthorizedAccessException){return Forbid();}
    }
    [HttpPost,RequestSizeLimit(1024),EnableCors(PrivatePilotPolicy.CorsPolicy)]
    [EnableRateLimiting("LoginPolicy")]
    public async Task<IActionResult> Bootstrap(CancellationToken ct)
    {
        if(Request.Headers.Origin.Count!=1||Request.Headers.Origin[0]!=PrivatePilotPolicy.Frontend)return Forbid();
        try
        {
            var config=policy.Require();if(config.InlineDemo)return NotFound();
            var actor=await access.RequireAsync(User,false,ct);var now=DateTimeOffset.UtcNow;
            await HttpContext.SignInAsync(PrivatePilotPolicy.Scheme,PrivatePilotAccess.CookiePrincipal(actor,config),
                new AuthenticationProperties{IssuedUtc=now,ExpiresUtc=now.AddMinutes(15),IsPersistent=false,AllowRefresh=false});
            return Ok(new{success=true,data=new{disponible=true,url=PrivatePilotPolicy.Store}});
        }
        catch(PrivatePilotUnavailableException){return NotFound();}
        catch(UnauthorizedAccessException){return Forbid();}
    }
}

[ApiController,PrivatePilotAvailable,ApiExplorerSettings(IgnoreApi=true)]
[Authorize(AuthenticationSchemes=PrivatePilotPolicy.Scheme,Roles="COMERCIO")]
[Route("piloto-tienda")]
[EnableRateLimiting("PasarelaCheckoutPolicy")]
public sealed class PrivatePilotStoreController(PrivatePilotStore service,PrivatePilotPolicy policy,IPrivatePilotAccess access,
    IAntiforgery antiforgery):ControllerBase
{
    private const string Prefix="Xpay.Api.PrivatePilotTienda.Assets.";
    [HttpGet(""),HttpGet("pedido/{id:guid}")]
    public async Task<IActionResult> Home(CancellationToken ct)
    {
        await access.RequireAsync(User,true,ct);var tokens=antiforgery.GetAndStoreTokens(HttpContext);
        using var stream=typeof(PrivatePilotStoreController).Assembly.GetManifestResourceStream(Prefix+"store.html")!;
        using var reader=new StreamReader(stream);
        return Content(reader.ReadToEnd().Replace("%%CSRF%%",HtmlEncoder.Default.Encode(tokens.RequestToken??""))
            .Replace("%%RUN%%",policy.Require().RunId.ToString("D")),"text/html; charset=utf-8");
    }
    [HttpGet("assets/{name}")]
    public IActionResult Asset(string name)
    {
        var mime=name switch{"store.js" or "qr.js"=>"application/javascript; charset=utf-8","store.css"=>"text/css; charset=utf-8","xpay-logo-teal.png"=>"image/png",_=>null};
        if(mime is null)return NotFound();var stream=typeof(PrivatePilotStoreController).Assembly.GetManifestResourceStream(Prefix+name);
        return stream is null?NotFound():File(stream,mime);
    }
    [HttpGet("api/configuracion")]
    public Task<IActionResult> Configuration(CancellationToken ct)=>Run(async()=>
    {var actor=await access.RequireAsync(User,true,ct);var c=policy.Require();return new{producto=PrivatePilotPolicy.Product,monto=c.Amount,moneda="COP",comercio=actor.MerchantName,puedeCrear=PrivatePilotPolicy.CanCreate(c)};});
    [HttpPost("api/pedidos"),RequestSizeLimit(1024),OperacionFinanciera,EnableRateLimiting("PrivatePilotCreatePolicy")]
    public Task<IActionResult> Create(CreatePrivatePilotOrder request,CancellationToken ct)=>Run(async()=>
    {
        await ValidateCsrf();var actor=await access.RequireAsync(User,true,ct);return await service.CrearAsync(request.Intento,actor,ct);
    });
    [HttpGet("api/intentos/{intento:guid}")]
    public Task<IActionResult> Attempt(Guid intento,CancellationToken ct)=>Run(async()=>await service.IntentoAsync(intento,await access.RequireAsync(User,true,ct),ct));
    [HttpGet("api/pedidos/{id:guid}")]
    public Task<IActionResult> Order(Guid id,CancellationToken ct)=>Run(async()=>await service.ObtenerAsync(id,await access.RequireAsync(User,true,ct),ct));
    [HttpGet("api/pedido-actual")]
    public Task<IActionResult> Current(CancellationToken ct)=>Run(async()=>await service.ActualAsync(await access.RequireAsync(User,true,ct),ct));
    [HttpPost("api/salir"),RequestSizeLimit(1024)]
    public Task<IActionResult> Logout(CancellationToken ct)=>Run(async()=>
    {await ValidateCsrf();await access.RequireAsync(User,true,ct);await HttpContext.SignOutAsync(PrivatePilotPolicy.Scheme);return new{cerrado=true};});
    [HttpPost("api/xpay/eventos"),RequestSizeLimit(8192),AllowAnonymous]
    public async Task<IActionResult> Webhook(CancellationToken ct)
    {
        try
        {
            if(!Request.HasJsonContentType())return BadRequest();
            string Header(string name){var h=Request.Headers[name];if(h.Count!=1||string.IsNullOrEmpty(h[0]))throw new UnauthorizedAccessException();return h[0]!;}
            var timestamp=Header("X-XPAY-Timestamp");var eventId=Header("X-XPAY-Event-Id");var signature=Header("X-XPAY-Signature");
            using var memory=new MemoryStream();var bytes=new byte[2048];int count;
            while((count=await Request.Body.ReadAsync(bytes,ct))>0){if(memory.Length+count>8192)return StatusCode(413);await memory.WriteAsync(bytes.AsMemory(0,count),ct);}
            var raw=new UTF8Encoding(false,true).GetString(memory.ToArray());
            return Ok(await service.WebhookAsync(raw,timestamp,eventId,signature,ct));
        }
        catch(UnauthorizedAccessException){return Unauthorized();}
        catch(System.Text.Json.JsonException){return BadRequest();}
        catch(DecoderFallbackException){return BadRequest();}
        catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
        catch{return StatusCode(503,new{received=false});}
    }
    private async Task ValidateCsrf()
    {if(Request.Headers.Origin.Count!=1||Request.Headers.Origin[0]!=PrivatePilotPolicy.Origin)throw new UnauthorizedAccessException();await antiforgery.ValidateRequestAsync(HttpContext);}
    private async Task<IActionResult> Run(Func<Task<object?>> operation)
    {
        try{var data=await operation();return data is null?NotFound():Ok(new{success=true,data});}
        catch(PrivatePilotUnavailableException){return NotFound();}
        catch(AntiforgeryValidationException){return StatusCode(403,new{message="Actualiza la tienda antes de continuar."});}
        catch(UnauthorizedAccessException){return Forbid();}
        catch(ArgumentException){return BadRequest(new{message="Solicitud inválida."});}
        catch(InvalidOperationException){return Conflict(new{message="Conserva el mismo pedido y consulta su estado. La prueba tiene un límite de pedidos."});}
        catch(OperationCanceledException)when(HttpContext.RequestAborted.IsCancellationRequested){throw;}
        catch{return StatusCode(503,new{message="No pudimos confirmar el resultado. Consulta el mismo pedido; no repitas el pago."});}
    }
}
public sealed record CreatePrivatePilotOrder(Guid Intento);
