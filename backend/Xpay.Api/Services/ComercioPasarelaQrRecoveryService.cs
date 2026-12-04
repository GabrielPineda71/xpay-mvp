using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

// A lost Create response is recovered only with authenticated GETs. One page
// per leased attempt, a durable snapshot/cursor, and no replacement POST.
public sealed class ComercioPasarelaQrRecoveryService(XpayDbContext db,IPasarelaQrRecoveryClient bank,
    IPassportQrClient qr,IPassportHttpClient http,IPassportCustomerAccountClient accounts,
    ILogger<ComercioPasarelaQrRecoveryService> logger)
{
    public async Task RecuperarAsync(long? idCobro,long? idQrFijo,CancellationToken ct=default)
    {
        if(idCobro.HasValue==idQrFijo.HasValue)throw new ArgumentException("Recuperación inválida.");
        var fijo=idQrFijo.HasValue;var id=idCobro??idQrFijo!.Value;
        var c=fijo?null:await db.PasarelaCobros.AsNoTracking().SingleAsync(x=>x.IdCobro==id,ct);
        var f=!fijo?null:await db.PasarelaQrsFijos.AsNoTracking().SingleAsync(x=>x.IdQrFijo==id,ct);
        var state=c?.Estado??f!.Estado;var created=c?.CreadoUtc??f!.CreadoUtc;
        if(state!="GENERATION_UNCERTAIN"&&(state!="CREATING"||created>DateTime.UtcNow.AddSeconds(-90)))return;
        var key=c?.PassportKeyId??f!.PassportKeyId;var customer=c?.PassportCustomerId??f!.PassportCustomerId;
        var reference=c?.ReferenciaQr??f!.ReferenciaQr;
        PasarelaQrRecuperacion lease;
        db.ChangeTracker.Clear();
        await using(var tx=await db.Database.BeginTransactionAsync(ct))
        {
            await LockAsync(id,fijo,ct);
            var row=await db.PasarelaQrRecuperaciones.SingleOrDefaultAsync(x=>x.IdCobro==idCobro&&x.IdQrFijo==idQrFijo,ct);
            if(row is not null&&(row.Estado is "COMPLETE" or "REVIEW"||row.LeaseHastaUtc>DateTime.UtcNow||row.ProximaConsultaUtc>DateTime.UtcNow))
            {await tx.CommitAsync(ct);return;}
            row??=new PasarelaQrRecuperacion{IdCobro=idCobro,IdQrFijo=idQrFijo};
            if(row.IdRecuperacion==0)db.PasarelaQrRecuperaciones.Add(row);
            row.LeaseId=Guid.NewGuid();row.LeaseHastaUtc=DateTime.UtcNow.AddMinutes(2);row.ActualizadoUtc=DateTime.UtcNow;
            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);lease=row;
        }
        try
        {
            if(lease.Estado!="READY")
            {
                var page=await bank.ListarAsync(customer,key,fijo,lease.Pagina,lease.Snapshot,ct);
                var ids=page.QrCodes!.Where(x=>LibranzaRecaudoReferencia.ExtraerDePassport(x.QrCodeReference)==reference)
                    .Select(x=>CanonicalId(x.Id)).Distinct(StringComparer.Ordinal).ToList();
                db.ChangeTracker.Clear();
                await using var tx=await db.Database.BeginTransactionAsync(ct);await LockAsync(id,fijo,ct);
                var current=await db.PasarelaQrRecuperaciones.SingleAsync(x=>x.IdRecuperacion==lease.IdRecuperacion,ct);
                if(current.LeaseId!=lease.LeaseId){await tx.CommitAsync(ct);return;}
                var pages=page.PaginationInfo!.TotalPages!.Value;
                var elements=page.PaginationInfo.TotalElements!.Value;
                if(current.TotalPaginas is int expectedPages&&expectedPages!=pages
                    ||current.TotalElementos is int expectedElements&&expectedElements!=elements
                    ||current.Pagina>1&&(!current.TotalPaginas.HasValue||!current.TotalElementos.HasValue))
                {
                    // A frozen listing cannot shrink/grow underneath the scan.
                    // Never accept a sole candidate after an early final page.
                    current.Estado="REVIEW";current.LeaseId=null;current.LeaseHastaUtc=null;current.ActualizadoUtc=DateTime.UtcNow;
                    await MarcarRevisionAsync(id,fijo,"QR_RECUPERACION_PAGINACION_CAMBIO",ct);
                    await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);return;
                }
                current.TotalPaginas??=pages;current.TotalElementos??=elements;
                foreach(var candidate in ids)
                {
                    if(current.CandidatoId is null){current.CandidatoId=candidate;current.Coincidencias=1;}
                    else if(current.CandidatoId!=candidate)current.Coincidencias=2;
                }
                current.Snapshot??=page.PaginationInfo.FirstRequestTimestamp;
                if(current.Coincidencias>1||pages>50)current.Estado="REVIEW";
                else if(pages<=lease.Pagina)
                {
                    if(current.Coincidencias==1)current.Estado="READY";
                    else
                    {
                        // The provider's listing may lag a successful Create.
                        // Retry a NEW complete snapshot after durable backoff;
                        // never infer that zero results authorizes another POST.
                        current.RecorridosVacios++;
                        current.Estado=current.RecorridosVacios>=3||c?.VenceUtc<=DateTime.UtcNow?"REVIEW":"PENDING";
                        current.Pagina=1;current.Snapshot=null;current.TotalPaginas=null;current.TotalElementos=null;
                    }
                }
                else current.Pagina++;
                current.ActualizadoUtc=DateTime.UtcNow;
                if(current.Estado!="READY")
                {
                    current.LeaseId=null;current.LeaseHastaUtc=null;
                    current.ProximaConsultaUtc=DateTime.UtcNow.AddSeconds(current.RecorridosVacios>0&&current.Coincidencias==0?60:15);
                    if(current.Estado=="REVIEW")await MarcarRevisionAsync(id,fijo,
                        current.Coincidencias==0?"QR_RECUPERACION_SIN_COINCIDENCIA":"QR_RECUPERACION_NO_UNIVOCA",ct);
                    await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);return;
                }
                await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);lease=current;
            }
            var result=await bank.ObtenerAsync(lease.CandidatoId!,ct);
            ComercioPasarelaCobrosService.ValidarQr(result,reference,key,customer,c?.Monto,c?.IdIntegracion.HasValue==true);
            if(CanonicalId(result.Id)!=lease.CandidatoId)throw new PassportProtocolException("El QR recuperado no coincide.");
            var destination=await ComercioPasarelaCobrosService.VerificarDestinoAsync(http,accounts,key,c?.PassportAccountId??f!.PassportAccountId,customer,ct);
            await ComercioPasarelaCobrosService.ValidarContenidoQrAsync(qr,result,reference,customer,c?.Monto,destination,ct,c?.IdIntegracion.HasValue==true);
            db.ChangeTracker.Clear();
            await using(var tx=await db.Database.BeginTransactionAsync(ct))
            {
                await LockAsync(id,fijo,ct);
                var current=await db.PasarelaQrRecuperaciones.SingleAsync(x=>x.IdRecuperacion==lease.IdRecuperacion,ct);
                if(current.LeaseId!=lease.LeaseId){await tx.CommitAsync(ct);return;}
                if(fijo)
                {
                    var row=await db.PasarelaQrsFijos.FromSqlInterpolated($"SELECT * FROM comercio_pasarela_qrs_fijos WITH(UPDLOCK,ROWLOCK) WHERE id_qr_fijo={id}").SingleAsync(ct);
                    if(row.Estado is "CREATING" or "GENERATION_UNCERTAIN")
                    {row.QrData=result.QrCodeData;row.PassportQrId=result.Id;row.Estado="ACTIVE";row.Motivo=null;row.ActualizadoUtc=DateTime.UtcNow;}
                }
                else
                {
                    var row=await db.PasarelaCobros.FromSqlInterpolated($"SELECT * FROM comercio_pasarela_cobros WITH(UPDLOCK,ROWLOCK) WHERE id_cobro={id}").SingleAsync(ct);
                    if(row.Estado is "CREATING" or "GENERATION_UNCERTAIN")
                    {row.QrData=result.QrCodeData;row.PassportQrId=result.Id;row.Estado="PENDING";row.Motivo=null;row.ActualizadoUtc=DateTime.UtcNow;}
                }
                current.Estado="COMPLETE";current.LeaseId=null;current.LeaseHastaUtc=null;current.ActualizadoUtc=DateTime.UtcNow;
                await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
            }
        }
        catch(Exception ex)when(ex is not OutOfMemoryException)
        {
            logger.LogWarning("PASARELA_QR_RECUPERACION_PENDIENTE tipo={Tipo}",ex.GetType().Name);
            using var cleanup=new CancellationTokenSource(TimeSpan.FromSeconds(10));db.ChangeTracker.Clear();
            await using var tx=await db.Database.BeginTransactionAsync(cleanup.Token);await LockAsync(id,fijo,cleanup.Token);
            var row=await db.PasarelaQrRecuperaciones.SingleAsync(x=>x.IdRecuperacion==lease.IdRecuperacion,cleanup.Token);
            if(row.LeaseId==lease.LeaseId)
            {row.LeaseId=null;row.LeaseHastaUtc=null;row.ProximaConsultaUtc=DateTime.UtcNow.AddMinutes(1);row.ActualizadoUtc=DateTime.UtcNow;await db.SaveChangesAsync(cleanup.Token);}
            await tx.CommitAsync(cleanup.Token);
            if(ct.IsCancellationRequested)throw;
        }
    }
    private async Task MarcarRevisionAsync(long id,bool fijo,string reason,CancellationToken ct)
    {
        if(fijo)
        {
            var row=await db.PasarelaQrsFijos.FromSqlInterpolated($"SELECT * FROM comercio_pasarela_qrs_fijos WITH(UPDLOCK,ROWLOCK) WHERE id_qr_fijo={id}").SingleAsync(ct);
            if(row.Estado is "CREATING" or "GENERATION_UNCERTAIN"){row.Estado="REVIEW";row.Motivo=reason;}
        }
        else
        {
            var row=await db.PasarelaCobros.FromSqlInterpolated($"SELECT * FROM comercio_pasarela_cobros WITH(UPDLOCK,ROWLOCK) WHERE id_cobro={id}").SingleAsync(ct);
            if(row.Estado is "CREATING" or "GENERATION_UNCERTAIN"){row.Estado="REVIEW";row.Motivo=reason;}
        }
    }
    private async Task LockAsync(long id,bool fijo,CancellationToken ct)
    {
        if(await AppLockHelper.AdquirirAsync(db,$"XPAY:PASARELA:RECUPERAR:{fijo}:{id}",ct)<0)
            throw new InvalidOperationException("La recuperación del cobro está en curso.");
    }
    private static string CanonicalId(string? value)=>Guid.TryParse(value,out var id)&&id!=Guid.Empty?id.ToString("D")
        :throw new PassportProtocolException("Identificador QR no verificable.");
}
