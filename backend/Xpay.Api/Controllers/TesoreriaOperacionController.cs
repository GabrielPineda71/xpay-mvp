using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Services;

namespace Xpay.Api.Controllers;

[ApiController]
[Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
[Route("api/admin/tesoreria")]
public sealed class TesoreriaOperacionController(XpayDbContext db, IConfiguration config,
    TesoreriaAutorizacionService auth, TesoreriaCuentaService cuentas,
    TesoreriaRegistroStore store, TesoreriaCoberturaService cobertura,
    TesoreriaOperacionService operaciones) : ControllerBase
{
    private bool Pagos => config[TesoreriaCoberturaService.ClavePagos] == "true"
        && config[TesoreriaCoberturaService.ClaveCobertura] == "true";
    private bool Asignacion => TesoreriaCoberturaService.AsignacionDisponible(config);
    private TesoreriaPresupuestoResponse Visible(TesoreriaPresupuestoResponse p) => p with
    { AsignacionHabilitada = Asignacion, MotivoBloqueo = Asignacion ? null : TesoreriaRegistroStore.CoberturaPendiente };

    [HttpGet("preflight")]
    public Task<IActionResult> Respaldo(CancellationToken ct) => Ejecutar(async (actor, cuenta) =>
        await cobertura.ObtenerCorteInformativoAsync(actor, ct), ct);

    [HttpGet("presupuesto")]
    public Task<IActionResult> Presupuesto(CancellationToken ct) => Ejecutar(async (actor, cuenta) =>
        Visible(await store.LeerPresupuestoAsync(actor, cuenta, ct)), ct);

    [HttpPost("presupuesto/planificar"), OperacionFinanciera, RequestSizeLimit(16384)]
    public Task<IActionResult> Planificar(PlanificarTesoreriaPresupuestoRequest request, CancellationToken ct) =>
        Ejecutar(async (actor, cuenta) => {
            var r = await store.PlanificarAsync(actor, cuenta, request, ct);
            Response.Headers["Idempotency-Replayed"] = r.Replayed ? "true" : "false";
            return Visible(r.Data);
        }, ct);

    [HttpGet("presupuesto/operaciones/{idOperacion:guid}")]
    public Task<IActionResult> Revision(Guid idOperacion, CancellationToken ct) => Ejecutar(async (actor, cuenta) => {
        var r = await store.ObtenerRevisionAsync(actor, cuenta, idOperacion, ct);
        return r with { Presupuesto = Visible(r.Presupuesto) };
    }, ct);

    [HttpPost("presupuesto/asignar"), OperacionFinanciera, RequestSizeLimit(16384)]
    public Task<IActionResult> Asignar(AsignarTesoreriaPresupuestoRequest request, CancellationToken ct) => Ejecutar(async (actor, cuenta) => {
        var normalized = TesoreriaRegistroStore.NormalizarPlan(actor, cuenta, request);
        TesoreriaGastoCalculadora.ExigirImporte(request.FondosAsignados, "Los fondos asignados");
        var previous = await db.TesoreriaPresupuestoRevisiones.AsNoTracking().SingleOrDefaultAsync(x => x.IdOperacion == request.IdOperacion, ct);
        if (previous is not null)
        {
            if (previous.IdUsuarioActor != actor || previous.IdCuentaOperativa != cuenta
                || !CryptographicOperations.FixedTimeEquals(previous.RequestHash,
                    TesoreriaRegistroStore.HashPlan(actor, cuenta, normalized, request.FondosAsignados)))
                throw new IdempotencyConflictException("La operación ya corresponde a otra asignación.");
            Response.Headers["Idempotency-Replayed"] = "true";
            return Visible((await store.ObtenerRevisionAsync(actor, cuenta, request.IdOperacion, ct)).Presupuesto);
        }
        if (!Asignacion) throw new InvalidOperationException("La asignación de fondos sigue pendiente de habilitación.");
        var proof = await Pin(actor, request.Pin, ct); request.Pin = null;
        return await cobertura.EjecutarAsignacionCoherenteAsync(actor, cuenta, async snapshot => {
            var reserved = await db.TesoreriaReservas.Where(x => x.IdCuentaOperativa == cuenta && x.Estado == "ACTIVA").SumAsync(x => (decimal?)x.Bruto, ct) ?? 0m;
            var settled = await db.TesoreriaIntentosPago.Where(x => x.IdCuentaOperativa == cuenta && x.Estado == "LIQUIDADO").SumAsync(x => (decimal?)x.NetoProveedor, ct) ?? 0m;
            var retained = await db.TesoreriaRetenciones.Where(x => x.IdCuentaOperativa == cuenta && x.Estado == "PENDIENTE").SumAsync(x => (decimal?)x.Valor, ct) ?? 0m;
            snapshot.ExigirMargen(Math.Max(0, request.FondosAsignados - reserved - settled - retained));
            var capability = new TesoreriaAsignacionAutorizada(actor, cuenta, request.FondosAsignados,
                request.VersionEsperada, snapshot.VersionCobertura);
            var r = await store.AsignarEnTransaccionAsync(actor, cuenta, request, proof, capability, ct);
            Response.Headers["Idempotency-Replayed"] = r.Replayed ? "true" : "false";
            return Visible(r.Data);
        }, ct);
    }, ct);

    [HttpPost("gastos"), OperacionFinanciera, RequestSizeLimit(131072)]
    public Task<IActionResult> Crear(CrearTesoreriaGastoRequest request, CancellationToken ct) => Ejecutar(async (actor, cuenta) => {
        var result = await store.CrearGastoAsync(actor, cuenta, request, ct);
        Response.Headers["Idempotency-Replayed"] = result.Replayed ? "true" : "false";
        return result.Data;
    }, ct);

    [HttpGet("gastos")]
    public Task<IActionResult> Listar(CancellationToken ct) => Ejecutar(async (actor, cuenta) => await store.ListarGastosAsync(actor, cuenta, ct), ct);
    [HttpGet("gastos/{idGasto:guid}")]
    public Task<IActionResult> Consultar(Guid idGasto, CancellationToken ct) => Ejecutar(async (actor, cuenta) => await store.ObtenerGastoAsync(actor, cuenta, idGasto, ct), ct);
    [HttpGet("gastos/operaciones/{idOperacion:guid}")]
    public Task<IActionResult> ConsultarOperacion(Guid idOperacion, CancellationToken ct) => Ejecutar(async (actor, cuenta) =>
        await operaciones.ObtenerIntentoAsync(actor, idOperacion, ct) ?? throw new KeyNotFoundException(), ct);

    [HttpPost("gastos/{idGasto:guid}/destino"), OperacionFinanciera, RequestSizeLimit(4096)]
    public Task<IActionResult> Destino(Guid idGasto, PrepararTesoreriaDestinoRequest request, CancellationToken ct) => Ejecutar(async (actor, cuenta) =>
        await operaciones.PrepararDestinoAsync(actor, idGasto, request, ct), ct);

    [HttpPost("gastos/{idGasto:guid}/confirmar"), OperacionFinanciera, RequestSizeLimit(4096)]
    public Task<IActionResult> Confirmar(Guid idGasto, ConfirmarTesoreriaGastoRequest request, CancellationToken ct) => Ejecutar(async (actor, cuenta) => {
        var previous = await operaciones.ObtenerIntentoAsync(actor, request.IdOperacion, ct);
        var proof = previous is null ? await Pin(actor, request.Pin, ct) : null;
        request.Pin = null;
        var r = await operaciones.ConfirmarAsync(actor, idGasto, request, proof, ct);
        Response.Headers["Idempotency-Replayed"] = r.Replayed ? "true" : "false";
        return r.Data;
    }, ct);

    [HttpPost("gastos/{idGasto:guid}/actualizar"), OperacionFinanciera]
    public Task<IActionResult> Actualizar(Guid idGasto, CancellationToken ct) => Ejecutar(async (actor, cuenta) =>
        await operaciones.ActualizarAsync(actor, idGasto, ct), ct);

    private async Task<PruebaPinTransaccional> Pin(long actor, string? pin, CancellationToken ct)
    {
        var result = await PruebaPinTransaccional.AutenticarAsync(db, actor, pin, ct);
        return result.Prueba ?? throw new PruebaPinTransaccionalException(result.Verificacion.Resultado);
    }

    private async Task<IActionResult> Ejecutar(Func<long, long, Task<object>> action, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        try
        {
            if (User.IsInRole("CONSULTA_CONTABLE_XPAY") || !long.TryParse(User.FindFirst("idUsuario")?.Value, out var actor))
                throw new UnauthorizedAccessException();
            if (config[TesoreriaController.ClavePreparacion] != "true") return NotFound(new { success = false, codigo = "TESORERIA_NO_DISPONIBLE", message = "Tesorería no está habilitada." });
            _ = await auth.ExigirAsync(actor, ct); var cuenta = await cuentas.ExigirAsync(ct);
            return Ok(new { success = true, data = await action(actor, cuenta.IdCuentaOperativa) });
        }
        catch (UnauthorizedAccessException) { return StatusCode(403, new { success = false, codigo = "SIN_PERMISO", message = "Se requiere un administrador activo de XPAY." }); }
        catch (KeyNotFoundException) { return NotFound(new { success = false, codigo = "NO_ENCONTRADO", message = "La operación no existe para este administrador y cuenta." }); }
        catch (PruebaPinTransaccionalException ex) { return BadRequest(new { success = false, codigo = "PIN_" + ex.Resultado.ToString().ToUpperInvariant(), message = "Verifica tu PIN transaccional antes de confirmar." }); }
        catch (IdempotencyConflictException) { return Conflict(new { success = false, codigo = "OPERACION_NO_COINCIDE", message = "Conserva la operación original y actualiza el estado." }); }
        catch (ArgumentException ex) { return BadRequest(new { success = false, codigo = "DATO_NO_VALIDO", message = ex.Message }); }
        catch (InvalidOperationException ex) { return Conflict(new { success = false, codigo = "OPERACION_PENDIENTE", message = ex.Message }); }
        catch { return StatusCode(503, new { success = false, codigo = "TESORERIA_NO_DISPONIBLE", message = "No pudimos confirmar el resultado. Actualiza el estado de la misma operación antes de continuar." }); }
    }
}
