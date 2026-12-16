using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Exceptions;

namespace Xpay.Api.Services;

// Continues an already reserved QR even after the customer closes the browser.
// Reuses the same durable GET-only recovery, cursor and distributed lease.
public sealed class ComercioPasarelaQrRecoveryWorker(XpayDbContext db,IConfiguration config,
    ComercioPasarelaCobrosService core,ComercioPasarelaQrRecoveryService recovery,
    ControlOperacionesFinancieras control,ILogger<ComercioPasarelaQrRecoveryWorker> logger)
{
    public const int MaximoPorCiclo=10;
    public async Task<int> EjecutarAsync(CancellationToken ct=default)
    {
        if(!bool.TryParse(config[ComercioPasarelaCobrosService.FeatureFlag],out var enabled)||!enabled||!control.EstaHabilitado())return 0;
        long[] merchants;
        try{merchants=ComercioPasarelaCobrosService.ComerciosHabilitados(config);}
        catch(PasarelaNoDisponibleException){return 0;}
        var approvedAdmins=ComercioPasarelaCobrosService.AdministradoresAprobadosHabilitados(config);
        var now=DateTime.UtcNow;var abandoned=now.AddSeconds(-90);
        var cobros=await db.PasarelaCobros.AsNoTracking()
            // Historical membership bounds the new policy to the stored actor,
            // merchant and ally. A revoked/changed membership is still selected
            // for review, then revalidated below before any provider request.
            .Where(c=>(merchants.Contains(c.IdComercio)||approvedAdmins&&db.ComercioUsuarios.Any(m=>
                    m.IdUsuario==c.IdUsuarioCreador&&m.IdComercioExistente==c.IdComercio&&m.IdComercioAliado==c.IdComercioAliado))
                &&(c.Estado=="GENERATION_UNCERTAIN"||c.Estado=="CREATING"&&c.CreadoUtc<=abandoned)
                &&!db.PasarelaQrRecuperaciones.Any(r=>r.IdCobro==c.IdCobro
                    &&(r.Estado=="COMPLETE"||r.Estado=="REVIEW"||r.LeaseHastaUtc>now||r.ProximaConsultaUtc>now)))
            .OrderBy(c=>c.CreadoUtc).ThenBy(c=>c.IdCobro).Take(MaximoPorCiclo)
            .Select(c=>new Candidate(c.IdCobro,false,c.IdUsuarioCreador,c.IdComercio,c.IdComercioAliado,c.IdEstablecimiento,c.CreadoUtc)).ToListAsync(ct);
        var fijos=await db.PasarelaQrsFijos.AsNoTracking()
            .Where(f=>(merchants.Contains(f.IdComercio)||approvedAdmins&&db.ComercioUsuarios.Any(m=>
                    m.IdUsuario==f.IdUsuarioCreador&&m.IdComercioExistente==f.IdComercio&&m.IdComercioAliado==f.IdComercioAliado))
                &&(f.Estado=="GENERATION_UNCERTAIN"||f.Estado=="CREATING"&&f.CreadoUtc<=abandoned)
                &&!db.PasarelaQrRecuperaciones.Any(r=>r.IdQrFijo==f.IdQrFijo
                    &&(r.Estado=="COMPLETE"||r.Estado=="REVIEW"||r.LeaseHastaUtc>now||r.ProximaConsultaUtc>now)))
            .OrderBy(f=>f.CreadoUtc).ThenBy(f=>f.IdQrFijo).Take(MaximoPorCiclo)
            .Select(f=>new Candidate(f.IdQrFijo,true,f.IdUsuarioCreador,f.IdComercio,f.IdComercioAliado,f.IdEstablecimiento,f.CreadoUtc)).ToListAsync(ct);
        var attempts=0;
        foreach(var candidate in cobros.Concat(fijos).OrderBy(x=>x.Created).ThenBy(x=>x.Id).Take(MaximoPorCiclo))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Never fabricate an actor/scope, and recheck current gates per
                // attempt. A revoked/restricted creator cannot drive provider calls.
                var scope=await core.ResolverScopeAsync(candidate.User,ct);
                if(scope.IdComercioExistente!=candidate.Merchant||scope.IdComercioAliado!=candidate.Ally
                    ||scope.RolComercio!="ADMIN_COMERCIO"&&scope.IdEstablecimiento!=candidate.Location)
                {await MarcarScopeReviewAsync(candidate,ct);continue;}
                // The new policy does not authorize a cashier/site admin. Mark
                // a changed creator for review instead of starving later rows.
                if(!merchants.Contains(candidate.Merchant)&&approvedAdmins&&scope.RolComercio!="ADMIN_COMERCIO")
                {await MarcarScopeReviewAsync(candidate,ct);continue;}
                core.ExigirPuedeCrearCobros(scope);
                if(!control.EstaHabilitado())break;
                attempts++;
                await recovery.RecuperarAsync(candidate.Fixed?null:candidate.Id,candidate.Fixed?candidate.Id:null,ct);
            }
            catch(OperationCanceledException)when(ct.IsCancellationRequested){throw;}
            catch(UnauthorizedAccessException){await MarcarScopeReviewAsync(candidate,ct);}
            catch(ScopeComercioAmbiguoException){await MarcarScopeReviewAsync(candidate,ct);}
            catch(Exception ex)
            {
                // No body, key, QR data, checkout token or buyer data in logs.
                logger.LogWarning("PASARELA_QR_RECUPERACION_AUTOMATICA_PENDIENTE tipo={Tipo}",ex.GetType().Name);
                db.ChangeTracker.Clear();
            }
        }
        return attempts;
    }

    private async Task MarcarScopeReviewAsync(Candidate candidate,CancellationToken ct)
    {
        db.ChangeTracker.Clear();await using var tx=await db.Database.BeginTransactionAsync(ct);
        if(candidate.Fixed)
        {
            var row=await db.PasarelaQrsFijos.FromSqlInterpolated($"SELECT * FROM comercio_pasarela_qrs_fijos WITH(UPDLOCK,ROWLOCK) WHERE id_qr_fijo={candidate.Id}").SingleAsync(ct);
            if(row.Estado is "CREATING" or "GENERATION_UNCERTAIN")
            {row.Estado="REVIEW";row.Motivo="CREATOR_SCOPE_REQUIRES_REVIEW";row.ActualizadoUtc=DateTime.UtcNow;}
        }
        else
        {
            var row=await db.PasarelaCobros.FromSqlInterpolated($"SELECT * FROM comercio_pasarela_cobros WITH(UPDLOCK,ROWLOCK) WHERE id_cobro={candidate.Id}").SingleAsync(ct);
            if(row.Estado is "CREATING" or "GENERATION_UNCERTAIN")
            {row.Estado="REVIEW";row.Motivo="CREATOR_SCOPE_REQUIRES_REVIEW";row.ActualizadoUtc=DateTime.UtcNow;}
        }
        await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
    }
    private sealed record Candidate(long Id,bool Fixed,long User,long Merchant,long Ally,long Location,DateTime Created);
}

public sealed class ComercioPasarelaQrRecoveryScheduler(IServiceScopeFactory scopes,
    ILogger<ComercioPasarelaQrRecoveryScheduler> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while(!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope=scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<ComercioPasarelaQrRecoveryWorker>().EjecutarAsync(stoppingToken);
            }
            catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){break;}
            catch(Exception ex){logger.LogWarning("PASARELA_QR_RECUPERACION_CICLO_PENDIENTE tipo={Tipo}",ex.GetType().Name);}
            try{await Task.Delay(TimeSpan.FromSeconds(30),stoppingToken);}
            catch(OperationCanceledException)when(stoppingToken.IsCancellationRequested){break;}
        }
    }
}
