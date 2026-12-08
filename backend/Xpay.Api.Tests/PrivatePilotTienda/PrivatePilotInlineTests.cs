using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Xpay.Api.Common;
using Xpay.Api.DTOs;
using Xpay.Api.Models;
using Xpay.Api.PrivatePilotTienda;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.PrivatePilotTienda;

public sealed class PrivatePilotInlineTests
{
    internal static Dictionary<string,string?> Settings()
    {
        var s=PrivatePilotPureTests.Settings();s[PasarelaPilotoEmisionPolicy.Mode]="false";
        s[PrivatePilotPolicy.Prefix+"INLINE_ENABLED"]="true";
        s[PrivatePilotPolicy.Prefix+"API_ORIGIN"]=PrivatePilotPolicy.NativeOrigin;
        s["ASPNETCORE_ENVIRONMENT"]="Production";
        return s;
    }
    private static IConfiguration Config(Dictionary<string,string?>? s=null)=>new ConfigurationBuilder().AddInMemoryCollection(s??Settings()).Build();
    private static ComercioScope Scope(long actor=456)=>new(actor,"ADMIN_COMERCIO",71,123,null,true,false,false,false,false,false);
    private static PasarelaIntegracion Integration()=>new(){IdPublico=PrivatePilotPureTests.Integration,IdActorUsuario=456,IdComercio=123,
        TiendaOrigen=PrivatePilotPolicy.NativeOrigin+"/piloto-tienda",CallbackPath="/piloto-tienda/api/xpay/eventos",Estado="ACTIVE"};
    private static CrearCobroPasarelaRequest Request()=>new(5000,"PILOT-"+Guid.NewGuid().ToString("N"));

