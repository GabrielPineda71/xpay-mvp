using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Xpay.Api.Authorization;

public sealed class ConsultaContableRequirement : IAuthorizationRequirement { }

public sealed class ConsultaContableAuthorizationHandler : AuthorizationHandler<ConsultaContableRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ConsultaContableRequirement requirement)
    {
        if (!ConsultaContableScope.EsConsultaContable(context.User))
        {
            context.Succeed(requirement);
            return Task.CompletedTask;
        }

        var http = context.Resource switch
        {
            HttpContext h => h,
            AuthorizationFilterContext f => f.HttpContext,
            _ => null,
        };
        if (http is not null && ConsultaContableScope.PermiteAccion(http)) context.Succeed(requirement);
        else context.Fail();
        return Task.CompletedTask;
    }
}
