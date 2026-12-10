using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Services;

namespace Xpay.Api.Controllers;

[ApiController]
[Route("api/cartera-ordinaria")]
[Authorize]
[AltaWalletSinCredito]
public class CarteraOrdinariaController(
    CarteraOrdinariaService svc,
    XpayDbContext db,
    ICarteraDecisionCrediticiaOrchestrator orchestrator,
    ICarteraSolicitudEvaluacionReader evaluacionReader,
    ICarteraConsultaRiesgoReconciliacion reconciliacion,
    ICarteraConsultaRiesgoPurgaBatchRunner purgaB4BatchRunner,
    AuditLogService audit) : ControllerBase
{
    private long IdUsuarioActual => long.Parse(User.FindFirst("idUsuario")?.Value ?? "0");

    // Idempotency-Key: header HTTP obligatorio generado por el cliente — nunca
    // por el backend. Mismo criterio que WalletsController/QrController
    // (presente, valor único, GUID válido) más el rechazo explícito de
    // Guid.Empty exigido por la originación de cupo.
    private bool TryGetIdempotencyKey(out Guid idempotencyKey, out string errorMessage)
    {
        idempotencyKey = Guid.Empty;
        if (!Request.Headers.TryGetValue("Idempotency-Key", out var values) || values.Count == 0)
        {
            errorMessage = "Falta el encabezado Idempotency-Key.";
            return false;
        }
        if (values.Count > 1)
        {
            errorMessage = "Se recibió más de un valor para Idempotency-Key.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(values[0]) || !Guid.TryParse(values[0], out idempotencyKey) || idempotencyKey == Guid.Empty)
        {
            errorMessage = "Idempotency-Key debe ser un identificador válido.";
            return false;
        }
        errorMessage = string.Empty;
        return true;
    }

    // Mensajes EXACTOS que CrearSolicitudCupoAsync (Etapa 3 + hardening 017)
    // lanza como InvalidOperationException para conflictos de originación /
    // idempotencia / concurrencia → HTTP 409. Cualquier OTRA
    // InvalidOperationException del service (p. ej. "No hay una política de
    // crédito activa", o una inconsistencia interna) NO entra aquí: se deja
    // propagar a ErrorHandlingMiddleware, que responde 500 genérico sin
    // exponer el mensaje.
    private static readonly string[] MensajesConflictoSolicitudCupo =
    {
        "Ya tienes una solicitud de cupo en curso",
        "Ya tienes un cupo ordinario registrado. Consulta su estado.",
        "Idempotency-Key ya utilizada para otra solicitud.",
        "Hay otra solicitud de cupo en proceso para este usuario. Intenta de nuevo en unos segundos.",
    };

    private static bool EsConflictoSolicitudCupo(string message) =>
        Array.Exists(MensajesConflictoSolicitudCupo, m => m == message);

    // ── ADMIN: Parámetros de utilización ──────────────────────────────
    [HttpGet("admin/parametros")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    public async Task<IActionResult> GetParametros()
        => Ok(await svc.GetParametrosAsync());

    [HttpPost("admin/parametros/{tipo}")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    public async Task<IActionResult> CrearParametro(string tipo, [FromBody] UpsertParametroUtilizacionRequest req)
    {
        try
        {
            var result = await svc.CrearParametroAsync(tipo, req, IdUsuarioActual);
            return CreatedAtAction(nameof(GetParametroPublico), new { tipo = result.TipoUtilizacion }, result);
        }
        catch (CarteraParametroDuplicadoException ex)
        {
            return Conflict(new { message = ex.Message, error = ex.Message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message, error = ex.Message });
        }
    }

    [HttpPut("admin/parametros/{tipo}")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    public async Task<IActionResult> UpsertParametro(string tipo, [FromBody] UpsertParametroUtilizacionRequest req)
    {
        try
        {
            var result = await svc.UpsertParametroAsync(tipo, req, IdUsuarioActual);
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { message = ex.Message, error = ex.Message });
        }
    }

    // ── ADMIN: Gastos de cobranza ─────────────────────────────────────
    [HttpGet("admin/gastos-cobranza")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    public async Task<IActionResult> GetGastosCobranza()
        => Ok(await svc.GetGastosCobranzaAsync());

    [HttpPost("admin/gastos-cobranza")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    public async Task<IActionResult> CreateGastoCobranza([FromBody] UpsertGastosCobranzaRequest req)
        => Ok(await svc.UpsertGastoCobranzaAsync(null, req));

    [HttpPut("admin/gastos-cobranza/{id:long}")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    public async Task<IActionResult> UpdateGastoCobranza(long id, [FromBody] UpsertGastosCobranzaRequest req)
    {
        try { return Ok(await svc.UpsertGastoCobranzaAsync(id, req)); }
        catch (KeyNotFoundException ex) { return NotFound(new { error = ex.Message }); }
    }

    // ── ADMIN: Política de crédito ─────────────────────────────────────
    [HttpGet("admin/politica")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    public async Task<IActionResult> GetPolitica()
    {
        var politica = await svc.GetPoliticaVigenteAsync();
        return politica is null ? NotFound(new { error = "Sin política activa" }) : Ok(politica);
    }

    [HttpPut("admin/politica")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    // XPAY-676B — fail-closed: la política que gobierna el motor es
    // CarteraPolicyParameters.Vigente() (working copy aprobada). Esta tabla
    // NO gobierna CarteraDecisionEngine, así que no se permite aparentar que
    // se modifica la política. Cualquier cambio de política requiere una nueva
    // versión aprobada del motor.
    public IActionResult UpsertPolitica()
        => Conflict(new { error = MensajePoliticaNoEditable });

    internal const string MensajePoliticaNoEditable =
        "La política de crédito vigente está gobernada por la versión aprobada del motor " +
        "y no se modifica desde este endpoint.";

    // ── ADMIN: Cupos ──────────────────────────────────────────────────
    [HttpGet("admin/cupos")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    public async Task<IActionResult> GetCupos()
        => Ok(await svc.GetCuposAsync());

    [OperacionFinanciera]
    [HttpPost("admin/cupos")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    // XPAY-717 - inexistente (404) en cualquier ambiente productivo. La
    // materialización legítima (revisión manual / orquestador) no pasa por aquí.
    [SoloAmbienteNoProductivo]
    public async Task<IActionResult> AsignarCupo([FromBody] AsignarCupoRequest req)
    {
        try { return Ok(await svc.AsignarCupoAsync(req, IdUsuarioActual)); }
        catch (KeyNotFoundException ex) { return NotFound(new { error = ex.Message }); }
        catch (CarteraCupoConcurrenteException ex) { return Conflict(new { error = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { error = ex.Message }); }
    }

    // ── USUARIO: Mi cupo ──────────────────────────────────────────────
    [Authorize(Policy = "KycAprobado")]
    [HttpGet("mi-cupo")]
    public async Task<IActionResult> GetMiCupo()
    {
        var cupo = await svc.GetMiCupoAsync(IdUsuarioActual);
        return cupo is null ? NotFound(new { error = "No tienes un cupo ordinario registrado" }) : Ok(cupo);
    }

    // ── USUARIO: Solicitar cupo ordinario (originación PRE-CALL) ──────
    // ETAPA 4: sólo expone CrearSolicitudCupoAsync. El service resuelve
    // idempotencia, AppLock, snapshot de política, replay + ownership y la
    // creación atómica de solicitud + primer intento. Sin proveedor, sin
    // decisión crediticia, sin cálculo de edad, sin uso de score.
    [Authorize(Policy = "KycAprobado")]
    [OperacionFinanciera]
    [CarteraPilotoOperacion(habilitar: true)]
    [HttpPost("solicitar-cupo")]
    public async Task<IActionResult> SolicitarCupo()
    {
        if (!TryGetIdempotencyKey(out var idempotencyKey, out var idempotencyError))
            return BadRequest(new { error = idempotencyError });

        // correlationId controlado por el servidor — CorrelationIdMiddleware ya
        // lo dejó en HttpContext.Items["CorrelationId"] (del header
        // X-Correlation-ID entrante o un GUID nuevo). Nunca se toma del body.
        var correlationId = HttpContext.Items["CorrelationId"]?.ToString() ?? HttpContext.TraceIdentifier;

        try
        {
            var result = await svc.CrearSolicitudCupoAsync(
                IdUsuarioActual, idempotencyKey, correlationId);
            return Ok(result);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (InvalidOperationException ex) when (EsConflictoSolicitudCupo(ex.Message))
        {
            return Conflict(new { error = ex.Message });
        }
        // Otras InvalidOperationException (config ausente / inconsistencia
        // interna) y cualquier excepción no prevista se propagan a
        // ErrorHandlingMiddleware → 500 genérico sin detalle.
    }

    // ── USUARIO: Autorización de consulta en centrales de riesgo (V1) ─────
    // ACTA 001 §3 · XPAY-195/196/197. Evidencia durable de aceptación. NO llama
    // a MiDecisor. NO avanza la solicitud. Regla V1 estricta: la aceptación
    // autoriza EXCLUSIVAMENTE la consulta de esta misma solicitud.

    // Texto vigente — única fuente de verdad = recurso backend. Autenticado
    // (hereda [Authorize] de la clase) ; el texto no es secreto.
    [HttpGet("autorizacion-consulta-riesgo/texto-vigente")]
    public IActionResult GetTextoAutorizacionConsultaRiesgo()
        => Ok(new AutorizacionConsultaRiesgoTextoResponse(
            CarteraAutorizacionConsultaRiesgoTextos.V1_Version,
            CarteraAutorizacionConsultaRiesgoTextos.V1_Texto,
            CarteraAutorizacionConsultaRiesgoTextos.V1_HashSha256));

    [Authorize(Policy = "KycAprobado")]
    [OperacionFinanciera]
    [CarteraPilotoOperacion]
    [HttpPost("solicitudes/{idSolicitud:long}/autorizar-consulta-riesgo")]
    public async Task<IActionResult> AutorizarConsultaRiesgo(
        long idSolicitud, [FromBody] RegistrarAutorizacionConsultaRiesgoRequest req)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.Version))
            return BadRequest(new { error = "Falta la versión del texto de autorización." });

        // correlationId controlado por el servidor (mismo patrón que SolicitarCupo).
        var correlationId = HttpContext.Items["CorrelationId"]?.ToString() ?? HttpContext.TraceIdentifier;

        // El store se instancia con el XpayDbContext scoped (mismo patrón que las
        // primitivas dormidas M2.4b/M2.4c en sus tests). NO se registra en DI.
        var store = new CarteraAutorizacionConsultaRiesgoStore(db);
        var resultado = await store.RegistrarAceptacionAsync(
            idSolicitud, IdUsuarioActual, req.Version, correlationId, HttpContext.RequestAborted);

        return resultado switch
        {
            ResultadoRegistroAutorizacion.Registrada => Ok(new RegistrarAutorizacionConsultaRiesgoResponse(
                idSolicitud, CarteraAutorizacionConsultaRiesgoTextos.V1_Version, "registrada")),
            ResultadoRegistroAutorizacion.YaRegistrada => Ok(new RegistrarAutorizacionConsultaRiesgoResponse(
                idSolicitud, CarteraAutorizacionConsultaRiesgoTextos.V1_Version, "ya_registrada")),
            _ => BadRequest(new { error = "La solicitud no admite el registro de autorización en este momento." }),
        };
    }

    // ── USUARIO: Iniciar evaluación crediticia (M2.4d — trigger explícito) ─
    // Dispara el pipeline solicitud → consulta de riesgo → decisión →
    // materialización mediante el orquestador resume-aware. La idempotencia real
    // NO la aporta ningún header: es la transición durable
    // RECIBIDA→CONSULTANDO_RIESGO del servicio de consulta, el no-auto-retry tras
    // ENVIO_INCIERTO y los guards YaConsumido/YaDecidido/YaMaterializado
    // downstream. Por eso NO se exige Idempotency-Key (repetir la llamada es
    // seguro e idempotente). Con la DI actual la barrera de autorización es el
    // gate QA (AutorizacionConsultaRiesgoQaGate): sin configuración QA impide
    // alcanzar MiDecisor y el consentimiento durable capturado NO basta. Con
    // STOP_AFTER_CONSULTA activo el orquestador devuelve DetenidaTrasConsulta
    // (solicitud en EN_EVALUACION, sin decisión ni cupo).
    [Authorize(Policy = "KycAprobado")]
    [OperacionFinanciera]
    [CarteraPilotoOperacion]
    [HttpPost("solicitudes/{idSolicitud:long}/iniciar-evaluacion")]
    public async Task<IActionResult> IniciarEvaluacion(long idSolicitud)
    {
        var correlationId = HttpContext.Items["CorrelationId"]?.ToString() ?? HttpContext.TraceIdentifier;
        var idUsuario     = IdUsuarioActual;

        audit.LogSensitiveAction(HttpContext, "CARTERA_EVALUACION_INICIO",
            new { idSolicitud, idUsuario, correlationId });

        var r = await orchestrator.EvaluarAsync(idSolicitud, idUsuario, correlationId, HttpContext.RequestAborted);

        if (r.Resultado == OrquestacionEvaluacionEstado.NoEncontrada)
            return NotFound(new { error = "Solicitud no encontrada." });

        audit.LogSensitiveAction(HttpContext, "CARTERA_EVALUACION_RESULTADO",
            new { idSolicitud, idUsuario, resultado = r.Resultado.ToString(), estado = r.EstadoSolicitud, correlationId });

        var mensaje = MensajeIniciarEvaluacion(r);

        return Ok(new IniciarEvaluacionResponse(
            idSolicitud,
            r.EstadoSolicitud ?? CarteraSolicitudCupoEstados.Recibida,
            r.DecisionCrediticia ?? CarteraDecisionCrediticia.Pendiente,
            r.MontoAprobado,
            r.FechaDecision,
            r.RequiereRevisionManual,
            mensaje));
    }

    // Mensaje de IniciarEvaluacion por resultado del orquestador. Extraído
    // (XPAY-656) para poder probarlo sin construir el controller; mismo mapeo
    // que antes más DetenidaTrasConsulta.
    internal static string MensajeIniciarEvaluacion(OrquestacionEvaluacionResultado r) => r.Resultado switch
    {
        OrquestacionEvaluacionEstado.AutorizacionNoDisponible =>
            "No pudimos completar la evaluación. La solicitud requiere revisión.",
        OrquestacionEvaluacionEstado.DatosPersonaInsuficientes =>
            "No pudimos completar la evaluación con la información disponible. La solicitud requiere revisión.",
        OrquestacionEvaluacionEstado.RequiereReconciliacion =>
            "La evaluación quedó en un estado que requiere revisión.",
        // XPAY-656 — stop de orquestación: sin decisión crediticia ni cupo.
        OrquestacionEvaluacionEstado.DetenidaTrasConsulta =>
            "Evaluación detenida después de la consulta de riesgo y antes de la decisión crediticia.",
        _ when r.RequiereRevisionManual => "Tu solicitud pasó a revisión manual.",
        _ => "Evaluación procesada.",
    };

    // ── USUARIO: Estado de una solicitud de cupo (M2.4d) ──────────────────
    // Proyección segura: nunca expone provider raw, P0, score crudo,
    // resultado_tecnico, señal de suplantación ni correlación interna. La
    // decisión/monto sólo se exponen cuando ya hay una decisión final.
    [Authorize(Policy = "KycAprobado")]
    [HttpGet("solicitudes/{idSolicitud:long}")]
    public async Task<IActionResult> GetSolicitudEvaluacion(long idSolicitud)
    {
        var snap = await evaluacionReader.LeerAsync(idSolicitud, IdUsuarioActual, HttpContext.RequestAborted);
        if (snap is null)
            return NotFound(new { error = "Solicitud no encontrada." });

        var hayDecision      = snap.FechaDecision is not null;
        var decisionExpuesta = hayDecision ? snap.DecisionCrediticia : CarteraDecisionCrediticia.Pendiente;
        var montoExpuesto    = hayDecision ? snap.MontoAprobado : null;
        var requiereRevision = string.Equals(
            snap.EstadoSolicitud, CarteraSolicitudCupoEstados.PendienteRevisionManual, StringComparison.Ordinal);

        return Ok(new SolicitudEvaluacionEstadoResponse(
            snap.IdSolicitud, snap.EstadoSolicitud, decisionExpuesta, montoExpuesto, snap.FechaDecision, requiereRevision));
    }

    // ── ADMIN: Reconciliar una consulta de riesgo atascada (M2.4d — W2/W3) ─
    // Cierra fail-closed una solicitud en CONSULTANDO_RIESGO cuyo intento quedó
    // en PRE_CALL / ENVIO_INCIERTO tras un crash: estado → ERROR_PROVEEDOR,
    // intento → RESULTADO_INCIERTO. NUNCA vuelve a llamar a MiDecisor, no
    // reconstruye resultado, no hace retry. Idempotente. El actor / motivo /
    // correlación se registran vía AuditLogService (no hay columna durable
    // dedicada — gap conocido XPAY-204).
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    [OperacionFinanciera]
    [HttpPost("admin/solicitudes/{idSolicitud:long}/reconciliar-consulta-atascada")]
    public async Task<IActionResult> ReconciliarConsultaAtascada(
        long idSolicitud, [FromBody] ReconciliarConsultaAtascadaRequest req)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.MotivoOperativo))
            return BadRequest(new { error = "Falta el motivo operativo." });

        var motivo = req.MotivoOperativo.Trim();
        if (motivo.Length > 300) motivo = motivo[..300];

        var correlationId = HttpContext.Items["CorrelationId"]?.ToString() ?? HttpContext.TraceIdentifier;
        var adminId       = IdUsuarioActual;

        audit.LogSensitiveAction(HttpContext, "CARTERA_CONSULTA_RIESGO_RECONCILIACION_ATTEMPT",
            new { idSolicitud, adminId, motivo, correlationId });

        var resultado = await reconciliacion.ReconciliarConsultaAtascadaAsync(idSolicitud, HttpContext.RequestAborted);

        audit.LogSensitiveAction(HttpContext, "CARTERA_CONSULTA_RIESGO_RECONCILIACION_RESULTADO",
            new { idSolicitud, adminId, motivo, correlationId, resultado = resultado.ToString() });

        return resultado switch
        {
            ResultadoReconciliacionConsulta.Reconciliada => Ok(new ReconciliarConsultaAtascadaResponse(
                idSolicitud, CarteraSolicitudCupoEstados.ErrorProveedor, "reconciliada")),
            ResultadoReconciliacionConsulta.SolicitudYaCerrada => Ok(new ReconciliarConsultaAtascadaResponse(
                idSolicitud, CarteraSolicitudCupoEstados.ErrorProveedor, "solicitud_ya_cerrada")),
            _ => Conflict(new { error = "La solicitud no está en un estado reconciliable." }),
        };
    }

    // ── ADMIN: Ejecutar UN lote controlado del purge B4 (XPAY-213/214) ────
    // Política de retención XPAY-212 §Q.8: 5 años desde fecha_fin de cada
    // consulta, SCOPE_OPTION_C, MANUAL_REVIEW_HOLD=YES. El cutoff SIEMPRE se
    // deriva internamente (UTC now - 5 años calendario) — este endpoint NO
    // acepta ningún parámetro del cliente: no hay body, no se puede cambiar
    // duración/clock, no se puede saltar el hold, no se puede indicar
    // idSolicitud para evitar la selección de candidatos. Respuesta
    // EXCLUSIVAMENTE agregada — nunca expone idSolicitud/raw/score/documento/
    // comportamiento/dato del proveedor. IMPORTANTE (XPAY-214): este endpoint
    // queda implementado pero NO se invoca en este prompt.
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    [HttpPost("admin/purge-b4/ejecutar-lote")]
    public async Task<IActionResult> EjecutarLotePurgaB4()
    {
        var correlationId = HttpContext.Items["CorrelationId"]?.ToString() ?? HttpContext.TraceIdentifier;
        var adminId       = IdUsuarioActual;

        audit.LogSensitiveAction(HttpContext, "CARTERA_PURGE_B4_LOTE_ATTEMPT", new { adminId, correlationId });

        var resultado = await purgaB4BatchRunner.EjecutarLoteAsync(cancellationToken: HttpContext.RequestAborted);

        // XPAY-216 (P1-1) — el gate del batch runner ya bloqueó cualquier
        // lectura/escritura antes de este punto. 503 (no 200) para que el
        // caller nunca confunda "deshabilitado" con "se ejecutó y purgó 0
        // filas" — ambos tendrían Candidatos=0 en el cuerpo si se usara 200.
        if (resultado.Estado == CarteraPurgaB4EstadoEjecucion.Deshabilitado)
        {
            audit.LogSensitiveAction(HttpContext, "CARTERA_PURGE_B4_LOTE_DESHABILITADO", new { adminId, correlationId });
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                error   = "PURGE_B4_DISABLED",
                mensaje = "El purge B4 está deshabilitado (gate de configuración ausente o distinto de \"true\"). No se ejecutó ninguna lectura ni escritura.",
            });
        }

        audit.LogSensitiveAction(HttpContext, "CARTERA_PURGE_B4_LOTE_RESULTADO", new
        {
            adminId,
            correlationId,
            candidatos  = resultado.Candidatos,
            purgados    = resultado.Purgados,
            retenidos   = resultado.RetenidosPorRevisionManual,
            yaPurgados  = resultado.YaPurgados,
            noElegibles = resultado.NoElegibles,
            errores     = resultado.Errores,
            duracionMs  = resultado.Duracion.TotalMilliseconds,
        });

        return Ok(new PurgaB4LoteResponse(
            resultado.Candidatos,
            resultado.Purgados,
            resultado.RetenidosPorRevisionManual,
            resultado.YaPurgados,
            resultado.NoElegibles,
            resultado.Errores,
            resultado.Duracion.TotalMilliseconds));
    }

    // ── USUARIO: Simulador ────────────────────────────────────────────
    [HttpPost("simular")]
    public async Task<IActionResult> SimularUtilizacion([FromBody] SimularUtilizacionRequest req)
    {
        try { return Ok(await svc.SimularUtilizacionAsync(req, IdUsuarioActual)); }
        catch (KeyNotFoundException ex) { return NotFound(new { error = ex.Message }); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }
    }

    // ── USUARIO: Confirmación real de utilización (AVANCE_WALLET) ─────
    [Authorize(Policy = "KycAprobado")]
    [OperacionFinanciera]
    [HttpPost("confirmar-avance-wallet")]
    public async Task<IActionResult> ConfirmarAvanceWallet([FromBody] ConfirmarAvanceWalletRequest req)
    {
        // XPAY-712 - Idempotency-Key obligatoria (mismo patrón que QrController.Pagar).
        if (!TryGetIdempotencyKey(out var idempotencyKey, out var idempotencyError))
            return BadRequest(new { error = idempotencyError });

        try
        {
            var r = await svc.ConfirmarAvanceWalletAsync(req, IdUsuarioActual, idempotencyKey);
            if (r.Replayed)
                Response.Headers["Idempotent-Replayed"] = "true";
            return Ok(r.Data);
        }
        catch (CarteraPinException ex) { return RespuestaPinCartera(ex.Verificacion); }
        catch (IdempotencyConflictException ex) { return Conflict(new { error = ex.Message }); }
        catch (IdempotencyUnavailableException ex) { return StatusCode(503, new { error = ex.Message }); }
        catch (KeyNotFoundException ex) { return NotFound(new { error = ex.Message }); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { error = ex.Message }); }
    }

    // ── USUARIO: Mis créditos y pago manual de cuotas ──────────────────
    [Authorize(Policy = "KycAprobado")]
    [HttpGet("mis-creditos")]
    public async Task<IActionResult> GetMisCreditos()
        => Ok(await svc.GetMisCreditosAsync(IdUsuarioActual));

    [Authorize(Policy = "KycAprobado")]
    [HttpGet("mis-creditos/{idUtilizacion:long}/cuotas")]
    public async Task<IActionResult> GetCuotasCredito(long idUtilizacion)
    {
        try { return Ok(await svc.GetCuotasCreditoAsync(idUtilizacion, IdUsuarioActual)); }
        catch (KeyNotFoundException ex) { return NotFound(new { error = ex.Message }); }
    }

    [Authorize(Policy = "KycAprobado")]
    [OperacionFinanciera]
    [HttpPost("pagar-cuota-wallet")]
    public async Task<IActionResult> PagarCuotaWallet([FromBody] PagarCuotaWalletRequest req)
    {
        if (!TryGetIdempotencyKey(out var key, out var error)) return BadRequest(new { error });
        try
        {
            var result = await svc.PagarCuotaWalletAsync(req, IdUsuarioActual, key);
            if (result.Replayed) Response.Headers["Idempotent-Replayed"] = "true";
            return Ok(result.Data);
        }
        catch (CarteraPinException ex) { return RespuestaPinCartera(ex.Verificacion); }
        catch (IdempotencyConflictException ex) { return Conflict(new { error = ex.Message }); }
        catch (IdempotencyUnavailableException ex) { return StatusCode(503, new { error = ex.Message }); }
        catch (KeyNotFoundException ex) { return NotFound(new { error = ex.Message }); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { error = ex.Message }); }
    }

    [Authorize(Policy = "KycAprobado")]
    [HttpGet("pagos/intentos/{key:guid}")]
    public async Task<IActionResult> ObtenerIntentoPagoCuota(Guid key)
    {
        try
        {
            var data = await svc.ObtenerIntentoPagoCuotaAsync(IdUsuarioActual, key);
            return data is null ? NotFound(new { success = false, message = "No encontramos un pago confirmado con esta solicitud." })
                : Ok(new { success = true, data });
        }
        catch (ArgumentException ex) { return BadRequest(new { success = false, message = ex.Message }); }
        catch (IdempotencyUnavailableException ex) { return StatusCode(503, new { success = false, message = ex.Message }); }
    }

    private IActionResult RespuestaPinCartera(VerificacionPin v)
    {
        var (status, codigo, message) = v.Resultado switch
        {
            ResultadoPin.NoConfigurado => (428, "PIN_NO_CONFIGURADO", RequierePinTransaccionalAttribute.MensajeNoConfigurado),
            ResultadoPin.ActualizacionRequerida => (428, "PIN_ACTUALIZACION_REQUERIDA", RequierePinTransaccionalAttribute.MensajeActualizacion),
            ResultadoPin.Bloqueado => (423, "PIN_BLOQUEADO", RequierePinTransaccionalAttribute.MensajeBloqueado),
            ResultadoPin.CambiadoConcurrentemente => (400, "PIN_CAMBIADO", RequierePinTransaccionalAttribute.MensajeCambiado),
            ResultadoPin.FormatoInvalido => (400, "PIN_REQUERIDO", RequierePinTransaccionalAttribute.MensajeRequerido),
            _ => (400, "PIN_INCORRECTO", $"PIN incorrecto. Te quedan {v.IntentosRestantes} intento(s)."),
        };
        return StatusCode(status, new { success = false, codigo, message, intentosRestantes = v.IntentosRestantes });
    }

    // ── USUARIO: Compra QR con Cupo Ordinario ──────────────────────────
    [Authorize(Policy = "KycAprobado")]
    [OperacionFinanciera]
    [HttpPost("pagar-qr-con-cupo")]
    public async Task<IActionResult> PagarQrConCupo([FromBody] PagarQrConCupoRequest req)
    {
        if (!TryGetIdempotencyKey(out var key, out var error)) return BadRequest(new { error });
        try
        {
            var result = await svc.PagarQrConCupoAsync(req, IdUsuarioActual, key);
            if (result.Replayed) Response.Headers["Idempotent-Replayed"] = "true";
            return Ok(result.Data);
        }
        catch (CarteraPinException ex) { return RespuestaPinCartera(ex.Verificacion); }
        catch (IdempotencyConflictException ex) { return Conflict(new { error = ex.Message }); }
        catch (IdempotencyUnavailableException ex) { return StatusCode(503, new { error = ex.Message }); }
        catch (KeyNotFoundException ex) { return NotFound(new { error = ex.Message }); }
        catch (ArgumentException ex) { return BadRequest(new { error = ex.Message }); }
        catch (InvalidOperationException ex) { return BadRequest(new { error = ex.Message }); }
    }

    [Authorize(Policy = "KycAprobado")]
    [HttpGet("avances/intentos/{key:guid}")]
    public async Task<IActionResult> ObtenerIntentoAvanceWallet(Guid key)
    {
        try
        {
            var data = await svc.ObtenerIntentoAvanceWalletAsync(IdUsuarioActual, key);
            return data is null ? NotFound(new { success = false, message = "Desembolso no encontrado." }) : Ok(new { success = true, data });
        }
        catch (ArgumentException ex) { return BadRequest(new { success = false, message = ex.Message }); }
        catch (IdempotencyUnavailableException ex) { return StatusCode(503, new { success = false, message = ex.Message }); }
    }

    [Authorize(Policy = "KycAprobado")]
    [HttpGet("qr/intentos/{key:guid}")]
    public async Task<IActionResult> ObtenerIntentoCompraQrCupo(Guid key)
    {
        try
        {
            var data = await svc.ObtenerIntentoCompraQrCupoAsync(IdUsuarioActual, key);
            return data is null ? NotFound(new { success = false, message = "Compra no encontrada." }) : Ok(new { success = true, data });
        }
        catch (ArgumentException ex) { return BadRequest(new { success = false, message = ex.Message }); }
        catch (IdempotencyUnavailableException ex) { return StatusCode(503, new { success = false, message = ex.Message }); }
    }

    // ── CUALQUIER ROL AUTENTICADO: Parámetros públicos ────────────────
    [HttpGet("parametros/{tipo}")]
    public async Task<IActionResult> GetParametroPublico(string tipo)
    {
        var param = await svc.GetParametroByTipoAsync(tipo.ToUpperInvariant());
        return param is null ? NotFound() : Ok(param);
    }
}
