using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Controllers;
using Xpay.Api.DTOs;
using Xpay.Api.PrivatePilotTienda;
using Xpay.Api.Services;
using Xpay.Api.Tests.Services;
using Xunit;

namespace Xpay.Api.Tests.PrivatePilotTienda;

// Genuine SQL only on the existing guarded disposable loopback CI fixture.
// Every merchant/person/payment is synthetic; no HTTP, token or bank is contacted.
[Collection("SqlIntegration")]
public sealed class PrivatePilotInlineSqlTests
{
    [Fact]public async Task Lost_create_response_recovers_same_order_then_signed_callback_finishes_once_without_personal_KYC()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);f.Client.LoseCreateResponse=true;
        var key=Guid.NewGuid();PrivatePilotOrderView created;
        await using(var db=f.Open())created=await f.Store(db).CrearAsync(key,await f.Actor(),default);
        Assert.Equal("CREATING",created.Estado);Assert.Equal(1,f.Client.Posts);
        await using(var db=f.Open())
        {
            await db.Trabajos.Where(x=>x.PedidoId==created.Id).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.ProximoUtc,DateTime.UtcNow.AddSeconds(-1)));
            await f.Store(db).ProcesarTrabajosAsync(default);
            Assert.Equal("PENDING",(await f.Store(db).IntentoAsync(key,await f.Actor(),default))!.Estado);
        }
        Assert.Equal(1,f.Client.Posts);
        Guid publicCharge;await using(var db=f.Core.Abrir())publicCharge=await db.PasarelaCobros.Where(c=>c.IdIntegracion==f.IntegrationId).Select(c=>c.IdPublico).SingleAsync();
        var inbox=await f.Core.InboxAsync(publicCharge);
        await using(var db=f.Core.Abrir())await f.Core.Aplicacion(db).ProcesarInboxAsync(inbox.IdInbox);
        string raw;Guid eventId;
        await using(var db=f.Core.Abrir())
        {
            var notice=await db.PasarelaNotificaciones.SingleAsync(x=>x.IdIntegracion==f.IntegrationId);raw=notice.CuerpoJson;eventId=notice.IdEvento;
            Assert.Equal(5000m,await db.WalletSaldos.Where(x=>x.IdWallet==f.Core.Wallet).Select(x=>x.SaldoDisponible).SingleAsync());
            Assert.Single(await db.WalletMovimientos.Where(x=>x.IdWallet==f.Core.Wallet).ToListAsync());
            Assert.False(await db.KycVerificaciones.AnyAsync(x=>x.IdUsuario==f.Core.Usuario));
            Assert.False(await db.Wallets.AnyAsync(x=>x.IdPersona==f.Core.Persona));
        }
        await using(var db=f.Open())Assert.Equal("PENDING",(await f.Store(db).ObtenerAsync(created.Id,await f.Actor(),default))!.Estado);
        var ts=DateTimeOffset.UtcNow.ToUnixTimeSeconds();var signature=PasarelaWebhookSignature.Sign(f.Policy.Require().WebhookSecret,ts,eventId,raw);
        await Task.WhenAll(Enumerable.Range(0,2).Select(async _=>{await using var db=f.Open();return await f.Store(db).WebhookAsync(raw,ts.ToString(CultureInfo.InvariantCulture),eventId.ToString("D"),signature,default);}));
        await using(var db=f.Open())
        {
            var order=await db.Pedidos.SingleAsync(x=>x.Integracion==f.Integration);
            Assert.Equal("PAID",order.Estado);Assert.Null(order.CompletadoUtc);
            Assert.Single(await db.Recibos.Where(x=>x.PedidoId==order.Id).ToListAsync());
            Assert.Single(await db.Trabajos.Where(x=>x.PedidoId==order.Id&&x.Tipo=="FULFILL").ToListAsync());
            await f.Store(db).ProcesarTrabajosAsync(default);await f.Store(db).ProcesarTrabajosAsync(default);
            Assert.True((await f.Store(db).ObtenerAsync(order.Id,await f.Actor(),default))!.Completado);
        }
        await using(var db=f.Core.Abrir())
        {
            var payment=await db.PasarelaPagos.SingleAsync(x=>x.IdComercio==f.Core.Comercio);
            Assert.Equal("PAID",payment.Estado);
            var moves=await db.LedgerMovimientos.Where(x=>x.IdTransaccionLedger==payment.IdTransaccionLedger).ToListAsync();
            Assert.Equal(2,moves.Count);Assert.Equal(5000,moves.Where(x=>x.Naturaleza=="D").Sum(x=>x.Valor));
            Assert.Equal(5000,moves.Where(x=>x.Naturaleza=="C").Sum(x=>x.Valor));
            Assert.Single(f.Core.QrFake.Requests);Assert.Equal(1,f.Client.Posts);
        }
    }

    [Fact]public async Task Dedicated_direct_API_is_fenced_by_durable_order_and_concurrent_quota_while_normal_POS_stays_open()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);
        await using(var db=f.Core.Abrir())await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>f.Core.Core(db).CrearAsync(f.Core.Scope,
            new(5000,"PILOT-"+Guid.NewGuid().ToString("N"),IdEstablecimiento:f.Core.Sede),Guid.NewGuid(),f.IntegrationId));
        Assert.Empty(f.Core.QrFake.Requests);
        var orders=Enumerable.Range(0,2).Select(_=>new PilotOrder{Id=Guid.NewGuid(),RunId=f.Policy.Require().RunId,Intento=Guid.NewGuid(),
            IdUsuario=f.Core.Usuario,Integracion=f.Integration,Comercio=f.Core.Comercio,ComercioNombre="Synthetic",Monto=5000,Estado="CREATING",CreadoUtc=DateTime.UtcNow}).ToArray();
        foreach(var p in orders)p.Referencia="PILOT-"+p.Id.ToString("N");
        // Deliberately create two synthetic store markers to test the independent
        // core fence; production Store quota permits only one of these rows.
        await using(var db=f.Open()){db.Pedidos.AddRange(orders);await db.SaveChangesAsync();}
        var results=await Task.WhenAll(orders.Select(async p=>
        {await using var db=f.Core.Abrir();try{return(await f.Core.Core(db).CrearAsync(f.Core.Scope,new(5000,p.Referencia,IdEstablecimiento:f.Core.Sede),p.Intento,f.IntegrationId)).IdPublico;}catch(PasarelaNoDisponibleException){return(Guid?)null;}}));
        Assert.Single(results,x=>x.HasValue);Assert.Single(f.Core.QrFake.Requests);
        f.Values[PrivatePilotPolicy.Prefix+"INLINE_ENABLED"]="false";f.Refresh();
        await using(var db=f.Core.Abrir())
        {
            var row=await db.PasarelaCobros.SingleAsync(x=>x.IdIntegracion==f.IntegrationId);
            var replay=await f.Core.Core(db).CrearAsync(f.Core.Scope,new(5000,row.ReferenciaPedido,IdEstablecimiento:f.Core.Sede),row.IdempotencyKey,f.IntegrationId);
            Assert.Equal(row.IdPublico,replay.IdPublico);
            await Assert.ThrowsAsync<PasarelaNoDisponibleException>(()=>f.Core.Core(db).CrearAsync(f.Core.Scope,new(5000,"PILOT-"+Guid.NewGuid().ToString("N"),IdEstablecimiento:f.Core.Sede),Guid.NewGuid(),f.IntegrationId));
            Assert.True(f.Core.Core(db).GatewayCompletoDisponible(f.Core.Scope));
        }
        var normal=await f.Core.CrearAsync();Assert.Equal("PENDING",normal.Estado);Assert.Equal(2,f.Core.QrFake.Requests.Count);
    }

    [Fact]public async Task Typed_operator_reaches_exact_demo_filter_chain_but_not_personal_wallet_and_revocation_is_live()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);
        Assert.True(await f.Pipeline(typeof(PrivatePilotBearerController),nameof(PrivatePilotBearerController.Configuracion),"GET"));
        Assert.False(await f.Pipeline(typeof(WalletsController),nameof(WalletsController.ObtenerMiWallet),"GET"));
        await using(var db=f.Core.Abrir())await db.AccesosNegocio.Where(x=>x.IdUsuario==f.Core.Usuario).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Estado,"INACTIVO"));
        Assert.False(await f.Pipeline(typeof(PrivatePilotBearerController),nameof(PrivatePilotBearerController.Configuracion),"GET"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>f.Actor());
        Assert.Empty(f.Core.QrFake.Requests);
    }
    [Theory][InlineData("email")][InlineData("integration_key")][InlineData("integration_revoked")][InlineData("site")][InlineData("version")]
    public async Task Email_integration_site_and_session_changes_deny_before_order_or_provider(string change)
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);Assert.Equal(f.Core.Sede,(await f.Actor()).IdEstablecimiento);
        await using(var db=f.Core.Abrir())
        {
            if(change=="email")await db.Usuarios.Where(x=>x.IdUsuario==f.Core.Usuario).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.EmailVerificado,false));
            else if(change=="version")await db.Usuarios.Where(x=>x.IdUsuario==f.Core.Usuario).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.VersionSeguridad,1));
            else if(change=="site")await db.ComercioEstablecimientos.Where(x=>x.IdEstablecimiento==f.Core.Sede).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Estado,"INACTIVO"));
            else if(change=="integration_revoked")await db.PasarelaIntegraciones.Where(x=>x.IdIntegracion==f.IntegrationId).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Estado,"REVOKED"));
            else await db.PasarelaIntegraciones.Where(x=>x.IdIntegracion==f.IntegrationId).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.ApiKeyHash,new string('f',64)));
        }
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>f.Actor());Assert.Empty(f.Core.QrFake.Requests);
        await using var check=f.Open();Assert.Empty(await check.Pedidos.Where(x=>x.Integracion==f.Integration).ToListAsync());
    }

    private sealed class Fixture(PasarelaSqlFixture core,string cs):IAsyncDisposable
    {
        internal PasarelaSqlFixture Core=core;internal Dictionary<string,string?> Values=null!;internal Guid Integration;internal long IntegrationId;
        internal Bridge Client=null!;internal PrivatePilotPolicy Policy=>PrivatePilotPureTests.Policy(Values);
        internal PrivatePilotDbContext Open()=>new(new DbContextOptionsBuilder<PrivatePilotDbContext>().UseSqlServer(cs).Options);
        internal PrivatePilotStore Store(PrivatePilotDbContext db)=>new(db,Policy,Client,Core.Protection);
        internal void Refresh()=>Core.ConfigOverride=new ConfigurationBuilder().AddInMemoryCollection(Values).Build();
        internal static async Task<Fixture> Start(string cs)
        {
            var f=new Fixture(new PasarelaSqlFixture(cs),cs);
            try
            {
                await f.Core.SembrarAsync();await f.Core.HacerOperadorTipadoAsync();
                await using var db=f.Core.Abrir();var service=f.Core.Integracion(db);
                var i=await service.CrearAsync(f.Core.Usuario,new("Synthetic inline demo",PrivatePilotPolicy.NativeOrigin+"/piloto-tienda","/piloto-tienda/api/xpay/eventos",f.Core.Sede),default);
                await service.VerificarCallbackAsync(f.Core.Usuario,i.IdIntegracion,default);f.Integration=i.IdIntegracion;
                f.IntegrationId=await db.PasarelaIntegraciones.Where(x=>x.IdPublico==i.IdIntegracion).Select(x=>x.IdIntegracion).SingleAsync();
                f.Values=f.Core.Config.AsEnumerable().Where(x=>x.Value is not null).ToDictionary(x=>x.Key,x=>x.Value);
                foreach(var pair in PrivatePilotInlineTests.Settings())f.Values[pair.Key]=pair.Value;
                f.Values[PrivatePilotPolicy.Prefix+"OPERATOR_ID"]=f.Core.Usuario.ToString(CultureInfo.InvariantCulture);
                f.Values[PrivatePilotPolicy.Prefix+"MERCHANT_ID"]=f.Core.Comercio.ToString(CultureInfo.InvariantCulture);
                f.Values[PrivatePilotPolicy.Prefix+"INTEGRATION_ID"]=i.IdIntegracion.ToString("D");
                f.Values[PrivatePilotPolicy.Prefix+"API_KEY"]=i.ApiKey;f.Values[PrivatePilotPolicy.Prefix+"WEBHOOK_SECRET"]=i.WebhookSecret;
                f.Values["XPAY_PASARELA_CHECKOUT_BASE_URL"]="https://app.xpaycol.com";
                f.Refresh();f.Client=new Bridge(f);return f;
            }
            catch{await f.DisposeAsync();throw;}
        }
        internal ClaimsPrincipal Principal()=>new(new ClaimsIdentity(new[]{new Claim("idUsuario",Core.Usuario.ToString(CultureInfo.InvariantCulture)),new Claim("vs","0"),new Claim(ClaimTypes.Role,"COMERCIO")},"Bearer"));
        internal async Task<PrivatePilotActor> Actor()
        {await using var db=Core.Abrir();return await new PrivatePilotAccess(Policy,db,Core.Integracion(db)).RequireAsync(Principal(),false,default);}
        internal async Task<bool> Pipeline(Type type,string method,string verb)
        {
            await using var db=Core.Abrir();var http=new DefaultHttpContext{User=Principal()};http.Request.Method=verb;
            var descriptor=new ControllerActionDescriptor{ControllerTypeInfo=type.GetTypeInfo(),MethodInfo=type.GetMethod(method)!,ActionName=method};
            var context=new ResourceExecutingContext(new ActionContext(http,new RouteData(),descriptor),new List<IFilterMetadata>(),new List<IValueProviderFactory>());var reached=false;
            await new AccesoNegocioScopeFilter(db,NullLogger<AccesoNegocioScopeFilter>.Instance).OnResourceExecutionAsync(context,async()=>
            {await new CuentaLimitadaFilter(db,NullLogger<CuentaLimitadaFilter>.Instance).OnResourceExecutionAsync(context,()=>
             {reached=true;return Task.FromResult(new ResourceExecutedContext(context,context.Filters));});return new ResourceExecutedContext(context,context.Filters){Result=context.Result};});
            return reached;
        }
        public async ValueTask DisposeAsync()
        {
            if(Integration!=Guid.Empty)
            {
                await using var db=Open();var ids=db.Pedidos.Where(x=>x.Integracion==Integration&&x.Comercio==Core.Comercio).Select(x=>x.Id);
                await db.Recibos.Where(x=>ids.Contains(x.PedidoId)).ExecuteDeleteAsync();
                await db.Trabajos.Where(x=>ids.Contains(x.PedidoId)).ExecuteDeleteAsync();
                await db.Pedidos.Where(x=>x.Integracion==Integration&&x.Comercio==Core.Comercio).ExecuteDeleteAsync();
            }
            await Core.DisposeAsync();
        }
    }
    // Test bridge exercises the actual universal authentication/core and receipt
    // contract on local SQL. Production PrivatePilotClient remains HTTPS-only.
    private sealed class Bridge(Fixture f):IPrivatePilotClient
    {
        internal int Posts;internal bool LoseCreateResponse;
        public async Task<PrivatePilotSnapshot?> CrearAsync(PilotOrder p,string? retorno,CancellationToken ct)
        {
            Interlocked.Increment(ref Posts);Assert.Null(retorno);
            await using var db=f.Core.Abrir();var(i,scope)=await f.Core.Integracion(db).AutenticarAsync(f.Values[PrivatePilotPolicy.Prefix+"API_KEY"],ct);
            var result=await f.Core.Core(db).CrearAsync(scope,new(p.Monto,p.Referencia,IdEstablecimiento:i.IdEstablecimiento),p.Intento,i.IdIntegracion,ct);
            if(LoseCreateResponse)throw new HttpRequestException("Synthetic response loss after durable gateway commit.");
            return new(i.IdPublico,i.IdComercio,i.TiendaOrigen,result);
        }
        public async Task<PrivatePilotSnapshot?> RecuperarAsync(Guid intento,CancellationToken ct)
        {
            await using var db=f.Core.Abrir();var(i,scope)=await f.Core.Integracion(db).AutenticarAsync(f.Values[PrivatePilotPolicy.Prefix+"API_KEY"],ct);
            var c=await f.Core.Core(db).ObtenerIntentoAsync(scope,intento,i.IdIntegracion,ct);return c is null?null:new(i.IdPublico,i.IdComercio,i.TiendaOrigen,c);
        }
        public async Task<PrivatePilotSnapshot?> ObtenerAsync(Guid id,CancellationToken ct)
        {
            await using var db=f.Core.Abrir();var(i,scope)=await f.Core.Integracion(db).AutenticarAsync(f.Values[PrivatePilotPolicy.Prefix+"API_KEY"],ct);
            var c=await f.Core.Core(db).ObtenerAsync(scope,id,i.IdIntegracion,ct);return c is null?null:new(i.IdPublico,i.IdComercio,i.TiendaOrigen,c);
        }
    }
}
