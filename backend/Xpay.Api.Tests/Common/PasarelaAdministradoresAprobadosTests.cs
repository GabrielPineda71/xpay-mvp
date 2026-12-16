using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.DTOs;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Common;

public sealed class PasarelaAdministradoresAprobadosTests
{
    private static ComercioScope Scope(string role="ADMIN_COMERCIO",long? merchant=13) =>
        new(99,role,4,merchant,null,true,false,false,false,false,false);
    private static ComercioPasarelaCobrosService Service(string? policy="true",string? merchants="12",
        string qr="true",string? privateMode=null,bool financial=true,string checkout="https://checkout.example")
    {
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            [ComercioPasarelaCobrosService.FeatureFlag]=qr,
            [ComercioPasarelaCobrosService.AdministradoresAprobadosFlag]=policy,
            ["XPAY_PASARELA_COMERCIOS_HABILITADOS"]=merchants,
            [PasarelaPilotoEmisionPolicy.Mode]=privateMode,
            ["XPAY_PASARELA_CHECKOUT_BASE_URL"]=checkout
        }).Build();
        return new(null!,config,null!,null!,null!,null!,financial?ControlesFinancierosPrueba.Habilitado():ControlesFinancierosPrueba.CerradoEnProduccion(),
            new EphemeralDataProtectionProvider(),NullLogger<ComercioPasarelaCobrosService>.Instance);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("false")]
    [InlineData("True")]
    [InlineData("1")]
    [InlineData("invalid")]
    public void La_ampliacion_requiere_true_explicito(string? value) =>
        Assert.Throws<PasarelaNoDisponibleException>(()=>Service(value).ExigirPuedeCrearCobros(Scope()));

    [Fact]
    public void La_politica_alcanza_administradores_de_IDs_no_enumerados_sin_mutar_su_scope()
    {
        foreach(var id in new long[]{13,8541})
        {
            var scope=Scope(merchant:id);Assert.False(scope.PuedeGenerarQr);
            Service().ExigirPuedeConfigurarIntegracion(scope);
            Assert.True(Service().GatewayCompletoDisponible(scope));
            Assert.False(scope.PuedeGenerarQr);Assert.Equal("ADMIN_COMERCIO",scope.RolComercio);
        }
    }

    [Theory]
    [InlineData("CAJERO")]
    [InlineData("ADMIN_SEDE_COMERCIO")]
    public void La_ampliacion_no_promueve_roles_subordinados(string role) =>
        Assert.Throws<PasarelaNoDisponibleException>(()=>Service().ExigirPuedeCrearCobros(Scope(role)));

    [Theory]
    [InlineData("USUARIO_FINAL")]
    [InlineData("ADMIN_XPAY")]
    [InlineData("CONSULTA_CONTABLE_XPAY")]
    [InlineData("UNKNOWN")]
    public void La_politica_no_autoriza_roles_ajenos_al_comercio(string role) =>
        Assert.Throws<UnauthorizedAccessException>(()=>Service().ExigirPuedeCrearCobros(Scope(role)));

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    [InlineData(-1L)]
    public void Un_administrador_sin_comercio_positivo_no_recibe_acceso(long? merchant) =>
        Assert.Throws<PasarelaNoDisponibleException>(()=>Service().ExigirPuedeCrearCobros(Scope(merchant:merchant)));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("*")]
    [InlineData("12,,13")]
    [InlineData("12,-1")]
    public void Una_lista_malformada_sigue_cerrando_el_acceso(string? merchants) =>
        Assert.Throws<PasarelaNoDisponibleException>(()=>Service(merchants:merchants).ExigirPuedeCrearCobros(Scope()));

    [Theory]
    [InlineData("CAJERO")]
    [InlineData("ADMIN_SEDE_COMERCIO")]
    public void La_autorizacion_explicita_anterior_de_la_sede_se_conserva(string role)
    {
        var scope=Scope(role,12);Service().ExigirPuedeCrearCobros(scope);
        Assert.False(scope.PuedeGenerarQr);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("invalid")]
    public void El_modo_privado_o_invalido_no_se_abre_por_la_nueva_politica(string mode) =>
        Assert.False(Service(privateMode:mode).GatewayCompletoDisponible(Scope()));

    [Theory]
    [InlineData("*")]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("11111111-1111-4111-8111-111111111111,")]
    [InlineData("11111111-1111-4111-8111-111111111111,11111111-1111-4111-8111-111111111111")]
    public void La_lista_manual_de_notificaciones_malformada_no_admite_la_politica_nueva(string value)
    {
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            [ComercioPasarelaCobrosService.AdministradoresAprobadosFlag]="true",
            [PasarelaNotificacionDeliveryPolicy.AllowedIntegrations]=value
        }).Build();
        Assert.False(PasarelaNotificacionDeliveryPolicy.ExplicitSelectionIsValid(config));
        Assert.Empty(PasarelaNotificacionDeliveryPolicy.AllowedIds(config,AmbienteXpayTests.Ambiente("Production"))!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void Lista_manual_vacia_no_es_un_comodin_de_destinos_en_produccion(string? value)
    {
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        { [PasarelaNotificacionDeliveryPolicy.AllowedIntegrations]=value }).Build();
        Assert.True(PasarelaNotificacionDeliveryPolicy.ExplicitSelectionIsValid(config));
        Assert.Empty(PasarelaNotificacionDeliveryPolicy.AllowedIds(config,AmbienteXpayTests.Ambiente("Production"))!);
    }

    [Fact]
    public void Los_interruptores_y_el_checkout_seguro_siguen_siendo_obligatorios()
    {
        Assert.False(Service(qr:"false").GatewayCompletoDisponible(Scope()));
        Assert.False(Service(financial:false).GatewayCompletoDisponible(Scope()));
        Assert.False(Service(checkout:"http://localhost").GatewayCompletoDisponible(Scope()));
    }
}
