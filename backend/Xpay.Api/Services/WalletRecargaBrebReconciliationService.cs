using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

public sealed record WalletRecargaBrebReconciliationOptions(string AccountId,DateTime StartUtc,int IntervalSeconds,int PageSize,int MaxPayments,int RequestDelayMs)
{
    public const string Enabled="WALLET_RECARGA_RECONCILIATION_ENABLED",Start="WALLET_RECARGA_RECONCILIATION_START_UTC";
    public static WalletRecargaBrebReconciliationOptions? FromConfiguration(IConfiguration c)
    {
        if(!string.Equals(c[Enabled],"true",StringComparison.OrdinalIgnoreCase))return null;
        var startRaw=c[Start];
        if(startRaw is null||!(startRaw.EndsWith("Z",StringComparison.OrdinalIgnoreCase)||startRaw.EndsWith("+00:00",StringComparison.Ordinal))
           ||!Uri.TryCreate(c[PassportOptions.EnvBaseUrl],UriKind.Absolute,out var endpoint)||endpoint.Scheme!="https"||endpoint.UserInfo.Length!=0||endpoint.AbsolutePath!="/"||endpoint.Query.Length!=0||endpoint.Fragment.Length!=0)return null;
        if(!Guid.TryParse(c[PassportOptions.EnvOperationalAccountId],out var a)||a==Guid.Empty
           ||!DateTimeOffset.TryParse(c[Start],CultureInfo.InvariantCulture,DateTimeStyles.None,out var start)||start.Offset!=TimeSpan.Zero
           ||start>=DateTimeOffset.UtcNow||string.IsNullOrWhiteSpace(c[PassportOptions.EnvBaseUrl])||string.IsNullOrWhiteSpace(c[PassportOptions.EnvClientId])||string.IsNullOrWhiteSpace(c[PassportOptions.EnvClientSecret]))return null;
        int Read(string key,int value,int min,int max)=>c[key] is null?value:int.TryParse(c[key],out var n)&&n>=min&&n<=max?n:0;
        var interval=Read("WALLET_RECARGA_RECONCILIATION_INTERVAL_SECONDS",60,30,3600);var size=Read("WALLET_RECARGA_RECONCILIATION_PAGE_SIZE",10,1,25);var max=Read("WALLET_RECARGA_RECONCILIATION_MAX_PAYMENTS",5,1,10);var delay=Read("WALLET_RECARGA_RECONCILIATION_REQUEST_DELAY_MS",1000,1000,10000);
        return interval==0||size==0||max==0||delay==0?null:new(a.ToString("D"),start.UtcDateTime,interval,size,max,delay);
    }
}

