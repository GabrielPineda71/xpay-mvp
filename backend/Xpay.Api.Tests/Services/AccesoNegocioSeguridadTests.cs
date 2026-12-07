using System.Data.Common;
using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Controllers;
using Xpay.Api.Data;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class AccesoNegocioSeguridadTests
{
    [Theory]
    [InlineData("COMERCIO", "COMERCIO", true)]
    [InlineData("EMPRESA", "EMPRESA", true)]
    [InlineData("USUARIO_FINAL", "USUARIO_FINAL", false)]
    [InlineData("SUPERUSUARIO", "COMERCIO", false)]
    [InlineData("CONSULTA_CONTABLE_XPAY", "EMPRESA", false)]
    [InlineData("comercio", "COMERCIO", false)]
    public void Operational_role_is_exact_and_never_a_personal_or_privileged_role(string role, string kind, bool expected)
        => Assert.Equal(expected, SeguridadAccesoNegocio.RolesTipadosValidos(new[] { role }, kind));

    [Theory]
    [InlineData("COMERCIO", "SUPERUSUARIO")]
    [InlineData("EMPRESA", "CONSULTA_CONTABLE_XPAY")]
    [InlineData("COMERCIO", "USUARIO_FINAL")]
    [InlineData("EMPRESA", "ADMIN_XPAY")]
    [InlineData("COMERCIO", "EMPRESA")]
    [InlineData("COMERCIO", "COMERCIO")]
    public void Mixed_or_duplicate_roles_cannot_become_an_operational_account(string first, string second)
        => Assert.False(SeguridadAccesoNegocio.RolesTipadosValidos(new[] { first, second }, first));

    [Theory]
    [InlineData("COMERCIO", "GERENTE_COMERCIO")]
    [InlineData("COMERCIO", "ADMIN_TIENDA")]
    [InlineData("COMERCIO", "CAJERO")]
    [InlineData("COMERCIO", "CONSULTA_COMERCIO")]
    [InlineData("EMPRESA", "GERENTE_EMPRESA")]
    [InlineData("EMPRESA", "AUXILIAR_NOMINA")]
    [InlineData("EMPRESA", "PAGADOR_EMPRESA")]
    [InlineData("EMPRESA", "CONSULTA_EMPRESA")]
    public void Known_legacy_roles_are_compatible_only_with_their_bound_domain(string kind, string role)
    {
        Assert.True(SeguridadAccesoNegocio.RolesLegadosValidos(new[] { kind, "USUARIO_FINAL", role }, kind));
        Assert.False(SeguridadAccesoNegocio.RolesLegadosValidos(new[] { role }, kind == "COMERCIO" ? "EMPRESA" : "COMERCIO"));
        Assert.False(SeguridadAccesoNegocio.RolesTipadosValidos(new[] { kind, role }, kind));
    }

    [Theory]
    [InlineData("COMERCIO", "EMPRESA")]
    [InlineData("COMERCIO", "SUPERUSUARIO")]
    [InlineData("EMPRESA", "CONSULTA_CONTABLE_XPAY")]
    [InlineData("EMPRESA", "COMERCIO")]
    [InlineData("COMERCIO", "OTRO_COMERCIO")]
    [InlineData("EMPRESA", "gerente_empresa")]
    [InlineData("COMERCIO", "ADMIN_TIENDA ")]
    public void Incompatible_unknown_or_privileged_roles_cannot_bypass_legacy_business_validation(string kind, string role)
        => Assert.False(SeguridadAccesoNegocio.RolesLegadosValidos(new[] { kind, role }, kind));

    [Theory]
    [InlineData("mail@example.invalid", "mail@example.invalid", true, true)]
    [InlineData(" MAIL@example.invalid ", "mail@example.invalid", true, true)]
    [InlineData("mail@example.invalid", "mail@example.invalid", false, false)]
    [InlineData("mail+other@example.invalid", "mail@example.invalid", true, false)]
    [InlineData("mail@example.invalid", "MAIL@example.invalid", true, false)]
    [InlineData("mail@example.invalid", "mail@example.invalid ", true, false)]
    public void Confirmation_binds_the_frozen_normalized_recipient_without_alias_adoption(string actual, string approved, bool verified, bool expected)
        => Assert.Equal(expected, SeguridadAccesoNegocio.CorreoConfirmado(actual, approved, verified));

    [Fact]
    public void Personal_financial_identity_and_admin_actions_are_outside_the_business_boundary()
    {
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(UsuariosController), "ObtenerMiPerfil", "GET"));
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(PreparacionWalletController), "Activar", "POST"));
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(KycController), "VeriffSession", "POST"));
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(ComerciosAliadosController), "Crear", "POST"));
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(ComerciosController), "ConfirmarPago", "POST"));
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(ComerciosController), "RechazarRetiro", "POST"));
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(ComerciosController), "LiquidarVentaQr", "POST"));
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(LedgerConsultasController), "ListarLedgerTransacciones", "GET"));
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(BrebController), "SimularRetiro", "POST"));
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(BrebController), "GetCuentaOperativa", "GET"));
        Assert.Equal("COMERCIO", AccesoNegocioScopeFilter.TipoAccion(typeof(BrebController), "GetLlaveComercio", "GET"));
    }

    [Fact]
    public void Action_and_http_method_are_bound_not_just_controller_or_url_prefix()
    {
        Assert.Equal("COMERCIO", AccesoNegocioScopeFilter.TipoAccion(typeof(ComercioViewController), "GetDashboard", "GET"));
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(ComercioViewController), "GetDashboard", "POST"));
        Assert.Equal("EMPRESA", AccesoNegocioScopeFilter.TipoAccion(typeof(LibranzaEmpresaController), "GenerarQrLote", "POST"));
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(LibranzaEmpresaController), "GenerarQrLote", "GET"));
        Assert.True(AccesoNegocioScopeFilter.EsSeguridadPropia(typeof(PinController), "Crear", "POST"));
        Assert.False(AccesoNegocioScopeFilter.EsSeguridadPropia(typeof(UsuariosController), "ActualizarMiPerfil", "PATCH"));
        Assert.False(AccesoNegocioScopeFilter.EsSeguridadPropia(typeof(PinController), "Crear", "GET"));
    }

    [Fact]
    public void A_customer_cannot_produce_business_evidence_with_claims_headers_items_or_query()
    {
        var context = Context(typeof(ComercioViewController), "GetDashboard", "GET", new Claim("idUsuario", "7"), new Claim(ClaimTypes.Role, "COMERCIO"));
        context.HttpContext.Request.Headers["X-Acceso-Negocio"] = "ACTIVO";
        context.HttpContext.Request.QueryString = new("?tipo=COMERCIO&correoVerificado=true&idComercioAliado=1");
        context.HttpContext.Items["ValidatedBusinessKey"] = true;
        context.HttpContext.Items["AccesoNegocioValidado"] = true;
        Assert.False(AccesoNegocioScopeFilter.EsNegocioValidado(context));
    }

    [Fact]
    public async Task Database_failure_returns_503_and_never_executes_a_customer_action()
    {
        var stop = new StopBeforeNetwork();
        await using var db = Db(stop);
        var filter = new AccesoNegocioScopeFilter(db, NullLogger<AccesoNegocioScopeFilter>.Instance);
        var context = Context(typeof(ComercioViewController), "GetDashboard", "GET", new Claim("idUsuario", "7"));
        var ran = false;
        await filter.OnResourceExecutionAsync(context, () => { ran = true; throw new Exception("must not execute"); });
        Assert.False(ran);
        Assert.Equal(503, Assert.IsType<ObjectResult>(context.Result).StatusCode);
        Assert.Equal(1, stop.Calls);
    }

    [Theory]
    [InlineData("0", null)]
    [InlineData("01", null)]
    [InlineData("+1", null)]
    [InlineData("1 ", null)]
    [InlineData("1", "1")]
    public async Task Invalid_or_ambiguous_user_claim_is_rejected_before_any_database_access(string id, string? duplicate)
    {
        var stop = new StopBeforeNetwork();
        await using var db = Db(stop);
        var filter = new AccesoNegocioScopeFilter(db, NullLogger<AccesoNegocioScopeFilter>.Instance);
        var claims = new List<Claim> { new("idUsuario", id) }; if (duplicate is not null) claims.Add(new("idUsuario", duplicate));
        var context = Context(typeof(ComercioViewController), "GetDashboard", "GET", claims.ToArray());
        await filter.OnResourceExecutionAsync(context, () => throw new Exception("must not execute"));
        Assert.IsType<UnauthorizedResult>(context.Result); Assert.Equal(0, stop.Calls);
    }

    [Fact]
    public void Operational_mapping_has_unique_user_and_request_without_personal_wallet_relationship()
    {
        using var db = Db();
        var model = db.Model.FindEntityType(typeof(AccesoNegocio))!;
        Assert.Contains(model.GetIndexes(), x => x.IsUnique && x.Properties.Select(p => p.Name).SequenceEqual(new[] { "IdUsuario" }));
        Assert.Contains(model.GetIndexes(), x => x.IsUnique && x.Properties.Select(p => p.Name).SequenceEqual(new[] { "IdSolicitudUsuarioComercio" }));
        Assert.DoesNotContain(model.GetForeignKeys(), x => x.PrincipalEntityType.ClrType == typeof(Wallet));
        var invite = db.Model.FindEntityType(typeof(InvitacionAccesoNegocio))!;
        Assert.Equal(32, invite.FindProperty("TokenHash")!.GetMaxLength());
        Assert.Contains(invite.GetIndexes(), x => x.IsUnique && x.Properties.Single().Name == "TokenHash");
        Assert.DoesNotContain(invite.GetForeignKeys(), x => x.PrincipalEntityType.ClrType == typeof(UsuarioToken));
    }

    [Fact]
    public void Business_money_actions_retain_their_independent_financial_switch()
    {
        foreach (var (type, name) in new[] { (typeof(ComerciosController), "SolicitarRetiro"),
            (typeof(ComercioDisponibilidadController), "LiquidarAhora"), (typeof(WalletRecargaComercioController), "Recargar"),
            (typeof(LibranzaEmpresaController), "GenerarQrLote"), (typeof(LibranzaEmpresaController), "CrearLote") })
            Assert.NotNull(type.GetMethod(name)!.GetCustomAttribute<OperacionFinancieraAttribute>());
    }

    private static XpayDbContext Db(params IInterceptor[] interceptors)
        => new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer("Server=localhost;Database=synthetic_no_open;Integrated Security=true;TrustServerCertificate=true;")
            .AddInterceptors(interceptors).Options);
    private static ResourceExecutingContext Context(Type type, string method, string verb, params Claim[] claims)
    {
        var http = new DefaultHttpContext(); http.Request.Method = verb;
        http.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "synthetic"));
        var descriptor = new ControllerActionDescriptor { ControllerTypeInfo = type.GetTypeInfo(), MethodInfo = type.GetMethod(method)!, ActionName = method };
        return new(new ActionContext(http, new RouteData(), descriptor), new List<IFilterMetadata>(), new List<IValueProviderFactory>());
    }
    private sealed class StopBeforeNetwork : DbConnectionInterceptor
    {
        public int Calls { get; private set; }
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        { Calls++; throw new InvalidOperationException("synthetic transport unavailable; never open a socket"); }
    }
}
