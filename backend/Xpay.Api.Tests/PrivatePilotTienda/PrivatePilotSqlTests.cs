using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xpay.Api.Common;
using Xpay.Api.PrivatePilotTienda;
using Xpay.Api.Tests.Services;
using Xunit;

namespace Xpay.Api.Tests.PrivatePilotTienda;

// Only the existing guarded disposable CI SQL fixture. No cloud/provider client is constructed.
[Collection("SqlIntegration")]
public sealed class PrivatePilotSqlTests
{
    [Fact]public async Task Concurrent_creation_and_lost_response_recover_same_order_without_second_outgoing_POST()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);f.Client.FailCreate=true;
        var intent=Guid.NewGuid();
        await using(var db=f.Open())await f.Service(db).CrearAsync(intent,f.Actor,default);
        await Task.WhenAll(Enumerable.Range(0,2).Select(async _=>{await using var db=f.Open();return await f.Service(db).CrearAsync(intent,f.Actor,default);}));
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
            var result=await f.Service(db).IntentoAsync(intent,f.Actor,default);Assert.NotNull(result);Assert.Equal("PENDING",result.Estado);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>f.Service(db).IntentoAsync(intent,f.Actor with{UserId=999},default));
        }
    }
    [Fact]public async Task Signed_callback_and_parallel_replay_commit_one_receipt_and_one_fulfillment()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);var intent=Guid.NewGuid();
        PrivatePilotOrderView view;await using(var db=f.Open())view=await f.Service(db).CrearAsync(intent,f.Actor,default);
        var before=view.Id;f.Client.Paid=true;
        await using(var db=f.Open())
        {
            // A return URL/GET never mutates the order into PAID, even if XPAY's GET is already paid.
            Assert.Equal("PENDING",(await f.Service(db).ObtenerAsync(before,f.Actor,default))!.Estado);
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
        {await using var db=f.Open();try{await f.Service(db).CrearAsync(Guid.NewGuid(),f.Actor,default);return true;}catch(InvalidOperationException){return false;}}));
        Assert.Single(outcomes,x=>x);Assert.Equal(1,f.Client.Posts);
        await using var check=f.Open();Assert.Equal(1,await check.Pedidos.CountAsync(p=>p.RunId==f.Run));
    }
    [Fact]public async Task Failure_after_SQL_writes_before_commit_rolls_back_order_receipt_and_outbox_then_replay_recovers()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);
        await using(var db=f.Open())await f.Service(db).CrearAsync(Guid.NewGuid(),f.Actor,default);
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
        await using(var create=f.Open())await f.Service(create).CrearAsync(Guid.NewGuid(),f.Actor,default);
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

    [Fact]public async Task Pause_and_run_rotation_keep_private_history_callback_and_fulfillment_without_new_POST()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);var intent=Guid.NewGuid();PrivatePilotOrderView order;
        await using(var db=f.Open())order=await f.Service(db).CrearAsync(intent,f.Actor,default);
        f.Settings[PrivatePilotPolicy.Prefix+"CREATION_ENABLED"]="false";
        f.Settings[PrivatePilotPolicy.Prefix+"RUN_ID"]=Guid.NewGuid().ToString("D");f.RefreshPolicy();
        f.Client.Paid=true;var id=Guid.NewGuid();var raw=f.Event(id);var ts=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await using(var db=f.Open())
        {
            Assert.Equal(order.Id,(await f.Service(db).ObtenerAsync(order.Id,f.Actor,default))!.Id);
            await Assert.ThrowsAsync<PrivatePilotUnavailableException>(()=>f.Service(db).CrearAsync(Guid.NewGuid(),f.Actor,default));
            await f.Service(db).WebhookAsync(raw,ts.ToString(),id.ToString("D"),PasarelaWebhookSignature.Sign(f.Policy.Require().WebhookSecret,ts,id,raw),default);
            await f.Service(db).ProcesarTrabajosAsync(default);
            Assert.True((await f.Service(db).ObtenerAsync(order.Id,f.Actor,default))!.Completado);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>f.Service(db).ObtenerAsync(order.Id,f.Actor with{UserId=999},default));
        }
        Assert.Equal(1,f.Client.Posts);
    }
    [Fact]public async Task SQL_roundtrip_keeps_expiry_UTC_and_private_response_never_discloses_public_checkout_token()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);PrivatePilotOrderView view;
        await using(var db=f.Open())view=await f.Service(db).CrearAsync(Guid.NewGuid(),f.Actor,default);
        await using(var db=f.Open())
        {
            var stored=await db.Pedidos.SingleAsync(p=>p.RunId==f.Run);Assert.Equal(DateTimeKind.Utc,stored.VenceUtc!.Value.Kind);Assert.Equal(DateTimeKind.Utc,stored.CreadoUtc.Kind);
            view=(await f.Service(db).ObtenerAsync(view.Id,f.Actor,default))!;var json=JsonSerializer.Serialize(view,new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.Contains("Z\"",json);Assert.DoesNotContain("/pagar/",json);Assert.DoesNotContain("xpay_sk_",json);Assert.Contains("SYNTHETIC-QR-NO-BANK-PAYMENT",view.QrData);
        }
    }
    [Fact]public async Task Crash_after_reservation_before_outgoing_POST_closes_for_review_after_repeated_authenticated_404_without_retrying_money()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs,1);var intent=Guid.NewGuid();var id=Guid.NewGuid();
        await using(var db=f.Open())
        {
            db.Pedidos.Add(new(){Id=id,RunId=f.Run,Intento=intent,IdUsuario=456,Integracion=PrivatePilotPureTests.Integration,Comercio=123,ComercioNombre="Sintético",
                Monto=5000,Referencia="PILOT-"+id.ToString("N"),Estado="CREATING",CreadoUtc=DateTime.UtcNow.AddMinutes(-2)});
            db.Trabajos.Add(new(){Id=Guid.NewGuid(),PedidoId=id,Tipo="RECOVER",Intentos=2,ProximoUtc=DateTime.UtcNow.AddSeconds(-1)});await db.SaveChangesAsync();
            await f.Service(db).ProcesarTrabajosAsync(default);db.ChangeTracker.Clear();
            Assert.Equal("REVIEW",(await db.Pedidos.SingleAsync()).Estado);Assert.Equal("DONE",(await db.Trabajos.SingleAsync()).Estado);
            Assert.Equal("REVIEW",(await f.Service(db).CrearAsync(intent,f.Actor,default)).Estado);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>f.Service(db).CrearAsync(Guid.NewGuid(),f.Actor,default));
        }
        Assert.Equal(0,f.Client.Posts);Assert.Equal(1,f.Client.Gets);
    }
    [Theory][InlineData("DROP INDEX UX_private_pilot_recibo_pago ON dbo.pasarela_piloto_recibos; CREATE UNIQUE INDEX UX_private_pilot_recibo_pago ON dbo.pasarela_piloto_recibos(EventId)")]
    [InlineData("ALTER TABLE dbo.pasarela_piloto_pedidos DROP CONSTRAINT CK_private_pilot_monto; ALTER TABLE dbo.pasarela_piloto_pedidos ADD CONSTRAINT CK_private_pilot_monto CHECK(Monto>=0)")]
    public async Task Existing_named_but_weakened_schema_is_rejected_without_repair(string drift)
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);await using var db=f.Open();
        await db.Database.ExecuteSqlRawAsync(drift);
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("EXEC sys.sp_set_session_context @key=N'XPAY_PRIVATE_PILOT_DDL',@value={0}",db.Database.GetDbConnection().Database);
        var error=await Assert.ThrowsAsync<SqlException>(()=>db.Database.ExecuteSqlRawAsync(File.ReadAllText(Path.Combine(Fixture.Root(),"database","065_pasarela_piloto_privado.sql"))));
        Assert.Contains(error.Number,new[]{51002,51003});
        // Independent disposable catalog is dropped by fixture; never repair a named drift.
    }

    [Fact]public async Task Migration_requires_explicit_catalog_context_before_any_persistent_schema_change()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs,install:false);await using var db=f.Open();
        var error=await Assert.ThrowsAsync<SqlException>(()=>db.Database.ExecuteSqlRawAsync(File.ReadAllText(Path.Combine(Fixture.Root(),"database","065_pasarela_piloto_privado.sql"))));
        Assert.Equal(51065,error.Number);
        Assert.Equal(0,await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM sys.tables WHERE name LIKE 'pasarela[_]piloto[_]%' ").SingleAsync());
    }

    private sealed class Fixture(string cs):IAsyncDisposable
    {
        internal Guid Run=Guid.NewGuid();internal Client Client=new();internal PrivatePilotPolicy Policy=null!;
        internal Dictionary<string,string?> Settings=null!;
        internal PrivatePilotActor Actor=>PrivatePilotPureTests.Actor() with{RunId=Policy.Require().RunId};
        internal void RefreshPolicy()=>Policy=PrivatePilotPureTests.Policy(Settings);
        private IDataProtectionProvider protection=new EphemeralDataProtectionProvider();
        internal PrivatePilotDbContext Open(params IInterceptor[] interceptors)=>new(new DbContextOptionsBuilder<PrivatePilotDbContext>().UseSqlServer(cs).AddInterceptors(interceptors).Options);
        internal PrivatePilotStore Service(PrivatePilotDbContext db)=>new(db,Policy,Client,protection);
        internal static async Task<Fixture> Start(string cs,int max=2,bool install=true)
        {
            var sql=new SqlConnectionStringBuilder(cs);
            // Both existing CI suites run only loopback SQL. Use an independent database,
            // so schema-drift tests never alter other tests' tables or a shared catalog.
            var catalog="XPAY_CONTINUIDAD_QA_PILOT_"+Guid.NewGuid().ToString("N");
            var master=new SqlConnectionStringBuilder(cs){InitialCatalog="master"};
            await using(var connection=new SqlConnection(master.ConnectionString))
            {await connection.OpenAsync();await using var cmd=connection.CreateCommand();cmd.CommandText="CREATE DATABASE ["+catalog+"]";await cmd.ExecuteNonQueryAsync();}
            sql.InitialCatalog=catalog;cs=sql.ConnectionString;
            var f=new Fixture(cs);var settings=PrivatePilotPureTests.Settings();f.Settings=settings;
            // Policy always uses the strict fictional QA DSN in Settings; it is never opened.
            // The injected DbContext uses only the existing loopback disposable fixture.
            settings[PrivatePilotPolicy.Prefix+"RUN_ID"]=f.Run.ToString("D");settings[PrivatePilotPolicy.Prefix+"MAX_ORDERS"]=max.ToString();
            f.Policy=PrivatePilotPureTests.Policy(settings);
            if(!install)return f;
            await using var db=f.Open();await db.Database.OpenConnectionAsync();
            await db.Database.ExecuteSqlRawAsync("EXEC sys.sp_set_session_context @key=N'XPAY_PRIVATE_PILOT_DDL',@value={0}",sql.InitialCatalog);
            var path=Path.Combine(Root(),"database","065_pasarela_piloto_privado.sql");
            await db.Database.ExecuteSqlRawAsync(await File.ReadAllTextAsync(path));
            await db.Database.ExecuteSqlRawAsync("EXEC sys.sp_set_session_context @key=N'XPAY_PRIVATE_PILOT_DDL',@value=NULL");
            return f;
        }
        internal string Event(Guid id)=>JsonSerializer.Serialize(new{type="payment.paid",eventId=id,createdAt=DateTime.UtcNow,
            data=new{idCobro=Client.IdCobro,idIntegracion=PrivatePilotPureTests.Integration,idComercio=123,
                tiendaOrigen=PrivatePilotPolicy.Store,referenciaPedido=Client.Order!.Referencia,monto=5000,moneda="COP",estado="PAID",idPago=Client.IdPago}});
        public async ValueTask DisposeAsync()
        {
            var sql=new SqlConnectionStringBuilder(cs);
            Assert.StartsWith("XPAY_CONTINUIDAD_QA_PILOT_",sql.InitialCatalog,StringComparison.Ordinal);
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
            if(eventData.Context?.ChangeTracker.Entries<PilotReceipt>().Any()==true)
                throw new InvalidOperationException("Synthetic failure after SQL rows, before store commit.");
            return ValueTask.FromResult(result);
        }
    }
    private sealed class Client:IPrivatePilotClient
    {
        internal Guid IdCobro=Guid.NewGuid(),IdPago=Guid.NewGuid();internal int Posts,Gets;internal bool FailCreate,Paid;
        internal PilotOrder? Order;
        public Task<PrivatePilotSnapshot?> CrearAsync(PilotOrder p,string? retorno,CancellationToken ct)
        {Interlocked.Increment(ref Posts);Order=p;if(FailCreate)throw new HttpRequestException("Synthetic response lost.");return Task.FromResult<PrivatePilotSnapshot?>(Snapshot(p));}
        public Task<PrivatePilotSnapshot?> RecuperarAsync(Guid id,CancellationToken ct)
        {Interlocked.Increment(ref Gets);return Task.FromResult(Order is null?null:Snapshot(Order));}
        public Task<PrivatePilotSnapshot?> ObtenerAsync(Guid id,CancellationToken ct)
        {Interlocked.Increment(ref Gets);return Task.FromResult(Order is null||id!=IdCobro?null:Snapshot(Order));}
        private PrivatePilotSnapshot Snapshot(PilotOrder p)
        {var s=PrivatePilotPureTests.Snapshot(p,Paid?"PAID":"PENDING");return s with{Cobro=s.Cobro with{IdPublico=IdCobro,
            Pago=Paid?new(IdPago,"PAID",5000,"COP",DateTime.UtcNow):null}};}
    }
}
