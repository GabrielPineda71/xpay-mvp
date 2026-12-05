using System.Text;
using Xpay.Api.Common;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.RateLimiting;

namespace Xpay.Api.DemoTienda;

[AttributeUsage(AttributeTargets.Class)]
public sealed class QaDemoDisponibleAttribute : Attribute,IResourceFilter
{
    public void OnResourceExecuting(ResourceExecutingContext context)
    {
        var policy=context.HttpContext.RequestServices.GetRequiredService<QaDemoTiendaPolicy>();
        if(!policy.Permite(context.HttpContext.Request)){context.Result=new NotFoundResult();return;}
        var h=context.HttpContext.Response.Headers;
        h.CacheControl="no-store";h["Referrer-Policy"]="no-referrer";h["X-Content-Type-Options"]="nosniff";h["X-Frame-Options"]="DENY";
        h["Content-Security-Policy"]="default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
    }
    public void OnResourceExecuted(ResourceExecutedContext context) { }
}

[ApiController,QaDemoDisponible,ApiExplorerSettings(IgnoreApi=true)]
[Route("qa-demo-tienda")]
[EnableRateLimiting("PasarelaCheckoutPolicy")]
public sealed class QaDemoTiendaController(QaDemoTiendaService service,IAntiforgery antiforgery,QaDemoTiendaPolicy policy) : ControllerBase
{
    private const string Prefix="Xpay.Api.DemoTienda.Assets.";
    [AllowAnonymous]
    [HttpGet(""),HttpGet("pedido/{token}")]
    public IActionResult Home()
    {
        if(!QaDemoTiendaPolicy.TokenValido(Request.Cookies[QaDemoTiendaPolicy.SessionCookie]))
            Response.Cookies.Append(QaDemoTiendaPolicy.SessionCookie,QaDemoTiendaPolicy.NuevoToken(),new CookieOptions
            {HttpOnly=true,Secure=true,SameSite=SameSiteMode.Lax,Path="/",MaxAge=TimeSpan.FromHours(2),IsEssential=true});
        var tokens=antiforgery.GetAndStoreTokens(HttpContext);
        using var stream=typeof(QaDemoTiendaController).Assembly.GetManifestResourceStream(Prefix+"store.html")!;
        using var reader=new StreamReader(stream);
        return Content(reader.ReadToEnd().Replace("%%CSRF%%",HtmlEncoder.Default.Encode(tokens.RequestToken??""))
            .Replace("%%RUN%%",policy.Require().RunId.ToString("D")),"text/html; charset=utf-8");
    }
    [AllowAnonymous]
    [HttpGet("assets/{name}")]
    public IActionResult Asset(string name)
    {
        var mime=name switch{"store.js"=>"application/javascript; charset=utf-8","store.css"=>"text/css; charset=utf-8","xpay-logo-teal.png"=>"image/png",_=>null};
        if(mime is null)return NotFound();
        var stream=typeof(QaDemoTiendaController).Assembly.GetManifestResourceStream(Prefix+name);
        return stream is null?NotFound():File(stream,mime);
    }
    [AllowAnonymous,OperacionFinanciera]
    [HttpPost("api/pedidos"),RequestSizeLimit(4096),EnableRateLimiting("QaDemoTiendaCreatePolicy")]
    public async Task<IActionResult> Crear(CrearPedidoDemo request,CancellationToken ct)=>await Run(async()=>
    {
        if(Request.Headers.Origin.Count!=1 || Request.Headers.Origin[0]!=QaDemoTiendaPolicy.Origin)throw new UnauthorizedAccessException();
        await antiforgery.ValidateRequestAsync(HttpContext);
        var session=Request.Cookies[QaDemoTiendaPolicy.SessionCookie];
        if(!QaDemoTiendaPolicy.TokenValido(session))throw new UnauthorizedAccessException();
        return await service.CrearAsync(request.Intento,session!,ct);
    });
    [AllowAnonymous]
    [HttpGet("api/intentos/{intento:guid}")]
    public async Task<IActionResult> Intento(Guid intento,CancellationToken ct)
    {
        var session=Request.Cookies[QaDemoTiendaPolicy.SessionCookie];
        if(!QaDemoTiendaPolicy.TokenValido(session))return NotFound();
        return await Run(async()=>await service.IntentoAsync(intento,session!,ct));
    }
    [AllowAnonymous]
    [HttpGet("api/pedidos/{token}")]
    public async Task<IActionResult> Pedido(string token,CancellationToken ct)=>await Run(async()=>await service.ObtenerAsync(token,ct));
    [AllowAnonymous]
    [HttpPost("api/xpay/eventos"),RequestSizeLimit(8192)]
    public async Task<IActionResult> Webhook(CancellationToken ct)
    {
        try
        {
            if(!Request.HasJsonContentType())return BadRequest();
            string Header(string name)
            {var value=Request.Headers[name];if(value.Count!=1 || string.IsNullOrEmpty(value[0]))throw new UnauthorizedAccessException();return value[0]!;}
            var timestamp=Header("X-XPAY-Timestamp");var eventId=Header("X-XPAY-Event-Id");var signature=Header("X-XPAY-Signature");
            using var memory=new MemoryStream();var bytes=new byte[2048];int read;
            while((read=await Request.Body.ReadAsync(bytes,ct))>0)
            {if(memory.Length+read>8192)return StatusCode(413);await memory.WriteAsync(bytes.AsMemory(0,read),ct);}
            var raw=new UTF8Encoding(false,true).GetString(memory.ToArray());
            // Direct protocol object, not the public store envelope; ACK only follows store commit.
            return Ok(await service.WebhookAsync(raw,timestamp,eventId,signature,ct));
        }
        catch(UnauthorizedAccessException){return Unauthorized();}
        catch(System.Text.Json.JsonException){return BadRequest();}
        catch(DecoderFallbackException){return BadRequest();}
        catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
        catch{ return StatusCode(503,new{received=false}); }
    }
    private async Task<IActionResult> Run(Func<Task<object?>> operation)
    {
        try {var data=await operation();return data is null?NotFound():Ok(new{success=true,data});}
        catch(QaDemoNoDisponibleException){return NotFound();}
        catch(AntiforgeryValidationException){return StatusCode(403,new{message="Actualiza la tienda antes de crear el pedido."});}
        catch(UnauthorizedAccessException){return StatusCode(403,new{message="Actualiza la tienda antes de continuar."});}
        catch(ArgumentException){return BadRequest(new{message="Solicitud de demostración inválida."});}
        catch(InvalidOperationException){return Conflict(new{message="La demostración alcanzó su límite o el pedido sigue pendiente. Consulta el mismo intento."});}
        catch(OperationCanceledException)when(HttpContext.RequestAborted.IsCancellationRequested){throw;}
        catch{return StatusCode(503,new{message="No pudimos confirmar el pedido. Conserva el mismo intento y consulta su estado."});}
    }
}
public sealed record CrearPedidoDemo(Guid Intento);
