using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xpay.Api.Common;
using Xpay.Api.DTOs;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.PrivatePilotTienda;
using Xunit;

namespace Xpay.Api.Tests.PrivatePilotTienda;

public sealed class PrivatePilotPureTests
{
    internal static readonly Guid Run=Guid.Parse("659c0afc-4982-4271-98e3-1fe3ab2a89b3"),Integration=Guid.Parse("4896da3b-5f9e-441f-8fb1-c078d35c87c8"),Cobro=Guid.Parse("914908f4-8eca-49f8-888a-e735986365d2"),Pago=Guid.Parse("5ccf48ce-3d4a-4efa-b6cf-2bd97b4b5759");
    internal static Dictionary<string,string?> Settings()=>new()
    {
        [PrivatePilotPolicy.Prefix+"ENABLED"]="true",["XPAY_PASARELA_PRIVATE_PILOT_ONLY"]="true",
        [PrivatePilotPolicy.Prefix+"CREATION_ENABLED"]="true",[PrivatePilotPolicy.Prefix+"CREATION_UNTIL_UTC"]=DateTimeOffset.UtcNow.AddHours(1).ToString("O"),
        [PrivatePilotPolicy.Prefix+"RUN_ID"]=Run.ToString("D"),[PrivatePilotPolicy.Prefix+"INTEGRATION_ID"]=Integration.ToString("D"),
        [PrivatePilotPolicy.Prefix+"MERCHANT_ID"]="123",[PrivatePilotPolicy.Prefix+"OPERATOR_ID"]="456",
        [PrivatePilotPolicy.Prefix+"AMOUNT"]="5000",[PrivatePilotPolicy.Prefix+"MAX_ORDERS"]="1",
        [PrivatePilotPolicy.Prefix+"API_KEY"]="xpay_sk_"+new string('a',43),[PrivatePilotPolicy.Prefix+"WEBHOOK_SECRET"]=new string('b',43),
        [PassportOptions.EnvBaseUrl]="https://api.paas.co.passportfintech.com/",
        ["ConnectionStrings:XpayConnection"]="Server=tcp:xpay-sql-prod.database.windows.net,1433;Database=sqldb-xpay-prod;Integrated Security=true;Encrypt=true"
    };
    internal static PrivatePilotPolicy Policy(Dictionary<string,string?>? values=null,string environment="Production")=>new(new ConfigurationBuilder().AddInMemoryCollection(values??Settings()).Build(),new Env(environment));
    internal sealed record Env(string Nombre):IAmbienteXpay
    {public bool PermiteMecanismosNoProductivos=>AmbienteXpay.EsNoProductivo(Nombre);public bool EsProductivo=>!PermiteMecanismosNoProductivos;}
    internal static PrivatePilotActor Actor()=>new(456,123,"Comercio sintético",0,Run);
    internal static PilotOrder Order()=>new(){Id=Guid.NewGuid(),RunId=Run,Intento=Guid.NewGuid(),IdUsuario=456,Integracion=Integration,Comercio=123,ComercioNombre="Comercio sintético",Monto=5000,Referencia="PILOT-SYNTHETIC",Estado="PENDING",IdCobro=Cobro};
    internal static PrivatePilotSnapshot Snapshot(PilotOrder order,string state="PENDING")=>new(Integration,123,PrivatePilotPolicy.Store,
        new(Cobro,order.Referencia,null,order.Monto,"COP",state,"https://app.xpaycol.com/pagar/"+new string('t',43),"SYNTHETIC-QR-NO-BANK-PAYMENT",DateTime.UtcNow.AddMinutes(5),DateTime.UtcNow,null,null,
            state=="PAID"?new(Pago,"PAID",order.Monto,"COP",DateTime.UtcNow):null));
    [Fact]public void Master_default_off_and_private_mode_required()
    {var s=Settings();s.Remove(PrivatePilotPolicy.Prefix+"ENABLED");Assert.False(Policy(s).TryGet(out _));s=Settings();s.Remove("XPAY_PASARELA_PRIVATE_PILOT_ONLY");Assert.False(Policy(s).TryGet(out _));}
    [Theory][InlineData("QA")][InlineData("Test")][InlineData("Development")][InlineData("Staging")][InlineData("production")][InlineData("")]
    public void Only_exact_production_pair_is_accepted(string env)=>Assert.False(Policy(environment:env).TryGet(out _));
    [Theory][InlineData("AMOUNT","5001")][InlineData("AMOUNT","0")][InlineData("AMOUNT","1.001")][InlineData("MAX_ORDERS","4")][InlineData("MAX_ORDERS","0")]
    [InlineData("OPERATOR_ID","0456")][InlineData("OPERATOR_ID","-1")][InlineData("API_KEY","")][InlineData("WEBHOOK_SECRET","")]
    public void Invalid_bounded_identity_amount_or_credentials_closes_policy(string key,string value)
    {var s=Settings();s[PrivatePilotPolicy.Prefix+key]=value;Assert.False(Policy(s).TryGet(out _));}
    [Theory][InlineData("https://api.paas.sandbox.co.passportfintech.com/")][InlineData("http://api.paas.co.passportfintech.com/")]
    [InlineData("https://api.paas.co.passportfintech.com/other")][InlineData("https://api.paas.co.passportfintech.com.evil.invalid/")]
    public void Wrong_passport_target_is_rejected(string target)
    {var s=Settings();s[PassportOptions.EnvBaseUrl]=target;Assert.False(Policy(s).TryGet(out _));}
    [Theory][InlineData("Server=xpay-sql-qa.database.windows.net;Database=sqldb-xpay-prod;Encrypt=true")]
    [InlineData("Server=xpay-sql-prod.database.windows.net;Database=sqldb-xpay-qa;Encrypt=true")]
    [InlineData("Server=xpay-sql-prod.database.windows.net;Database=sqldb-xpay-prod;Encrypt=false")]
    [InlineData("Server=xpay-sql-prod.database.windows.net;Database=sqldb-xpay-prod;Encrypt=true;TrustServerCertificate=true")]
    [InlineData("Server=xpay-sql-prod.database.windows.net;Database=sqldb-xpay-prod;Encrypt=true;Failover Partner=alternate.invalid")]
    public void Wrong_or_alternate_database_transport_is_rejected(string cs)
    {var s=Settings();s["ConnectionStrings:XpayConnection"]=cs;Assert.False(Policy(s).TryGet(out _));}
    [Theory][InlineData("false","2099-01-01T00:00:00Z")][InlineData("true","2000-01-01T00:00:00Z")][InlineData("true","")][InlineData("true","invalid")]
    public void Pause_or_expired_window_closes_only_creation_while_history_and_callback_config_remains_available(string enabled,string until)
    {var s=Settings();s[PrivatePilotPolicy.Prefix+"CREATION_ENABLED"]=enabled;s[PrivatePilotPolicy.Prefix+"CREATION_UNTIL_UTC"]=until;Assert.True(Policy(s).TryGet(out var c));Assert.False(PrivatePilotPolicy.CanCreate(c));}
    [Fact]public void Scheme_registration_does_not_change_default_bearer_or_open_cookie_options()
    {
        var services=new ServiceCollection();services.AddLogging();services.AddAuthentication("Bearer").AddJwtBearer();
        services.AddPrivatePilotTienda(new ConfigurationBuilder().AddInMemoryCollection(Settings()).Build());using var provider=services.BuildServiceProvider();
        Assert.Equal("Bearer",provider.GetRequiredService<IOptions<AuthenticationOptions>>().Value.DefaultScheme);
        var cookie=provider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(PrivatePilotPolicy.Scheme);
        Assert.False(cookie.SlidingExpiration);Assert.Equal(TimeSpan.FromMinutes(15),cookie.ExpireTimeSpan);Assert.True(cookie.Cookie.HttpOnly);
        Assert.Equal(CookieSecurePolicy.Always,cookie.Cookie.SecurePolicy);Assert.Equal(SameSiteMode.Strict,cookie.Cookie.SameSite);
        Assert.Null(cookie.Cookie.Domain);Assert.Equal("/",cookie.Cookie.Path);Assert.Equal(typeof(PrivatePilotCookieEvents),cookie.EventsType);
    }
    [Fact]public async Task Real_REST_client_never_returns_public_checkout_to_browser_view_or_repeats_POST()
    {
        var p=Order();var methods=new List<HttpMethod>();var handler=new Handler((r,_)=>
        {methods.Add(r.Method);Assert.Equal("api.xpaycol.com",r.RequestUri!.Host);Assert.True(r.Headers.Contains("X-XPAY-Api-Key"));Assert.False(r.Headers.Contains("Authorization"));return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=JsonContent.Create(new{success=true,data=Snapshot(p)})});});
        using var http=new HttpClient(handler);var client=new PrivatePilotClient(http,Policy());
        await client.CrearAsync(p,PrivatePilotPolicy.Store+"/pedido/"+p.Id.ToString("D"),default);await client.RecuperarAsync(p.Intento,default);
        Assert.Single(methods,m=>m==HttpMethod.Post);
        Assert.DoesNotContain(typeof(PrivatePilotOrderView).GetProperties(),p=>p.Name.Contains("Checkout",StringComparison.OrdinalIgnoreCase)||p.Name.Contains("Token",StringComparison.OrdinalIgnoreCase)||p.Name.Contains("Key",StringComparison.OrdinalIgnoreCase));
    }
    [Fact]public async Task Signed_challenge_does_not_need_cookie_SQL_or_payment_GET_even_when_creation_is_paused()
    {
        var s=Settings();s[PrivatePilotPolicy.Prefix+"CREATION_ENABLED"]="false";var policy=Policy(s);var config=policy.Require();
        await using var db=NoSql();var client=new NeverClient();var store=new PrivatePilotStore(db,policy,client,new EphemeralDataProtectionProvider());
        var id=Guid.NewGuid();var raw=JsonSerializer.Serialize(new{type="integration.challenge",eventId=id,createdAt=DateTime.UtcNow,challenge=new string('c',43)});
        var ts=DateTimeOffset.UtcNow.ToUnixTimeSeconds();var sig=PasarelaWebhookSignature.Sign(config.WebhookSecret,ts,id,raw);
        var result=JsonSerializer.SerializeToElement(await store.WebhookAsync(raw,ts.ToString(),id.ToString("D"),sig,default));
        Assert.Equal(64,result.GetProperty("signature").GetString()!.Length);Assert.Equal(0,client.Calls);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>store.WebhookAsync(raw,ts.ToString(),id.ToString("D"),new string('0',64),default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>store.WebhookAsync(raw,(ts-301).ToString(),id.ToString("D"),sig,default));
    }
    [Fact]public void SQL_datetime_converter_restores_UTC_before_browser_serialization()
    {
        using var db=NoSql();var property=db.Model.FindEntityType(typeof(PilotOrder))!.FindProperty(nameof(PilotOrder.VenceUtc))!;
        var utc=(DateTime)property.GetValueConverter()!.ConvertFromProvider(new DateTime(2026,12,5,20,0,0,DateTimeKind.Unspecified))!;
        Assert.Equal(DateTimeKind.Utc,utc.Kind);Assert.EndsWith("Z\"",JsonSerializer.Serialize(utc));
    }
    [Fact]public void Cookie_principal_contains_only_scoped_identity_and_no_server_secret()
    {var p=PrivatePilotAccess.CookiePrincipal(Actor(),Policy().Require());Assert.Equal(PrivatePilotPolicy.Scheme,p.Identity!.AuthenticationType);Assert.Equal("456",p.FindFirst("idUsuario")!.Value);Assert.DoesNotContain(p.Claims,c=>c.Value.Contains("xpay_sk_"));}
    internal static PrivatePilotDbContext NoSql()=>new(new DbContextOptionsBuilder<PrivatePilotDbContext>().UseSqlServer(Settings()["ConnectionStrings:XpayConnection"]).AddInterceptors(new NoConnection()).Options);
    private sealed class NoConnection:DbConnectionInterceptor
    {public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection c,ConnectionEventData e,InterceptionResult r,CancellationToken ct=default)=>throw new Xunit.Sdk.XunitException("Pure tests must never connect to SQL.");}
    private sealed class Handler(Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> send):HttpMessageHandler
    {protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken ct)=>send(r,ct);}
    internal sealed class NeverClient:IPrivatePilotClient
    {public int Calls;public Task<PrivatePilotSnapshot?> CrearAsync(PilotOrder p,string? url,CancellationToken ct){Calls++;throw new Exception();}public Task<PrivatePilotSnapshot?> RecuperarAsync(Guid key,CancellationToken ct){Calls++;throw new Exception();}public Task<PrivatePilotSnapshot?> ObtenerAsync(Guid id,CancellationToken ct){Calls++;throw new Exception();}}
}
