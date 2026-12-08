using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Controllers;
using Xpay.Api.Data;
using Xpay.Api.Services;
using Xpay.Api.PrivatePilotTienda;

namespace Xpay.Api.Common;

// Operational accounts are denied everywhere except the named business or own
// security action. Existing action/service transaction controls still run.
public sealed class AccesoNegocioScopeFilter(XpayDbContext db, ILogger<AccesoNegocioScopeFilter> logger)
    : IAsyncResourceFilter, IOrderedFilter
{
    public const int Orden = -2100;
    public int Order => Orden;
    private static readonly object ValidatedBusinessKey = new();
    private sealed record Validation(long User, Type Controller, string Action, string Verb);
    private static readonly Dictionary<(Type Controller, string Action, string Verb), string> Business = BuildBusiness();
    private static readonly HashSet<(Type Controller, string Action, string Verb)> OwnSecurity =
    [
        (typeof(BrebEnviosController), nameof(BrebEnviosController.Configuracion), "GET"),
        (typeof(AuthController), nameof(AuthController.CambiarClave), "POST"),
        (typeof(AuthController), nameof(AuthController.CambiarClaveObligatoria), "POST"),
        (typeof(PinController), nameof(PinController.Estado), "GET"),
        (typeof(PinController), nameof(PinController.Crear), "POST"),
        (typeof(PinController), nameof(PinController.Cambiar), "POST"),
    ];
    internal static string? TipoAccion(Type controller, string action, string verb)
        => Business.GetValueOrDefault((controller, action, verb));
    internal static bool EsSeguridadPropia(Type controller, string action, string verb)
        => OwnSecurity.Contains((controller, action, verb));

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var action = context.ActionDescriptor as ControllerActionDescriptor;
        if (context.HttpContext.User.Identity?.IsAuthenticated != true || action is null
            || context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is not null
            || context.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any()
            || action.MethodInfo.IsDefined(typeof(AllowAnonymousAttribute), true)
            || action.ControllerTypeInfo.IsDefined(typeof(AllowAnonymousAttribute), true))
        { await next(); return; }
        var claims = context.HttpContext.User.FindAll("idUsuario").ToArray();
        if (claims.Length != 1 || !long.TryParse(claims[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var user)
            || user <= 0 || user.ToString(CultureInfo.InvariantCulture) != claims[0].Value)
        { context.Result = new UnauthorizedResult(); return; }
        var type = action.ControllerTypeInfo.AsType();
        var verb = context.HttpContext.Request.Method;
        var exactDeclaration = action.MethodInfo.DeclaringType == type;
        var kind = exactDeclaration ? TipoAccion(type, action.MethodInfo.Name, verb) : null;
        var security = exactDeclaration && EsSeguridadPropia(type, action.MethodInfo.Name, verb);
        try
        {
            if (!await ValidarContexto(context, user, type, action.MethodInfo.Name, verb, kind, security)) { Deny(context); return; }
        }
        catch (UnauthorizedAccessException) { Deny(context); return; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("No se pudo comprobar el acceso operativo ({TipoError}).", ex.GetType().Name);
            context.Result = new ObjectResult(new { success = false, message = "No pudimos comprobar los permisos del negocio. Intenta de nuevo." }) { StatusCode = 503 };
            return;
        }
        // Exceptions from downstream filters/actions preserve their own behavior.
        await next();
    }

    private async Task<bool> ValidarContexto(ResourceExecutingContext context, long user, Type type, string action, string verb, string? kind, bool security)
    {
        var ct = context.HttpContext.RequestAborted;
        var typed = await db.AccesosNegocio.AsNoTracking().AnyAsync(a => a.IdUsuario == user, ct);
        if (typed && kind is null && !security) return false;
        if (!typed && kind is null && !security) return true;
        var verified = await SeguridadAccesoNegocio.ComprobarAsync(db, user, ct);
        if (verified is null)
        {
            if (typed) return false;
            if (kind is null) return true;
            var admin = await (from ur in db.UsuarioRoles.AsNoTracking() join r in db.Roles.AsNoTracking() on ur.IdRol equals r.IdRol
                where ur.IdUsuario == user && ur.Estado == "ACTIVO" && r.Estado == "ACTIVO" select r.Codigo).ToListAsync(ct);
            return !admin.Contains("CONSULTA_CONTABLE_XPAY", StringComparer.Ordinal) && admin.Any(SeguridadAccesoNegocio.EsRolXpay);
        }
        if (kind is not null && kind != verified.Tipo) return false;
        if (kind == "EMPRESA" && type == typeof(LibranzaEmpresaController)
            && action is not (nameof(LibranzaEmpresaController.GetMisConvenios) or nameof(LibranzaEmpresaController.DescargarPlantilla)))
        {
            long? selected = null;
            if (context.HttpContext.Request.Query.TryGetValue("idConvenio", out var values))
            {
                if (values.Count != 1 || !long.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0) return false;
                selected = id;
            }
            // Query input cannot confer membership: the database must prove this
            // exact user owns the selected (or normal default) active agreement.
            if (!await SeguridadAccesoNegocio.EmpresaSeleccionadaVigenteAsync(db, user, selected, ct)) return false;
        }
        if (kind is not null) context.HttpContext.Items[ValidatedBusinessKey] = new Validation(user, type, action, verb);
        return true;
    }

    // Only this filter can produce the private context key. A token claim,
    // request header, URL, body or query string cannot produce this evidence.
    internal static bool EsNegocioValidado(ResourceExecutingContext context)
    {
        var action = context.ActionDescriptor as ControllerActionDescriptor;
        if (action is null || action.MethodInfo.DeclaringType != action.ControllerTypeInfo.AsType()
            || !context.HttpContext.Items.TryGetValue(ValidatedBusinessKey, out var raw) || raw is not Validation validation)
            return false;
        var claims = context.HttpContext.User.FindAll("idUsuario").ToArray();
        return claims.Length == 1 && claims[0].Value == validation.User.ToString(CultureInfo.InvariantCulture)
            && validation.Controller == action.ControllerTypeInfo.AsType() && validation.Action == action.MethodInfo.Name
            && validation.Verb == context.HttpContext.Request.Method && TipoAccion(validation.Controller, validation.Action, validation.Verb) is not null;
    }

    private static void Deny(ResourceExecutingContext c) => c.Result = new ObjectResult(new { success = false,
        message = "Tu cuenta no tiene acceso a esta operacion del negocio." }) { StatusCode = 403 };

    private static Dictionary<(Type, string, string), string> BuildBusiness()
    {
        var result = new Dictionary<(Type, string, string), string>();
        void Add<T>(string kind, string verb, params string[] actions)
        { foreach (var action in actions) result.Add((typeof(T), action, verb), kind); }
        Add<PrivatePilotBearerController>("COMERCIO", "GET", nameof(PrivatePilotBearerController.Configuracion),
            nameof(PrivatePilotBearerController.Actual), nameof(PrivatePilotBearerController.Intento), nameof(PrivatePilotBearerController.Pedido));
        Add<PrivatePilotBearerController>("COMERCIO", "POST", nameof(PrivatePilotBearerController.Crear));
        Add<BrebEnviosController>("COMERCIO", "GET", nameof(BrebEnviosController.IntentoComercio), nameof(BrebEnviosController.PreparacionComercio));
        Add<BrebEnviosController>("COMERCIO", "POST", nameof(BrebEnviosController.PrepararComercio), nameof(BrebEnviosController.ConfirmarComercio), nameof(BrebEnviosController.EstadoComercio));
        Add<ComercioPasarelaController>("COMERCIO", "GET", nameof(ComercioPasarelaController.Capacidades),
            nameof(ComercioPasarelaController.Listar), nameof(ComercioPasarelaController.Obtener), nameof(ComercioPasarelaController.Intento),
            nameof(ComercioPasarelaController.Resumen), nameof(ComercioPasarelaController.Establecimientos), nameof(ComercioPasarelaController.Ingresos),
            nameof(ComercioPasarelaController.QrsFijos), nameof(ComercioPasarelaController.IntentoQrFijo));
        Add<ComercioPasarelaController>("COMERCIO", "POST", nameof(ComercioPasarelaController.Crear), nameof(ComercioPasarelaController.CrearQrFijo));
        Add<PasarelaIntegracionController>("COMERCIO", "GET", nameof(PasarelaIntegracionController.Listar));
        Add<PasarelaIntegracionController>("COMERCIO", "POST", nameof(PasarelaIntegracionController.Crear), nameof(PasarelaIntegracionController.Verificar));
        Add<PasarelaIntegracionController>("COMERCIO", "DELETE", nameof(PasarelaIntegracionController.Revocar));
        Add<ComercioViewController>("COMERCIO", "GET", nameof(ComercioViewController.GetMiScope), nameof(ComercioViewController.GetDashboard),
            nameof(ComercioViewController.GetTotales), nameof(ComercioViewController.GetVentas), nameof(ComercioViewController.GetUltimoIdVentaQr), nameof(ComercioViewController.GetMiQr));
        Add<ComercioDisponibilidadController>("COMERCIO", "GET", nameof(ComercioDisponibilidadController.GetResumen),
            nameof(ComercioDisponibilidadController.ListarNoDisponibles), nameof(ComercioDisponibilidadController.ObtenerLiquidacion));
        Add<ComercioDisponibilidadController>("COMERCIO", "POST", nameof(ComercioDisponibilidadController.LiquidarAhora));
        Add<ComerciosController>("COMERCIO", "GET", nameof(ComerciosController.ListarRetiros), nameof(ComerciosController.GetRetiro));
        Add<ComerciosController>("COMERCIO", "POST", nameof(ComerciosController.SolicitarRetiro));
        // These are separate merchant-only actions, not the personal Bre-B APIs.
        // Their existing scope, financial switch and QA-only simulation guards run.
        Add<BrebController>("COMERCIO", "GET", nameof(BrebController.GetLlaveComercio), nameof(BrebController.GetRetirosComercio));
        Add<BrebController>("COMERCIO", "POST", nameof(BrebController.RegistrarLlaveComercio), nameof(BrebController.SimularRetiroComercio));
        Add<WalletRecargaComercioController>("COMERCIO", "GET", nameof(WalletRecargaComercioController.BuscarUsuario),
            nameof(WalletRecargaComercioController.ObtenerIntento), nameof(WalletRecargaComercioController.MisRecargas));
        Add<WalletRecargaComercioController>("COMERCIO", "POST", nameof(WalletRecargaComercioController.Recargar));
        Add<WalletCajaComercioController>("COMERCIO", "GET", nameof(WalletCajaComercioController.MiCajaActual), nameof(WalletCajaComercioController.Listar));
        Add<WalletCajaComercioController>("COMERCIO", "PATCH", nameof(WalletCajaComercioController.CorregirFondoInicial));
        Add<WalletCajaComercioController>("COMERCIO", "POST", nameof(WalletCajaComercioController.Abrir),
            nameof(WalletCajaComercioController.IniciarCuadre), nameof(WalletCajaComercioController.Cerrar), nameof(WalletCajaComercioController.Revisar));
        Add<WalletCierreDiarioComercioController>("COMERCIO", "GET", nameof(WalletCierreDiarioComercioController.Preview),
            nameof(WalletCierreDiarioComercioController.MisCierres), nameof(WalletCierreDiarioComercioController.Detalle));
        Add<WalletCierreDiarioComercioController>("COMERCIO", "POST", nameof(WalletCierreDiarioComercioController.Generar));
        Add<LibranzaEmpresaController>("EMPRESA", "GET", nameof(LibranzaEmpresaController.GetMisConvenios), nameof(LibranzaEmpresaController.GetMiConvenio),
            nameof(LibranzaEmpresaController.GetEmpleados), nameof(LibranzaEmpresaController.DescargarPlantilla), nameof(LibranzaEmpresaController.GetCobros),
            nameof(LibranzaEmpresaController.GetLotes), nameof(LibranzaEmpresaController.GetLote));
        Add<LibranzaEmpresaController>("EMPRESA", "POST", nameof(LibranzaEmpresaController.ImportarEmpleados), nameof(LibranzaEmpresaController.AplicarPago),
            nameof(LibranzaEmpresaController.CrearLote), nameof(LibranzaEmpresaController.GenerarQrLote), nameof(LibranzaEmpresaController.CancelarLote));
        return result;
    }
}