    [Fact]public void Native_inline_demo_keeps_general_POS_open_and_uses_no_return_URL()
    {
        var s=Settings();Assert.True(PrivatePilotPureTests.Policy(s).TryGet(out var c));Assert.True(c.InlineDemo);
        var config=Config(s);Assert.False(PasarelaPilotoEmisionPolicy.EsPrivado(config));
        Assert.Equal(1,PasarelaPilotoEmisionPolicy.ExigirSolicitud(config,Scope(),Request(),Integration(),DateTimeOffset.UtcNow));
        Assert.Equal(0,PasarelaPilotoEmisionPolicy.ExigirSolicitud(config,Scope(),new(2000,"POS-normal"),null,DateTimeOffset.UtcNow));
        var unrelated=Integration();unrelated.IdPublico=Guid.NewGuid();
        Assert.Equal(0,PasarelaPilotoEmisionPolicy.ExigirSolicitud(config,Scope(999),new(2000,"otra-tienda"),unrelated,DateTimeOffset.UtcNow));
    }
    [Theory]
    [InlineData("http://xpay-api-prod.azurewebsites.net")]
    [InlineData("https://xpay-api-prod.azurewebsites.net/")]
    [InlineData("https://xpay-api-prod.azurewebsites.net.evil.invalid")]
    [InlineData("https://api-qa.xpaycol.com")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://xpay-api-prod.azurewebsites.net:8443")]
    [InlineData("https://user@xpay-api-prod.azurewebsites.net")]
    [InlineData("https://xpay-api-prod.azurewebsites.net?host=other")]
    public void Origin_is_a_closed_enum_never_browser_input(string origin)
    {
        var s=Settings();s[PrivatePilotPolicy.Prefix+"API_ORIGIN"]=origin;
        Assert.False(PrivatePilotPureTests.Policy(s).TryGet(out _));
        Assert.Throws<PasarelaNoDisponibleException>(()=>PasarelaPilotoEmisionPolicy.OriginInline(Config(s)));
    }
    [Theory][InlineData("AMOUNT","4999")][InlineData("MAX_ORDERS","2")][InlineData("INLINE_ENABLED","True")]
    public void Inline_requires_exact_fixed_amount_and_one_order(string k,string v)
    {var s=Settings();s[PrivatePilotPolicy.Prefix+k]=v;Assert.False(PrivatePilotPureTests.Policy(s).TryGet(out _));}
    [Fact]public void Inline_does_not_repurpose_QA_or_the_old_cookie_channel()
    {
        Assert.False(PrivatePilotPureTests.Policy(Settings(),"QA").TryGet(out _));
        var s=Settings();s[PasarelaPilotoEmisionPolicy.Mode]="true";Assert.False(PrivatePilotPureTests.Policy(s).TryGet(out _));
        s=PrivatePilotPureTests.Settings();s[PrivatePilotPolicy.Prefix+"API_ORIGIN"]=PrivatePilotPolicy.NativeOrigin;
        Assert.False(PrivatePilotPureTests.Policy(s).TryGet(out _));
    }
    [Theory][InlineData("INLINE_ENABLED","false")][InlineData("ENABLED","false")][InlineData("CREATION_ENABLED","false")]
    public void Pausing_demo_never_reopens_direct_API_key_issuance(string k,string v)
    {
        var s=Settings();s[PrivatePilotPolicy.Prefix+k]=v;
        Assert.True(PasarelaPilotoEmisionPolicy.EsIntegracionInlineAdministrada(Config(s),PrivatePilotPureTests.Integration));
        Assert.Throws<PasarelaNoDisponibleException>(()=>PasarelaPilotoEmisionPolicy.ExigirSolicitud(Config(s),Scope(),Request(),Integration(),DateTimeOffset.UtcNow));
        Assert.Equal(0,PasarelaPilotoEmisionPolicy.ExigirSolicitud(Config(s),Scope(),new(5000,"POS-normal"),null,DateTimeOffset.UtcNow));
    }
    [Theory][InlineData(null)][InlineData("")][InlineData("not-a-guid")]
    public void Missing_selected_integration_closes_external_creation_but_not_normal_POS(string? id)
    {
        var s=Settings();s[PrivatePilotPolicy.Prefix+"INTEGRATION_ID"]=id;
        Assert.False(PrivatePilotPureTests.Policy(s).TryGet(out _));
        Assert.Throws<PasarelaNoDisponibleException>(()=>PasarelaPilotoEmisionPolicy.ExigirSolicitud(Config(s),Scope(),Request(),Integration(),DateTimeOffset.UtcNow));
        Assert.Equal(0,PasarelaPilotoEmisionPolicy.ExigirSolicitud(Config(s),Scope(),new(5000,"POS-normal"),null,DateTimeOffset.UtcNow));
    }
    [Fact]public void Wrong_operator_or_browser_return_cannot_authorize_demo_order()
    {
        Assert.Throws<UnauthorizedAccessException>(()=>PasarelaPilotoEmisionPolicy.ExigirSolicitud(Config(),Scope(999),Request(),Integration(),DateTimeOffset.UtcNow));
        Assert.Throws<UnauthorizedAccessException>(()=>PasarelaPilotoEmisionPolicy.ExigirSolicitud(Config(),Scope(),Request()with{RetornoUrl=PrivatePilotPolicy.NativeOrigin+"/piloto-tienda/pedido/"+Guid.NewGuid()},Integration(),DateTimeOffset.UtcNow));
        Assert.Throws<PasarelaNoDisponibleException>(()=>PasarelaPilotoEmisionPolicy.ExigirSolicitud(Config(),Scope(),Request(),Integration(),DateTimeOffset.UtcNow.AddDays(2)));
    }
    [Fact]public async Task Native_REST_client_sends_server_key_and_null_return_without_redirect_or_second_POST()
    {
        var policy=PrivatePilotPureTests.Policy(Settings());var p=PrivatePilotPureTests.Order();var calls=new List<HttpMethod>();
        using var http=new HttpClient(new Handler(async request=>
        {
            calls.Add(request.Method);Assert.Equal("xpay-api-prod.azurewebsites.net",request.RequestUri!.Host);
            Assert.True(request.Headers.Contains("X-XPAY-Api-Key"));Assert.False(request.Headers.Contains("Authorization"));
            if(request.Method==HttpMethod.Post)
            {var body=JsonDocument.Parse(await request.Content!.ReadAsStringAsync());Assert.Equal(JsonValueKind.Null,body.RootElement.GetProperty("retornoUrl").ValueKind);}
            var snapshot=PrivatePilotPureTests.Snapshot(p)with{TiendaOrigen=PrivatePilotPolicy.StoreFor(policy.Require())};
            return new(HttpStatusCode.OK){Content=JsonContent.Create(new{success=true,data=snapshot})};
        }));
        var client=new PrivatePilotClient(http,policy);await client.CrearAsync(p,null,default);await client.RecuperarAsync(p.Intento,default);
        Assert.Equal(new[]{HttpMethod.Post,HttpMethod.Get},calls);
    }
    [Theory][InlineData("PAID",false)][InlineData("PAID",true)][InlineData("REVIEW",false)][InlineData("EXPIRED",false)]
    public void Browser_receipt_hides_QR_after_payment_and_never_claims_fulfillment_early(string state,bool complete)
    {
        var raw=new PrivatePilotOrderView(Guid.NewGuid(),"Synthetic",5000,"COP","PILOT-SYNTHETIC","Synthetic merchant",state,"SYNTHETIC-QR",DateTime.UtcNow.AddMinutes(2),complete);
        var dto=JsonSerializer.SerializeToElement(PrivatePilotBearerController.View(raw,PrivatePilotPureTests.Actor()with{IdEstablecimiento=71,NombreEstablecimiento="Synthetic site"}));
        Assert.Equal(state,dto.GetProperty("estado").GetString());Assert.Equal(JsonValueKind.Null,dto.GetProperty("qrData").ValueKind);
        Assert.Equal(complete,dto.GetProperty("Completado").GetBoolean());
        Assert.DoesNotContain("Token",dto.ToString());Assert.DoesNotContain("Wallet",dto.ToString());
    }
    [Fact]public void Expired_pending_preview_cannot_offer_another_payment()
    {
        var p=new PrivatePilotOrderView(Guid.NewGuid(),"SYN",5000,"COP","PILOT-SYN","SYN","PENDING","SYN-QR",DateTime.UtcNow.AddMinutes(-1),false);
        var d=JsonSerializer.SerializeToElement(PrivatePilotBearerController.View(p,PrivatePilotPureTests.Actor()));
        Assert.Equal("EXPIRED",d.GetProperty("estado").GetString());Assert.Equal(JsonValueKind.Null,d.GetProperty("qrData").ValueKind);
    }
    [Fact]public void Only_exact_business_actions_are_allowlisted_and_creation_remains_financial()
    {
        var t=typeof(PrivatePilotBearerController);
        foreach(var n in new[]{nameof(PrivatePilotBearerController.Configuracion),nameof(PrivatePilotBearerController.Actual),nameof(PrivatePilotBearerController.Intento),nameof(PrivatePilotBearerController.Pedido)})
            Assert.Equal("COMERCIO",AccesoNegocioScopeFilter.TipoAccion(t,n,"GET"));
        Assert.Equal("COMERCIO",AccesoNegocioScopeFilter.TipoAccion(t,nameof(PrivatePilotBearerController.Crear),"POST"));
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(t,nameof(PrivatePilotBearerController.Crear),"GET"));
        Assert.True(t.GetMethod(nameof(PrivatePilotBearerController.Crear))!.IsDefined(typeof(OperacionFinancieraAttribute),true));
        Assert.DoesNotContain(t.GetMethods(),m=>m.IsDefined(typeof(AllowAnonymousAttribute),true));
        Assert.Equal("Bearer",t.GetCustomAttribute<AuthorizeAttribute>()!.AuthenticationSchemes);
    }
    private sealed class Handler(Func<HttpRequestMessage,Task<HttpResponseMessage>> send):HttpMessageHandler
    {protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken ct)=>send(r);}
}
