using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Xpay.Api.Controllers;
using Xpay.Api.DTOs;
using Xunit;

namespace Xpay.Api.Tests.Controllers;

public sealed class TesoreriaControllerTests
{
    private static TesoreriaController Controller(string? flag, params string[] roles)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { [TesoreriaController.ClavePreparacion] = flag }).Build();
        var claims = roles.Select(r => new Claim(ClaimTypes.Role, r)).Append(new Claim("idUsuario", "1"));
        return new(null!, config, null!)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"))
                }
            }
        };
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("TRUE")]
    [InlineData(" true")]
    public async Task Preparation_is_closed_without_exact_opt_in_and_does_not_call_bank(string? flag)
    {
        var controller = Controller(flag, "ADMIN_XPAY");
        var configResult = Assert.IsType<OkObjectResult>(await controller.Configuracion(default));
        var data = JsonSerializer.SerializeToElement(configResult.Value).GetProperty("data");
        Assert.False(data.GetProperty("asignacionHabilitada").GetBoolean());
        Assert.False(data.GetProperty("pagosHabilitados").GetBoolean());
        Assert.IsType<NotFoundObjectResult>(await controller.Cuenta(default));
        Assert.IsType<NotFoundObjectResult>(await controller.Calcular(new TesoreriaGastoCalculoRequest(), default));
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
    }

    [Theory]
    [InlineData("CONSULTA_CONTABLE_XPAY")]
    [InlineData("ADMIN_COMERCIO")]
    [InlineData("USUARIO_FINAL")]
    [InlineData("SOPORTE_XPAY")]
    public async Task Non_admin_cannot_read_or_calculate_even_with_flag(string role)
    {
        var c = Controller("true", role);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await c.Configuracion(default)).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await c.Cuenta(default)).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await c.Calcular(new(), default)).StatusCode);
    }

    [Theory]
    [InlineData("ADMIN_XPAY")]
    [InlineData("SUPERUSUARIO")]
    public async Task Accounting_role_cannot_combine_with_admin_to_gain_treasury(string admin)
    {
        var c = Controller("true", admin, "CONSULTA_CONTABLE_XPAY");
        Assert.Equal(403, Assert.IsType<ObjectResult>(await c.Cuenta(default)).StatusCode);
    }

    [Fact]
    public void Http_contract_requires_admin_and_contains_no_payment_or_bank_confirmation_action()
    {
        var auth = Assert.Single(typeof(TesoreriaController).GetCustomAttributes(typeof(AuthorizeAttribute), true)
            .Cast<AuthorizeAttribute>());
        Assert.Equal("ADMIN_XPAY,SUPERUSUARIO", auth.Roles);
        var actions = typeof(TesoreriaController).GetMethods()
            .Where(m => m.GetCustomAttributes(typeof(HttpGetAttribute), true).Length > 0
                || m.GetCustomAttributes(typeof(HttpPostAttribute), true).Length > 0).ToArray();
        Assert.Equal(new[] { "Calcular", "Configuracion", "Cuenta" }, actions.Select(x => x.Name).Order().ToArray());
    }
}
