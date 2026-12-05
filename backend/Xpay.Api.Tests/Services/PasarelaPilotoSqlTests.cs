using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xpay.Api.DTOs;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
public sealed class PasarelaPilotoSqlTests
{
    private static CrearCobroPasarelaRequest Request(Guid order,long site)=>new(5000,"PILOT-"+order.ToString("N"),
        IdEstablecimiento:site,RetornoUrl:PasarelaPilotoEmisionPolicy.Store+"/pedido/"+order.ToString("D"));
    private static async Task MarkOrder(PasarelaSqlFixture f,Guid integration,Guid order,Guid intent)
    {
        await using var db=f.Abrir();var reference="PILOT-"+order.ToString("N");var now=DateTime.UtcNow;
        var run=Guid.Parse(f.Config["XPAY_PROD_PILOT_STORE_RUN_ID"]!);
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT dbo.pasarela_piloto_pedidos(Id,RunId,Intento,IdUsuario,Integracion,Comercio,ComercioNombre,Monto,Referencia,Estado,CreadoUtc) VALUES({order},{run},{intent},{f.Usuario},{integration},{f.Comercio},N'Sintético',5000,{reference},'CREATING',{now})");
    }
    private static async Task DeleteOrders(PasarelaSqlFixture f,Guid integration)
    {await using var db=f.Abrir();await db.Database.ExecuteSqlInterpolatedAsync($"DELETE dbo.pasarela_piloto_pedidos WHERE Integracion={integration} AND Comercio={f.Comercio}");}
    private static async Task<(long Id,Guid Public,Dictionary<string,string?> Settings)> Setup(PasarelaSqlFixture f)
    {
        await using var db=f.Abrir();var service=f.Integracion(db);
        var created=await service.CrearAsync(f.Usuario,new("Piloto sintético",PasarelaPilotoEmisionPolicy.Store,"/piloto-tienda/api/xpay/eventos",f.Sede),default);
        await service.VerificarCallbackAsync(f.Usuario,created.IdIntegracion,default);
        var id=await db.PasarelaIntegraciones.Where(x=>x.IdPublico==created.IdIntegracion).Select(x=>x.IdIntegracion).SingleAsync();
        var settings=PasarelaPilotoEmisionTests.Settings(f.Usuario,f.Comercio,created.IdIntegracion);
        f.ConfigOverride=new ConfigurationBuilder().AddConfiguration(f.Config).AddInMemoryCollection(settings).Build();
        return(id,created.IdIntegracion,settings);
    }
    [Fact]public async Task Parallel_direct_API_orders_share_one_durable_quota_and_creation_pause_preserves_history_and_replay()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();var integration=await Setup(f);
        var attempts=new[]{(Key:Guid.NewGuid(),Order:Guid.NewGuid()),(Key:Guid.NewGuid(),Order:Guid.NewGuid())};
        foreach(var a in attempts)await MarkOrder(f,integration.Public,a.Order,a.Key);
        try
        {
        var results=await Task.WhenAll(attempts.Select(async a=>
        {await using var db=f.Abrir();try{return(await f.Core(db).CrearAsync(await f.Core(db).ResolverScopeAsync(f.Usuario),Request(a.Order,f.Sede),a.Key,integration.Id)).IdPublico;}catch(PasarelaNoDisponibleException){return(Guid?)null;}}));
        Assert.Single(results.Where(x=>x.HasValue));Assert.Single(f.QrFake.Requests);
        await using var check=f.Abrir();var row=await check.PasarelaCobros.SingleAsync(x=>x.IdIntegracion==integration.Id);
        integration.Settings["XPAY_PROD_PILOT_STORE_CREATION_ENABLED"]="false";
        f.ConfigOverride=new ConfigurationBuilder().AddConfiguration(f.Config).AddInMemoryCollection(integration.Settings).Build();
        var core=f.Core(check);var scope=await core.ResolverScopeAsync(f.Usuario);
        Assert.False(core.GatewayCompletoDisponible(scope));Assert.NotNull(await core.ObtenerAsync(scope,row.IdPublico,integration.Id));
        var order=Guid.ParseExact(row.ReferenciaPedido[6..],"N");
        var replay=await core.CrearAsync(scope,Request(order,f.Sede),row.IdempotencyKey,integration.Id);
        Assert.Equal(row.IdPublico,replay.IdPublico);Assert.Single(f.QrFake.Requests);
        await Assert.ThrowsAsync<PasarelaNoDisponibleException>(()=>core.CrearAsync(scope,Request(Guid.NewGuid(),f.Sede),Guid.NewGuid(),integration.Id));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>core.CrearQrFijoAsync(scope,new("No fijo",f.Sede),Guid.NewGuid()));
        }
        finally{await DeleteOrders(f,integration.Public);}
    }
    [Fact]public async Task Durable_private_order_blocks_public_token_after_master_flag_and_run_change_without_hiding_normal_QA_checkout()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();var integration=await Setup(f);var order=Guid.NewGuid();
        await using var db=f.Abrir();var intent=Guid.NewGuid();
        // The private store commits this marker before its external POST. No financial rows here.
        await MarkOrder(f,integration.Public,order,intent);
        try
        {
            var core=f.Core(db);var scope=await core.ResolverScopeAsync(f.Usuario);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>core.CrearAsync(scope,Request(Guid.NewGuid(),f.Sede),Guid.NewGuid(),integration.Id));
            Assert.Empty(f.QrFake.Requests);
            var created=await core.CrearAsync(scope,Request(order,f.Sede),intent,integration.Id);
            var token=new Uri(created.CheckoutUrl).AbsolutePath.Split('/').Last();Assert.Null(await core.PublicoAsync(token));
            integration.Settings[PasarelaPilotoEmisionPolicy.Mode]="false";integration.Settings["XPAY_PROD_PILOT_STORE_ENABLED"]="false";
            integration.Settings["XPAY_PROD_PILOT_STORE_RUN_ID"]=Guid.NewGuid().ToString("D");
            f.ConfigOverride=new ConfigurationBuilder().AddConfiguration(f.Config).AddInMemoryCollection(integration.Settings).Build();
            Assert.Null(await f.Core(db).PublicoAsync(token));
            var normal=await f.CrearAsync();var normalToken=new Uri(normal.CheckoutUrl).AbsolutePath.Split('/').Last();
            Assert.NotNull(await f.Core(db).PublicoAsync(normalToken));
        }
        finally{await db.Database.ExecuteSqlInterpolatedAsync($"DELETE dbo.pasarela_piloto_pedidos WHERE Id={order} AND Integracion={integration.Public} AND Comercio={f.Comercio}");}
    }
}
