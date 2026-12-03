using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xpay.Api.Authorization;
using Xpay.Api.Controllers;
using Xpay.Api.Middleware;
using Xunit;

namespace Xpay.Api.Tests.Common;

public sealed class ConsultaContableAuthorizationTests
{
    private static ClaimsPrincipal Usuario(params string[] roles) => new(new ClaimsIdentity(
        roles.Select(r => new Claim(ClaimTypes.Role, r)), "test"));

    private static HttpContext Accion(Type controller, string method, string verb, ClaimsPrincipal? user = null)
    {
        var http = new DefaultHttpContext { User = user ?? Usuario(ConsultaContableScope.Rol) };
        http.Request.Method = verb;
        http.Response.Body = new MemoryStream();
        http.SetEndpoint(new Endpoint(_ => Task.CompletedTask,
            new EndpointMetadataCollection(new ControllerActionDescriptor
            {
                ControllerTypeInfo = controller.GetTypeInfo(), MethodInfo = controller.GetMethod(method)!,
            }), "test"));
        return http;
    }

    public static TheoryData<Type, string, string> Permitidas => new()
    {
        { typeof(LedgerConsultasController), nameof(LedgerConsultasController.ListarLedgerTransacciones), "GET" },
        { typeof(ReportesController), nameof(ReportesController.LedgerTransaccion), "GET" },
        { typeof(AuthController), nameof(AuthController.Login), "POST" },
        { typeof(AuthController), nameof(AuthController.CambiarClave), "POST" },
        { typeof(AuthController), nameof(AuthController.CambiarClaveObligatoria), "POST" },
    };

    [Theory]
    [MemberData(nameof(Permitidas))]
    public async Task Permite_solo_consultas_ledger_y_seguridad_de_la_propia_cuenta(Type controller, string method, string verb)
    {
        var http = Accion(controller, method, verb);
        var executed = 0;
        await new ConsultaContableScopeMiddleware(_ => { executed++; return Task.CompletedTask; }).InvokeAsync(http);
        Assert.Equal(1, executed);
        Assert.Equal(200, http.Response.StatusCode);
    }

    [Theory]
    [InlineData("ADMIN_XPAY")]
    [InlineData("SUPERUSUARIO")]
    [InlineData("USUARIO_FINAL")]
    [InlineData("CARTERA_XPAY")]
    public async Task Rol_combinado_no_autoriza_escrituras_ni_otros_datos(string otro)
    {
        foreach (var (controller, method, verb) in new[]
        {
            (typeof(AdminController), nameof(AdminController.ListarWallets), "GET"),
            (typeof(UsuariosAdminController), nameof(UsuariosAdminController.Listar), "GET"),
            (typeof(UsuariosAdminController), nameof(UsuariosAdminController.Activar), "POST"),
            (typeof(LibranzaController), nameof(LibranzaController.ActualizarConvenio), "PUT"),
            (typeof(ReportesController), nameof(ReportesController.EstadoCuentaWallet), "GET"),
            (typeof(ReportesController), nameof(ReportesController.ResumenGeneral), "GET"),
            (typeof(CarteraOrdinariaController), nameof(CarteraOrdinariaController.ConfirmarAvanceWallet), "POST"),
            (typeof(UsuariosController), nameof(UsuariosController.RegistrarUsuarioFinal), "POST"),
            (typeof(PinController), nameof(PinController.Crear), "POST"),
            (typeof(PinController), nameof(PinController.Estado), "GET"),
        })
        {
            var http = Accion(controller, method, verb, Usuario(ConsultaContableScope.Rol, otro));
            // Spoof the approved URL: metadata of the selected action must win.
            http.Request.Path = "/api/admin/ledger-transacciones";
            var executed = false;
            await new ConsultaContableScopeMiddleware(_ => { executed = true; return Task.CompletedTask; }).InvokeAsync(http);
            Assert.False(executed);
            Assert.Equal(403, http.Response.StatusCode);
        }
    }

