using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xpay.Api.Common;
using Xpay.Api.DemoTienda;
using Xpay.Api.DTOs;
using Xpay.Api.Integrations.Passport;
using Xunit;

namespace Xpay.Api.Tests.DemoTienda;

public sealed class QaDemoTiendaPureTests
{
    internal static readonly Guid Run=Guid.Parse("ee8e2394-4cee-4c6e-b395-037acff88b6b");
    internal static readonly Guid Integration=Guid.Parse("6272fba6-6405-4ee3-aaf9-091f3e42cf98");
    internal static readonly Guid Cobro=Guid.Parse("2443a631-7981-49e0-9756-870091989d33");
    internal static readonly Guid Pago=Guid.Parse("7311dbb8-5511-4aac-9b51-8d939581e34e");
    internal static Dictionary<string,string?> Settings()=>new()
    {
        ["XPAY_QA_DEMO_STORE_ENABLED"]="true",["XPAY_QA_DEMO_STORE_RUN_ID"]=Run.ToString("D"),
        ["XPAY_QA_DEMO_STORE_INTEGRATION_ID"]=Integration.ToString("D"),["XPAY_QA_DEMO_STORE_MERCHANT_ID"]="123",
        ["XPAY_QA_DEMO_STORE_MAX_ORDERS"]="2",["XPAY_QA_DEMO_STORE_API_KEY"]="xpay_sk_"+new string('a',43),
        ["XPAY_QA_DEMO_STORE_WEBHOOK_SECRET"]=new string('b',43),
        [PassportOptions.EnvBaseUrl]="https://"+PassportEnvironmentClassifier.SandboxHost,
        ["ConnectionStrings:XpayConnection"]=$"Server=tcp:{QaDemoTiendaPolicy.SqlServer},1433;Database={QaDemoTiendaPolicy.Database};Integrated Security=true;Encrypt=true"
    };
    internal static QaDemoTiendaPolicy Policy(Dictionary<string,string?>? settings=null,string env="QA")=>
        new(new ConfigurationBuilder().AddInMemoryCollection(settings??Settings()).Build(),new Environment(env));
    internal sealed record Environment(string Nombre):IAmbienteXpay
    {public bool PermiteMecanismosNoProductivos=>AmbienteXpay.EsNoProductivo(Nombre);public bool EsProductivo=>!PermiteMecanismosNoProductivos;}
    internal static QaDemoPedido Order()=>new(){Id=Guid.NewGuid(),RunId=Run,Integracion=Integration,Comercio=123,
        Intento=Guid.NewGuid(),Referencia="QA-DEMO-SYNTHETIC",Monto=5000,Estado="PENDING",IdCobro=Cobro};
    internal static QaDemoSnapshot Snapshot(QaDemoPedido p,string state="PENDING")=>new(Integration,123,QaDemoTiendaPolicy.Store,
        new(Cobro,p.Referencia,null,5000,"COP",state,"https://app-qa.xpaycol.com/pagar/"+new string('t',43),null,
            DateTime.UtcNow.AddMinutes(5),DateTime.UtcNow,null,null,state=="PAID"?new(Pago,"PAID",5000,"COP",DateTime.UtcNow):null));

    [Fact]public void Default_off_even_when_every_other_setting_is_valid()
    {var s=Settings();s.Remove("XPAY_QA_DEMO_STORE_ENABLED");Assert.False(Policy(s).TryGet(out _));}
    [Theory][InlineData("Production")][InlineData("Staging")][InlineData("Development")][InlineData("Test")][InlineData("qa")][InlineData("")]
    public void Only_exact_QA_environment_can_enable_the_store(string environment)=>Assert.False(Policy(env:environment).TryGet(out _));
    [Theory][InlineData("http://api.paas.sandbox.co.passportfintech.com")][InlineData("https://api.passportfintech.com")]
    [InlineData("https://api.paas.sandbox.co.passportfintech.com/alternate")][InlineData("https://api.paas.sandbox.co.passportfintech.com.evil.invalid")][InlineData("https://name@api.paas.sandbox.co.passportfintech.com")]
    public void Non_sandbox_or_non_https_provider_is_closed(string url)
    {var s=Settings();s[PassportOptions.EnvBaseUrl]=url;Assert.False(Policy(s).TryGet(out _));}
    [Theory][InlineData("XPAY_QA_DEMO_STORE_MAX_ORDERS","0")][InlineData("XPAY_QA_DEMO_STORE_MAX_ORDERS","21")]
    [InlineData("XPAY_QA_DEMO_STORE_RUN_ID","00000000-0000-0000-0000-000000000000")]
    [InlineData("XPAY_QA_DEMO_STORE_API_KEY","")][InlineData("XPAY_QA_DEMO_STORE_WEBHOOK_SECRET","")]
    public void Missing_credentials_run_or_bounded_quota_disables_store(string name,string value)
    {var s=Settings();s[name]=value;Assert.False(Policy(s).TryGet(out _));}
    [Theory][InlineData("Server=xpay-sql-prod.database.windows.net;Database=sqldb-xpay-qa;Integrated Security=true")]
    [InlineData("Server=xpay-sql-qa.database.windows.net;Database=sqldb-xpay-prod;Integrated Security=true")]
    public void Wrong_physical_database_is_rejected_before_SQL(string cs)
    {var s=Settings();s["ConnectionStrings:XpayConnection"]=cs;Assert.False(Policy(s).TryGet(out _));}
    [Theory][InlineData("Failover Partner=evil.invalid")][InlineData("AttachDBFilename=/tmp/alternate.mdf")]
    [InlineData("User Instance=True")][InlineData("HostNameInCertificate=alternate.invalid")]
    [InlineData("TrustServerCertificate=True")][InlineData("Encrypt=False")]
    public void Alternate_database_and_certificate_routes_are_closed(string extra)
    {var s=Settings();s["ConnectionStrings:XpayConnection"]+=";"+extra;Assert.False(Policy(s).TryGet(out _));}
    [Fact]public void Route_requires_the_approved_https_domain()
    {var p=Policy();var http=new DefaultHttpContext();http.Request.Scheme="https";http.Request.Host=new("api-qa.xpaycol.com");
     Assert.True(p.Permite(http.Request));http.Request.Host=new("app.xpaycol.com");Assert.False(p.Permite(http.Request));
     http.Request.Host=new("api-qa.xpaycol.com");http.Request.Scheme="http";Assert.False(p.Permite(http.Request));}

