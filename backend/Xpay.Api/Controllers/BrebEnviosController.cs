using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xpay.Api.Common;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
namespace Xpay.Api.Controllers;

[ApiController]
[Authorize]
[ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
[RequestSizeLimit(8192)]
public sealed class BrebEnviosController(BrebEnvioService service,BrebPaymentService payments):ControllerBase
{
    [HttpGet("api/breb/envios/config")]
    [CuentaLimitadaPermitida]
    public IActionResult Configuracion()=>Ok(new{success=true,data=new{habilitado=service.Habilitado}});
    private long Actor()=>long.TryParse(User.FindFirst("idUsuario")?.Value,out var id)&&id>0?id:throw new UnauthorizedAccessException();
    private async Task<IActionResult> Run<T>(Func<Task<T>> work)
    {
        try{return Ok(new{success=true,data=await work()});}
        catch(UnauthorizedAccessException){return StatusCode(403,new{success=false,message="No tienes permiso para este envío."});}
        catch(KeyNotFoundException){return NotFound(new{success=false,message="No se encontró este envío."});}
        catch(BrebEnviosNoDisponiblesException){return StatusCode(503,new{success=false,message="Los envíos a llaves Bre-B no están disponibles."});}
        catch(BrebConsultaLimitadaException){return StatusCode(429,new{success=false,message="Has realizado varias consultas. Espera un minuto."});}
        catch(IdempotencyConflictException ex){return Conflict(new{success=false,message=ex.Message});}
        catch(IdempotencyUnavailableException ex){return StatusCode(503,new{success=false,message=ex.Message});}
        catch(BrebPaymentRequestBuilder.ResolutionExpiradaException ex){return BadRequest(new{success=false,codigo="RESOLUCION_VENCIDA",message=ex.Message});}
        catch(PruebaPinTransaccionalException){return BadRequest(new{success=false,codigo="PIN_CAMBIADO",message="Verifica nuevamente tu PIN antes de enviar."});}
        catch(OperacionFinancieraBloqueadaException ex){return StatusCode(ex.EsLimite?400:503,new{success=false,message=ex.Message});}
        catch(InvalidOperationException ex){return BadRequest(new{success=false,message=ex.Message});}
        catch(ArgumentException){return BadRequest(new{success=false,message="Revisa los datos del envío."});}
        catch(PassportException){return StatusCode(502,new{success=false,message="No pudimos confirmar la respuesta del banco. Consulta el estado antes de repetir."});}
    }
    [OperacionFinanciera]
    [Authorize(Policy="KycAprobado")]
    [RequiereContactosVerificados]
    [HttpPost("api/breb/envios/usuarios/preparar")]
    public Task<IActionResult> PrepararUsuario([FromBody]PrepararEnvioBrebRequest request,CancellationToken ct)=>Run(()=>service.PrepararAsync(Actor(),null,request,ct));
    [OperacionFinanciera]
    [Authorize(Policy="KycAprobado")]
    [RequiereContactosVerificados]
    [RequierePinTransaccional(true)]
    [HttpPost("api/breb/envios/usuarios/confirmar")]
    public Task<IActionResult> ConfirmarUsuario([FromBody]ConfirmarEnvioBrebRequest request,CancellationToken ct)=>Run(()=>Confirmar(null,request,ct));
    [Authorize(Policy="KycAprobado")]
    [HttpGet("api/breb/envios/usuarios/intentos/{key:guid}")]
    public Task<IActionResult> IntentoUsuario(Guid key,CancellationToken ct)=>Intento(null,key,ct);
    [Authorize(Policy="KycAprobado")]
    [HttpGet("api/breb/envios/usuarios/preparaciones/{idPreparacion:guid}")]
    public Task<IActionResult> PreparacionUsuario(Guid idPreparacion,CancellationToken ct)=>Run(()=>service.ObtenerPreparacionAsync(Actor(),null,idPreparacion,ct));
    [OperacionFinanciera]
    [Authorize(Policy="KycAprobado")]
    [HttpPost("api/breb/envios/usuarios/{idRetiro:long}/actualizar-estado")]
    public Task<IActionResult> EstadoUsuario(long idRetiro,CancellationToken ct)=>Run(async()=>ToResponse(await service.ActualizarEstadoAsync(Actor(),null,idRetiro,ct)));
    [Authorize(Roles="COMERCIO")]
    [OperacionFinanciera]
    [HttpPost("api/breb/envios/comercios/{idComercio:long}/preparar")]
    public Task<IActionResult> PrepararComercio(long idComercio,[FromBody]PrepararEnvioBrebRequest request,CancellationToken ct)=>Run(()=>service.PrepararAsync(Actor(),idComercio,request,ct));
    [Authorize(Roles="COMERCIO")]
    [OperacionFinanciera]
    [RequierePinTransaccional(true)]
    [HttpPost("api/breb/envios/comercios/{idComercio:long}/confirmar")]
    public Task<IActionResult> ConfirmarComercio(long idComercio,[FromBody]ConfirmarEnvioBrebRequest request,CancellationToken ct)=>Run(()=>Confirmar(idComercio,request,ct));
    [Authorize(Roles="COMERCIO")]
    [HttpGet("api/breb/envios/comercios/{idComercio:long}/intentos/{key:guid}")]
    public Task<IActionResult> IntentoComercio(long idComercio,Guid key,CancellationToken ct)=>Intento(idComercio,key,ct);
    [Authorize(Roles="COMERCIO")]
    [HttpGet("api/breb/envios/comercios/{idComercio:long}/preparaciones/{idPreparacion:guid}")]
    public Task<IActionResult> PreparacionComercio(long idComercio,Guid idPreparacion,CancellationToken ct)=>Run(()=>service.ObtenerPreparacionAsync(Actor(),idComercio,idPreparacion,ct));
    [OperacionFinanciera]
    [Authorize(Roles="COMERCIO")]
    [HttpPost("api/breb/envios/comercios/{idComercio:long}/{idRetiro:long}/actualizar-estado")]
    public Task<IActionResult> EstadoComercio(long idComercio,long idRetiro,CancellationToken ct)=>Run(async()=>ToResponse(await service.ActualizarEstadoAsync(Actor(),idComercio,idRetiro,ct)));
    private async Task<RetiroRealResponse> Confirmar(long? merchant,ConfirmarEnvioBrebRequest request,CancellationToken ct)
    {
        if(!Request.Headers.TryGetValue("Idempotency-Key",out var values)||values.Count!=1||!Guid.TryParse(values[0],out var key)||key==Guid.Empty)
            throw new ArgumentException();
        var proof=PruebaPinTransaccional.Obtener(HttpContext)??throw new UnauthorizedAccessException();
        var result=await service.ConfirmarAsync(Actor(),merchant,request.IdPreparacion,key,proof,ct);
        if(result.Replayed){Response.Headers["Idempotent-Replayed"]="true";return ToResponse(result.Data);}
        // Freeze the durable reservation BEFORE the sender can mutate tracked
        // entities. A later status transaction may roll back after setting a
        // terminal state in memory; that state must never clear the UI journal.
        var committedReservation=ToResponse(result.Data);
        // The reservation is committed. Any unknown send outcome stays pending;
        // never hide the durable resource, auto-resend or release on timeout.
        // Once funds are committed, browser disconnection must not cancel the
        // only send attempt. Provider transport retains its own bounded timeout.
        try{return ToResponse(await payments.EnviarPaymentAsync(result.Data.IdBrebRetiro));}
        catch{return committedReservation;}
    }
    private Task<IActionResult> Intento(long? merchant,Guid key,CancellationToken ct)=>Run(async()=>
        ToResponse(await service.ObtenerIntentoAsync(Actor(),merchant,key,ct)??throw new KeyNotFoundException()));
    private static RetiroRealResponse ToResponse(PassportBrebRetiro r)=>new(){IdPreparacion=r.IdDestinoOperacion,IdBrebRetiro=r.IdBrebRetiro,Valor=r.Valor,Moneda=r.Moneda,Estado=r.Estado,
        PaymentIdFingerprint=Fingerprint.Compute(r.PassportPaymentId),ResolutionIdFingerprint=Fingerprint.Compute(r.PassportResolutionId),
        FechaSolicitud=r.FechaSolicitud,FechaEnvioPassport=r.FechaEnvioPassport,MotivoRechazo=r.MotivoRechazo};
}
