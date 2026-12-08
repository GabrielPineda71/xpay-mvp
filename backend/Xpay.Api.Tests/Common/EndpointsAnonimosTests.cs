using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Xpay.Api.Common;
using Xpay.Api.Controllers;
using Xunit;

namespace Xpay.Api.Tests.Common;

// P0-A — con FallbackPolicy (deny-by-default) los únicos endpoints públicos son
// los marcados [AllowAnonymous]. Este test fija el conjunto CERRADO: falla si
// falta uno o si aparece cualquier [AllowAnonymous] adicional.
public class EndpointsAnonimosTests
{
    private static readonly string[] Esperados =
    {
        "GET api/diagnostics/error-test",
        "GET api/diagnostics/ping",
        "GET api/diagnostics/ready",
        "GET api/usuarios/registro/configuracion",
        "GET api/version",
        // Public checkout is a read-only 256-bit capability. The three v1
        // operations authenticate a server API key and recheck its DB scope;
        // none accepts a browser callback as proof or exposes a payment setter.
        "GET api/pasarela/publico/{token}",
        "POST api/pasarela/v1/cobros",
        "GET api/pasarela/v1/cobros/intentos/{key:guid}",
        "GET api/pasarela/v1/cobros/{id:guid}",
        // QA-only demo merchant: hard domain/environment/SQL/Sandbox gates; fixed 5000 COP
        // with CSRF/session quota. Callback requires HMAC plus authenticated PAID lookup.
        "GET qa-demo-tienda",
        "GET qa-demo-tienda/pedido/{token}",
        "GET qa-demo-tienda/assets/{name}",
        "POST qa-demo-tienda/api/pedidos",
        "GET qa-demo-tienda/api/intentos/{intento:guid}",
        "GET qa-demo-tienda/api/pedidos/{token}",
        "POST qa-demo-tienda/api/xpay/eventos",
        // Authenticated private storefront; only the HMAC machine protocol is anonymous.
        "POST piloto-tienda/api/xpay/eventos",
        "GET health",
        // Only purpose-isolated invitation lookup and owner acceptance.
        // No account or scope can be created from these public actions.
        "POST api/accesos-negocio/invitacion/consultar",
        "POST api/accesos-negocio/invitacion/aceptar",
        "POST api/auth/login",
        "POST api/auth/recuperar-clave",
        "POST api/auth/restablecer-clave",
        "POST api/kyc/veriff/webhook",
        "POST api/passport/webhook",
        "POST api/usuarios/registro",
        "POST api/usuarios/registro-final",
        "POST api/usuarios/registro-inicial",
        "POST api/usuarios/reenviar-verificacion",
        "POST api/usuarios/verificar-email",
    };

    private static IEnumerable<(Type Controller, MethodInfo Accion, string Endpoint)> Acciones()
    {
        var controllers = typeof(AuthController).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract);
        foreach (var c in controllers)
        {
            var rutaClase = c.GetCustomAttribute<RouteAttribute>()?.Template ?? string.Empty;
            foreach (var m in c.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                foreach (var h in m.GetCustomAttributes<HttpMethodAttribute>())
                {
                    var plantilla = h.Template ?? string.Empty;
                    var ruta = plantilla.StartsWith('/') ? plantilla
                             : string.IsNullOrEmpty(plantilla) ? rutaClase
                             : string.IsNullOrEmpty(rutaClase) ? plantilla
                             : $"{rutaClase}/{plantilla}";
                    yield return (c, m, $"{h.HttpMethods.Single()} {ruta.TrimStart('/')}");
                }
        }
    }

    private static bool EsAnonima(Type c, MethodInfo m) =>
        m.IsDefined(typeof(AllowAnonymousAttribute), inherit: true)
        || c.IsDefined(typeof(AllowAnonymousAttribute), inherit: true);

    [Fact]
    public void AccionesAnonimas_SonExactamenteLasAcordadas()
    {
        var anonimas = Acciones().Where(a => EsAnonima(a.Controller, a.Accion))
            .Select(a => a.Endpoint).OrderBy(e => e, StringComparer.Ordinal).ToList();

        Assert.Equal(Esperados.OrderBy(e => e, StringComparer.Ordinal), anonimas);
    }

    [Fact]
    public void NingunController_DeclaraAllowAnonymousAnivelDeClase()
    {
        var conAnonimoDeClase = typeof(AuthController).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && t.IsDefined(typeof(AllowAnonymousAttribute), true))
            .Select(t => t.Name).ToList();

        Assert.Empty(conAnonimoDeClase);
    }

    [Fact]
    public void ErrorTest_ConservaRestriccionNoProductiva()
    {
        var accion = Acciones().Single(a => a.Endpoint == "GET api/diagnostics/error-test").Accion;
        Assert.True(accion.IsDefined(typeof(SoloAmbienteNoProductivoAttribute), inherit: true));
    }

    [Fact]
    public void PasarelaSoloExponeLecturaPublicaYCreacionFinancieraConAutenticacionPropia()
    {
        var external=Acciones().Where(a=>a.Controller==typeof(PasarelaApiController)).ToList();
        Assert.Equal(3,external.Count);
        Assert.All(external,a=>Assert.True(a.Accion.IsDefined(typeof(AllowAnonymousAttribute),true)));
        var create=Assert.Single(external,a=>a.Endpoint.StartsWith("POST ",StringComparison.Ordinal));
        Assert.True(create.Accion.IsDefined(typeof(OperacionFinancieraAttribute),true));
        var publicCheckout=Acciones().Where(a=>a.Controller==typeof(PasarelaPublicoController)).ToList();
        Assert.StartsWith("GET ",Assert.Single(publicCheckout).Endpoint);
        Assert.All(Acciones().Where(a=>a.Controller==typeof(PasarelaIntegracionController)),
            a=>Assert.False(EsAnonima(a.Controller,a.Accion)));
    }
}
