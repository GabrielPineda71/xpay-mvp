using System.Data;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;

namespace Xpay.Api.PrivatePilotTienda;

public sealed record PrivatePilotOrderView(Guid Id,string Producto,decimal Monto,string Moneda,string Referencia,
    string Comercio,string Estado,string? QrData,DateTime? VenceUtc,bool Completado);
public sealed record PrivatePilotPaidData(Guid IdCobro,Guid IdIntegracion,long IdComercio,string TiendaOrigen,
    string ReferenciaPedido,decimal Monto,string Moneda,string Estado,Guid IdPago);
public sealed record PrivatePilotEvent(string Type,Guid EventId,DateTime CreatedAt,string? Challenge,PrivatePilotPaidData? Data);

public sealed class PrivatePilotStore(PrivatePilotDbContext db,PrivatePilotPolicy policy,
    IPrivatePilotClient client,IDataProtectionProvider protection)
{
    private IDataProtector Protector=>protection.CreateProtector("XPAY.PrivateProductionPilotStore.v1");
    public async Task<PrivatePilotOrderView> CrearAsync(Guid intento,PrivatePilotActor actor,CancellationToken ct)
    {
        var config=policy.Require();RequireActor(actor,config);
        if(intento==Guid.Empty)throw new ArgumentException("Solicitud inválida.");
        PilotOrder p;var nuevo=false;
        await using(var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct))
        {
            // One durable quota across instances and run IDs; never reset it by changing a browser or run.
            var resource="PRIVATE_PILOT_STORE:"+config.Integration.ToString("D");
            await db.Database.ExecuteSqlInterpolatedAsync($"DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource={resource},@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=5000; IF @r<0 THROW 51000,N'Pilot temporarily busy',1;",ct);
            var existing=await db.Pedidos.SingleOrDefaultAsync(x=>x.Integracion==config.Integration&&x.Intento==intento,ct);
            if(existing is not null)
            {if(existing.IdUsuario!=actor.UserId||existing.Comercio!=actor.Merchant)throw new UnauthorizedAccessException();p=existing;}
            else
            {
                if(!PrivatePilotPolicy.CanCreate(config))throw new PrivatePilotUnavailableException();
                if(await db.Pedidos.CountAsync(x=>x.Integracion==config.Integration,ct)>=config.MaxOrders)
                    throw new InvalidOperationException("Se alcanzó el límite de pedidos de esta prueba privada.");
                var now=DateTime.UtcNow;var id=Guid.NewGuid();
                p=new(){Id=id,RunId=config.RunId,Intento=intento,IdUsuario=actor.UserId,Integracion=config.Integration,
                    Comercio=actor.Merchant,ComercioNombre=actor.MerchantName,Monto=config.Amount,
                    Referencia="PILOT-"+id.ToString("N"),Estado="CREATING",CreadoUtc=now};
                db.Pedidos.Add(p);db.Trabajos.Add(new(){Id=Guid.NewGuid(),PedidoId=p.Id,Tipo="RECOVER",ProximoUtc=now.AddSeconds(20)});
                await db.SaveChangesAsync(ct);nuevo=true;
            }
            await tx.CommitAsync(ct);
        }
        if(nuevo)
        {
            try{var snapshot=await client.CrearAsync(p,config.InlineDemo?null:Url(p),ct);if(snapshot is not null)await GuardarSnapshotAsync(p.Id,snapshot,ct);}
            catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
            catch(Exception){/* Durable GET-only recovery retains the sole outgoing POST intent. */}
        }
        db.ChangeTracker.Clear();return View(await PedidoPropio(p.Id,config,ct));
    }
    private static void RequireActor(PrivatePilotActor actor,PrivatePilotConfig c)
    {if(actor.UserId!=c.Operator||actor.Merchant!=c.Merchant||actor.RunId!=c.RunId)throw new UnauthorizedAccessException();}
    public async Task<PrivatePilotOrderView?> IntentoAsync(Guid intento,PrivatePilotActor actor,CancellationToken ct)
    {
        var c=policy.Require();RequireActor(actor,c);if(intento==Guid.Empty)return null;
        var p=await Own(c).SingleOrDefaultAsync(x=>x.Intento==intento,ct);return p is null?null:View(p);
    }
    public async Task<PrivatePilotOrderView?> ObtenerAsync(Guid id,PrivatePilotActor actor,CancellationToken ct)
    {
        var c=policy.Require();RequireActor(actor,c);var p=await Own(c).SingleOrDefaultAsync(x=>x.Id==id,ct);return p is null?null:View(p);
    }
    public async Task<PrivatePilotOrderView?> ActualAsync(PrivatePilotActor actor,CancellationToken ct)
    {
        var c=policy.Require();RequireActor(actor,c);var p=await Own(c).OrderByDescending(x=>x.CreadoUtc).FirstOrDefaultAsync(ct);return p is null?null:View(p);
    }
    public async Task<int> CantidadPedidosAsync(PrivatePilotActor actor,CancellationToken ct)
    {var c=policy.Require();RequireActor(actor,c);return await db.Pedidos.CountAsync(p=>p.Integracion==c.Integration,ct);}
    private IQueryable<PilotOrder> Own(PrivatePilotConfig c)=>db.Pedidos.AsNoTracking().Where(x=>
        x.Integracion==c.Integration&&x.Comercio==c.Merchant&&x.IdUsuario==c.Operator);
    private Task<PilotOrder> PedidoPropio(Guid id,PrivatePilotConfig c,CancellationToken ct)=>Own(c).SingleAsync(x=>x.Id==id,ct);
    private string Url(PilotOrder p)=>PrivatePilotPolicy.StoreFor(policy.Require())+"/pedido/"+p.Id.ToString("D");
    private PrivatePilotOrderView View(PilotOrder p)=>new(p.Id,PrivatePilotPolicy.Product,p.Monto,"COP",p.Referencia,p.ComercioNombre,p.Estado,
        p.Estado=="PENDING"&&p.QrProtegido is not null?Protector.Unprotect(p.QrProtegido):null,p.VenceUtc,p.CompletadoUtc.HasValue);

    internal static void ValidarSnapshot(PilotOrder p,PrivatePilotSnapshot s,PrivatePilotConfig c)
    {
        if(p.IdUsuario!=c.Operator || p.Integracion!=c.Integration || p.Comercio!=c.Merchant
            || s.IdIntegracion!=p.Integracion || s.IdComercio!=p.Comercio || s.TiendaOrigen!=PrivatePilotPolicy.StoreFor(c)
            || s.Cobro is null || s.Cobro.IdPublico==Guid.Empty || s.Cobro.ReferenciaPedido!=p.Referencia
            || s.Cobro.Monto!=p.Monto || s.Cobro.Moneda!="COP" || p.Monto<=0 || p.Monto>5000
            || p.IdCobro.HasValue && p.IdCobro!=s.Cobro.IdPublico || !PrivatePilotPolicy.CheckoutValid(s.Cobro.CheckoutUrl))
            throw new InvalidOperationException("La confirmación no corresponde al pedido de demostración.");
    }
    private async Task GuardarSnapshotAsync(Guid id,PrivatePilotSnapshot snapshot,CancellationToken ct)
    {
        var c=policy.Require();db.ChangeTracker.Clear();
        await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        var p=await BloquearAsync(id,c,ct);ValidarSnapshot(p,snapshot,c);
        if(p.Estado!="PAID")
        {
            p.IdCobro=snapshot.Cobro.IdPublico;
            p.CheckoutProtegido=Protector.Protect(snapshot.Cobro.CheckoutUrl);
            p.QrProtegido=snapshot.Cobro.QrData is {Length:>0 and <=65536} data?Protector.Protect(data):null;
            p.VenceUtc=snapshot.Cobro.VenceUtc;
            // Authenticated GET PAID is not a fake callback: until the real callback commits, stay pending.
            p.Estado=snapshot.Cobro.Estado is "PENDING" or "PAID"?"PENDING":
                snapshot.Cobro.Estado is "EXPIRED" or "CANCELLED" or "REVIEW"?snapshot.Cobro.Estado:"CREATING";
        }
        await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
    }
    private Task<PilotOrder> BloquearAsync(Guid id,PrivatePilotConfig c,CancellationToken ct)=>
        db.Pedidos.FromSqlInterpolated($"SELECT * FROM dbo.pasarela_piloto_pedidos WITH(UPDLOCK,HOLDLOCK) WHERE Id={id} AND IdUsuario={c.Operator} AND Integracion={c.Integration} AND Comercio={c.Merchant}").SingleAsync(ct);

    public async Task<object> WebhookAsync(string raw,string timestamp,string eventId,string signature,CancellationToken ct)
    {
        var c=policy.Require();
        if(!PasarelaWebhookSignature.Verify(c.WebhookSecret,timestamp,eventId,raw,signature,DateTimeOffset.UtcNow))
            throw new UnauthorizedAccessException();
        using(var document=JsonDocument.Parse(raw,new JsonDocumentOptions{MaxDepth=12}))ExigirClavesUnicas(document.RootElement);
        var e=JsonSerializer.Deserialize<PrivatePilotEvent>(raw,new JsonSerializerOptions(JsonSerializerDefaults.Web){MaxDepth=12});
        if(e is null || e.EventId==Guid.Empty || e.EventId.ToString("D")!=eventId.ToLowerInvariant())throw new UnauthorizedAccessException();
        if(e.Type=="integration.challenge")
        {
            if(e.Challenge is null || !System.Text.RegularExpressions.Regex.IsMatch(e.Challenge,"^[A-Za-z0-9_-]{43}$"))throw new UnauthorizedAccessException();
            return new{challenge=e.Challenge,signature=Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(c.WebhookSecret),System.Text.Encoding.UTF8.GetBytes("XPAY-CHALLENGE\n"+e.Challenge))).ToLowerInvariant()};
        }
        var d=e.Data;
        if(e.Type!="payment.paid" || d is null || d.Estado!="PAID" || d.IdIntegracion!=c.Integration
            || d.IdComercio!=c.Merchant || d.TiendaOrigen!=PrivatePilotPolicy.StoreFor(c) || d.Moneda!="COP"
            || d.Monto<=0 || d.Monto>5000 || d.IdCobro==Guid.Empty || d.IdPago==Guid.Empty)throw new UnauthorizedAccessException();
        var order=await db.Pedidos.AsNoTracking().SingleOrDefaultAsync(x=>x.IdUsuario==c.Operator && x.Referencia==d.ReferenciaPedido
            && x.Integracion==c.Integration && x.Comercio==c.Merchant,ct)??throw new InvalidOperationException("Pedido pendiente de confirmar.");
        if(d.Monto!=order.Monto)throw new UnauthorizedAccessException();
        var snapshot=order.IdCobro.HasValue?await client.ObtenerAsync(d.IdCobro,ct):await client.RecuperarAsync(order.Intento,ct);
        if(snapshot is null)throw new InvalidOperationException("La confirmación sigue pendiente.");
        ValidarSnapshot(order,snapshot,c);ValidarPago(d,snapshot);
        db.ChangeTracker.Clear();await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        var p=await BloquearAsync(order.Id,c,ct);ValidarSnapshot(p,snapshot,c);ValidarPago(d,snapshot);
        var bodyHash=PrivatePilotPolicy.Hash(raw);
        var previous=await db.Recibos.SingleOrDefaultAsync(x=>x.EventId==e.EventId,ct);
        if(previous is not null && (previous.PedidoId!=p.Id || previous.IdPago!=d.IdPago || previous.BodyHash!=bodyHash))
            throw new UnauthorizedAccessException();
        if(p.Estado=="PAID")
        {
            if(p.IdPago!=d.IdPago)throw new InvalidOperationException("El pedido ya tiene otro pago.");
        }
        else
        {
            if(previous is not null || p.Estado is "CANCELLED" or "REVIEW")throw new InvalidOperationException("El pedido requiere revisión.");
            p.IdCobro=d.IdCobro;p.IdPago=d.IdPago;p.Estado="PAID";p.PagadoUtc=DateTime.UtcNow;
            db.Recibos.Add(new(){EventId=e.EventId,PedidoId=p.Id,IdPago=d.IdPago,BodyHash=bodyHash,CreadoUtc=DateTime.UtcNow});
            db.Trabajos.Add(new(){Id=Guid.NewGuid(),PedidoId=p.Id,Tipo="FULFILL",ProximoUtc=DateTime.UtcNow});
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);return new{received=true,eventId=e.EventId.ToString("D")};
    }
    internal static void ValidarPago(PrivatePilotPaidData d,PrivatePilotSnapshot s)
    {
        var pago=s.Cobro.Pago;
        if(s.Cobro.Estado!="PAID" || pago?.Estado!="PAID" || pago.IdPublico!=d.IdPago || s.Cobro.IdPublico!=d.IdCobro
            || pago.Monto!=d.Monto || s.Cobro.Monto!=d.Monto || pago.Moneda!="COP")
            throw new InvalidOperationException("No existe un pago confirmado para este pedido.");
    }
    private static void ExigirClavesUnicas(JsonElement value)
    {
        if(value.ValueKind==JsonValueKind.Object)
        {var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);foreach(var p in value.EnumerateObject()){if(!names.Add(p.Name))throw new UnauthorizedAccessException();ExigirClavesUnicas(p.Value);}}
        else if(value.ValueKind==JsonValueKind.Array)foreach(var p in value.EnumerateArray())ExigirClavesUnicas(p);
    }
    public async Task<int> ProcesarTrabajosAsync(CancellationToken ct)
    {
        var c=policy.Require();var now=DateTime.UtcNow;
        var ids=await db.Trabajos.AsNoTracking().Where(j=>j.Estado=="PENDING" && j.ProximoUtc<=now
            && (j.LeaseHastaUtc==null || j.LeaseHastaUtc<now)
            && db.Pedidos.Any(p=>p.Id==j.PedidoId && p.IdUsuario==c.Operator && p.Integracion==c.Integration && p.Comercio==c.Merchant))
            .OrderBy(j=>j.ProximoUtc).Select(j=>j.Id).Take(5).ToListAsync(ct);
        var count=0;
        foreach(var id in ids)
        {
            var lease=Guid.NewGuid();now=DateTime.UtcNow;
            var took=await db.Trabajos.Where(j=>j.Id==id && j.Estado=="PENDING" && j.ProximoUtc<=now && (j.LeaseHastaUtc==null || j.LeaseHastaUtc<now))
                .ExecuteUpdateAsync(s=>s.SetProperty(j=>j.LeaseToken,lease).SetProperty(j=>j.LeaseHastaUtc,now.AddMinutes(1)).SetProperty(j=>j.Intentos,j=>j.Intentos+1),ct);
            if(took!=1)continue;
            var job=await db.Trabajos.AsNoTracking().SingleAsync(j=>j.Id==id && j.LeaseToken==lease,ct);
            try
            {
                if(job.Tipo=="RECOVER")
                {
                    var p=await PedidoPropio(job.PedidoId,c,ct);
                    if(p.Estado=="CREATING")
                    {
                        var s=await client.RecuperarAsync(p.Intento,ct);
                        if(s is not null)await GuardarSnapshotAsync(p.Id,s,ct);
                        else if(job.Intentos>=3&&p.CreadoUtc<DateTime.UtcNow.AddMinutes(-1))
                        {
                            // A crash may have happened after reservation but before the only POST.
                            // An authenticated 404 cannot prove a future request won't arrive: stop
                            // this order for operator review, never send a second financial POST.
                            db.ChangeTracker.Clear();await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
                            var locked=await BloquearAsync(p.Id,c,ct);
                            if(locked.Estado=="CREATING")locked.Estado="REVIEW";
                            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
                        }
                    }
                    var done=await db.Pedidos.AsNoTracking().AnyAsync(p=>p.Id==job.PedidoId && p.Estado!="CREATING",ct);
                    await FinalizarTrabajo(id,lease,done,job.Intentos,ct);
                }
                else if(job.Tipo=="FULFILL")
                {
                    db.ChangeTracker.Clear();await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
                    var p=await BloquearAsync(job.PedidoId,c,ct);
                    if(p.Estado!="PAID" || !p.IdPago.HasValue)throw new InvalidOperationException();
                    p.CompletadoUtc??=DateTime.UtcNow;await db.SaveChangesAsync(ct);
                    await FinalizarTrabajo(id,lease,true,job.Intentos,ct);await tx.CommitAsync(ct);
                }
                count++;
            }
            catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
            catch(Exception){db.ChangeTracker.Clear();await FinalizarTrabajo(id,lease,false,job.Intentos,ct);}
        }
        return count;
    }
    private Task<int> FinalizarTrabajo(Guid id,Guid lease,bool done,int attempts,CancellationToken ct)=>
        db.Trabajos.Where(j=>j.Id==id && j.LeaseToken==lease && j.Estado=="PENDING").ExecuteUpdateAsync(s=>
            s.SetProperty(j=>j.Estado,done?"DONE":"PENDING").SetProperty(j=>j.LeaseToken,(Guid?)null)
            .SetProperty(j=>j.LeaseHastaUtc,(DateTime?)null).SetProperty(j=>j.ProximoUtc,DateTime.UtcNow.AddSeconds(Math.Min(300,15*Math.Pow(2,Math.Min(attempts,4))))),ct);
}
