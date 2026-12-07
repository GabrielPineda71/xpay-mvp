using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xpay.Api.Common;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Services;

namespace Xpay.Api.Controllers;

[ApiController]
public class BrebController : ControllerBase
{
    private readonly BrebService             _breb;
    private readonly AuditLogService         _audit;
    private readonly IConfiguration          _config;
    private readonly ComercioScopeService    _scope;
    // XPAY-372 — separado de BrebService a propósito (ver
    // CuentaOperativaService: sin dependencia de XpayDbContext).
    private readonly CuentaOperativaService  _cuentaOperativa;
    // XPAY-373 — flujo REAL de Payment Bre-B (separado de BrebService, que
    // sigue siendo el flujo simulado — ver comentario de clase en
    // BrebPaymentService.cs).
    private readonly BrebPaymentService      _brebPayment;

    public BrebController(
        BrebService breb, AuditLogService audit, IConfiguration config, ComercioScopeService scope,
        CuentaOperativaService cuentaOperativa, BrebPaymentService brebPayment)
    {
        _breb            = breb;
        _audit           = audit;
        _config          = config;
        _scope           = scope;
        _cuentaOperativa = cuentaOperativa;
        _brebPayment     = brebPayment;
    }

    // KYC-GATING-001 / BREB-COMERCIO-IDOR-FIX-001: valida que el idComercio
    // solicitado esté dentro del scope operativo del usuario autenticado —
    // solo cuando el caller tiene rol COMERCIO. ADMIN_XPAY/SUPERUSUARIO
    // preservan su alcance administrativo actual sobre cualquier comercio
    // (no tienen fila propia en ComercioUsuarios, así que aplicarles el
    // mismo check los bloquearía incorrectamente — comportamiento actual
    // preservado a propósito, no una omisión).
    // P0-A: `permiso` (p. ej. PuedeEnviarBreb) se exige además del comercio,
    // con el mismo alcance que el check de scope (solo rol COMERCIO).
    private async Task<IActionResult?> ValidarScopeComercioAsync(
        long idUsuario, long idComercio, Func<ComercioScope, bool>? permiso = null)
    {
        if (!User.IsInRole("COMERCIO")) return null;
        try
        {
            var scope = await _scope.RequireScopeForComercioAsync(idUsuario, idComercio);
            return permiso is null || permiso(scope) ? null : Forbid();
        }
        catch (UnauthorizedAccessException) { return Forbid(); }
    }

    private bool TryGetIdPersona(out long id) =>
        long.TryParse(User.FindFirst("idPersona")?.Value, out id) && id > 0;

    private bool TryGetIdUsuario(out long id) =>
        long.TryParse(User.FindFirst("idUsuario")?.Value, out id) && id > 0;

