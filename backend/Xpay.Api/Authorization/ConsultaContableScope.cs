using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc.Controllers;
using Xpay.Api.Controllers;

namespace Xpay.Api.Authorization;

// This role is restrictive even when combined with an operational/admin role.
// Match the selected MVC action, never a caller-supplied URL or query string.
public static class ConsultaContableScope
{
    public const string Rol = "CONSULTA_CONTABLE_XPAY";
    public const string RolesLedger = "ADMIN_XPAY,SUPERUSUARIO," + Rol;

    private static readonly Dictionary<MethodInfo, string> Acciones = new()
    {
        [typeof(LedgerConsultasController).GetMethod(nameof(LedgerConsultasController.ListarLedgerTransacciones))!] = HttpMethods.Get,
        [typeof(ReportesController).GetMethod(nameof(ReportesController.LedgerTransaccion))!] = HttpMethods.Get,
        [typeof(AuthController).GetMethod(nameof(AuthController.Login))!] = HttpMethods.Post,
        [typeof(AuthController).GetMethod(nameof(AuthController.CambiarClave))!] = HttpMethods.Post,
        [typeof(AuthController).GetMethod(nameof(AuthController.CambiarClaveObligatoria))!] = HttpMethods.Post,
    };

    public static bool EsConsultaContable(ClaimsPrincipal usuario) =>
        usuario.Identity?.IsAuthenticated == true && usuario.IsInRole(Rol);

    public static bool PermiteAccion(HttpContext http)
    {
        var accion = http.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>();
        return accion is not null && accion.ControllerTypeInfo.AsType() == accion.MethodInfo.DeclaringType
            && Acciones.TryGetValue(accion.MethodInfo, out var verbo)
            && string.Equals(http.Request.Method, verbo, StringComparison.Ordinal);
    }
}