    [Fact]
    public async Task Sin_rol_contable_se_conserva_el_pipeline_existente()
    {
        var http = Accion(typeof(AdminController), nameof(AdminController.ListarWallets), "GET", Usuario("SUPERUSUARIO"));
        var executed = false;
        await new ConsultaContableScopeMiddleware(_ => { executed = true; return Task.CompletedTask; }).InvokeAsync(http);
        Assert.True(executed);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    [InlineData("PATCH")]
    [InlineData("HEAD")]
    public async Task Un_verbo_distinto_no_reutiliza_permiso_de_lectura(string verb)
    {
        var http = Accion(typeof(LedgerConsultasController), nameof(LedgerConsultasController.ListarLedgerTransacciones), verb);
        var executed = false;
        await new ConsultaContableScopeMiddleware(_ => { executed = true; return Task.CompletedTask; }).InvokeAsync(http);
        Assert.False(executed);
        Assert.Equal(403, http.Response.StatusCode);
    }

    [Fact]
    public async Task Endpoint_sin_descriptor_y_url_aprobada_falla_cerrado()
    {
        var http = new DefaultHttpContext { User = Usuario(ConsultaContableScope.Rol) };
        http.Request.Path = "/api/admin/ledger-transacciones"; http.Request.Method = "GET";
        http.Response.Body = new MemoryStream();
        var executed = false;
        await new ConsultaContableScopeMiddleware(_ => { executed = true; return Task.CompletedTask; }).InvokeAsync(http);
        Assert.False(executed);
        Assert.Equal(403, http.Response.StatusCode);
    }

    [Fact]
    public void Matriz_de_todas_las_acciones_publicas_no_amplia_el_alcance()
    {
        var allowed = new HashSet<(Type, string, string)>(Permitidas.Select(x => ((Type)x[0], (string)x[1], (string)x[2])));
        var checkedActions = 0;
        foreach (var controller in typeof(AuthController).Assembly.GetTypes().Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract))
        foreach (var method in controller.GetMethods(BindingFlags.Instance | BindingFlags.Public).Where(m => m.GetCustomAttributes<HttpMethodAttribute>().Any()))
        foreach (var verb in new[] { "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD" })
        {
            Assert.Equal(allowed.Contains((controller, method.Name, verb)),
                ConsultaContableScope.PermiteAccion(Accion(controller, method.Name, verb)));
            checkedActions++;
        }
        Assert.True(checkedActions > 100);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("SoloAutenticado")]
    [InlineData("KycAprobado")]
    public async Task Politicas_default_y_nombradas_conservan_la_restriccion(string? policyName)
    {
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IAuthorizationHandler, ConsultaContableAuthorizationHandler>()
            .AddSingleton<IAuthorizationHandler>(new OtrosRequisitosDePrueba())
            .AddAuthorization(AutorizacionPoliticas.Configurar).BuildServiceProvider();
        var provider = services.GetRequiredService<IAuthorizationPolicyProvider>();
        var service = services.GetRequiredService<IAuthorizationService>();
        var policy = policyName is null ? await provider.GetDefaultPolicyAsync() : await provider.GetPolicyAsync(policyName);
        Assert.NotNull(policy);
        Assert.Contains(policy!.Requirements, r => r is ConsultaContableRequirement);
        var user = Usuario(ConsultaContableScope.Rol, "SUPERUSUARIO");
        var allowed = Accion(typeof(ReportesController), nameof(ReportesController.LedgerTransaccion), "GET", user);
        var denied = Accion(typeof(AdminController), nameof(AdminController.ListarWallets), "GET", user);
        Assert.True((await service.AuthorizeAsync(user, allowed, policy)).Succeeded);
        Assert.False((await service.AuthorizeAsync(user, denied, policy)).Succeeded);
    }

    [Theory]
    [InlineData("ADMIN_XPAY", true)]
    [InlineData("SUPERUSUARIO", true)]
    [InlineData(ConsultaContableScope.Rol, true)]
    [InlineData("OPERADOR_XPAY", false)]
    [InlineData("USUARIO_FINAL", false)]
    public async Task Ambos_endpoints_ledger_tienen_roles_explicitos_y_conservan_accesos_anteriores(string role, bool expected)
    {
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IAuthorizationHandler, ConsultaContableAuthorizationHandler>()
            .AddSingleton<IAuthorizationHandler>(new ClaveVigenteDePrueba())
            .AddAuthorization(AutorizacionPoliticas.Configurar).BuildServiceProvider();
        var provider = services.GetRequiredService<IAuthorizationPolicyProvider>();
        var service = services.GetRequiredService<IAuthorizationService>();
        foreach (var (type, method) in new[]
        {
            (typeof(LedgerConsultasController), nameof(LedgerConsultasController.ListarLedgerTransacciones)),
            (typeof(ReportesController), nameof(ReportesController.LedgerTransaccion)),
        })
        {
            var attributes = type.GetCustomAttributes<AuthorizeAttribute>().Concat(type.GetMethod(method)!.GetCustomAttributes<AuthorizeAttribute>());
            var policy = await AuthorizationPolicy.CombineAsync(provider, attributes);
            Assert.NotNull(policy);
            Assert.Contains(policy!.Requirements, r => r is ClaveVigenteRequirement);
            Assert.Contains(policy.Requirements, r => r is ConsultaContableRequirement);
            var user = Usuario(role);
            Assert.Equal(expected, (await service.AuthorizeAsync(user, Accion(type, method, "GET", user), policy)).Succeeded);
        }
    }

    private sealed class OtrosRequisitosDePrueba : IAuthorizationHandler
    {
        public Task HandleAsync(AuthorizationHandlerContext context)
        {
            foreach (var r in context.Requirements.Where(r => r is not ConsultaContableRequirement)) context.Succeed(r);
            return Task.CompletedTask;
        }
    }

    private sealed class ClaveVigenteDePrueba : AuthorizationHandler<ClaveVigenteRequirement>
    {
        protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ClaveVigenteRequirement requirement)
        {
            context.Succeed(requirement);
            return Task.CompletedTask;
        }
    }
}