    // ──────────────────────────────────────────────────────────────────────
    // GET /api/passport/health-config
    // Sólo admin. Confirma presencia de variables, nunca devuelve valores.
    // ──────────────────────────────────────────────────────────────────────
    [HttpGet("api/passport/health-config")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    public IActionResult PassportHealthConfig()
    {
        var result = _breb.GetHealthConfig(_config);
        return Ok(new { success = true, data = result });
    }

    // ──────────────────────────────────────────────────────────────────────
    // GET /api/breb/mi-llave
    // Usuario autenticado — devuelve llave propia (USUARIO context).
    // ──────────────────────────────────────────────────────────────────────
    [HttpGet("api/breb/mi-llave")]
    [Authorize]
    [Authorize(Policy = "KycAprobado")]
    public async Task<IActionResult> GetMiLlave()
    {
        if (!TryGetIdPersona(out var idPersona))
            return Unauthorized(new { success = false, message = "Token inválido." });
        try
        {
            var llave = await _breb.GetMiLlaveAsync(idPersona);
            return Ok(new { success = true, data = llave });
        }
        catch (InvalidOperationException ex)
        { return BadRequest(new { success = false, message = ex.Message }); }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // POST /api/breb/mi-llave
    // Usuario autenticado — registra o reemplaza llave propia (USUARIO).
    // Validaciones: formato, no duplicar llave ajena, hash en DB.
    // ──────────────────────────────────────────────────────────────────────
    [OperacionFinanciera]
    [HttpPost("api/breb/mi-llave")]
    [Authorize]
    [Authorize(Policy = "KycAprobado")]
    public async Task<IActionResult> RegistrarMiLlave([FromBody] RegistrarLlaveRequest request)
    {
        if (!TryGetIdPersona(out var idPersona) || !TryGetIdUsuario(out var idUsuario))
            return Unauthorized(new { success = false, message = "Token inválido." });

        _audit.LogSensitiveAction(HttpContext, "BREB_LLAVE_REGISTRO_ATTEMPT",
            new { idUsuario, keyType = request.KeyType });
        try
        {
            var llave = await _breb.RegistrarLlaveAsync(idPersona, idUsuario, request);
            _audit.LogSensitiveAction(HttpContext, "BREB_LLAVE_REGISTRO_OK",
                new { idUsuario, idBrebLlave = llave.IdBrebLlave });
            return Ok(new { success = true, data = llave });
        }
        catch (InvalidOperationException ex)
        { return BadRequest(new { success = false, message = ex.Message }); }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno registrando llave." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // POST /api/breb/mi-llave/resolver
    // XPAY-371 — usuario autenticado, resolución REAL vía Passport
    // (IPassportKeyClient.ResolveKeyAsync) de la llave ACTIVA de su propia
    // Wallet. El body sólo reconfirma el valor ya registrado (validado
    // contra el hash almacenado antes de llamar a Passport — ver
    // BrebKeyResolutionRequestBuilder) — nunca acepta una llave/destino
    // distinto. Distinto e independiente de
    // POST /api/breb/admin/simular-validacion-llave (que se preserva sin
    // cambios para QA/demo).
    // ──────────────────────────────────────────────────────────────────────
    [OperacionFinanciera]
    [HttpPost("api/breb/mi-llave/resolver")]
    [Authorize]
    [Authorize(Policy = "KycAprobado")]
    public async Task<IActionResult> ResolverMiLlave([FromBody] ResolverLlaveRequest request)
    {
        if (!TryGetIdPersona(out var idPersona) || !TryGetIdUsuario(out var idUsuario))
            return Unauthorized(new { success = false, message = "Token inválido." });

        _audit.LogSensitiveAction(HttpContext, "BREB_LLAVE_RESOLVER_ATTEMPT", new { idUsuario });
        try
        {
            var resultado = await _breb.ResolverMiLlaveAsync(idPersona, idUsuario, request);
            _audit.LogSensitiveAction(HttpContext, "BREB_LLAVE_RESOLVER_OK",
                new { idUsuario, idBrebLlave = resultado.IdBrebLlave });
            return Ok(new { success = true, data = resultado });
        }
        catch (InvalidOperationException ex)
        {
            _audit.LogSensitiveAction(HttpContext, "BREB_LLAVE_RESOLVER_RECHAZADO", new { idUsuario, motivo = ex.Message });
            return BadRequest(new { success = false, message = ex.Message });
        }
        // Xpay.Api.Integrations.Passport.PassportException (configuración,
        // transporte/timeout, autenticación, protocolo) — Message ya está
        // saneado por diseño en toda la jerarquía (ver PassportExceptions.cs);
        // seguro de devolver tal cual, nunca incluye body/tokens/PII.
        catch (Xpay.Api.Integrations.Passport.PassportException ex)
        {
            _audit.LogSensitiveAction(HttpContext, "BREB_LLAVE_RESOLVER_PASSPORT_ERROR",
                new { idUsuario, tipo = ex.GetType().Name });
            var message = ex.Message;
            if (ex is Xpay.Api.Integrations.Passport.PassportAuthenticationException authError)
            {
                if (authError.SupportReference is { } reference)
                    message += $" Referencia de Passport {reference}.";
                if (authError.OAuthErrorCode is { } code)
                    message += $" Código OAuth {code}.";
            }
            return StatusCode(502, new { success = false, message });
        }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno resolviendo la llave." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // GET /api/breb/mi-llave/comercio?idComercio={id}
    // COMERCIO o ADMIN — llave Bre-B del comercio.
    // ──────────────────────────────────────────────────────────────────────
    [HttpGet("api/breb/mi-llave/comercio")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO,COMERCIO")]
    public async Task<IActionResult> GetLlaveComercio([FromQuery] long idComercio)
    {
        if (idComercio <= 0)
            return BadRequest(new { success = false, message = "idComercio inválido." });
        if (!TryGetIdUsuario(out var idUsuario))
            return Unauthorized(new { success = false, message = "Token inválido." });
        if (await ValidarScopeComercioAsync(idUsuario, idComercio) is { } denied)
            return denied;
        try
        {
            var llave = await _breb.GetLlaveComercioAsync(idComercio);
            return Ok(new { success = true, data = llave });
        }
        catch (InvalidOperationException ex)
        { return BadRequest(new { success = false, message = ex.Message }); }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // POST /api/breb/mi-llave/comercio
    // COMERCIO o ADMIN — registra llave para el comercio.
    // ──────────────────────────────────────────────────────────────────────
    [OperacionFinanciera]
    [HttpPost("api/breb/mi-llave/comercio")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO,COMERCIO")]
    public async Task<IActionResult> RegistrarLlaveComercio([FromBody] RegistrarLlaveRequest request)
    {
        if (!TryGetIdUsuario(out var idUsuario))
            return Unauthorized(new { success = false, message = "Token inválido." });
        if (request.IdComercio is null or <= 0)
            return BadRequest(new { success = false, message = "idComercio requerido para contexto COMERCIO." });
        if (await ValidarScopeComercioAsync(idUsuario, request.IdComercio.Value, s => s.PuedeEnviarBreb) is { } denied)
            return denied;

        _audit.LogSensitiveAction(HttpContext, "BREB_LLAVE_COMERCIO_REGISTRO_ATTEMPT",
            new { idUsuario, idComercio = request.IdComercio, keyType = request.KeyType });
        try
        {
            var llave = await _breb.RegistrarLlaveComercioAsync(request.IdComercio.Value, idUsuario, request);
            _audit.LogSensitiveAction(HttpContext, "BREB_LLAVE_COMERCIO_REGISTRO_OK",
                new { idComercio = request.IdComercio, idBrebLlave = llave.IdBrebLlave });
            return Ok(new { success = true, data = llave });
        }
        catch (InvalidOperationException ex)
        { return BadRequest(new { success = false, message = ex.Message }); }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno registrando llave comercio." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // GET /api/breb/admin/cuenta-operativa
    // XPAY-372 — Sólo ADMIN_XPAY/SUPERUSUARIO. account_id se obtiene
    // EXCLUSIVAMENTE server-side desde configuración (nunca del request) —
    // consulta real Passport (RetrieveAccountAsync) vía CuentaOperativaService.
    // NO crea/modifica nada — read-only. La cuenta operativa es de XPAY, no
    // de ningún usuario individual — este endpoint nunca acepta un
    // identificador de wallet/usuario como parámetro.
    // ──────────────────────────────────────────────────────────────────────
    [HttpGet("api/breb/admin/cuenta-operativa")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    public async Task<IActionResult> GetCuentaOperativa()
    {
        try
        {
            var resultado = await _cuentaOperativa.ObtenerCuentaOperativaAsync();
            return Ok(new { success = true, data = resultado });
        }
        catch (Xpay.Api.Integrations.Passport.PassportException ex)
        {
            _audit.LogSensitiveAction(HttpContext, "CUENTA_OPERATIVA_CONSULTA_ERROR", new { tipo = ex.GetType().Name });
            return StatusCode(502, new { success = false, message = ex.Message });
        }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno consultando la cuenta operativa." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // GET /api/breb/admin/retiros
    // Solo ADMIN_XPAY/SUPERUSUARIO. Lista todos los retiros Bre-B.
    // ──────────────────────────────────────────────────────────────────────
    [HttpGet("api/breb/admin/retiros")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    public async Task<IActionResult> GetAdminRetiros()
    {
        try
        {
            var retiros = await _breb.GetAdminRetirosAsync();
            return Ok(new { success = true, data = retiros });
        }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // GET /api/breb/admin/retiros/envio-incierto
    // P0 J.1 - SOLO LECTURA. Retiros reales que requieren revisión humana:
    // ENVIADO_PASSPORT, sin payment_id y con más de 2 h desde el envío (fondos
    // retenidos). La selección vive en BrebPaymentService. No resuelve, no
    // libera, no llama a Passport. Operación real: sin [SoloAmbienteNoProductivo].
    // ──────────────────────────────────────────────────────────────────────
    [HttpGet("api/breb/admin/retiros/envio-incierto")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    public async Task<IActionResult> ListarEnviosInciertos()
    {
        try
        {
            var data = await _brebPayment.ListarEnviosInciertosSinPaymentIdAsync();
            return Ok(new { success = true, data });
        }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // POST /api/breb/admin/retiros/{id}/resolver-envio-incierto/rechazo-confirmado
    // P0 J.3 - decisión operativa privilegiada: el admin certifica evidencia
    // FIRME de Passport de que el pago no existe. Libera el Held (ver
    // BrebPaymentService.ResolverRechazoConfirmadoAsync). Operación real.
    // ──────────────────────────────────────────────────────────────────────
    [OperacionFinanciera]
    [HttpPost("api/breb/admin/retiros/{id:long}/resolver-envio-incierto/rechazo-confirmado")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    public async Task<IActionResult> ResolverRechazoConfirmado(long id, [FromBody] ResolverRechazoConfirmadoRequest request)
    {
        if (!TryGetIdUsuario(out var adminId))
            return Unauthorized(new { success = false, message = "Token inválido." });

        _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_RECHAZO_CONFIRMADO_ATTEMPT",
            new { idBrebRetiro = id, adminId, evidenciaLongitud = request?.Evidencia?.Trim().Length ?? 0 });
        try
        {
            var retiro = await _brebPayment.ResolverRechazoConfirmadoAsync(id, request?.Evidencia, adminId);
            _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_RECHAZO_CONFIRMADO_OK",
                new { idBrebRetiro = id, adminId, estado = retiro.Estado });
            return Ok(new { success = true, data = ToRetiroRealResponse(retiro) });
        }
        catch (KeyNotFoundException ex)
        { return NotFound(new { success = false, message = ex.Message }); }
        catch (InvalidOperationException ex)
        {
            _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_RECHAZO_CONFIRMADO_RECHAZADO",
                new { idBrebRetiro = id, adminId, motivo = ex.Message });
            return BadRequest(new { success = false, message = ex.Message });
        }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // POST /api/breb/admin/retiros/{id}/liberar-pendiente-envio
    // P0 J.6 - libera un retiro huérfano PENDIENTE_ENVIO_PASSPORT (> 15 min),
    // que nunca llegó a Passport (ver LiberarPendienteEnvioHuerfanoAsync).
    // Operación real: sin frontera de ambiente no productivo.
    // ──────────────────────────────────────────────────────────────────────
    [OperacionFinanciera]
    [HttpPost("api/breb/admin/retiros/{id:long}/liberar-pendiente-envio")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    public async Task<IActionResult> LiberarPendienteEnvio(long id)
    {
        if (!TryGetIdUsuario(out var adminId))
            return Unauthorized(new { success = false, message = "Token inválido." });

        _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_ORPHAN_LIBERAR_ATTEMPT", new { idBrebRetiro = id, adminId });
        try
        {
            var retiro = await _brebPayment.LiberarPendienteEnvioHuerfanoAsync(id, adminId);
            _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_ORPHAN_LIBERAR_OK",
                new { idBrebRetiro = id, adminId, estado = retiro.Estado });
            return Ok(new { success = true, data = ToRetiroRealResponse(retiro) });
        }
        catch (KeyNotFoundException ex)
        { return NotFound(new { success = false, message = ex.Message }); }
        catch (InvalidOperationException ex)
        {
            _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_ORPHAN_LIBERAR_RECHAZADO",
                new { idBrebRetiro = id, adminId, motivo = ex.Message });
            return BadRequest(new { success = false, message = ex.Message });
        }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // POST /api/breb/admin/retiros/{id}/confirmar
    // CREADO → CONFIRMADO. Descuenta saldo y crea ledger DR 210101 / CR 210204.
    // ──────────────────────────────────────────────────────────────────────
    [OperacionFinanciera]
    [HttpPost("api/breb/admin/retiros/{id:long}/confirmar")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    // XPAY-717 - flujo simulado (solo CREADO): inexistente (404) en ambiente productivo.
    [SoloAmbienteNoProductivo]
    public async Task<IActionResult> ConfirmarRetiro(long id)
    {
        if (!TryGetIdUsuario(out var adminId))
            return Unauthorized(new { success = false, message = "Token inválido." });

        _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_CONFIRMAR_ATTEMPT", new { idBrebRetiro = id, adminId });
        try
        {
            var msg = await _breb.ConfirmarRetiroAsync(id, adminId);
            _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_CONFIRMAR_OK", new { idBrebRetiro = id });
            return Ok(new { success = true, message = msg });
        }
        catch (InvalidOperationException ex)
        { return BadRequest(new { success = false, message = ex.Message }); }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno confirmando retiro." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // POST /api/breb/admin/retiros/{id}/liquidar
    // CONFIRMADO → LIQUIDADO. Crea ledger DR 210204 / CR 110102.
    // ──────────────────────────────────────────────────────────────────────
    [OperacionFinanciera]
    [HttpPost("api/breb/admin/retiros/{id:long}/liquidar")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    // XPAY-717 - flujo simulado (solo CONFIRMADO): inexistente (404) en ambiente productivo.
    [SoloAmbienteNoProductivo]
    public async Task<IActionResult> LiquidarRetiro(long id)
    {
        if (!TryGetIdUsuario(out var adminId))
            return Unauthorized(new { success = false, message = "Token inválido." });

        _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_LIQUIDAR_ATTEMPT", new { idBrebRetiro = id, adminId });
        try
        {
            var msg = await _breb.LiquidarRetiroAsync(id, adminId);
            _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_LIQUIDAR_OK", new { idBrebRetiro = id });
            return Ok(new { success = true, message = msg });
        }
        catch (InvalidOperationException ex)
        { return BadRequest(new { success = false, message = ex.Message }); }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno liquidando retiro." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // POST /api/breb/admin/retiros/{id}/rechazar
    // CREADO → RECHAZADO (sin ledger) o CONFIRMADO → RECHAZADO (reverso ledger).
    // ──────────────────────────────────────────────────────────────────────
    [OperacionFinanciera]
    [HttpPost("api/breb/admin/retiros/{id:long}/rechazar")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    // XPAY-717 - flujo simulado (solo CREADO/CONFIRMADO): inexistente (404) en ambiente productivo.
    [SoloAmbienteNoProductivo]
    public async Task<IActionResult> RechazarRetiro(long id, [FromBody] RechazarRetiroRequest request)
    {
        if (!TryGetIdUsuario(out var adminId))
            return Unauthorized(new { success = false, message = "Token inválido." });

        _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_RECHAZAR_ATTEMPT", new { idBrebRetiro = id, adminId });
        try
        {
            var msg = await _breb.RechazarRetiroAsync(id, request.Motivo, adminId);
            _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_RECHAZAR_OK", new { idBrebRetiro = id });
            return Ok(new { success = true, message = msg });
        }
        catch (InvalidOperationException ex)
        { return BadRequest(new { success = false, message = ex.Message }); }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno rechazando retiro." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // GET /api/breb/admin/llaves
    // Solo ADMIN_XPAY/SUPERUSUARIO. Lista todas las llaves Bre-B.
    // No devuelve keyValueHash, keyValueEncrypted ni datos sensibles.
    // ──────────────────────────────────────────────────────────────────────
    [HttpGet("api/breb/admin/llaves")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    public async Task<IActionResult> GetAdminLlaves()
    {
        try
        {
            var llaves = await _breb.GetAdminLlavesAsync();
            return Ok(new { success = true, data = llaves });
        }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // POST /api/breb/admin/simular-validacion-llave
    // Solo ADMIN_XPAY/SUPERUSUARIO. QA only.
    // Marca llave como VALIDADA o RECHAZADA sin llamar Passport real.
    // ──────────────────────────────────────────────────────────────────────
    [OperacionFinanciera]
    [HttpPost("api/breb/admin/simular-validacion-llave")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    // XPAY-717 - validación simulada sin Passport: inexistente (404) en ambiente productivo.
    [SoloAmbienteNoProductivo]
    public async Task<IActionResult> SimularValidacionLlave([FromBody] SimularValidacionLlaveRequest request)
    {
        if (!TryGetIdUsuario(out var idUsuario))
            return Unauthorized(new { success = false, message = "Token inválido." });

        _audit.LogSensitiveAction(HttpContext, "BREB_VALIDACION_SIMULADA_ATTEMPT",
            new { idUsuario, idBrebLlave = request.IdBrebLlave, estado = request.Estado });
        try
        {
            var msg = await _breb.SimularValidacionAsync(request, idUsuario);
            _audit.LogSensitiveAction(HttpContext, "BREB_VALIDACION_SIMULADA_OK",
                new { idBrebLlave = request.IdBrebLlave, estado = request.Estado });
            return Ok(new { success = true, message = msg });
        }
        catch (InvalidOperationException ex)
        { return BadRequest(new { success = false, message = ex.Message }); }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno simulando validación." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // GET /api/breb/mis-retiros
    // Usuario autenticado — lista retiros propios (USUARIO context).
    // ──────────────────────────────────────────────────────────────────────
    [HttpGet("api/breb/mis-retiros")]
    [Authorize]
    [Authorize(Policy = "KycAprobado")]
    public async Task<IActionResult> GetMisRetiros()
    {
        if (!TryGetIdPersona(out var idPersona))
            return Unauthorized(new { success = false, message = "Token inválido." });
        try
        {
            var retiros = await _breb.GetMisRetirosAsync(idPersona);
            return Ok(new { success = true, data = retiros });
        }
        catch (InvalidOperationException ex)
        { return BadRequest(new { success = false, message = ex.Message }); }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // GET /api/breb/mis-retiros/comercio?idComercio={id}
    // COMERCIO o ADMIN — lista retiros del comercio.
    // ──────────────────────────────────────────────────────────────────────
    [HttpGet("api/breb/mis-retiros/comercio")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO,COMERCIO")]
    public async Task<IActionResult> GetRetirosComercio([FromQuery] long idComercio)
    {
        if (idComercio <= 0)
            return BadRequest(new { success = false, message = "idComercio inválido." });
        if (!TryGetIdUsuario(out var idUsuario))
            return Unauthorized(new { success = false, message = "Token inválido." });
        if (await ValidarScopeComercioAsync(idUsuario, idComercio) is { } denied)
            return denied;
        try
        {
            var retiros = await _breb.GetRetirosComercioAsync(idComercio);
            return Ok(new { success = true, data = retiros });
        }
        catch (InvalidOperationException ex)
        { return BadRequest(new { success = false, message = ex.Message }); }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // POST /api/breb/retiros/simular
    // KYC-GATING-001: separado del endpoint COMERCIO (antes una sola action
    // ramificaba por request.IdComercio) para poder exigir identidad
    // verificada exclusivamente en el contexto USUARIO sin bloquear COMERCIO,
    // que tiene sus propias reglas de autorización. Ruta sin cambios —
    // mismo contrato ya consumido por UserWalletPage.tsx.
    // Usuario final autenticado — crea retiro simulado propio.
    // En Fase 64: CREADO, sin tocar ledger ni saldo.
    // En Fase 65: llamará Passport real, moverá saldo transaccionalmente.
    // ──────────────────────────────────────────────────────────────────────
    [OperacionFinanciera]
    [HttpPost("api/breb/retiros/simular")]
    [Authorize]
    [Authorize(Policy = "KycAprobado")]
    // XPAY-717 - retiro simulado (CREADO, sin Passport): inexistente (404) en ambiente productivo.
    [SoloAmbienteNoProductivo]
    public async Task<IActionResult> SimularRetiro([FromBody] SimularRetiroRequest request)
    {
        if (!TryGetIdPersona(out var idPersona) || !TryGetIdUsuario(out var idUsuario))
            return Unauthorized(new { success = false, message = "Token inválido." });

        _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_SIMULAR_ATTEMPT",
            new { idUsuario, valor = request.Valor });
        try
        {
            var retiro = await _breb.SimularRetiroAsync(idPersona, idUsuario, request);
            _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_SIMULAR_OK",
                new { idUsuario, idBrebRetiro = retiro.IdBrebRetiro, estado = retiro.Estado });
            return Ok(new { success = true, data = retiro });
        }
        catch (InvalidOperationException ex)
        { return BadRequest(new { success = false, message = ex.Message }); }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno creando retiro." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // POST /api/breb/retiros/simular/comercio
    // KYC-GATING-001: nueva ruta — mismo patrón ya usado en este controller
    // para separar USUARIO/COMERCIO (mi-llave/comercio, mis-retiros/comercio).
    // COMERCIO o ADMIN — crea retiro simulado del comercio. Sin KycAprobado:
    // la identidad de persona natural verificada vía Veriff no aplica al
    // onboarding/KYB de un comercio (alcance futuro separado).
    // ──────────────────────────────────────────────────────────────────────
    [OperacionFinanciera]
    [HttpPost("api/breb/retiros/simular/comercio")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO,COMERCIO")]
    // XPAY-717 - retiro simulado (CREADO, sin Passport): inexistente (404) en ambiente productivo.
    [SoloAmbienteNoProductivo]
    public async Task<IActionResult> SimularRetiroComercio([FromBody] SimularRetiroRequest request)
    {
        if (!TryGetIdUsuario(out var idUsuario))
            return Unauthorized(new { success = false, message = "Token inválido." });
        if (request.IdComercio is null or <= 0)
            return BadRequest(new { success = false, message = "idComercio requerido para contexto COMERCIO." });
        if (await ValidarScopeComercioAsync(idUsuario, request.IdComercio.Value, s => s.PuedeEnviarBreb) is { } denied)
            return denied;

        _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_SIMULAR_COMERCIO_ATTEMPT",
            new { idUsuario, valor = request.Valor, idComercio = request.IdComercio });
        try
        {
            var retiro = await _breb.SimularRetiroComercioAsync(request.IdComercio!.Value, idUsuario, request);
            _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_SIMULAR_COMERCIO_OK",
                new { idUsuario, idBrebRetiro = retiro.IdBrebRetiro, estado = retiro.Estado });
            return Ok(new { success = true, data = retiro });
        }
        catch (InvalidOperationException ex)
        { return BadRequest(new { success = false, message = ex.Message }); }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno creando retiro." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // POST /api/breb/retiros/real
    // XPAY-373 — usuario autenticado, retiro REAL (dinero real de la
    // cuenta operativa QA XPAY). SIEMPRE usa la llave activa REALMENTE
    // resuelta (WasResolvedByPassport) de la Wallet del usuario autenticado
    // — jamás una llave/cuenta/monto arbitrario del request (el único
    // campo del body es Monto). Reserva Wallet + intento de envío a
    // Passport encadenados: si la reserva falla (saldo insuficiente, llave
    // no resuelta, resolución vencida), nunca se intenta contactar
    // Passport.
    // ──────────────────────────────────────────────────────────────────────
    [OperacionFinanciera]
    [RequiereContactosVerificados]
    [RequierePinTransaccional]
    [HttpPost("api/breb/retiros/real")]
    [Authorize]
    [Authorize(Policy = "KycAprobado")]
    public async Task<IActionResult> SolicitarRetiroReal([FromBody] SolicitarRetiroRealRequest request)
    {
        if (!TryGetIdPersona(out var idPersona) || !TryGetIdUsuario(out var idUsuario))
            return Unauthorized(new { success = false, message = "Token inválido." });
        if (!Request.Headers.TryGetValue("Idempotency-Key", out var keys) || keys.Count != 1
            || !Guid.TryParse(keys[0], out var idempotencyKey) || idempotencyKey == Guid.Empty)
            return BadRequest(new { success = false, message = "Idempotency-Key debe ser un identificador válido." });

        _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_REAL_ATTEMPT", new { idUsuario, monto = request.Monto });
        try
        {
            var resultado = await _brebPayment.SolicitarRetiroRealAsync(idPersona, idUsuario, request.Monto, idempotencyKey);
            var retiro = resultado.Data;
            if (resultado.Replayed)
            {
                Response.Headers["Idempotent-Replayed"] = "true";
                return Ok(new { success = true, data = ToRetiroRealResponse(retiro) });
            }
            // Preserve only the committed reservation on an unknown outcome.
            // The sender can mutate this tracked entity before a status commit
            // fails; never report that uncommitted terminal state as success.
            var reservaConfirmada = ToRetiroRealResponse(retiro);
            try
            {
                retiro = await _brebPayment.EnviarPaymentAsync(retiro.IdBrebRetiro);
            }
            catch (Exception exEnvio)
            {
                // La reserva YA quedó persistida — EnviarPaymentAsync ya
                // maneja internamente fallo local (libera) vs. incierto
                // (deja ENVIADO_PASSPORT). Si esta llamada en sí lanza
                // (p.ej. una excepción no contemplada), se informa al
                // usuario que el retiro quedó creado pero debe consultarse
                // su estado — nunca se oculta el retiro ya persistido.
                _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_REAL_ENVIO_ERROR",
                    new { idUsuario, idBrebRetiro = retiro.IdBrebRetiro, tipo = exEnvio.GetType().Name });
                return Ok(new { success = true, data = reservaConfirmada, warning = "El retiro se creó pero su envío a Passport no pudo confirmarse; consulta su estado." });
            }

            _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_REAL_OK",
                new { idUsuario, idBrebRetiro = retiro.IdBrebRetiro, estado = retiro.Estado });
            return Ok(new { success = true, data = ToRetiroRealResponse(retiro) });
        }
        catch (IdempotencyConflictException ex)
        { return Conflict(new { success = false, message = ex.Message }); }
        catch (IdempotencyUnavailableException ex)
        { return StatusCode(503, new { success = false, message = ex.Message }); }
        catch (ArgumentException ex)
        { return BadRequest(new { success = false, message = ex.Message }); }
        catch (BrebPaymentRequestBuilder.ResolutionExpiradaException ex)
        { return BadRequest(new { success = false, codigo = "RESOLUCION_VENCIDA", message = ex.Message }); }
        catch (Xpay.Api.Exceptions.OperacionFinancieraBloqueadaException ex)
        {
            // Piloto PROD — pausa/configuración → 503; tope o límite diario XPAY → 400.
            var accion = ex.Motivo == MotivoBloqueoFinanciero.LimiteDiarioXpay
                ? "BREB_RETIRO_REAL_BLOQUEADO_LIMITE_DIARIO_XPAY"
                : ex.EsLimite ? "BREB_RETIRO_REAL_BLOQUEADO_TOPE_OPERACION" : "BREB_RETIRO_REAL_BLOQUEADO_CONTROL";
            _audit.LogSensitiveAction(HttpContext, accion, new { idUsuario, motivo = ex.Motivo.ToString() });
            return ex.EsLimite
                ? BadRequest(new { success = false, message = ex.Message })
                : StatusCode(503, new { success = false, message = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_REAL_RECHAZADO", new { idUsuario, motivo = ex.Message });
            return BadRequest(new { success = false, message = ex.Message });
        }
        catch (Xpay.Api.Integrations.Passport.PassportException ex)
        {
            _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_REAL_PASSPORT_ERROR", new { idUsuario, tipo = ex.GetType().Name });
            return StatusCode(502, new { success = false, message = ex.Message });
        }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno creando el retiro real." }); }
    }

    // Recuperar una intención después de un corte solo lee estado local.
    // No requiere repetir PIN ni contactar al banco y no depende de que la
    // llave siga vigente. Clave y recurso siempre pertenecen al actor actual.
    [HttpGet("api/breb/retiros/real/intentos/{idempotencyKey:guid}")]
    [Authorize]
    [Authorize(Policy = "KycAprobado")]
    public async Task<IActionResult> GetIntentoRetiroReal(Guid idempotencyKey)
    {
        if (!TryGetIdPersona(out var idPersona) || !TryGetIdUsuario(out var idUsuario))
            return Unauthorized(new { success = false, message = "Token inválido." });
        try
        {
            var retiro = await _brebPayment.ObtenerIntentoPropioAsync(idPersona, idUsuario, idempotencyKey, HttpContext.RequestAborted);
            return retiro is null ? NotFound(new { success = false, message = "Retiro no encontrado." })
                : Ok(new { success = true, data = ToRetiroRealResponse(retiro) });
        }
        catch (IdempotencyUnavailableException ex)
        { return StatusCode(503, new { success = false, message = ex.Message }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // POST /api/breb/admin/retiros/{id}/actualizar-estado
    // XPAY-373 FASE 10 — consulta GET /v1/payments/{payment_id} y aplica
    // el estado resultante (idempotente). Sólo ADMIN_XPAY/SUPERUSUARIO
    // (arquitectura administrativa existente, per FASE 10: "endpoint
    // administrativo... según arquitectura existente"). El payment_id
    // NUNCA se recibe del caller — se obtiene server-side desde el propio
    // retiro. NO ejecuta red real en XPAY-373 (PASSPORT_ACCOUNT_ID/
    // PASSPORT_BASE_URL ausentes en todo ambiente).
    // ──────────────────────────────────────────────────────────────────────
    [OperacionFinanciera]
    [HttpPost("api/breb/admin/retiros/{id:long}/actualizar-estado")]
    [Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
    public async Task<IActionResult> ActualizarEstadoRetiroReal(long id)
    {
        if (!TryGetIdUsuario(out var adminId))
            return Unauthorized(new { success = false, message = "Token inválido." });

        _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_REAL_ACTUALIZAR_ESTADO_ATTEMPT", new { idBrebRetiro = id, adminId });
        try
        {
            var retiro = await _brebPayment.ConsultarEstadoAsync(id);
            _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_REAL_ACTUALIZAR_ESTADO_OK",
                new { idBrebRetiro = id, estado = retiro.Estado });
            return Ok(new { success = true, data = ToRetiroRealResponse(retiro) });
        }
        catch (InvalidOperationException ex)
        { return BadRequest(new { success = false, message = ex.Message }); }
        catch (Xpay.Api.Integrations.Passport.PassportException ex)
        {
            _audit.LogSensitiveAction(HttpContext, "BREB_RETIRO_REAL_ACTUALIZAR_ESTADO_PASSPORT_ERROR",
                new { idBrebRetiro = id, tipo = ex.GetType().Name });
            return StatusCode(502, new { success = false, message = ex.Message });
        }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno actualizando estado del retiro." }); }
    }

    // ──────────────────────────────────────────────────────────────────────
    // POST /api/breb/mis-retiros/{id}/actualizar-estado
    // XPAY-377 FASE 5 — cierra el gap documentado en XPAY-375/376: hasta
    // ahora sólo existía refresh admin-only. El usuario dueño del retiro
    // puede consultar/reconciliar SU PROPIO retiro tras una respuesta
    // incierta (timeout del navegador, XPAY-377 FASE 4) sin depender de un
    // admin. payment_id NUNCA se recibe del caller — sólo el id LOCAL del
    // retiro, cuya propiedad se verifica server-side
    // (BrebPaymentService.ConsultarEstadoPropioAsync) antes de tocar nada.
    // Reutiliza ApplyPassportPaymentStatusAsync — idempotente, mismo
    // camino que el admin y que el propio EnviarPaymentAsync — sin
    // duplicar lógica financiera.
    // ──────────────────────────────────────────────────────────────────────
    [OperacionFinanciera]
    [HttpPost("api/breb/mis-retiros/{id:long}/actualizar-estado")]
    [Authorize]
    [Authorize(Policy = "KycAprobado")]
    public async Task<IActionResult> ActualizarEstadoMiRetiro(long id)
    {
        if (!TryGetIdPersona(out var idPersona) || !TryGetIdUsuario(out var idUsuario))
            return Unauthorized(new { success = false, message = "Token inválido." });

        _audit.LogSensitiveAction(HttpContext, "BREB_MI_RETIRO_ACTUALIZAR_ESTADO_ATTEMPT", new { idBrebRetiro = id, idUsuario });
        try
        {
            var retiro = await _brebPayment.ConsultarEstadoPropioAsync(idPersona, id);
            _audit.LogSensitiveAction(HttpContext, "BREB_MI_RETIRO_ACTUALIZAR_ESTADO_OK",
                new { idBrebRetiro = id, idUsuario, estado = retiro.Estado });
            return Ok(new { success = true, data = ToRetiroRealResponse(retiro) });
        }
        catch (InvalidOperationException ex)
        {
            _audit.LogSensitiveAction(HttpContext, "BREB_MI_RETIRO_ACTUALIZAR_ESTADO_RECHAZADO", new { idBrebRetiro = id, idUsuario, motivo = ex.Message });
            return BadRequest(new { success = false, message = ex.Message });
        }
        catch (Xpay.Api.Integrations.Passport.PassportException ex)
        {
            _audit.LogSensitiveAction(HttpContext, "BREB_MI_RETIRO_ACTUALIZAR_ESTADO_PASSPORT_ERROR",
                new { idBrebRetiro = id, idUsuario, tipo = ex.GetType().Name });
            return StatusCode(502, new { success = false, message = ex.Message });
        }
        catch
        { return StatusCode(500, new { success = false, message = "Error interno actualizando estado del retiro." }); }
    }

    private static RetiroRealResponse ToRetiroRealResponse(Xpay.Api.Models.PassportBrebRetiro r) => new()
    {
        IdPreparacion = r.IdDestinoOperacion,
        IdBrebRetiro            = r.IdBrebRetiro,
        Valor                   = r.Valor,
        Moneda                  = r.Moneda,
        Estado                  = r.Estado,
        PaymentIdFingerprint    = Xpay.Api.Common.Fingerprint.Compute(r.PassportPaymentId),
        ResolutionIdFingerprint = Xpay.Api.Common.Fingerprint.Compute(r.PassportResolutionId),
        FechaSolicitud          = r.FechaSolicitud,
        FechaEnvioPassport      = r.FechaEnvioPassport,
        MotivoRechazo           = r.MotivoRechazo,
    };
}
