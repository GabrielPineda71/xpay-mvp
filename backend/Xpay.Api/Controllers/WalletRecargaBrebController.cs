using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xpay.Api.Common;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Services;

namespace Xpay.Api.Controllers;

[ApiController]
[Authorize(Policy = "KycAprobado")]
[Route("api/wallets/mi-wallet/recarga-breb")]
public sealed class WalletRecargaBrebController(WalletRecargaBrebQrService service,
    ILogger<WalletRecargaBrebController>? logger = null) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Obtener(CancellationToken ct)
    {
        if (!Identificar(out var idPersona, out var idUsuario))
            return Unauthorized(new { success = false, message = "Token inválido." });
        try
        {
            return Ok(new { success = true, data = await service.ObtenerAsync(idPersona, idUsuario, ct) });
        }
        catch (KeyNotFoundException)
        { return NotFound(new { success = false, message = "No se encontró una Wallet activa." }); }
        catch (InvalidOperationException ex)
        { return Conflict(new { success = false, message = ex.Message }); }
        catch (PassportConfigurationException)
        { return StatusCode(503, new { success = false, message = "La recarga por Bre-B aún no está configurada." }); }
        catch (PassportException ex)
        { return FalloPassport(ex, esConsulta: true); }
    }

    [HttpPost]
    [OperacionFinanciera]
    public async Task<IActionResult> Generar(CancellationToken ct)
    {
        if (!Identificar(out var idPersona, out var idUsuario))
            return Unauthorized(new { success = false, message = "Token inválido." });
        try
        {
            return Ok(new { success = true, data = await service.GenerarAsync(idPersona, idUsuario, ct) });
        }
        catch (KeyNotFoundException)
        { return NotFound(new { success = false, message = "No se encontró una Wallet activa." }); }
        catch (InvalidOperationException ex)
        { return Conflict(new { success = false, message = ex.Message }); }
        catch (PassportConfigurationException)
        { return StatusCode(503, new { success = false, message = "La recarga por Bre-B aún no está configurada." }); }
        catch (PassportException ex)
        { return FalloPassport(ex, esConsulta: false); }
    }

    // Keep the same public error boundary for creation and GET-only recovery.
    // Never log exception bodies/messages, references, identifiers or credentials.
    internal IActionResult FalloPassport(PassportException error, bool esConsulta)
    {
        var status = error is PassportTransportException { StatusCode: >= 400 and <= 599 } transport
            ? transport.StatusCode : null;
        var codigo = status is int http ? $"PASSPORT_HTTP_{http}" : error switch
        {
            PassportAuthenticationException => "PASSPORT_AUTH",
            PassportProtocolException => "PASSPORT_RESPONSE",
            _ => "PASSPORT_CONNECTION",
        };
        var safeCode = error is PassportTransportException t ? CodigoProveedorSeguro(t.SafeErrorCode) : null;
        var etapa = error.Data["WalletQrStage"] is string stage
            && stage is "KEY" or "ACCOUNT" or "CREATE" or "RECOVERY_LIST" or "RECOVERY_GET" or "VALIDATE"
                ? stage : null;
        var soporte = Guid.NewGuid().ToString("N");
        logger?.LogWarning("Wallet QR Passport operation={Operation} stage={Stage} type={Type} http={HttpStatus} code={SafeCode} support={Support}",
            esConsulta ? "GET_RECOVERY" : "GENERATE", etapa, error.GetType().Name, status, safeCode, soporte);
        return StatusCode(502, new
        {
            success = false,
            message = esConsulta
                ? "No pudimos consultar el QR con Passport. Puedes volver a consultar su estado."
                : "No pudimos confirmar el QR con Passport. Consulta el estado de la generación.",
            codigo,
            referenciaSoporte = soporte,
        });
    }

    private static string? CodigoProveedorSeguro(string? code) => code is
        "invalid_request" or "invalid_client" or "invalid_grant" or "invalid_scope" or "unauthorized_client"
        or "unsupported_grant_type" or "access_denied" or "server_error" or "temporarily_unavailable"
        ? code : code is { Length: 4 } && (code[0] is 'B' or 'U') && code.AsSpan(1).ToArray().All(char.IsAsciiDigit) ? code : null;

    private bool Identificar(out long idPersona, out long idUsuario)
    {
        idUsuario = 0;
        return long.TryParse(User.FindFirst("idPersona")?.Value, out idPersona) && idPersona > 0
            && long.TryParse(User.FindFirst("idUsuario")?.Value, out idUsuario) && idUsuario > 0;
    }
}
