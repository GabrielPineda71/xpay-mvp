using System.Data;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;

namespace Xpay.Api.DemoTienda;

public sealed record QaDemoPedidoView(string Producto,decimal Monto,string Moneda,string Referencia,
    string Estado,string PedidoUrl,string? CheckoutUrl,bool Completado);
public sealed record QaDemoPaidData(Guid IdCobro,Guid IdIntegracion,long IdComercio,string TiendaOrigen,
    string ReferenciaPedido,decimal Monto,string Moneda,string Estado,Guid IdPago);
public sealed record QaDemoEvent(string Type,Guid EventId,DateTime CreatedAt,string? Challenge,QaDemoPaidData? Data);

public sealed class QaDemoTiendaService(QaDemoStoreDbContext db,QaDemoTiendaPolicy policy,
    IQaDemoPasarelaClient client,IDataProtectionProvider protection)
{
    private IDataProtector Protector=>protection.CreateProtector("XPAY.QaDemoStore.v1");
    public async Task<QaDemoPedidoView> CrearAsync(Guid intento,string sesion,CancellationToken ct)
    {
        var config=policy.Require();
        if(intento==Guid.Empty || !QaDemoTiendaPolicy.TokenValido(sesion))throw new ArgumentException("Solicitud inválida.");
        var hash=QaDemoTiendaPolicy.Hash(sesion);QaDemoPedido p;var nuevo=false;
        await using(var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct))
        {
            // A cross-instance lock bounds ALL public creation for this run, not just one process/IP.
            var resource="QA_DEMO_STORE:"+config.RunId.ToString("D");
            await db.Database.ExecuteSqlInterpolatedAsync($"DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource={resource},@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=5000; IF @r<0 THROW 51000,N'Demo temporarily busy',1;",ct);
            var existing=await db.Pedidos.SingleOrDefaultAsync(x=>x.RunId==config.RunId && x.SessionHash==hash,ct);
            if(existing is not null) p=existing;
            else
            {
                if(await db.Pedidos.CountAsync(x=>x.RunId==config.RunId,ct)>=config.MaxPedidos)
                    throw new InvalidOperationException("Se alcanzó el límite de pedidos de esta demostración.");
                if(await db.Pedidos.AnyAsync(x=>x.RunId==config.RunId && x.Intento==intento,ct))
                    throw new InvalidOperationException("La solicitud pertenece a otra sesión.");
                var token=QaDemoTiendaPolicy.NuevoToken();var id=Guid.NewGuid();var now=DateTime.UtcNow;
                p=new(){Id=id,RunId=config.RunId,Intento=intento,SessionHash=hash,TokenHash=QaDemoTiendaPolicy.Hash(token),
                    TokenProtegido=Protector.Protect(token),Integracion=config.Integracion,Comercio=config.Comercio,
                    Referencia="QA-DEMO-"+id.ToString("N"),Monto=QaDemoTiendaPolicy.Monto,Estado="CREATING",CreadoUtc=now};
                db.Pedidos.Add(p);db.Trabajos.Add(new(){Id=Guid.NewGuid(),PedidoId=p.Id,Tipo="RECOVER",ProximoUtc=now.AddSeconds(20)});
                await db.SaveChangesAsync(ct);nuevo=true;
            }
            await tx.CommitAsync(ct);
        }
        // The durable row reserves the only outgoing POST. A restart/duplicate request uses GET only.
        if(nuevo)
        {
            try
            {
                var snapshot=await client.CrearAsync(p,Url(p),ct);
                if(snapshot is not null)await GuardarSnapshotAsync(p.Id,snapshot,ct);
            }
            catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
            catch(Exception){ /* Durable recovery job retains the SAME intent; no POST retry. */ }
        }
        db.ChangeTracker.Clear();return View(await PedidoPropio(p.Id,config,ct));
    }
    public async Task<QaDemoPedidoView?> IntentoAsync(Guid intento,string sesion,CancellationToken ct)
    {
        var c=policy.Require();if(intento==Guid.Empty || !QaDemoTiendaPolicy.TokenValido(sesion))return null;
        var hash=QaDemoTiendaPolicy.Hash(sesion);
        // One durable order per browser/run: another tab can lose its response with a different local intent.
        var p=await db.Pedidos.AsNoTracking().SingleOrDefaultAsync(x=>x.RunId==c.RunId && x.SessionHash==hash
            && x.Integracion==c.Integracion && x.Comercio==c.Comercio,ct);
        return p is null?null:View(p);
    }
    public async Task<QaDemoPedidoView?> ObtenerAsync(string token,CancellationToken ct)
    {
        var c=policy.Require();if(!QaDemoTiendaPolicy.TokenValido(token))return null;var hash=QaDemoTiendaPolicy.Hash(token);
        var p=await db.Pedidos.AsNoTracking().SingleOrDefaultAsync(x=>x.RunId==c.RunId && x.TokenHash==hash
            && x.Integracion==c.Integracion && x.Comercio==c.Comercio,ct);
        return p is null?null:View(p);
    }
    private Task<QaDemoPedido> PedidoPropio(Guid id,QaDemoTiendaConfig c,CancellationToken ct)=>
        db.Pedidos.AsNoTracking().SingleAsync(x=>x.Id==id && x.RunId==c.RunId && x.Integracion==c.Integracion && x.Comercio==c.Comercio,ct);
    private string Url(QaDemoPedido p)=>QaDemoTiendaPolicy.Store+"/pedido/"+Protector.Unprotect(p.TokenProtegido);
    private QaDemoPedidoView View(QaDemoPedido p)=>new(QaDemoTiendaPolicy.Producto,p.Monto,"COP",p.Referencia,p.Estado,
        Url(p),p.Estado=="PENDING" && p.CheckoutProtegido is not null?Protector.Unprotect(p.CheckoutProtegido):null,p.CompletadoUtc.HasValue);

    internal static void ValidarSnapshot(QaDemoPedido p,QaDemoSnapshot s,QaDemoTiendaConfig c)
    {
        if(p.RunId!=c.RunId || p.Integracion!=c.Integracion || p.Comercio!=c.Comercio
            || s.IdIntegracion!=p.Integracion || s.IdComercio!=p.Comercio || s.TiendaOrigen!=QaDemoTiendaPolicy.Store
            || s.Cobro is null || s.Cobro.IdPublico==Guid.Empty || s.Cobro.ReferenciaPedido!=p.Referencia
            || s.Cobro.Monto!=p.Monto || s.Cobro.Moneda!="COP" || p.Monto!=QaDemoTiendaPolicy.Monto
            || p.IdCobro.HasValue && p.IdCobro!=s.Cobro.IdPublico || !QaDemoTiendaPolicy.CheckoutValido(s.Cobro.CheckoutUrl))
            throw new InvalidOperationException("La confirmación no corresponde al pedido de demostración.");
    }
    private async Task GuardarSnapshotAsync(Guid id,QaDemoSnapshot snapshot,CancellationToken ct)
    {
        var c=policy.Require();db.ChangeTracker.Clear();
        await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        var p=await BloquearAsync(id,c,ct);ValidarSnapshot(p,snapshot,c);
        if(p.Estado!="PAID")
        {
            p.IdCobro=snapshot.Cobro.IdPublico;
            p.CheckoutProtegido=Protector.Protect(snapshot.Cobro.CheckoutUrl);
            // Authenticated GET PAID is not a fake callback: until the real callback commits, stay pending.
            p.Estado=snapshot.Cobro.Estado is "PENDING" or "PAID"?"PENDING":
                snapshot.Cobro.Estado is "EXPIRED" or "CANCELLED" or "REVIEW"?snapshot.Cobro.Estado:"CREATING";
        }
        await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
    }
    private Task<QaDemoPedido> BloquearAsync(Guid id,QaDemoTiendaConfig c,CancellationToken ct)=>
        db.Pedidos.FromSqlInterpolated($"SELECT * FROM dbo.qa_demo_tienda_pedidos WITH(UPDLOCK,HOLDLOCK) WHERE Id={id} AND RunId={c.RunId} AND Integracion={c.Integracion} AND Comercio={c.Comercio}").SingleAsync(ct);

    public async Task<object> WebhookAsync(string raw,string timestamp,string eventId,string signature,CancellationToken ct)
    {
        var c=policy.Require();
        if(!PasarelaWebhookSignature.Verify(c.WebhookSecret,timestamp,eventId,raw,signature,DateTimeOffset.UtcNow))
            throw new UnauthorizedAccessException();
        using(var document=JsonDocument.Parse(raw,new JsonDocumentOptions{MaxDepth=12}))ExigirClavesUnicas(document.RootElement);
        var e=JsonSerializer.Deserialize<QaDemoEvent>(raw,new JsonSerializerOptions(JsonSerializerDefaults.Web){MaxDepth=12});
        if(e is null || e.EventId==Guid.Empty || e.EventId.ToString("D")!=eventId.ToLowerInvariant())throw new UnauthorizedAccessException();
        if(e.Type=="integration.challenge")
        {
            if(!QaDemoTiendaPolicy.TokenValido(e.Challenge))throw new UnauthorizedAccessException();
            return new{challenge=e.Challenge,signature=Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(c.WebhookSecret),System.Text.Encoding.UTF8.GetBytes("XPAY-CHALLENGE\n"+e.Challenge))).ToLowerInvariant()};
        }
        var d=e.Data;
        if(e.Type!="payment.paid" || d is null || d.Estado!="PAID" || d.IdIntegracion!=c.Integracion
            || d.IdComercio!=c.Comercio || d.TiendaOrigen!=QaDemoTiendaPolicy.Store || d.Moneda!="COP"
            || d.Monto!=QaDemoTiendaPolicy.Monto || d.IdCobro==Guid.Empty || d.IdPago==Guid.Empty)throw new UnauthorizedAccessException();
        var order=await db.Pedidos.AsNoTracking().SingleOrDefaultAsync(x=>x.RunId==c.RunId && x.Referencia==d.ReferenciaPedido
            && x.Integracion==c.Integracion && x.Comercio==c.Comercio,ct)??throw new InvalidOperationException("Pedido pendiente de confirmar.");
        var snapshot=order.IdCobro.HasValue?await client.ObtenerAsync(d.IdCobro,ct):await client.RecuperarAsync(order.Intento,ct);
        if(snapshot is null)throw new InvalidOperationException("La confirmación sigue pendiente.");
        ValidarSnapshot(order,snapshot,c);ValidarPago(d,snapshot);
        db.ChangeTracker.Clear();await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        var p=await BloquearAsync(order.Id,c,ct);ValidarSnapshot(p,snapshot,c);ValidarPago(d,snapshot);
        var bodyHash=QaDemoTiendaPolicy.Hash(raw);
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
    internal static void ValidarPago(QaDemoPaidData d,QaDemoSnapshot s)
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
            && db.Pedidos.Any(p=>p.Id==j.PedidoId && p.RunId==c.RunId && p.Integracion==c.Integracion && p.Comercio==c.Comercio))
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
                    {var s=await client.RecuperarAsync(p.Intento,ct);if(s is not null)await GuardarSnapshotAsync(p.Id,s,ct);}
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
