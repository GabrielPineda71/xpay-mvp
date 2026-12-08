using Microsoft.Extensions.Configuration;
using Xpay.Api.DTOs;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Common;

public sealed class PasarelaPilotoEmisionTests
{
    [Theory][InlineData("true")][InlineData("invalid")]
    public void Private_or_invalid_mode_hides_full_gateway_even_if_the_store_is_disabled(string mode)
    {
        var s=Settings();s[PasarelaPilotoEmisionPolicy.Mode]=mode;s["XPAY_PROD_PILOT_STORE_ENABLED"]="false";
        s[ComercioPasarelaCobrosService.FeatureFlag]="true";s["XPAY_PASARELA_COMERCIOS_HABILITADOS"]="81";
        var core=new ComercioPasarelaCobrosService(null!,Config(s),null!,null!,null!,null!,null!,
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ComercioPasarelaCobrosService>.Instance);
        Assert.False(core.GatewayCompletoDisponible(Scope()));
    }
    private static readonly Guid Integration = Guid.Parse("93c335a1-67a0-43d8-8813-1772c235cc31");
    private static readonly Guid Order = Guid.Parse("0f72f9b6-6055-4ea0-a186-a39b8b8d300e");
    internal static Dictionary<string,string?> Settings(long actor=91,long merchant=81,Guid? integration=null) => new()
    {
        [PasarelaPilotoEmisionPolicy.Mode]="true",["ASPNETCORE_ENVIRONMENT"]="Production",
        ["XPAY_PROD_PILOT_STORE_ENABLED"]="true",["XPAY_PROD_PILOT_STORE_CREATION_ENABLED"]="true",
        ["XPAY_PROD_PILOT_STORE_OPERATOR_ID"]=actor.ToString(),["XPAY_PROD_PILOT_STORE_MERCHANT_ID"]=merchant.ToString(),
        ["XPAY_PROD_PILOT_STORE_RUN_ID"]=Guid.NewGuid().ToString("D"),
        ["XPAY_PROD_PILOT_STORE_INTEGRATION_ID"]=(integration??Integration).ToString("D"),
        ["XPAY_PROD_PILOT_STORE_AMOUNT"]="5000",["XPAY_PROD_PILOT_STORE_MAX_ORDERS"]="1",
        ["XPAY_PROD_PILOT_STORE_CREATION_UNTIL_UTC"]=DateTimeOffset.UtcNow.AddHours(1).ToString("O")
    };
    private static IConfiguration Config(Dictionary<string,string?>? values=null)=>new ConfigurationBuilder().AddInMemoryCollection(values??Settings()).Build();
    private static ComercioScope Scope(long actor=91,long merchant=81)=>new(actor,"ADMIN_COMERCIO",71,merchant,null,true,false,false,false,false,false);
    private static PasarelaIntegracion Row()=>new(){IdPublico=Integration,IdActorUsuario=91,IdComercio=81,Estado="ACTIVE",
        TiendaOrigen=PasarelaPilotoEmisionPolicy.Store,CallbackPath="/piloto-tienda/api/xpay/eventos"};
    private static CrearCobroPasarelaRequest Request(decimal amount=5000)=>new(amount,"PILOT-"+Order.ToString("N"),
        RetornoUrl:PasarelaPilotoEmisionPolicy.Store+"/pedido/"+Order.ToString("D"));
    [Fact]public void Default_absent_or_false_preserves_normal_gateway_policy()
    {
        foreach(var value in new string?[]{null,"false"})
        {var s=Settings();s[PasarelaPilotoEmisionPolicy.Mode]=value;Assert.False(PasarelaPilotoEmisionPolicy.EsPrivado(Config(s)));
         Assert.Equal(0,PasarelaPilotoEmisionPolicy.ExigirSolicitud(Config(s),Scope(999),Request(),null,DateTimeOffset.UtcNow));}
    }
    [Theory][InlineData("True")][InlineData("invalid")][InlineData(" ")]
    public void Malformed_restriction_mode_fails_closed(string value)
    {var s=Settings();s[PasarelaPilotoEmisionPolicy.Mode]=value;Assert.Throws<PasarelaNoDisponibleException>(()=>PasarelaPilotoEmisionPolicy.EsPrivado(Config(s)));}
    [Fact]public void Approved_actor_can_bootstrap_metadata_before_store_or_integration_is_enabled()
    {
        var s=Settings();s.Remove("XPAY_PROD_PILOT_STORE_INTEGRATION_ID");s["XPAY_PROD_PILOT_STORE_ENABLED"]="false";
        PasarelaPilotoEmisionPolicy.ExigirActor(Config(s),Scope());
        Assert.Throws<PasarelaNoDisponibleException>(()=>PasarelaPilotoEmisionPolicy.ExigirSolicitud(Config(s),Scope(),Request(),Row(),DateTimeOffset.UtcNow));
        Assert.Throws<UnauthorizedAccessException>(()=>PasarelaPilotoEmisionPolicy.ExigirQrFijoPermitido(Config(s)));
    }
    [Theory][InlineData(92,81)][InlineData(91,82)]
    public void Same_merchant_other_operator_and_other_merchant_are_denied(long uid,long merchant)
        =>Assert.Throws<UnauthorizedAccessException>(()=>PasarelaPilotoEmisionPolicy.ExigirActor(Config(),Scope(uid,merchant)));
    [Theory][InlineData(4999)][InlineData(5001)]
    public void Only_the_approved_exact_amount_can_be_issued(decimal amount)
        =>Assert.Throws<UnauthorizedAccessException>(()=>PasarelaPilotoEmisionPolicy.ExigirSolicitud(Config(),Scope(),Request(amount),Row(),DateTimeOffset.UtcNow));
    [Fact]public void POS_and_other_integration_keys_cannot_emit_for_the_selected_merchant()
    {
        Assert.Throws<UnauthorizedAccessException>(()=>PasarelaPilotoEmisionPolicy.ExigirSolicitud(Config(),Scope(),Request(),null,DateTimeOffset.UtcNow));
        var row=Row();row.IdPublico=Guid.NewGuid();
        Assert.Throws<UnauthorizedAccessException>(()=>PasarelaPilotoEmisionPolicy.ExigirSolicitud(Config(),Scope(),Request(),row,DateTimeOffset.UtcNow));
    }
    [Theory][InlineData("XPAY_PROD_PILOT_STORE_CREATION_ENABLED","false")][InlineData("XPAY_PROD_PILOT_STORE_ENABLED","false")]
    [InlineData("XPAY_PROD_PILOT_STORE_MAX_ORDERS","4")][InlineData("XPAY_PROD_PILOT_STORE_AMOUNT","5001")]
    [InlineData("XPAY_PROD_PILOT_STORE_CREATION_UNTIL_UTC","")][InlineData("ASPNETCORE_ENVIRONMENT","QA")]
    public void Paused_missing_or_unsafe_creation_configuration_does_not_reopen_general_issuance(string key,string value)
    {var s=Settings();s[key]=value;Assert.Throws<PasarelaNoDisponibleException>(()=>PasarelaPilotoEmisionPolicy.ExigirSolicitud(Config(s),Scope(),Request(),Row(),DateTimeOffset.UtcNow));}
    [Fact]public void Return_and_order_reference_must_identify_the_same_private_order()
    {
        var config=Config();Assert.Equal(1,PasarelaPilotoEmisionPolicy.ExigirSolicitud(config,Scope(),Request(),Row(),DateTimeOffset.UtcNow));
        Assert.Throws<UnauthorizedAccessException>(()=>PasarelaPilotoEmisionPolicy.ExigirSolicitud(config,Scope(),Request()with{ReferenciaPedido="other"},Row(),DateTimeOffset.UtcNow));
        Assert.Throws<UnauthorizedAccessException>(()=>PasarelaPilotoEmisionPolicy.ExigirSolicitud(config,Scope(),Request()with{RetornoUrl="https://other.example/"},Row(),DateTimeOffset.UtcNow));
        Assert.Throws<PasarelaNoDisponibleException>(()=>PasarelaPilotoEmisionPolicy.ExigirSolicitud(config,Scope(),Request(),Row(),DateTimeOffset.UtcNow.AddDays(1)));
    }
}
