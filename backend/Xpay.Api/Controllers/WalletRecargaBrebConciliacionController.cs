using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;

namespace Xpay.Api.Controllers;

[ApiController]
[Authorize(Roles = "ADMIN_XPAY,SUPERUSUARIO")]
[Route("api/admin/recargas-breb/conciliacion")]
public sealed class WalletRecargaBrebConciliacionController(
    WalletRecargaBrebInboxService servicio, XpayDbContext db) : ControllerBase
{
    private async Task<long?> AdministradorAsync(CancellationToken ct)
    {
        if (!long.TryParse(User.FindFirst("idUsuario")?.Value, out var id) || id <= 0) return null;
        var autorizado = await (from u in db.Usuarios.AsNoTracking()
            join ur in db.UsuarioRoles.AsNoTracking() on u.IdUsuario equals ur.IdUsuario
            join r in db.Roles.AsNoTracking() on ur.IdRol equals r.IdRol
            where u.IdUsuario == id && u.Estado == "ACTIVO" && ur.Estado == "ACTIVO" && r.Estado == "ACTIVO"
                && (r.Codigo == "ADMIN_XPAY" || r.Codigo == "SUPERUSUARIO")
            select u.IdUsuario).AnyAsync(ct);
        return autorizado ? id : null;
    }

    [HttpGet]
    public async Task<IActionResult> Listar([FromQuery] int pagina = 1, [FromQuery] int tamanio = 20,
        CancellationToken ct = default)
    {
        if (await AdministradorAsync(ct) is null) return Forbid();
        if (pagina < 1 || pagina > 100_000 || tamanio is < 1 or > 50)
            return BadRequest(new { success = false, message = "Página inválida." });
        var items = await servicio.ListarPendientesAsync(pagina, tamanio, ct);
        var respuestas = new List<RecargaBrebCasoResponse>(items.Count);
        foreach (var item in items) respuestas.Add(await ProyectarAsync(item, ct));
        return Ok(new { success = true, data = new RecargaBrebBandejaResponse(
            respuestas, await servicio.ContarPendientesAsync(ct), pagina, tamanio) });
    }

    [HttpGet("{id:long}")]
    public async Task<IActionResult> Obtener(long id, CancellationToken ct)
    {
        if (await AdministradorAsync(ct) is null) return Forbid();
        var caso = await servicio.ObtenerCasoAsync(id, ct);
        return caso is null ? NotFound(new { success = false, message = "Recarga no encontrada." })
            : Ok(new { success = true, data = await ProyectarAsync(caso, ct) });
    }

    [HttpGet("destinatarios")]
    public async Task<IActionResult> BuscarDestinatarios([FromQuery] string? texto, CancellationToken ct)
    {
        if (await AdministradorAsync(ct) is null) return Forbid();
        var t = texto?.Trim();
        if (t is null || t.Length is < 2 or > 80 || t.Any(char.IsControl))
            return BadRequest(new { success = false, message = "Escribe al menos dos caracteres para buscar." });
        var candidatos = await (from u in db.Usuarios.AsNoTracking()
            join p in db.Personas.AsNoTracking() on u.IdPersona equals p.IdPersona
            where u.Estado == "ACTIVO" && db.Wallets.Any(w => w.IdPersona == u.IdPersona
                && w.TipoWallet == "PERSONA" && w.Estado == "ACTIVA")
                && (u.NombreUsuario.Contains(t) || (p.PrimerNombre ?? "").Contains(t)
                    || (p.PrimerApellido ?? "").Contains(t) || p.NumeroDocumento == t
                    || (p.IdentidadVerificada && u.EstadoKycActual == "APROBADO"
                        && ((p.NombreVerificadoCompleto ?? "").Contains(t)
                            || (p.ApellidoVerificadoCompleto ?? "").Contains(t)
                            || p.NumeroDocumentoVerificado == t)))
            orderby u.NombreUsuario, u.IdUsuario
            select new { u.IdUsuario, u.NombreUsuario, u.EstadoKycActual, p.IdentidadVerificada,
                p.PrimerNombre, p.SegundoNombre, p.PrimerApellido, p.SegundoApellido,
                p.NombreVerificadoCompleto, p.ApellidoVerificadoCompleto,
                p.NumeroDocumento, p.NumeroDocumentoVerificado }).Take(20).ToListAsync(ct);
        var data = candidatos.Select(p => new RecargaBrebDestinatarioResponse(p.IdUsuario, p.NombreUsuario,
            p.IdentidadVerificada && p.EstadoKycActual == "APROBADO"
                ? Nombre(p.NombreVerificadoCompleto, p.ApellidoVerificadoCompleto)
                : Nombre(p.PrimerNombre, p.SegundoNombre, p.PrimerApellido, p.SegundoApellido),
            Enmascarar(p.IdentidadVerificada && p.EstadoKycActual == "APROBADO"
                ? p.NumeroDocumentoVerificado : p.NumeroDocumento))).ToArray();
        return Ok(new { success = true, data });
    }

    [HttpPost("{id:long}/consultar")]
    [OperacionFinanciera]
    public async Task<IActionResult> ConsultarBanco(long id, CancellationToken ct)
    {
        if (await AdministradorAsync(ct) is null) return Forbid();
        try
        {
            var caso = await servicio.ObtenerCasoAsync(id, ct);
            if (caso is null) return NotFound(new { success = false, message = "Recarga no encontrada." });
            await servicio.ConciliarPagoAutenticadoAsync(caso.PassportPaymentId, ct);
            var actual = await servicio.ObtenerCasoAsync(id, ct);
            return actual is null ? NotFound() : Ok(new { success = true, data = await ProyectarAsync(actual, ct) });
        }
        catch (PassportException) { return StatusCode(502, new { success = false, message = "No pudimos confirmar el pago con Passport. Consulta este mismo caso más tarde." }); }
        catch (InvalidOperationException) { return Conflict(new { success = false, message = "La confirmación del pago requiere revisión. Actualiza este mismo caso." }); }
    }

    [HttpPost("{id:long}/asignar")]
    [OperacionFinanciera]
    public async Task<IActionResult> Asignar(long id, [FromBody] AsignarRecargaBrebRequest solicitud, CancellationToken ct)
    {
        var actor = await AdministradorAsync(ct);
        if (actor is null) return Forbid();
        if (!solicitud.ConfirmaTitularidad || solicitud.IdUsuarioDestino <= 0
            || !SoporteValido(solicitud.ReferenciaSoporte)
            || solicitud.HuellaRevision is null || solicitud.HuellaRevision.Length != 64
            || !solicitud.HuellaRevision.All(char.IsAsciiHexDigit))
            return BadRequest(new { success = false, message = "Selecciona la persona, confirma su titularidad e indica el soporte de la revisión." });
        try
        {
            await servicio.AsignarManualmenteAsync(id, solicitud.IdUsuarioDestino,
                solicitud.ReferenciaSoporte.Trim(), solicitud.HuellaRevision, actor.Value, ct);
            var actual = await servicio.ObtenerCasoAsync(id, ct);
            return actual is null ? NotFound() : Ok(new { success = true, data = await ProyectarAsync(actual, ct) });
        }
        catch (UnauthorizedAccessException) { return Forbid(); }
        catch (KeyNotFoundException) { return NotFound(new { success = false, message = "Recarga o Wallet no encontrada." }); }
        catch (InvalidOperationException) { return Conflict(new { success = false, message = "El caso o su destinatario cambiaron, o el pago necesita otra revisión. Actualiza antes de continuar." }); }
        catch (PassportException) { return StatusCode(502, new { success = false, message = "No pudimos confirmar el pago. Consulta este mismo caso antes de intentar nuevamente." }); }
    }

    private async Task<RecargaBrebCasoResponse> ProyectarAsync(WalletRecargaBrebInbox caso, CancellationToken ct)
    {
        var usuario = caso.IdUsuarioAsignado is long id
            ? await db.Usuarios.AsNoTracking().Where(u => u.IdUsuario == id).Select(u => u.NombreUsuario).SingleOrDefaultAsync(ct)
            : null;
        var motivo = caso.Motivo switch
        {
            "SIN_REFERENCIA" or "REFERENCIA_AUSENTE" => "Falta identificar a la persona que recargó.",
            "OTRO_PRODUCTO" => "Pago de otro producto; requiere su conciliación correspondiente.",
            _ => caso.Estado == "APLICADA" ? "Abono confirmado." : "Revisa la confirmación bancaria y el destinatario antes de asignar."
        };
        return new RecargaBrebCasoResponse(caso.IdInbox, Enmascarar(caso.PassportPaymentId), caso.FechaCreacion,
            caso.Valor, caso.Moneda, caso.Estado, motivo, caso.Fuente, caso.ReferenciaQr,
            caso.FechaUltimaConsulta, WalletRecargaBrebInboxService.CalcularHuellaRevision(caso),
            WalletRecargaBrebInboxService.PuedeAsignarManualmente(caso),
            caso.IdUsuarioAsignado, usuario, caso.IdRecarga);
    }

    private static bool SoporteValido(string? valor) => valor is not null && valor.Trim().Length is >= 10 and <= 200
        && !valor.Any(char.IsControl);
    private static string Nombre(params string?[] partes) => string.Join(" ", partes.Where(p => !string.IsNullOrWhiteSpace(p))).Trim();
    private static string Enmascarar(string? valor) => string.IsNullOrEmpty(valor) ? "Sin dato"
        : "***" + valor[^Math.Min(valor.Length, 4)..];
}
