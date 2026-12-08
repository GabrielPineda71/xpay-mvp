using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Controllers;
using Xpay.Api.Data;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Common;

public sealed class PasarelaBusinessBoundaryTests
{
    [Theory]
    [InlineData(typeof(ComercioPasarelaController))]
    [InlineData(typeof(PasarelaIntegracionController))]
    public void Approved_business_boundary_names_every_merchant_action_and_only_its_actual_verb(Type controller)
    {
        var methods = controller.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.DeclaredOnly);
        foreach (var action in methods)
        foreach (var route in action.GetCustomAttributes(typeof(HttpMethodAttribute), false).Cast<HttpMethodAttribute>())
        foreach (var verb in route.HttpMethods)
        {
            Assert.Equal("COMERCIO", AccesoNegocioScopeFilter.TipoAccion(controller, action.Name, verb));
            Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(UsuariosController), action.Name, verb));
            foreach (var other in new[] { "GET", "POST", "PUT", "PATCH", "DELETE" }.Except(route.HttpMethods))
                Assert.Null(AccesoNegocioScopeFilter.TipoAccion(controller, action.Name, other));
        }
    }

    [Fact]
    public void Business_actions_do_not_turn_public_or_integration_key_routes_into_personal_onboarding_exceptions()
    {
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(PasarelaApiController), nameof(PasarelaApiController.Crear), "POST"));
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(PasarelaPublicoController), nameof(PasarelaPublicoController.Obtener), "GET"));
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(PreparacionWalletController), nameof(PreparacionWalletController.Activar), "POST"));
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(KycController), nameof(KycController.VeriffSession), "POST"));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("5000", "5000")]
    [InlineData("5000.25", "5000.25")]
    public void Optional_issuance_ceiling_preserves_exact_COP_precision(string? setting, string? expected)
    {
        var actual = ComercioPasarelaCobrosService.MontoMaximoConfigurado(Configuration(setting));
        Assert.Equal(expected is null ? (decimal?)null : decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), actual);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("5000,50")]
    [InlineData("5,000")]
    [InlineData("5000.001")]
    [InlineData("1e4")]
    [InlineData(" ")]
    [InlineData("99999999999999999")]
    [InlineData("NaN")]
    public void Malformed_issuance_ceiling_fails_closed(string setting)
        => Assert.Throws<PasarelaNoDisponibleException>(() => ComercioPasarelaCobrosService.MontoMaximoConfigurado(Configuration(setting)));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("false")]
    [InlineData("invalid")]
    public void Dynamic_approval_does_not_implicitly_enable_amountless_static_QRs(string? setting)
    {
        var (service, scope) = StaticService(setting);
        Assert.True(service.GatewayCompletoDisponible(scope));
        Assert.False(service.PuedeCrearQrFijos(scope));
        Assert.Throws<PasarelaNoDisponibleException>(() => service.ExigirPuedeCrearQrFijos(scope));
    }

    [Fact]
    public void Explicit_static_approval_keeps_all_dynamic_merchant_controls()
    {
        var (service, scope) = StaticService("true");
        Assert.True(service.PuedeCrearQrFijos(scope));
        service.ExigirPuedeCrearQrFijos(scope);
        Assert.False(service.PuedeCrearQrFijos(scope with { IdComercioExistente = 99 }));
        Assert.False(service.PuedeCrearQrFijos(scope with { RolComercio = "CONSULTA_CONTABLE_XPAY" }));
    }

    [Fact]
    public void Model_keeps_business_approval_BreB_destinations_and_POS_invoice_uniqueness_together()
    {
        using var db = new XpayDbContext(new DbContextOptionsBuilder<XpayDbContext>()
            .UseSqlServer("Server=localhost;Database=synthetic_metadata_only;Integrated Security=true;TrustServerCertificate=true").Options);
        Assert.NotNull(db.Model.FindEntityType(typeof(AccesoNegocio)));
        Assert.NotNull(db.Model.FindEntityType(typeof(PassportBrebDestinoOperacion)));
        var entity = db.Model.FindEntityType(typeof(PasarelaCobro))!;
        var index = Assert.Single(entity.GetIndexes(), i => i.GetDatabaseName() == "uq_pasarela_cobro_pedido_pos");
        Assert.True(index.IsUnique);
        Assert.Equal(new[] { nameof(PasarelaCobro.IdComercio), nameof(PasarelaCobro.IdEstablecimiento), nameof(PasarelaCobro.ReferenciaPedido) },
            index.Properties.Select(p => p.Name));
        Assert.Equal("[id_integracion] IS NULL", index.GetFilter());
    }

    private static IConfiguration Configuration(string? setting) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { [ComercioPasarelaCobrosService.MontoMaximoFlag] = setting }).Build();

    private static (ComercioPasarelaCobrosService, Xpay.Api.DTOs.ComercioScope) StaticService(string? fixedFlag)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [ComercioPasarelaCobrosService.FeatureFlag] = "true",
            [ComercioPasarelaCobrosService.QrFijoFlag] = fixedFlag,
            ["XPAY_PASARELA_COMERCIOS_HABILITADOS"] = "12",
            ["XPAY_PASARELA_CHECKOUT_BASE_URL"] = "https://checkout.example"
        }).Build();
        return (new(null!, configuration, null!, null!, null!, null!, ControlesFinancierosPrueba.Habilitado(),
            new EphemeralDataProtectionProvider(), NullLogger<ComercioPasarelaCobrosService>.Instance),
            new(99, "ADMIN_COMERCIO", 4, 12, null, true, false, false, false, false, false));
    }
}
