using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Xpay.Api.Authorization;
using Xpay.Api.Common;
using Xpay.Api.Services;

namespace Xpay.Api.Controllers;

// Keep this read endpoint separate from other admin data/operations. Its route
// and response remain compatible with the existing ledger screen.
[ApiController]
[Authorize]
[Authorize(Roles = ConsultaContableScope.RolesLedger)]
[Route("api/admin")]
public sealed class LedgerConsultasController(AdminService adminService, AuditLogService audit) : ControllerBase
{
    [HttpGet("ledger-transacciones")]
    [CuentaLimitadaPermitida]
    public async Task<IActionResult> ListarLedgerTransacciones(
        [FromQuery] string? tipoTransaccion = null,
        [FromQuery] DateTime? desde = null,
        [FromQuery] DateTime? hasta = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20)
    {
        audit.LogSensitiveAction(HttpContext, "ADMIN_LEDGER_ACCESS", new { tipoTransaccion, page, pageSize });
        try
        {
            var data = await adminService.ListarLedgerTransaccionesAsync(tipoTransaccion, desde, hasta, page, pageSize);
            return Ok(new { success = true, data });
        }
        catch (InvalidOperationException ex) { return BadRequest(new { success = false, message = ex.Message }); }
        catch { return StatusCode(500, new { success = false, message = "Error interno listando las transacciones ledger." }); }
    }
}
