using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xpay.Api.Common;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Services;

namespace Xpay.Api.Controllers;

[ApiController]
[Authorize]
[Authorize(Roles = "COMERCIO")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("api/comercio/pasarela")]
public sealed class ComercioPasarelaController(ComercioPasarelaCobrosService service) : ControllerBase
{
    [HttpGet("capacidades")]
    public Task<IActionResult> Capacidades(CancellationToken ct) => Ejecutar(scope =>
        Task.FromResult<object?>(new { fullGatewayAvailable = service.GatewayCompletoDisponible(scope),
            puedeCrearQrFijos = service.PuedeCrearQrFijos(scope) }), ct);
    [HttpPost("cobros")]
    [OperacionFinanciera]
    public Task<IActionResult> Crear(CrearCobroPasarelaRequest request, CancellationToken ct) =>
        Ejecutar(async scope => await service.CrearAsync(scope,request,IdempotencyKey(),null,ct),ct);
    [HttpGet("cobros")]
    public Task<IActionResult> Listar([FromQuery] int pagina = 1,[FromQuery] int tamano = 25,
        [FromQuery]DateOnly? desde=null,[FromQuery]DateOnly? hasta=null,[FromQuery]string? estado=null,
        [FromQuery]string? referenciaPedido=null,[FromQuery]string? canal=null,[FromQuery]long? idEstablecimiento=null,
        CancellationToken ct = default) =>
        Ejecutar(async scope => await service.ListarAsync(scope,pagina,tamano,ct,new(desde,hasta,estado,referenciaPedido,canal,idEstablecimiento)),ct);
    [HttpGet("cobros/{idPublico:guid}")]
    public Task<IActionResult> Obtener(Guid idPublico,CancellationToken ct) =>
        Ejecutar(async scope => await service.ObtenerAsync(scope,idPublico,null,ct),ct);
    [HttpGet("intentos/{key:guid}")]
    public Task<IActionResult> Intento(Guid key,CancellationToken ct) =>
        Ejecutar(async scope => await service.ObtenerIntentoAsync(scope,key,null,ct),ct);
    [HttpGet("resumen")]
    public Task<IActionResult> Resumen([FromQuery]DateOnly? desde=null,[FromQuery]DateOnly? hasta=null,CancellationToken ct=default) =>
        Ejecutar(async scope => await service.ResumenAsync(scope,ct,new(desde,hasta)),ct);
    [HttpGet("establecimientos")]
    public Task<IActionResult> Establecimientos(CancellationToken ct) => Ejecutar(async scope => await service.EstablecimientosAsync(scope,ct),ct);
    [HttpGet("ingresos")]
    public Task<IActionResult> Ingresos(CancellationToken ct) => Ejecutar(async scope => await service.IngresosAsync(scope,ct),ct);
    [HttpGet("qrs-fijos")]
    public Task<IActionResult> QrsFijos(CancellationToken ct) => Ejecutar(async scope => await service.ListarQrsFijosAsync(scope,ct),ct);
    [HttpPost("qrs-fijos")]
    [OperacionFinanciera]
    public Task<IActionResult> CrearQrFijo(CrearQrFijoPasarelaRequest request,CancellationToken ct) =>
        Ejecutar(async scope => await service.CrearQrFijoAsync(scope,request,IdempotencyKey(),ct),ct);
    [HttpGet("qrs-fijos/intentos/{key:guid}")]
    public Task<IActionResult> IntentoQrFijo(Guid key,CancellationToken ct) =>
        Ejecutar(async scope => await service.ObtenerIntentoQrFijoAsync(scope,key,ct),ct);

    private Guid IdempotencyKey()
    {
        if (!Request.Headers.TryGetValue("Idempotency-Key",out var values) || values.Count != 1
            || !Guid.TryParseExact(values[0],"D",out var key) || key == Guid.Empty)
            throw new ArgumentException("Idempotency-Key debe ser un identificador válido.");
        return key;
    }
    private async Task<IActionResult> Ejecutar(Func<ComercioScope,Task<object?>> action,CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        if (!long.TryParse(User.FindFirst("idUsuario")?.Value,out var uid) || uid <= 0) return Unauthorized();
        try
        {
            var scope = await service.ResolverScopeAsync(uid,ct); var result = await action(scope);
            return result is null ? NotFound(new { success = false, codigo = "COBRO_NO_ENCONTRADO", message = "No se encontró el cobro." })
                : Ok(new { success = true, data = result });
        }
        catch (PasarelaNoDisponibleException ex) { return StatusCode(503,new { success=false,codigo="PASARELA_NO_DISPONIBLE",message=ex.Message }); }
        catch (ComercioTarifaNoConfiguradaException ex) { return StatusCode(503, new { success = false, codigo = "TARIFA_NO_CONFIGURADA", message = ex.Message }); }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (ScopeComercioAmbiguoException ex) { return Conflict(new { success=false,codigo="COMERCIO_AMBIGUO",message=ex.Message }); }
        catch (PasarelaPedidoExistenteException ex) { return Conflict(new { success=false,codigo="PEDIDO_YA_EXISTE",message=ex.Message }); }
        catch (IdempotencyConflictException ex) { return Conflict(new { success=false,codigo="IDEMPOTENCIA_CONFLICTO",message=ex.Message }); }
        catch (IdempotencyUnavailableException ex) { return StatusCode(503,new { success=false,codigo="COBRO_EN_PROCESO",message=ex.Message }); }
        catch (ArgumentException ex) { return BadRequest(new { success=false,codigo="DATOS_INVALIDOS",message=ex.Message }); }
    }
}
