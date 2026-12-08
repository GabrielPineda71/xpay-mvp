using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.IdentityModel.Tokens.Jwt;
using System.Reflection;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using System.Threading.RateLimiting;
using Xpay.Api.Common;
using Xpay.Api.Tests.Common;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xpay.Api.PrivatePilotTienda;
using Xunit;

namespace Xpay.Api.Tests.PrivatePilotTienda;

// Real HTTP and framework cookie/JWT/CORS/antiforgery handling. No SQL or provider is configured.
public sealed class PrivatePilotHttpTests
{
    [Fact]public async Task Cookie_is_only_for_private_store_bootstrap_CORS_is_narrow_and_revocation_is_live()
    {
        await using var host=await Host.Start();
        using(var noCookie=await host.Client.GetAsync("/piloto-tienda")){Assert.Equal(HttpStatusCode.Unauthorized,noCookie.StatusCode);Assert.Null(noCookie.Headers.Location);}
        using(var preflight=await host.Send(HttpMethod.Options,"/api/piloto-tienda/acceso",origin:PrivatePilotPolicy.Frontend))
        {Assert.Equal(HttpStatusCode.NoContent,preflight.StatusCode);Assert.Equal("true",preflight.Headers.GetValues("Access-Control-Allow-Credentials").Single());}
        using(var denied=await host.Send(HttpMethod.Post,"/api/piloto-tienda/acceso",jwt:true,origin:"https://evil.invalid"))
        {Assert.Equal(HttpStatusCode.Forbidden,denied.StatusCode);Assert.False(denied.Headers.Contains("Set-Cookie"));}
        var cookie=await host.Bootstrap();
        using(var page=await host.Send(HttpMethod.Get,"/piloto-tienda",cookie:cookie))
        {Assert.Equal(HttpStatusCode.OK,page.StatusCode);var html=await page.Content.ReadAsStringAsync();Assert.Contains("dinero real",html);Assert.DoesNotContain("xpay_sk_",html);Assert.DoesNotContain("/pagar/",html);}
        using(var api=await host.Send(HttpMethod.Get,"/auth-only",cookie:cookie,origin:PrivatePilotPolicy.Frontend))
        {Assert.Equal(HttpStatusCode.Unauthorized,api.StatusCode);Assert.False(api.Headers.Contains("Access-Control-Allow-Credentials"));}
        using(var csrf=await host.Send(HttpMethod.Post,"/piloto-tienda/api/pedidos",cookie:cookie,origin:PrivatePilotPolicy.Origin,body:"{\"intento\":\"98b9368b-26f2-4208-b00c-6fac2c59d9e5\"}"))
            Assert.Equal(HttpStatusCode.Forbidden,csrf.StatusCode); // Never reaches NoSql context.
        host.Access.Revoked=true;
        using(var revoked=await host.Send(HttpMethod.Get,"/piloto-tienda",cookie:cookie))Assert.Equal(HttpStatusCode.Unauthorized,revoked.StatusCode);
    }
    [Fact]public async Task Cookie_expires_at_fifteen_minutes_and_HMAC_challenge_still_works_without_human_authentication()
    {
        await using var host=await Host.Start();var cookie=await host.Bootstrap();host.Clock.Advance(TimeSpan.FromMinutes(16));
        using(var expired=await host.Send(HttpMethod.Get,"/piloto-tienda",cookie:cookie))Assert.Equal(HttpStatusCode.Unauthorized,expired.StatusCode);
        var id=Guid.NewGuid();var raw=JsonSerializer.Serialize(new{type="integration.challenge",eventId=id,createdAt=DateTime.UtcNow,challenge=new string('c',43)});
        var ts=DateTimeOffset.UtcNow.ToUnixTimeSeconds();using var request=new HttpRequestMessage(HttpMethod.Post,"/piloto-tienda/api/xpay/eventos"){Content=new StringContent(raw,Encoding.UTF8,"application/json")};
        request.Headers.Add("X-XPAY-Timestamp",ts.ToString());request.Headers.Add("X-XPAY-Event-Id",id.ToString("D"));
        request.Headers.Add("X-XPAY-Signature",PasarelaWebhookSignature.Sign(PrivatePilotPureTests.Policy().Require().WebhookSecret,ts,id,raw));
        using var callback=await host.Client.SendAsync(request);Assert.Equal(HttpStatusCode.OK,callback.StatusCode);Assert.Contains("\"signature\"",await callback.Content.ReadAsStringAsync());
    }
    [Fact]public async Task Inline_native_endpoints_require_existing_bearer_never_bootstrap_cookies_and_callback_stays_signed()
    {
        await using var host=await Host.Start(inline:true);
        using(var anonymous=await host.Send(HttpMethod.Get,"/api/comercio/tienda-demo/configuracion"))
            Assert.Equal(HttpStatusCode.Unauthorized,anonymous.StatusCode);
        using(var cookieOnly=await host.Send(HttpMethod.Get,"/api/comercio/tienda-demo/configuracion",cookie:PrivatePilotPolicy.Cookie+"=not-a-bearer"))
            Assert.Equal(HttpStatusCode.Unauthorized,cookieOnly.StatusCode);
        using(var oldBootstrap=await host.Send(HttpMethod.Post,"/api/piloto-tienda/acceso",jwt:true,origin:PrivatePilotPolicy.Frontend))
        {Assert.Equal(HttpStatusCode.NotFound,oldBootstrap.StatusCode);Assert.False(oldBootstrap.Headers.Contains("Set-Cookie"));}
        host.Access.Revoked=true;
        using(var revoked=await host.Send(HttpMethod.Post,"/api/comercio/tienda-demo/pedidos",jwt:true,origin:PrivatePilotPolicy.Frontend,body:"{\"intento\":\"74ec1520-dc2a-43b6-ad67-a40d16b14b36\"}"))
            Assert.Equal(HttpStatusCode.Forbidden,revoked.StatusCode); // Before the no-SQL store can be reached.
        var id=Guid.NewGuid();var raw=JsonSerializer.Serialize(new{type="integration.challenge",eventId=id,createdAt=DateTime.UtcNow,challenge=new string('c',43)});
        var ts=DateTimeOffset.UtcNow.ToUnixTimeSeconds();using var request=new HttpRequestMessage(HttpMethod.Post,"/piloto-tienda/api/xpay/eventos"){Content=new StringContent(raw,Encoding.UTF8,"application/json")};
        request.Headers.Add("X-XPAY-Timestamp",ts.ToString());request.Headers.Add("X-XPAY-Event-Id",id.ToString("D"));
        request.Headers.Add("X-XPAY-Signature",PasarelaWebhookSignature.Sign(PrivatePilotPureTests.Policy(PrivatePilotInlineTests.Settings()).Require().WebhookSecret,ts,id,raw));
        using var callback=await host.Client.SendAsync(request);Assert.Equal(HttpStatusCode.OK,callback.StatusCode);
        Assert.Contains("\"signature\"",await callback.Content.ReadAsStringAsync());Assert.False(callback.Headers.Contains("Set-Cookie"));
    }
    private sealed class Host: IAsyncDisposable
    {
        private const string Secret="synthetic-private-pilot-jwt-key-over-32-bytes-2026";
        private WebApplication app=null!;internal HttpClient Client=null!;internal Access Access=new();internal Clock Clock=new();
        internal static async Task<Host> Start(bool inline=false)
        {
            var h=new Host();var b=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Production"});b.Logging.ClearProviders();b.WebHost.UseUrls("http://127.0.0.1:0");
            var settings=inline?PrivatePilotInlineTests.Settings():PrivatePilotPureTests.Settings();b.Configuration.AddInMemoryCollection(settings);
            b.Services.AddSingleton<IAmbienteXpay>(new PrivatePilotPureTests.Env("Production"));
            b.Services.AddPrivatePilotTienda(b.Configuration);b.Services.RemoveAll<IHostedService>();b.Services.AddSingleton<IPrivatePilotAccess>(h.Access);
            b.Services.AddSingleton(ControlesFinancierosPrueba.Habilitado());
            b.Services.AddScoped(_=>PrivatePilotPureTests.NoSql());b.Services.AddScoped<IPrivatePilotClient,_NeverClient>();
            b.Services.AddAuthentication("Bearer").AddJwtBearer(o=>o.TokenValidationParameters=new(){ValidateIssuer=false,ValidateAudience=false,
                IssuerSigningKey=new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Secret)),ValidateIssuerSigningKey=true,ValidateLifetime=true,ClockSkew=TimeSpan.Zero});
            b.Services.PostConfigure<CookieAuthenticationOptions>(PrivatePilotPolicy.Scheme,o=>o.TimeProvider=h.Clock);
            b.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
            b.Services.AddAuthorization();b.Services.AddAntiforgery(o=>{o.HeaderName="X-Xpay-Demo-Csrf";o.Cookie.Name="__Host-XpayQaDemoCsrf";o.Cookie.SecurePolicy=Microsoft.AspNetCore.Http.CookieSecurePolicy.Always;o.Cookie.Path="/";});
            b.Services.AddCors(o=>o.AddPolicy("FrontendCorsPolicy",p=>p.WithOrigins(PrivatePilotPolicy.Frontend).AllowAnyHeader().AllowAnyMethod()));
            b.Services.AddRateLimiter(o=>{o.AddPolicy("LoginPolicy",_=>RateLimitPartition.GetNoLimiter("test"));o.AddPolicy("PasarelaCheckoutPolicy",_=>RateLimitPartition.GetNoLimiter("test"));});
            b.Services.AddControllers().AddApplicationPart(typeof(PrivatePilotStoreController).Assembly).ConfigureApplicationPartManager(m=>{m.FeatureProviders.Clear();m.FeatureProviders.Add(new OnlyPilot());});
            h.app=b.Build();
            // Test-only transport adaptation: Kestrel stays on loopback. Real source never trusts request headers to do this.
            h.app.Use(async(c,next)=>{c.Request.Scheme="https";c.Request.Host=new(inline?"xpay-api-prod.azurewebsites.net":"api.xpaycol.com");await next();});
            h.app.UseRouting();h.app.UseCors("FrontendCorsPolicy");h.app.UseAuthentication();h.app.UseRateLimiter();h.app.UseAuthorization();h.app.MapControllers();
            h.app.MapGet("/auth-only",()=>"JWT only").RequireAuthorization();
            await h.app.StartAsync();h.Client=new(new HttpClientHandler{UseCookies=false,AllowAutoRedirect=false}){BaseAddress=new Uri(h.app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())};
            return h;
        }
        internal async Task<HttpResponseMessage> Send(HttpMethod method,string path,bool jwt=false,string? origin=null,string? cookie=null,string? body=null)
        {
            using var r=new HttpRequestMessage(method,path);if(jwt)r.Headers.Authorization=new("Bearer",Token());if(origin is not null)r.Headers.Add("Origin",origin);if(cookie is not null)r.Headers.Add("Cookie",cookie);
            if(body is not null)r.Content=new StringContent(body,Encoding.UTF8,"application/json");if(method==HttpMethod.Options){r.Headers.Add("Access-Control-Request-Method","POST");r.Headers.Add("Access-Control-Request-Headers","authorization,content-type");}
            return await Client.SendAsync(r);
        }
        internal async Task<string> Bootstrap()
        {using var response=await Send(HttpMethod.Post,"/api/piloto-tienda/acceso",true,PrivatePilotPolicy.Frontend);Assert.Equal(HttpStatusCode.OK,response.StatusCode);
         var set=response.Headers.GetValues("Set-Cookie").Single(x=>x.StartsWith(PrivatePilotPolicy.Cookie+"=",StringComparison.Ordinal));Assert.Contains("secure",set);Assert.Contains("httponly",set);Assert.Contains("samesite=strict",set);Assert.DoesNotContain("domain=",set);return set.Split(';')[0];}
        private static string Token()=>new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(claims:new[]{new Claim("idUsuario","456"),new Claim("vs","0"),new Claim(ClaimTypes.Role,"COMERCIO")},expires:DateTime.UtcNow.AddHours(1),signingCredentials:new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Secret)),SecurityAlgorithms.HmacSha256)));
        public async ValueTask DisposeAsync(){Client?.Dispose();if(app is not null){await app.StopAsync();await app.DisposeAsync();}}
    }
    private sealed class Access:IPrivatePilotAccess
    {public bool Revoked;public Task<PrivatePilotActor> RequireAsync(ClaimsPrincipal p,bool cookie,CancellationToken ct)
     {if(Revoked||p.Identity?.IsAuthenticated!=true||p.FindFirst("idUsuario")?.Value!="456"||p.FindFirst("vs")?.Value!="0")throw new UnauthorizedAccessException();return Task.FromResult(PrivatePilotPureTests.Actor());}}
    private sealed class Clock:TimeProvider
    {private DateTimeOffset now=DateTimeOffset.UtcNow;public override DateTimeOffset GetUtcNow()=>now;public void Advance(TimeSpan value)=>now+=value;}
    private sealed class OnlyPilot:ControllerFeatureProvider
    {protected override bool IsController(TypeInfo t)=>t.AsType()==typeof(PrivatePilotAccessController)||t.AsType()==typeof(PrivatePilotStoreController)||t.AsType()==typeof(PrivatePilotBearerController);}
    private sealed class _NeverClient:IPrivatePilotClient
    {public Task<PrivatePilotSnapshot?> CrearAsync(PilotOrder p,string? u,CancellationToken ct)=>throw new Xunit.Sdk.XunitException("No provider call in auth tests.");public Task<PrivatePilotSnapshot?> RecuperarAsync(Guid key,CancellationToken ct)=>throw new Xunit.Sdk.XunitException("No provider call in auth tests.");public Task<PrivatePilotSnapshot?> ObtenerAsync(Guid key,CancellationToken ct)=>throw new Xunit.Sdk.XunitException("No provider call in auth tests.");}
}
