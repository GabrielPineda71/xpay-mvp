using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xpay.Api.Common;
using Xpay.Api.DemoTienda;
using Xpay.Api.Tests.Services;
using Xunit;

namespace Xpay.Api.Tests.DemoTienda;

// Only the existing guarded disposable CI SQL fixture. No cloud/provider client is constructed.
[Collection("SqlIntegration")]
public sealed class QaDemoTiendaSqlTests
{
    [Fact]public async Task Concurrent_creation_and_lost_response_recover_same_order_without_second_outgoing_POST()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);f.Client.FailCreate=true;
        var intent=Guid.NewGuid();var session=QaDemoTiendaPolicy.NuevoToken();
        await using(var db=f.Open())await f.Service(db).CrearAsync(intent,session,default);
        await Task.WhenAll(Enumerable.Range(0,2).Select(async _=>{await using var db=f.Open();return await f.Service(db).CrearAsync(intent,session,default);}));
        Assert.Equal(1,f.Client.Posts);
        await using(var db=f.Open())
        {
            Assert.Single(await db.Pedidos.Where(p=>p.RunId==f.Run).ToListAsync());
            await db.Trabajos.Where(j=>db.Pedidos.Any(p=>p.Id==j.PedidoId&&p.RunId==f.Run)).ExecuteUpdateAsync(s=>s.SetProperty(j=>j.ProximoUtc,DateTime.UtcNow.AddSeconds(-1)));
            await f.Service(db).ProcesarTrabajosAsync(default);
        }
        Assert.Equal(1,f.Client.Posts);Assert.True(f.Client.Gets>0);
        await using(var db=f.Open())
        {
            var result=await f.Service(db).IntentoAsync(intent,session,default);Assert.NotNull(result);Assert.Equal("PENDING",result.Estado);
            Assert.Null(await f.Service(db).IntentoAsync(intent,QaDemoTiendaPolicy.NuevoToken(),default));
        }
    }
    [Fact]public async Task Signed_callback_and_parallel_replay_commit_one_receipt_and_one_fulfillment()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);var intent=Guid.NewGuid();var session=QaDemoTiendaPolicy.NuevoToken();
        QaDemoPedidoView view;await using(var db=f.Open())view=await f.Service(db).CrearAsync(intent,session,default);
        var before=view.PedidoUrl;f.Client.Paid=true;
        await using(var db=f.Open())
        {
            // A return URL/GET never mutates the order into PAID, even if XPAY's GET is already paid.
            var token=before.Split('/').Last();Assert.Equal("PENDING",(await f.Service(db).ObtenerAsync(token,default))!.Estado);
            Assert.Empty(await db.Recibos.Where(r=>db.Pedidos.Any(p=>p.Id==r.PedidoId&&p.RunId==f.Run)).ToListAsync());
        }
        var id=Guid.NewGuid();var raw=f.Event(id);var timestamp=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature=PasarelaWebhookSignature.Sign(f.Policy.Require().WebhookSecret,timestamp,id,raw);
        await Task.WhenAll(Enumerable.Range(0,2).Select(async _=>{await using var db=f.Open();return await f.Service(db).WebhookAsync(raw,timestamp.ToString(),id.ToString("D"),signature,default);}));
        await using(var db=f.Open())
        {
            var order=await db.Pedidos.SingleAsync(p=>p.RunId==f.Run);Assert.Equal("PAID",order.Estado);Assert.Null(order.CompletadoUtc);
            Assert.Single(await db.Recibos.Where(r=>r.PedidoId==order.Id).ToListAsync());
            Assert.Single(await db.Trabajos.Where(j=>j.PedidoId==order.Id&&j.Tipo=="FULFILL").ToListAsync());
            await f.Service(db).ProcesarTrabajosAsync(default);db.ChangeTracker.Clear();order=await db.Pedidos.SingleAsync(p=>p.Id==order.Id);
            Assert.NotNull(order.CompletadoUtc);var completed=order.CompletadoUtc;
            await f.Service(db).WebhookAsync(raw,timestamp.ToString(),id.ToString("D"),signature,default);
            await f.Service(db).ProcesarTrabajosAsync(default);db.ChangeTracker.Clear();
            Assert.Equal(completed,(await db.Pedidos.SingleAsync(p=>p.Id==order.Id)).CompletadoUtc);
            Assert.Equal(1,await db.Recibos.CountAsync(r=>r.PedidoId==order.Id));
        }
        Assert.Equal(1,f.Client.Posts);
    }
    [Fact]public async Task Global_durable_quota_is_not_bypassed_by_parallel_new_sessions()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs,1);
        var outcomes=await Task.WhenAll(Enumerable.Range(0,2).Select(async _=>
        {await using var db=f.Open();try{await f.Service(db).CrearAsync(Guid.NewGuid(),QaDemoTiendaPolicy.NuevoToken(),default);return true;}catch(InvalidOperationException){return false;}}));
        Assert.Single(outcomes,x=>x);Assert.Equal(1,f.Client.Posts);
        await using var check=f.Open();Assert.Equal(1,await check.Pedidos.CountAsync(p=>p.RunId==f.Run));
    }
    [Fact]public async Task Failure_after_SQL_writes_before_commit_rolls_back_order_receipt_and_outbox_then_replay_recovers()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);
        await using(var db=f.Open())await f.Service(db).CrearAsync(Guid.NewGuid(),QaDemoTiendaPolicy.NuevoToken(),default);
        f.Client.Paid=true;var id=Guid.NewGuid();var raw=f.Event(id);var timestamp=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var sig=PasarelaWebhookSignature.Sign(f.Policy.Require().WebhookSecret,timestamp,id,raw);
        await using(var failure=f.Open(new FailAfterReceiptWrites()))
            await Assert.ThrowsAsync<InvalidOperationException>(()=>f.Service(failure).WebhookAsync(raw,timestamp.ToString(),id.ToString("D"),sig,default));
        await using(var check=f.Open())
        {
            Assert.Equal("PENDING",(await check.Pedidos.SingleAsync(p=>p.RunId==f.Run)).Estado);
            Assert.Equal(0,await check.Recibos.CountAsync(r=>check.Pedidos.Any(p=>p.Id==r.PedidoId&&p.RunId==f.Run)));
            Assert.Equal(0,await check.Trabajos.CountAsync(j=>j.Tipo=="FULFILL"&&check.Pedidos.Any(p=>p.Id==j.PedidoId&&p.RunId==f.Run)));
            await f.Service(check).WebhookAsync(raw,timestamp.ToString(),id.ToString("D"),sig,default);
            check.ChangeTracker.Clear();Assert.Equal("PAID",(await check.Pedidos.SingleAsync(p=>p.RunId==f.Run)).Estado);
            Assert.Equal(1,await check.Recibos.CountAsync(r=>check.Pedidos.Any(p=>p.Id==r.PedidoId&&p.RunId==f.Run)));
            Assert.Equal(1,await check.Trabajos.CountAsync(j=>j.Tipo=="FULFILL"&&check.Pedidos.Any(p=>p.Id==j.PedidoId&&p.RunId==f.Run)));
        }
    }
    [Fact]public async Task Signed_wrong_amount_unpaid_lookup_and_changed_body_for_same_event_never_apply_another_receipt()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);
        await using(var create=f.Open())await f.Service(create).CrearAsync(Guid.NewGuid(),QaDemoTiendaPolicy.NuevoToken(),default);
        var id=Guid.NewGuid();var raw=f.Event(id);var timestamp=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string Sign(string text)=>PasarelaWebhookSignature.Sign(f.Policy.Require().WebhookSecret,timestamp,id,text);
        await using(var db=f.Open())
        {
            var wrong=raw.Replace("\"monto\":5000","\"monto\":4000",StringComparison.Ordinal);
            Assert.NotEqual(raw,wrong);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>f.Service(db).WebhookAsync(wrong,timestamp.ToString(),id.ToString("D"),Sign(wrong),default));
            Assert.Equal(0,f.Client.Gets);
            // A genuine signature is insufficient while the authenticated payment lookup is still PENDING.
            await Assert.ThrowsAsync<InvalidOperationException>(()=>f.Service(db).WebhookAsync(raw,timestamp.ToString(),id.ToString("D"),Sign(raw),default));
            Assert.Equal("PENDING",(await db.Pedidos.AsNoTracking().SingleAsync(p=>p.RunId==f.Run)).Estado);
            Assert.Equal(0,await db.Recibos.CountAsync(r=>db.Pedidos.Any(p=>p.Id==r.PedidoId&&p.RunId==f.Run)));
        }
        f.Client.Paid=true;
        await using(var db=f.Open())
        {
            await f.Service(db).WebhookAsync(raw,timestamp.ToString(),id.ToString("D"),Sign(raw),default);
            var changed=" "+raw; // Same event/semantic payment but different exact bytes cannot replace the committed receipt.
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>f.Service(db).WebhookAsync(changed,timestamp.ToString(),id.ToString("D"),Sign(changed),default));
            Assert.Equal(1,await db.Recibos.CountAsync(r=>db.Pedidos.Any(p=>p.Id==r.PedidoId&&p.RunId==f.Run)));
        }
    }

    [Fact]public async Task Lost_second_tab_response_recovers_the_existing_session_order_without_new_gateway_POST()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);var session=QaDemoTiendaPolicy.NuevoToken();var first=Guid.NewGuid();var second=Guid.NewGuid();
        QaDemoPedidoView original;await using(var db=f.Open())original=await f.Service(db).CrearAsync(first,session,default);
        await using(var db=f.Open())await f.Service(db).CrearAsync(second,session,default); // its response was lost
        await using(var db=f.Open())
        {
            var recovered=await f.Service(db).IntentoAsync(second,session,default);
            Assert.Equal(original.PedidoUrl,recovered!.PedidoUrl);Assert.Equal(1,f.Client.Posts);
            Assert.Equal(first,(await db.Pedidos.SingleAsync(p=>p.RunId==f.Run)).Intento);
            Assert.Null(await f.Service(db).IntentoAsync(second,QaDemoTiendaPolicy.NuevoToken(),default));
        }
    }
    [Theory][InlineData("DROP INDEX UX_qa_demo_recibo_pago ON dbo.qa_demo_tienda_recibos; CREATE UNIQUE INDEX UX_qa_demo_recibo_pago ON dbo.qa_demo_tienda_recibos(EventId)")]
    [InlineData("ALTER TABLE dbo.qa_demo_tienda_pedidos DROP CONSTRAINT CK_qa_demo_monto; ALTER TABLE dbo.qa_demo_tienda_pedidos ADD CONSTRAINT CK_qa_demo_monto CHECK(Monto>=0)")]
    public async Task Existing_named_but_weakened_schema_is_rejected_without_repair(string drift)
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);await using var db=f.Open();
        await db.Database.ExecuteSqlRawAsync(drift);
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("EXEC sys.sp_set_session_context @key=N'XPAY_QA_DEMO_STORE_DDL',@value={0}",db.Database.GetDbConnection().Database);
        var error=await Assert.ThrowsAsync<SqlException>(()=>db.Database.ExecuteSqlRawAsync(File.ReadAllText(Path.Combine(Fixture.Root(),"database","qa","001_demo_tienda_qa.sql"))));
        Assert.Contains(error.Number,new[]{51002,51003});
        // Independent disposable catalog is dropped by fixture; never repair a named drift.
    }

    private sealed class Fixture(string cs):IAsyncDisposable
    {
        internal Guid Run=Guid.NewGuid();internal Client Client=new();internal QaDemoTiendaPolicy Policy=null!;
        private IDataProtectionProvider protection=new EphemeralDataProtectionProvider();
        internal QaDemoStoreDbContext Open(params IInterceptor[] interceptors)=>new(new DbContextOptionsBuilder<QaDemoStoreDbContext>().UseSqlServer(cs).AddInterceptors(interceptors).Options);
        internal QaDemoTiendaService Service(QaDemoStoreDbContext db)=>new(db,Policy,Client,protection);
        internal static async Task<Fixture> Start(string cs,int max=2)
        {
            var sql=new SqlConnectionStringBuilder(cs);
            // Both existing CI suites run only loopback SQL. Use an independent database,
            // so schema-drift tests never alter other tests' tables or a shared catalog.
            var catalog="XPAY_CONTINUIDAD_QA_DEMO_"+Guid.NewGuid().ToString("N");
            var master=new SqlConnectionStringBuilder(cs){InitialCatalog="master"};
            await using(var connection=new SqlConnection(master.ConnectionString))
            {await connection.OpenAsync();await using var cmd=connection.CreateCommand();cmd.CommandText="CREATE DATABASE ["+catalog+"]";await cmd.ExecuteNonQueryAsync();}
            sql.InitialCatalog=catalog;cs=sql.ConnectionString;
            var f=new Fixture(cs);var settings=QaDemoTiendaPureTests.Settings();
            // Policy always uses the strict fictional QA DSN in Settings; it is never opened.
            // The injected DbContext uses only the existing loopback disposable fixture.
            settings["XPAY_QA_DEMO_STORE_RUN_ID"]=f.Run.ToString("D");settings["XPAY_QA_DEMO_STORE_MAX_ORDERS"]=max.ToString();
            f.Policy=QaDemoTiendaPureTests.Policy(settings);
            await using var db=f.Open();await db.Database.OpenConnectionAsync();
            await db.Database.ExecuteSqlRawAsync("EXEC sys.sp_set_session_context @key=N'XPAY_QA_DEMO_STORE_DDL',@value={0}",sql.InitialCatalog);
            var path=Path.Combine(Root(),"database","qa","001_demo_tienda_qa.sql");
            await db.Database.ExecuteSqlRawAsync(await File.ReadAllTextAsync(path));
            await db.Database.ExecuteSqlRawAsync("EXEC sys.sp_set_session_context @key=N'XPAY_QA_DEMO_STORE_DDL',@value=NULL");
            return f;
        }
        internal string Event(Guid id)=>JsonSerializer.Serialize(new{type="payment.paid",eventId=id,createdAt=DateTime.UtcNow,
            data=new{idCobro=Client.IdCobro,idIntegracion=QaDemoTiendaPureTests.Integration,idComercio=123,
                tiendaOrigen=QaDemoTiendaPolicy.Store,referenciaPedido=Client.Order!.Referencia,monto=5000,moneda="COP",estado="PAID",idPago=Client.IdPago}});
        public async ValueTask DisposeAsync()
        {
            var sql=new SqlConnectionStringBuilder(cs);
            Assert.StartsWith("XPAY_CONTINUIDAD_QA_DEMO_",sql.InitialCatalog,StringComparison.Ordinal);
            var catalog=sql.InitialCatalog;sql.InitialCatalog="master";
            await using var connection=new SqlConnection(sql.ConnectionString);await connection.OpenAsync();
            await using var cmd=connection.CreateCommand();
            cmd.CommandText="ALTER DATABASE ["+catalog+"] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ["+catalog+"]";
            await cmd.ExecuteNonQueryAsync();
        }
        internal static string Root()
        {var d=new DirectoryInfo(AppContext.BaseDirectory);while(d is not null&&!Directory.Exists(Path.Combine(d.FullName,"database")))d=d.Parent;return d?.FullName??throw new InvalidOperationException("Source root not found.");}
    }
    private sealed class FailAfterReceiptWrites:SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData,int result,CancellationToken cancellationToken=default)
        {
            if(eventData.Context?.ChangeTracker.Entries<QaDemoRecibo>().Any()==true)
                throw new InvalidOperationException("Synthetic failure after SQL rows, before store commit.");
            return ValueTask.FromResult(result);
        }
    }
    private sealed class Client:IQaDemoPasarelaClient
    {
        internal Guid IdCobro=Guid.NewGuid(),IdPago=Guid.NewGuid();internal int Posts,Gets;internal bool FailCreate,Paid;
        internal QaDemoPedido? Order;
        public Task<QaDemoSnapshot?> CrearAsync(QaDemoPedido p,string retorno,CancellationToken ct)
        {Interlocked.Increment(ref Posts);Order=p;if(FailCreate)throw new HttpRequestException("Synthetic response lost.");return Task.FromResult<QaDemoSnapshot?>(Snapshot(p));}
        public Task<QaDemoSnapshot?> RecuperarAsync(Guid id,CancellationToken ct)
        {Interlocked.Increment(ref Gets);return Task.FromResult(Order is null?null:Snapshot(Order));}
        public Task<QaDemoSnapshot?> ObtenerAsync(Guid id,CancellationToken ct)
        {Interlocked.Increment(ref Gets);return Task.FromResult(Order is null||id!=IdCobro?null:Snapshot(Order));}
        private QaDemoSnapshot Snapshot(QaDemoPedido p)
        {var s=QaDemoTiendaPureTests.Snapshot(p,Paid?"PAID":"PENDING");return s with{Cobro=s.Cobro with{IdPublico=IdCobro,
            Pago=Paid?new(IdPago,"PAID",5000,"COP",DateTime.UtcNow):null}};}
    }
}
