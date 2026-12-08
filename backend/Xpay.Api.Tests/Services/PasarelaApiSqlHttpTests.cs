using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xpay.Api.Controllers;
using Xpay.Api.Data;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
public sealed class PasarelaApiSqlHttpTests
{
    [Fact]
    public async Task ServerApiCreatesRecoversAndIsolatesIntegrationWithTheActualAdminScope()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs); await f.SembrarAsync();
        var first = await Mint(f,"Primera tienda");
        var second = await Mint(f,"Segunda tienda");
        Assert.Null(f.Scope.IdEstablecimiento);
        await using var server = await LocalApi.Start(f);
        var key = Guid.NewGuid();
        using var created = await server.Send(HttpMethod.Post,"cobros",first.ApiKey,new { monto=5000m,referenciaPedido="pedido-http",retornoUrl="https://store.example/checkout?order=123#done" },key);
        Assert.Equal(HttpStatusCode.OK,created.StatusCode);
        var data = await Data(created);
        Assert.Equal(first.IdIntegracion,data.GetProperty("idIntegracion").GetGuid());
        Assert.Equal(f.Comercio,data.GetProperty("idComercio").GetInt64());
        var id = data.GetProperty("cobro").GetProperty("idPublico").GetGuid();
        using var read = await server.Send(HttpMethod.Get,$"cobros/{id:D}",first.ApiKey);
        Assert.Equal(HttpStatusCode.OK,read.StatusCode);
        using var recovered = await server.Send(HttpMethod.Get,$"cobros/intentos/{key:D}",first.ApiKey);
        Assert.Equal(id,(await Data(recovered)).GetProperty("cobro").GetProperty("idPublico").GetGuid());
        using var replay = await server.Send(HttpMethod.Post,"cobros",first.ApiKey,new { monto=5000m,referenciaPedido="pedido-http",retornoUrl="https://store.example/checkout?order=123#done" },key);
        Assert.Equal(id,(await Data(replay)).GetProperty("cobro").GetProperty("idPublico").GetGuid());
        Assert.Single(f.QrFake.Requests);
        using var different = await server.Send(HttpMethod.Post,"cobros",first.ApiKey,new { monto=6000m,referenciaPedido="pedido-http" },key);
        Assert.Equal(HttpStatusCode.Conflict,different.StatusCode);
        using var foreign = await server.Send(HttpMethod.Get,$"cobros/{id:D}",second.ApiKey);
        Assert.Equal(HttpStatusCode.NotFound,foreign.StatusCode);
        using var foreignIntent = await server.Send(HttpMethod.Get,$"cobros/intentos/{key:D}",second.ApiKey);
        Assert.Equal(HttpStatusCode.NotFound,foreignIntent.StatusCode);
        using var foreignLocation = await server.Send(HttpMethod.Post,"cobros",first.ApiKey,new { monto=5000m,referenciaPedido="otra-sede",idEstablecimiento=f.Sede+100000 },Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Forbidden,foreignLocation.StatusCode);
        using var jwtOnly = new HttpRequestMessage(HttpMethod.Get,$"api/pasarela/v1/cobros/{id:D}");
        jwtOnly.Headers.Authorization=new("Bearer","synthetic-not-an-api-key");
        using var noKey = await server.Client.SendAsync(jwtOnly);
        Assert.Equal(HttpStatusCode.Unauthorized,noKey.StatusCode);
        var inbox=await f.InboxAsync(id);
        await using(var application=f.Abrir())
            Assert.True(await f.Aplicacion(application).ProcesarInboxAsync(inbox.IdInbox));
        using var paid=await server.Send(HttpMethod.Get,$"cobros/{id:D}",first.ApiKey);
        Assert.Equal("PAID",(await Data(paid)).GetProperty("cobro").GetProperty("estado").GetString());
        // Closing new issuance must never hide an existing payment intent/result.
        f.EmissionEnabled=false;
        using var afterPause=await server.Send(HttpMethod.Get,$"cobros/{id:D}",first.ApiKey);
        Assert.Equal(HttpStatusCode.OK,afterPause.StatusCode);
        using var recoveryAfterPause=await server.Send(HttpMethod.Get,$"cobros/intentos/{key:D}",first.ApiKey);
        Assert.Equal(HttpStatusCode.OK,recoveryAfterPause.StatusCode);
        using var newAfterPause=await server.Send(HttpMethod.Post,"cobros",first.ApiKey,new{monto=5000m,referenciaPedido="emision-cerrada"},Guid.NewGuid());
        Assert.Equal(HttpStatusCode.ServiceUnavailable,newAfterPause.StatusCode);
        await using(var paused=f.Abrir())
        {
            Assert.Equal(2,(await f.Integracion(paused).ListarAsync(f.Usuario,default)).Count);
            await f.Integracion(paused).RevocarAsync(f.Usuario,second.IdIntegracion,default);
        }
        await using var db=f.Abrir();
        Assert.Single(await db.PasarelaCobros.Where(x=>x.IdComercio==f.Comercio).ToListAsync());
        Assert.Equal(5000m,await db.WalletSaldos.Where(x=>x.IdWallet==f.Wallet).Select(x=>x.SaldoDisponible).SingleAsync());
        Assert.Single(await db.WalletMovimientos.Where(x=>x.IdWallet==f.Wallet).ToListAsync());
        Assert.Single(await db.PasarelaNotificaciones.Where(x=>x.IdCobro==db.PasarelaCobros.Where(c=>c.IdPublico==id).Select(c=>c.IdCobro).Single()).ToListAsync());
    }

    [Fact]
    public async Task ExistingKeyCannotBypassTheReadOnlyAccountingRoleOrRevocation()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();
        var key=await Mint(f,"Roles sintéticos");
        await using var server=await LocalApi.Start(f);
        var intent=Guid.NewGuid();
        using var created=await server.Send(HttpMethod.Post,"cobros",key.ApiKey,new{monto=5000m,referenciaPedido="antes-rol"},intent);
        Assert.Equal(HttpStatusCode.OK,created.StatusCode);
        var id=(await Data(created)).GetProperty("cobro").GetProperty("idPublico").GetGuid();
        long roleId;
        await using(var db=f.Abrir())
        {
            roleId=await db.Roles.Where(x=>x.Codigo=="CONSULTA_CONTABLE_XPAY" && x.Estado=="ACTIVO").Select(x=>x.IdRol).SingleAsync();
            db.UsuarioRoles.Add(new UsuarioRol{IdUsuario=f.Usuario,IdRol=roleId,Estado="ACTIVO",FechaAsignacion=DateTime.UtcNow});
            await db.SaveChangesAsync();
        }
        using var forbiddenRead=await server.Send(HttpMethod.Get,$"cobros/{id:D}",key.ApiKey);
        Assert.Equal(HttpStatusCode.Unauthorized,forbiddenRead.StatusCode);
        using var forbiddenCreate=await server.Send(HttpMethod.Post,"cobros",key.ApiKey,new{monto=5000m,referenciaPedido="despues-rol"},Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Unauthorized,forbiddenCreate.StatusCode);
        Assert.Single(f.QrFake.Requests);
        await using(var db=f.Abrir())
        {
            await db.UsuarioRoles.Where(x=>x.IdUsuario==f.Usuario && x.IdRol==roleId).ExecuteDeleteAsync();
            await f.Integracion(db).RevocarAsync(f.Usuario,key.IdIntegracion,default);
        }
        using var revoked=await server.Send(HttpMethod.Get,$"cobros/{id:D}",key.ApiKey);
        Assert.Equal(HttpStatusCode.Unauthorized,revoked.StatusCode);
    }

    [Fact]
    public async Task UnknownQrCreationRetainsTheIntentAcrossServerRequestsWithoutAnotherProviderPost()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();
        var key=await Mint(f,"Respuesta perdida");f.QrFake.LoseResponse=true;
        await using var server=await LocalApi.Start(f);
        var intent=Guid.NewGuid();
        using var created=await server.Send(HttpMethod.Post,"cobros",key.ApiKey,new{monto=5000m,referenciaPedido="respuesta-perdida"},intent);
        Assert.Equal(HttpStatusCode.OK,created.StatusCode);
        var original=(await Data(created)).GetProperty("cobro");
        Assert.Equal("GENERATION_UNCERTAIN",original.GetProperty("estado").GetString());
        f.QrFake.LoseResponse=false;
        using var replay=await server.Send(HttpMethod.Post,"cobros",key.ApiKey,new{monto=5000m,referenciaPedido="respuesta-perdida"},intent);
        Assert.Equal(original.GetProperty("idPublico").GetGuid(),(await Data(replay)).GetProperty("cobro").GetProperty("idPublico").GetGuid());
        using var recovered=await server.Send(HttpMethod.Get,$"cobros/intentos/{intent:D}",key.ApiKey);
        Assert.Equal(HttpStatusCode.OK,recovered.StatusCode);
        Assert.Single(f.QrFake.Requests);
    }

    private static async Task<PasarelaIntegracionCreadaResponse> Mint(PasarelaSqlFixture f,string name)
    {
        await using var db=f.Abrir();var service=f.Integracion(db);
        var key=await service.CrearAsync(f.Usuario,new(name,"https://store.example","/callback",f.Sede),default);
        Assert.Equal("PENDING",key.Estado);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>service.AutenticarAsync(key.ApiKey,default));
        Assert.Equal("ACTIVE",(await service.VerificarCallbackAsync(f.Usuario,key.IdIntegracion,default)).Estado);
        var (_,scope)=await service.AutenticarAsync(key.ApiKey,default);
        Assert.Null(scope.IdEstablecimiento);
        return key;
    }
    private static async Task<JsonElement> Data(HttpResponseMessage response)
    {
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("data").Clone();
    }
    private sealed class LocalApi(WebApplication app,HttpClient client):IAsyncDisposable
    {
        internal HttpClient Client=>client;
        internal static async Task<LocalApi> Start(PasarelaSqlFixture f)
        {
            var builder=WebApplication.CreateBuilder(new WebApplicationOptions{EnvironmentName="Development"});
            builder.Logging.ClearProviders();builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Services.AddAuthorization();
            builder.Services.AddSingleton(f.Control);
            builder.Services.AddControllers().AddApplicationPart(typeof(PasarelaApiController).Assembly);
            builder.Services.AddScoped<XpayDbContext>(_=>f.Abrir());
            builder.Services.AddScoped<ComercioPasarelaCobrosService>(sp=>f.Core(sp.GetRequiredService<XpayDbContext>()));
            builder.Services.AddScoped<PasarelaIntegracionService>(sp=>f.Integracion(sp.GetRequiredService<XpayDbContext>()));
            var app=builder.Build();app.UseAuthorization();app.MapControllers();await app.StartAsync();
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            return new(app,new HttpClient{BaseAddress=new Uri(address),Timeout=TimeSpan.FromSeconds(30)});
        }
        internal async Task<HttpResponseMessage> Send(HttpMethod method,string path,string key,object? body=null,Guid? intent=null)
        {
            using var request=new HttpRequestMessage(method,"api/pasarela/v1/"+path);
            request.Headers.Add("X-XPAY-Api-Key",key);
            if(intent.HasValue)request.Headers.Add("Idempotency-Key",intent.Value.ToString("D"));
            if(body is not null)request.Content=JsonContent.Create(body);
            return await client.SendAsync(request);
        }
        public async ValueTask DisposeAsync(){client.Dispose();await app.StopAsync();await app.DisposeAsync();}
    }
}
