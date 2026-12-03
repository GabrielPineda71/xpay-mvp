using Xpay.Api.Authorization;

namespace Xpay.Api.Middleware;

// Enforces the same scope before authorization and MVC/model binding, including
// role-only policies and authenticated requests to AllowAnonymous actions.
public sealed class ConsultaContableScopeMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http)
    {
        if (ConsultaContableScope.EsConsultaContable(http.User) && !ConsultaContableScope.PermiteAccion(http))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            await http.Response.WriteAsJsonAsync(new
            {
                success = false,
                codigo = "CONSULTA_CONTABLE_SOLO_LECTURA",
                message = "El perfil Consulta contable solo permite consultar el ledger y cambiar su propia contraseña.",
            });
            return;
        }
        await next(http);
    }
}