    [Fact]public async Task Merchant_client_uses_real_REST_contract_with_one_POST_and_same_recovery_GUID()
    {
        var p=Order();var requests=new List<(HttpMethod Method,Uri Url,string? Key,string Body)>();
        var handler=new Handler(async(request,ct)=>
        {requests.Add((request.Method,request.RequestUri!,request.Headers.TryGetValues("Idempotency-Key",out var k)?k.Single():null,
            request.Content is null?"":await request.Content.ReadAsStringAsync(ct)));
         Assert.Equal(new string('a',43),request.Headers.GetValues("X-XPAY-Api-Key").Single()[8..]);
         Assert.False(request.Headers.Contains("Authorization"));
         return new(HttpStatusCode.OK){Content=JsonContent.Create(new{success=true,data=Snapshot(p)})};});
        using var http=new HttpClient(handler);var client=new QaDemoPasarelaClient(http,Policy());
        await client.CrearAsync(p,QaDemoTiendaPolicy.Store+"/pedido/"+new string('c',43),default);
        await client.RecuperarAsync(p.Intento,default);await client.ObtenerAsync(Cobro,default);
        Assert.Single(requests,x=>x.Method==HttpMethod.Post);Assert.Equal(p.Intento.ToString("D"),requests[0].Key);
        Assert.All(requests,x=>Assert.Equal("api-qa.xpaycol.com",x.Url.Host));
        Assert.Equal($"/api/pasarela/v1/cobros/intentos/{p.Intento:D}",requests[1].Url.AbsolutePath);
        Assert.DoesNotContain("xpay_sk_",requests[0].Body);Assert.DoesNotContain("comprador",requests[0].Body);
    }
    [Fact]public async Task Redirect_or_timeout_is_never_retried_as_another_POST()
    {
        var calls=0;var handler=new Handler((_,_)=>{calls++;return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect));});
        using var http=new HttpClient(handler);var client=new QaDemoPasarelaClient(http,Policy());
        await Assert.ThrowsAsync<InvalidOperationException>(()=>client.CrearAsync(Order(),QaDemoTiendaPolicy.Store,default));Assert.Equal(1,calls);
    }
    [Theory][InlineData("https://app.xpaycol.com/pagar/ttttttttttttttttttttttttttttttttttttttttttt")]
    [InlineData("javascript:alert(1)")][InlineData("https://app-qa.xpaycol.com/pagar/token?paid=true")]
    public void Checkout_cannot_escape_QA_or_carry_query_authority(string url)=>Assert.False(QaDemoTiendaPolicy.CheckoutValido(url));
    [Fact]public async Task Signed_challenge_works_before_integration_active_without_SQL_or_payment_GET()
    {
        var policy=Policy();var c=policy.Require();var id=Guid.NewGuid();var challenge=new string('c',43);
        var raw=JsonSerializer.Serialize(new{type="integration.challenge",eventId=id,createdAt=DateTime.UtcNow,challenge});
        await using var db=new QaDemoStoreDbContext(new DbContextOptionsBuilder<QaDemoStoreDbContext>().UseSqlServer(c.ConnectionString).AddInterceptors(new NoConnection()).Options);
        var client=new NeverClient();var service=new QaDemoTiendaService(db,policy,client,new EphemeralDataProtectionProvider());
        var timestamp=DateTimeOffset.UtcNow.ToUnixTimeSeconds();var sig=PasarelaWebhookSignature.Sign(c.WebhookSecret,timestamp,id,raw);
        var result=JsonSerializer.SerializeToElement(await service.WebhookAsync(raw,timestamp.ToString(),id.ToString("D"),sig,default));
        Assert.Equal(challenge,result.GetProperty("challenge").GetString());Assert.Equal(64,result.GetProperty("signature").GetString()!.Length);
        Assert.Equal(0,client.Calls);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>service.WebhookAsync(raw,(timestamp-301).ToString(),id.ToString("D"),sig,default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>service.WebhookAsync(raw,timestamp.ToString(),id.ToString("D"),new string('0',64),default));
        var duplicate=raw.Replace("\"type\":","\"type\":\"payment.paid\",\"type\":",StringComparison.Ordinal);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>service.WebhookAsync(duplicate,timestamp.ToString(),id.ToString("D"),PasarelaWebhookSignature.Sign(c.WebhookSecret,timestamp,id,duplicate),default));
    }
    [Fact]public async Task Public_creation_cannot_reach_SQL_or_REST_without_origin_and_CSRF_validation()
    {
        var policy=Policy();await using var db=new QaDemoStoreDbContext(new DbContextOptionsBuilder<QaDemoStoreDbContext>()
            .UseSqlServer(policy.Require().ConnectionString).AddInterceptors(new NoConnection()).Options);
        var client=new NeverClient();var service=new QaDemoTiendaService(db,policy,client,new EphemeralDataProtectionProvider());
        var anti=new RejectedAntiforgery();var controller=new QaDemoTiendaController(service,anti,policy);
        var context=new DefaultHttpContext();context.Request.Headers.Origin="https://foreign.example";
        context.Request.Headers.Cookie=QaDemoTiendaPolicy.SessionCookie+"="+new string('s',43);
        controller.ControllerContext=new(){HttpContext=context};
        var result=Assert.IsType<Microsoft.AspNetCore.Mvc.ObjectResult>(await controller.Crear(new(Guid.NewGuid()),default));
        Assert.Equal(403,result.StatusCode);Assert.Equal(0,anti.Calls);
        context.Request.Headers.Origin=QaDemoTiendaPolicy.Origin;
        result=Assert.IsType<Microsoft.AspNetCore.Mvc.ObjectResult>(await controller.Crear(new(Guid.NewGuid()),default));
        Assert.Equal(403,result.StatusCode);Assert.Equal(1,anti.Calls);Assert.Equal(0,client.Calls);
    }
    [Fact]public void Matching_signed_payload_alone_does_not_replace_authenticated_PAID_receipt()
    {
        var p=Order();var d=new QaDemoPaidData(Cobro,Integration,123,QaDemoTiendaPolicy.Store,p.Referencia,5000,"COP","PAID",Pago);
        Assert.Throws<InvalidOperationException>(()=>QaDemoTiendaService.ValidarPago(d,Snapshot(p)));
        QaDemoTiendaService.ValidarPago(d,Snapshot(p,"PAID"));
        Assert.Throws<InvalidOperationException>(()=>QaDemoTiendaService.ValidarPago(d with{Monto=4000},Snapshot(p,"PAID")));
        Assert.Throws<InvalidOperationException>(()=>QaDemoTiendaService.ValidarPago(d with{IdPago=Guid.NewGuid()},Snapshot(p,"PAID")));
    }
    [Theory][InlineData("/qa-demo-tienda/pedido/private-token")][InlineData("/qa-demo-tienda/api/pedidos/private-token")]
    public void Order_capability_is_not_in_application_request_logs(string path)=>Assert.DoesNotContain("private-token",RequestPathPrivacy.ForLogging(path));

    private sealed class Handler(Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> callback):HttpMessageHandler
    {protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)=>callback(request,ct);}
    private sealed class NoConnection:DbConnectionInterceptor
    {public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection,ConnectionEventData eventData,InterceptionResult result,CancellationToken cancellationToken=default)=>throw new Xunit.Sdk.XunitException("No SQL is allowed in challenge test.");}
    private sealed class NeverClient:IQaDemoPasarelaClient
    {public int Calls;public Task<QaDemoSnapshot?> CrearAsync(QaDemoPedido p,string r,CancellationToken ct){Calls++;throw new Exception();}
     public Task<QaDemoSnapshot?> RecuperarAsync(Guid id,CancellationToken ct){Calls++;throw new Exception();}
     public Task<QaDemoSnapshot?> ObtenerAsync(Guid id,CancellationToken ct){Calls++;throw new Exception();}}
    private sealed class RejectedAntiforgery:IAntiforgery
    {
        public int Calls;
        public AntiforgeryTokenSet GetAndStoreTokens(HttpContext context)=>throw new NotSupportedException();
        public AntiforgeryTokenSet GetTokens(HttpContext context)=>throw new NotSupportedException();
        public Task<bool> IsRequestValidAsync(HttpContext context)=>Task.FromResult(false);
        public void SetCookieTokenAndHeader(HttpContext context)=>throw new NotSupportedException();
        public Task ValidateRequestAsync(HttpContext context){Calls++;throw new AntiforgeryValidationException("Synthetic invalid token.");}
    }
}