public sealed class WalletRecargaBrebReconciliationRunner(XpayDbContext db,IConfiguration config,
    IPassportPaymentSearchClient search,WalletRecargaBrebInboxService inbox,ILogger<WalletRecargaBrebReconciliationRunner> logger)
{
    private static readonly TimeSpan Overlap=TimeSpan.FromMinutes(10);
    public async Task EjecutarUnaPaginaAsync(CancellationToken ct=default)
    {
        var options=WalletRecargaBrebReconciliationOptions.FromConfiguration(config);if(options is null)return;
        var lease=await AdquirirAsync(options,ct);if(lease is null)return;
        try
        {
            var lower=lease.DesdeUtc-Overlap;if(lower<options.StartUtc)lower=options.StartUtc;
            var page=await search.ListInboundSettledAsync(options.AccountId,DateTime.SpecifyKind(lower,DateTimeKind.Utc),DateTime.SpecifyKind(lease.VentanaHastaUtc!.Value,DateTimeKind.Utc),lease.Pagina,options.PageSize,lease.PrimerTimestamp,ct);
            var ids=new HashSet<string>(StringComparer.Ordinal);
            foreach(var payment in page.Payments!)
            {
                if(!Guid.TryParse(payment.Id,out var id)||id==Guid.Empty||!Guid.TryParse(payment.AccountId,out var a)||a.ToString("D")!=options.AccountId||payment.Direction!="INBOUND"||payment.Status!="SETTLED"||!ids.Add(id.ToString("D")))
                    throw new PassportProtocolException("Listado fuera del ámbito de conciliación.");
            }
            // Persist every discovered ID BEFORE moving the page, even when the per-cycle GET budget is smaller.
            foreach(var id in ids)await inbox.RegistrarDescubiertoAsync(id,ct);
            await CompletarPaginaAsync(options,lease,page,ct);
            await ReintentarPendientesAsync(options,ct);
            await LiberarExitosaAsync(options,lease.LeaseId!.Value,ct);
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested)
        {
            await LiberarParadaAsync(options,lease.LeaseId!.Value);
            throw;
        }
        catch(Exception ex)
        {
            logger.LogWarning("RECARGA_BREB_CONCILIACION_PAGINA_PENDIENTE tipo={Tipo}",ex.GetType().Name);
            var limitado=ex is PassportTransportException p&&p.StatusCode==429;
            if(!limitado)
            {
                try{await ReintentarPendientesAsync(options,ct);}
                catch(OperationCanceledException) when(ct.IsCancellationRequested){await LiberarParadaAsync(options,lease.LeaseId!.Value);throw;}
            }
            await LiberarErrorAsync(options,lease.LeaseId!.Value,limitado?"LIMITE_PROVEEDOR":"CONSULTA_NO_DISPONIBLE",ct);
        }
    }
    private async Task LiberarParadaAsync(WalletRecargaBrebReconciliationOptions options,Guid lease)
    {
        using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try{await LiberarErrorAsync(options,lease,"PARADA",cleanup.Token);}catch(Exception ex){logger.LogWarning("RECARGA_BREB_LEASE_LIBERACION_PENDIENTE tipo={Tipo}",ex.GetType().Name);}
    }
    private async Task ReintentarPendientesAsync(WalletRecargaBrebReconciliationOptions options,CancellationToken ct)
    {
        var pending=await db.WalletRecargasBrebInbox.AsNoTracking().Where(x=>x.Estado!="APLICADA"&&!x.Conflicto
            &&(x.Motivo!="OTRO_PRODUCTO"||!db.PasarelaPagos.Any(p=>p.PassportPaymentId==x.PassportPaymentId)
                &&(db.PasarelaCobros.Any(c=>c.ReferenciaQr==x.ReferenciaQr)||db.PasarelaQrsFijos.Any(f=>f.ReferenciaQr==x.ReferenciaQr))))
            .OrderBy(x=>x.FechaUltimoIntento).ThenBy(x=>x.IdInbox).Select(x=>x.PassportPaymentId).Take(options.MaxPayments).ToListAsync(ct);
        foreach(var id in pending)
        {
            await Task.Delay(options.RequestDelayMs,ct);
            try{await inbox.ConciliarPagoAutenticadoAsync(id,ct);}
            catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
            catch(PassportTransportException ex) when(ex.StatusCode==429){await EnfriarAsync(options.AccountId,"LIMITE_PROVEEDOR",ct);break;}
            catch(Exception ex){logger.LogWarning("RECARGA_BREB_CONCILIACION_PAGO_PENDIENTE tipo={Tipo}",ex.GetType().Name);}
        }
    }
    private async Task LiberarExitosaAsync(WalletRecargaBrebReconciliationOptions o,Guid lease,CancellationToken ct)
    {
        db.ChangeTracker.Clear();await using var tx=await db.Database.BeginTransactionAsync(ct);if(await AppLockHelper.AdquirirAsync(db,"XPAY:RECARGA_CURSOR:"+o.AccountId,ct)<0)return;
        var r=await db.WalletRecargasBrebCursors.SingleAsync(x=>x.PassportAccountId==o.AccountId,ct);
        if(r.LeaseId==lease){r.LeaseId=null;r.LeaseHastaUtc=null;var next=DateTime.UtcNow.AddSeconds(o.IntervalSeconds);if(r.ProximaConsultaUtc is null||r.ProximaConsultaUtc<next)r.ProximaConsultaUtc=next;await db.SaveChangesAsync(ct);}
        await tx.CommitAsync(ct);
    }
    private async Task<WalletRecargaBrebCursor?> AdquirirAsync(WalletRecargaBrebReconciliationOptions o,CancellationToken ct)
    {
        db.ChangeTracker.Clear();await using var tx=await db.Database.BeginTransactionAsync(ct);
        if(await AppLockHelper.AdquirirAsync(db,"XPAY:RECARGA_CURSOR:"+o.AccountId,ct)<0)return null;
        var now=DateTime.UtcNow;var row=await db.WalletRecargasBrebCursors.SingleOrDefaultAsync(x=>x.PassportAccountId==o.AccountId,ct);
        if(row is null){row=new(){PassportAccountId=o.AccountId,DesdeUtc=o.StartUtc,FechaActualizacion=now};db.WalletRecargasBrebCursors.Add(row);}
        if(row.LeaseHastaUtc>now||row.ProximaConsultaUtc>now)return null;
        if(row.VentanaHastaUtc is null)
        {
            var upper=now.AddSeconds(-5);var max=row.DesdeUtc.AddDays(1);if(upper>max)upper=max;
            if(upper<=row.DesdeUtc)return null;row.VentanaHastaUtc=upper;row.Pagina=1;row.PrimerTimestamp=null;
        }
        row.LeaseId=Guid.NewGuid();row.LeaseHastaUtc=now.AddMinutes(10);row.ProximaConsultaUtc=now.AddSeconds(o.IntervalSeconds);row.FechaActualizacion=now;
        await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);return row;
    }
    private async Task CompletarPaginaAsync(WalletRecargaBrebReconciliationOptions o,WalletRecargaBrebCursor lease,PassportListPaymentsResponse page,CancellationToken ct)
    {
        db.ChangeTracker.Clear();await using var tx=await db.Database.BeginTransactionAsync(ct);if(await AppLockHelper.AdquirirAsync(db,"XPAY:RECARGA_CURSOR:"+o.AccountId,ct)<0)throw new InvalidOperationException();
        var row=await db.WalletRecargasBrebCursors.SingleAsync(x=>x.PassportAccountId==o.AccountId,ct);
        if(row.LeaseId!=lease.LeaseId)throw new InvalidOperationException("La conciliación continuará con su revisión vigente.");
        if(page.PaginationInfo!.TotalPages<=lease.Pagina)
        {row.DesdeUtc=row.VentanaHastaUtc!.Value;row.VentanaHastaUtc=null;row.Pagina=1;row.PrimerTimestamp=null;}
        else{row.Pagina++;row.PrimerTimestamp??=page.PaginationInfo.FirstRequestTimestamp;}
        row.UltimoError=null;row.FechaActualizacion=DateTime.UtcNow;await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
    }
    private async Task LiberarErrorAsync(WalletRecargaBrebReconciliationOptions o,Guid lease,string error,CancellationToken ct)
    {
        db.ChangeTracker.Clear();await using var tx=await db.Database.BeginTransactionAsync(ct);if(await AppLockHelper.AdquirirAsync(db,"XPAY:RECARGA_CURSOR:"+o.AccountId,ct)<0)return;
        var r=await db.WalletRecargasBrebCursors.SingleAsync(x=>x.PassportAccountId==o.AccountId,ct);
        if(r.LeaseId==lease){r.LeaseId=null;r.LeaseHastaUtc=null;var next=DateTime.UtcNow.AddSeconds(error=="LIMITE_PROVEEDOR"?300:o.IntervalSeconds);if(r.ProximaConsultaUtc is null||r.ProximaConsultaUtc<next)r.ProximaConsultaUtc=next;r.UltimoError=error;r.FechaActualizacion=DateTime.UtcNow;await db.SaveChangesAsync(ct);}
        await tx.CommitAsync(ct);
    }
    private async Task EnfriarAsync(string account,string error,CancellationToken ct)
    {await db.WalletRecargasBrebCursors.Where(x=>x.PassportAccountId==account).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.ProximaConsultaUtc,DateTime.UtcNow.AddMinutes(5)).SetProperty(x=>x.UltimoError,error),ct);}
}

public sealed class WalletRecargaBrebReconciliationService(IServiceScopeFactory scopes,IConfiguration config,ILogger<WalletRecargaBrebReconciliationService> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try
            {
                if(WalletRecargaBrebReconciliationOptions.FromConfiguration(config) is not null)
                {using var scope=scopes.CreateScope();await scope.ServiceProvider.GetRequiredService<WalletRecargaBrebReconciliationRunner>().EjecutarUnaPaginaAsync(stoppingToken);}
            }
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){return;}
            catch(Exception ex){logger.LogWarning("RECARGA_BREB_WORKER_PENDIENTE tipo={Tipo}",ex.GetType().Name);}
        }while(await timer.WaitForNextTickAsync(stoppingToken));
    }
}
