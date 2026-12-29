using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

public sealed record ResultadoRecargaBrebInbox(long IdCaso,string Estado,long? IdRecarga,long? IdWallet);

public sealed class WalletRecargaBrebInboxService(XpayDbContext db,IConfiguration config,
    ControlOperacionesFinancieras control,IPassportPaymentClient passport,ILogger<WalletRecargaBrebInboxService> logger,
    ComercioPasarelaAplicacionService? pasarela=null)
{
    private readonly PassportInboundOwnershipService ownership=new(db);
    public const string Consulta="CONSULTA_PASSPORT",Webhook="WEBHOOK_FIRMADO";
    private const decimal Maximo=9999999999999999.99m;
    public Task<WalletRecargaBrebInbox?> ObtenerCasoAsync(long id,CancellationToken ct=default)=>db.WalletRecargasBrebInbox.AsNoTracking().SingleOrDefaultAsync(x=>x.IdInbox==id,ct);
    public Task<int> ContarPendientesAsync(CancellationToken ct=default)=>Pendientes().CountAsync(ct);
    public Task<List<WalletRecargaBrebInbox>> ListarPendientesAsync(int pagina,int tamano,CancellationToken ct=default)=>Pendientes().OrderBy(x=>x.FechaCreacion).ThenBy(x=>x.IdInbox).Skip((Math.Max(1,pagina)-1)*Math.Clamp(tamano,1,100)).Take(Math.Clamp(tamano,1,100)).ToListAsync(ct);
    private IQueryable<WalletRecargaBrebInbox> Pendientes()=>db.WalletRecargasBrebInbox.AsNoTracking().Where(x=>(x.Estado!="APLICADA"||x.Conflicto)&&x.Motivo!="OTRO_PRODUCTO");
    public static string CalcularHuellaRevision(WalletRecargaBrebInbox x)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new{x.PassportPaymentId,x.PassportAccountId,x.ReferenciaQr,x.Valor,x.Moneda,x.Direccion,x.EstadoPassport,x.Estado,x.Motivo,x.Conflicto,x.IdWallet,x.IdRecarga})))).ToLowerInvariant();
    public static bool PuedeAsignarManualmente(WalletRecargaBrebInbox x)=>x.Estado!="APLICADA"&&!x.Conflicto&&TryCanonical(x.PassportAccountId) is not null&&x.Direccion=="INBOUND"&&x.EstadoPassport=="SETTLED"&&x.Moneda=="COP"&&x.Valor is >0 and <=Maximo&&decimal.Round(x.Valor.Value,2)==x.Valor&&x.Motivo is not ("OTRO_PRODUCTO" or "DATOS_INCOMPLETOS" or "PAGO_NO_LIQUIDADO");

    public async Task<ResultadoRecargaBrebInbox> RegistrarDescubiertoAsync(string paymentId,CancellationToken ct=default)
    {
        paymentId=Canonical(paymentId);db.ChangeTracker.Clear();await using var tx=await db.Database.BeginTransactionAsync(ct);await Lock(paymentId,ct);
        var row=await db.WalletRecargasBrebInbox.SingleOrDefaultAsync(x=>x.PassportPaymentId==paymentId,ct);
        if(row is null){row=new(){PassportPaymentId=paymentId,FechaCreacion=DateTime.UtcNow,FechaActualizacion=DateTime.UtcNow,Motivo="CONSULTA_PENDIENTE"};db.WalletRecargasBrebInbox.Add(row);await db.SaveChangesAsync(ct);}
        await tx.CommitAsync(ct);return Resultado(row);
    }

    // Only this method obtains CONSULTA_PASSPORT provenance. Controllers never submit payment DTOs as proof.
    public async Task<ResultadoRecargaBrebInbox> ConciliarPagoAutenticadoAsync(string paymentId,CancellationToken ct=default)
    {
        paymentId=Canonical(paymentId);await RegistrarDescubiertoAsync(paymentId,ct);
        await RegistrarIntentoAsync(paymentId,ct);
        var response=await passport.RetrievePaymentAsync(paymentId,ct);
        var row=await GuardarEvidenciaAsync(paymentId,response,Consulta,null,false,ct);
        return await AplicarAutomaticamenteAsync(row.IdInbox,ct);
    }

    public async Task<ResultadoRecargaBrebInbox> RegistrarWebhookAsync(string paymentId,PassportPaymentResponse response,long idEventoFirmado,bool conflicto,CancellationToken ct=default)
    {
        paymentId=Canonical(paymentId);
        if(!await db.PassportWebhookEvents.AsNoTracking().AnyAsync(x=>x.IdEvent==idEventoFirmado&&x.PassportPaymentId==paymentId&&x.SignatureValid&&x.EventType==PassportInboundEventClassifier.EventInboundSettled,ct))
            throw new InvalidOperationException("La liquidación requiere una notificación firmada verificable.");
        var row=await GuardarEvidenciaAsync(paymentId,response,Webhook,idEventoFirmado,conflicto,ct);
        return await AplicarAutomaticamenteAsync(row.IdInbox,ct);
    }

    private async Task<WalletRecargaBrebInbox> GuardarEvidenciaAsync(string expected,PassportPaymentResponse p,string fuente,long? evento,bool conflicto,CancellationToken ct)
    {
        var account=CuentaConfigurada();db.ChangeTracker.Clear();await using var tx=await db.Database.BeginTransactionAsync(ct);await Lock(expected,ct);
        var row=await db.WalletRecargasBrebInbox.SingleOrDefaultAsync(x=>x.PassportPaymentId==expected,ct);
        if(row is null){row=new(){PassportPaymentId=expected,FechaCreacion=DateTime.UtcNow};db.WalletRecargasBrebInbox.Add(row);}
        var refNueva=Referencia(p.QrCodeReference);var cuentaNueva=TryCanonical(p.AccountId);var moneda=Safe(p.Amount?.Currency,3);var direccion=Safe(p.Direction,16);var status=Safe(p.Status,24);
        var monto=p.Amount?.Value is decimal amount&&amount>=-Maximo&&amount<=Maximo&&decimal.Round(amount,2)==amount?(decimal?)amount:null;
        var contradiccion=conflicto||Distinto(row.PassportAccountId,cuentaNueva)||Distinto(row.ReferenciaQr,refNueva)||Distinto(row.Moneda,moneda)||Distinto(row.Direccion,direccion)
            ||row.Valor.HasValue&&monto.HasValue&&row.Valor!=monto||row.EstadoPassport=="SETTLED"&&status is "REJECTED";
        row.Conflicto|=contradiccion;
        row.PassportAccountId??=cuentaNueva;row.ReferenciaQr??=refNueva;row.Valor??=monto;row.Moneda??=moneda;row.Direccion??=direccion;
        if(row.EstadoPassport!="SETTLED")row.EstadoPassport=status;
        if(fuente==Consulta){row.Fuente=Consulta;row.FechaUltimaConsulta=DateTime.UtcNow;}else if(row.Fuente!=Consulta||row.FechaUltimaConsulta is null)row.Fuente=Webhook;
        row.IdEventoFirmado??=evento;row.FechaActualizacion=DateTime.UtcNow;
        if(PassportSettlementTimestamp.TryParse(p.SettledAt,out var settled))
            row.FechaLiquidacionPassport??=settled;
        var error=Validar(p,expected,account);
        if(error is not null&&error!="DATOS_INCOMPLETOS"&&error!="PAGO_NO_LIQUIDADO")row.Conflicto=true;
        row.Motivo=row.Conflicto?"DATOS_CONTRADICTORIOS":error??(row.ReferenciaQr is null?"SIN_REFERENCIA":"APLICACION_PENDIENTE");
        if(row.Estado!="APLICADA")row.Estado=row.Conflicto||error is not null&&error!="DATOS_INCOMPLETOS"&&error!="PAGO_NO_LIQUIDADO"||row.ReferenciaQr is null?"REQUIERE_REVISION":"PENDIENTE";
        // A confirming GET must not reset the classification and invalidate the operator's unchanged proof.
        if(row.Estado!="APLICADA"&&!row.Conflicto&&error is null&&row.ReferenciaQr is not null)
        {
            if(await EsOtroProducto(row,ct)){row.Estado="REQUIERE_REVISION";row.Motivo="OTRO_PRODUCTO";}
            else if(!await db.WalletRecargaBrebQrs.AsNoTracking().AnyAsync(x=>x.Referencia==row.ReferenciaQr,ct))
            {row.Estado="REQUIERE_REVISION";row.Motivo="REFERENCIA_NO_IDENTIFICADA";}
        }
        await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);return row;
    }

    private async Task<ResultadoRecargaBrebInbox> AplicarAutomaticamenteAsync(long id,CancellationToken ct)
    {
        // Reuse the SAME authenticated evidence and bank scanner. A merchant
        // payment cannot fall through to personal-wallet manual assignment.
        if(pasarela is not null&&await pasarela.ProcesarInboxAsync(id,ct))
            return Resultado(await ObtenerCasoAsync(id,ct)??throw new KeyNotFoundException());
        var before=await ObtenerCasoAsync(id,ct)??throw new KeyNotFoundException();
        db.ChangeTracker.Clear();await using var tx=await db.Database.BeginTransactionAsync(ct);await Lock(before.PassportPaymentId,ct);
        var row=await db.WalletRecargasBrebInbox.SingleAsync(x=>x.IdInbox==id,ct);
        if(await ReconocerAplicadaAsync(row,null,ct)){await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);return Resultado(row);}
        var otro=await EsOtroProducto(row,ct);
        if(otro){row.Estado="REQUIERE_REVISION";row.Motivo="OTRO_PRODUCTO";await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);return Resultado(row);}
        if(!PruebaCompleta(row)||row.Conflicto){await tx.CommitAsync(ct);return Resultado(row);}
        var qr=row.ReferenciaQr is null?null:await db.WalletRecargaBrebQrs.AsNoTracking().SingleOrDefaultAsync(x=>x.Referencia==row.ReferenciaQr,ct);
        if(qr is null){row.Estado="REQUIERE_REVISION";row.Motivo=row.ReferenciaQr is null?"SIN_REFERENCIA":"REFERENCIA_NO_IDENTIFICADA";await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);return Resultado(row);}
        if(qr.PassportAccountId!=CuentaConfigurada()){row.Estado="REQUIERE_REVISION";row.Conflicto=true;row.Motivo="DESTINO_QR_NO_COINCIDE";await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);return Resultado(row);}
        await AbonarAsync(row,qr.IdWallet,qr.IdRecargaQr,null,null,null,ct);await tx.CommitAsync(ct);return Resultado(row);
    }

    public async Task<ResultadoRecargaBrebInbox> AsignarManualmenteAsync(long idCaso,long idUsuarioDestino,string referenciaSoporte,string huellaEsperada,long actorId,CancellationToken ct=default)
    {
        if(idCaso<=0||idUsuarioDestino<=0||string.IsNullOrWhiteSpace(referenciaSoporte)||referenciaSoporte.Trim().Length is <10 or >200||referenciaSoporte.Any(char.IsControl)||string.IsNullOrWhiteSpace(huellaEsperada))throw new InvalidOperationException("Revisa el usuario, el soporte y la revisión del pago.");
        await ExigirAdmin(actorId,ct);
        var original=await ObtenerCasoAsync(idCaso,ct)??throw new KeyNotFoundException("No se encontró el pago.");
        // An applied receipt is replayed under the same lock and owner checks below; no new bank query is necessary.
        if(original.IdRecarga is null)
        {
            if(CalcularHuellaRevision(original)!=huellaEsperada)throw new InvalidOperationException("El pago cambió. Actualiza y vuelve a revisarlo.");
            await RegistrarIntentoAsync(original.PassportPaymentId,ct);
            var fresh=await passport.RetrievePaymentAsync(original.PassportPaymentId,ct);
            await GuardarEvidenciaAsync(original.PassportPaymentId,fresh,Consulta,null,false,ct);
        }
        db.ChangeTracker.Clear();await using var tx=await db.Database.BeginTransactionAsync(ct);await Lock(original.PassportPaymentId,ct);await ExigirAdmin(actorId,ct);
        var row=await db.WalletRecargasBrebInbox.SingleAsync(x=>x.IdInbox==idCaso,ct);
        var user=await db.Usuarios.FromSqlInterpolated($"SELECT * FROM usuarios WITH (UPDLOCK,HOLDLOCK) WHERE id_usuario = {idUsuarioDestino}").SingleOrDefaultAsync(ct);
        if(user is null||user.Estado!="ACTIVO")throw new InvalidOperationException("El usuario de destino no está activo.");
        var wallet=await db.Wallets.FromSqlInterpolated($"SELECT * FROM wallets WITH (UPDLOCK,ROWLOCK) WHERE id_persona = {user.IdPersona} AND tipo_wallet = 'PERSONA' AND estado = 'ACTIVA'").SingleOrDefaultAsync(ct)
            ??throw new InvalidOperationException("El usuario no tiene una Wallet personal activa.");
        if(await ReconocerAplicadaAsync(row,wallet.IdWallet,ct)){await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);return Resultado(row);}
        if(CalcularHuellaRevision(row)!=huellaEsperada)throw new InvalidOperationException("El pago cambió. Actualiza y vuelve a revisarlo.");
        if(row.Fuente!=Consulta||row.FechaUltimaConsulta is null||row.FechaUltimaConsulta<DateTime.UtcNow.AddMinutes(-2)||!PruebaCompleta(row)||row.Conflicto||await EsOtroProducto(row,ct))
            throw new InvalidOperationException("El pago requiere una prueba bancaria coherente y liquidada antes de asignarlo.");
        var qr=row.ReferenciaQr is null?null:await db.WalletRecargaBrebQrs.AsNoTracking().SingleOrDefaultAsync(x=>x.Referencia==row.ReferenciaQr,ct);
        if(qr is not null&&(qr.IdWallet!=wallet.IdWallet||qr.PassportAccountId!=CuentaConfigurada()))throw new InvalidOperationException("La referencia ya pertenece a otra Wallet o cuenta de recaudo.");
        await AbonarAsync(row,wallet.IdWallet,qr?.IdRecargaQr,idUsuarioDestino,actorId,referenciaSoporte.Trim(),ct);await tx.CommitAsync(ct);return Resultado(row);
    }

    private async Task<bool> ReconocerAplicadaAsync(WalletRecargaBrebInbox row,long? expectedWallet,CancellationToken ct)
    {
        var aplicada=await db.WalletRecargasBreb.AsNoTracking().SingleOrDefaultAsync(x=>x.PassportPaymentId==row.PassportPaymentId,ct);
        if(aplicada is null)return false;
        if(expectedWallet is long w&&w!=aplicada.IdWallet)throw new InvalidOperationException("El pago ya se abonó a otra Wallet y no se puede reasignar.");
        row.IdRecarga=aplicada.IdRecarga;row.IdWallet=aplicada.IdWallet;row.Estado="APLICADA";if(!row.Conflicto)row.Motivo=null;return true;
    }
    private async Task<bool> EsOtroProducto(WalletRecargaBrebInbox row,CancellationToken ct)=>
        await ownership.EsReferenciaPasarelaAsync(row.ReferenciaQr,row.PassportPaymentId,ct)
        ||await db.PassportInboundAsignaciones.AsNoTracking().AnyAsync(x=>x.PassportPaymentId==row.PassportPaymentId&&x.Producto==PassportInboundOwnershipService.TesoreriaAporte,ct)
        ||await db.LibranzaLotesRecaudo.AsNoTracking().AnyAsync(x=>x.PassportPaymentId==row.PassportPaymentId||row.ReferenciaQr!=null&&x.ReferenciaPublica==row.ReferenciaQr,ct);
    private bool PruebaCompleta(WalletRecargaBrebInbox r)=>r.PassportAccountId==CuentaConfigurada()&&r.Direccion=="INBOUND"&&r.EstadoPassport=="SETTLED"&&r.Moneda=="COP"&&r.Valor is >0 and <=Maximo&&decimal.Round(r.Valor.Value,2)==r.Valor&&r.Motivo is not ("DATOS_INCOMPLETOS" or "PAGO_NO_LIQUIDADO");

    private async Task AbonarAsync(WalletRecargaBrebInbox row,long idWallet,long? qr,long? usuario,long? actor,string? soporte,CancellationToken ct)
    {
        control.ExigirInterruptor();
        if(!await ownership.TryClaimAsync(row.PassportPaymentId,PassportInboundOwnershipService.Recarga,idWallet,ct))
            throw new InvalidOperationException("El pago pertenece a otro producto y requiere revisión.");
        var wallet=await db.Wallets.FromSqlInterpolated($"SELECT * FROM wallets WITH (UPDLOCK,ROWLOCK) WHERE id_wallet = {idWallet}").SingleOrDefaultAsync(ct);
        if(wallet is null||wallet.Estado!="ACTIVA"||wallet.TipoWallet!="PERSONA")throw new InvalidOperationException("La Wallet no está disponible para aplicar la recarga.");
        var saldo=await db.WalletSaldos.FromSqlInterpolated($"SELECT * FROM wallet_saldos WITH (UPDLOCK,ROWLOCK) WHERE id_wallet = {idWallet}").SingleAsync(ct);
        var monto=row.Valor!.Value;if(saldo.SaldoDisponible>Maximo-monto)throw new InvalidOperationException("El saldo requiere revisión.");
        var banco=await db.LedgerCuentas.SingleAsync(x=>x.IdUnidadNegocio==wallet.IdUnidadNegocio&&x.Codigo=="110103"&&x.Estado=="ACTIVA",ct);
        var obligacion=await db.LedgerCuentas.SingleAsync(x=>x.IdUnidadNegocio==wallet.IdUnidadNegocio&&x.Codigo=="210101"&&x.Estado=="ACTIVA",ct);
        var ahora=DateTime.UtcNow;var ledger=new LedgerTransaccion{IdUnidadNegocio=wallet.IdUnidadNegocio,TipoTransaccion="WALLET_RECARGA_BREB",ReferenciaTipo="wallet_recargas_breb",Descripcion="Recarga de Wallet desde un banco por Bre-B.",ValorTotal=monto,Estado="REGISTRADA",FechaTransaccion=ahora};
        db.LedgerTransacciones.Add(ledger);await db.SaveChangesAsync(ct);
        var recarga=new WalletRecargaBreb{IdRecargaQr=qr,IdWallet=idWallet,PassportPaymentId=row.PassportPaymentId,Valor=monto,Moneda="COP",Estado="APLICADA",IdTransaccionLedger=ledger.IdTransaccionLedger,IdEventoSettled=row.IdEventoFirmado,IdInbox=row.IdInbox,Fecha=ahora};
        db.WalletRecargasBreb.Add(recarga);await db.SaveChangesAsync(ct);ledger.ReferenciaId=recarga.IdRecarga;
        db.LedgerMovimientos.AddRange(new LedgerMovimiento{IdCuenta=banco.IdCuenta,Naturaleza="D",IdTransaccionLedger=ledger.IdTransaccionLedger,Valor=monto,Concepto="RECARGA_BREB",ReferenciaTipo="wallet_recargas_breb",ReferenciaId=recarga.IdRecarga,Descripcion="Recarga de Wallet por Bre-B.",FechaMovimiento=ahora},new LedgerMovimiento{IdCuenta=obligacion.IdCuenta,Naturaleza="C",IdTransaccionLedger=ledger.IdTransaccionLedger,Valor=monto,Concepto="RECARGA_BREB",ReferenciaTipo="wallet_recargas_breb",ReferenciaId=recarga.IdRecarga,Descripcion="Recarga de Wallet por Bre-B.",FechaMovimiento=ahora});
        db.WalletMovimientos.Add(new WalletMovimiento{IdWallet=idWallet,IdTransaccionLedger=ledger.IdTransaccionLedger,TipoMovimiento="RECARGA_BREB",Naturaleza="C",Valor=monto,SaldoAntes=saldo.SaldoDisponible,SaldoDespues=saldo.SaldoDisponible+monto,Descripcion="Recarga desde un banco por Bre-B.",ReferenciaTipo="wallet_recargas_breb",ReferenciaId=recarga.IdRecarga,Estado="APLICADO",FechaMovimiento=ahora});
        saldo.SaldoDisponible+=monto;saldo.FechaActualizacion=ahora;row.IdWallet=idWallet;row.IdRecarga=recarga.IdRecarga;row.Estado="APLICADA";row.Motivo=null;row.FechaActualizacion=ahora;row.IdUsuarioAsignado=usuario;row.AsignadoPor=actor;row.ReferenciaSoporte=soporte;
        db.Auditorias.Add(new(){IdUsuario=actor,Modulo="WALLET",Accion=actor is null?"RECARGA_BREB_CONCILIADA":"RECARGA_BREB_ASIGNADA",Entidad="wallet_recargas_breb_inbox",IdEntidad=row.IdInbox.ToString(CultureInfo.InvariantCulture),ValorNuevo=JsonSerializer.Serialize(new{row.IdInbox,row.IdRecarga,row.IdWallet,fuente=row.Fuente,metodo=actor is null?"REFERENCIA_QR":"MANUAL",referenciaSoporte=soporte}),FechaEvento=ahora,Resultado="EXITOSO"});
        await db.SaveChangesAsync(ct);logger.LogInformation("RECARGA_BREB_APLICADA caso={Caso} recarga={Recarga}",row.IdInbox,row.IdRecarga);
    }
    private async Task ExigirAdmin(long actor,CancellationToken ct)
    {
        if(actor<=0||!await(from u in db.Usuarios join ur in db.UsuarioRoles on u.IdUsuario equals ur.IdUsuario join r in db.Roles on ur.IdRol equals r.IdRol where u.IdUsuario==actor&&u.Estado=="ACTIVO"&&!u.FechaBloqueo.HasValue&&!u.RequiereCambioClave&&ur.Estado=="ACTIVO"&&r.Estado=="ACTIVO"&&(r.Codigo=="ADMIN_XPAY"||r.Codigo=="SUPERUSUARIO")select u.IdUsuario).AnyAsync(ct))throw new UnauthorizedAccessException("Se requiere un administrador activo de XPAY.");
    }
    private async Task RegistrarIntentoAsync(string payment,CancellationToken ct)
    {
        db.ChangeTracker.Clear();await using var tx=await db.Database.BeginTransactionAsync(ct);await Lock(payment,ct);
        var row=await db.WalletRecargasBrebInbox.SingleAsync(x=>x.PassportPaymentId==payment,ct);row.FechaUltimoIntento=DateTime.UtcNow;
        await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
    }
    private static bool Distinto(string? old,string? fresh)=>old is not null&&fresh is not null&&old!=fresh;
    private string CuentaConfigurada()=>TryCanonical(config[PassportOptions.EnvOperationalAccountId])??throw new PassportConfigurationException("Cuenta de recaudo no configurada.");
    private static string Canonical(string value)=>TryCanonical(value)??throw new ArgumentException("Pago no válido.");
    private static string? TryCanonical(string? s)=>Guid.TryParse(s,out var g)&&g!=Guid.Empty?g.ToString("D"):null;
    private static string? Referencia(string? s)=>LibranzaRecaudoReferencia.ExtraerDePassport(s);
    private static string? Safe(string? s,int max)=>s is not null&&s.Length<=max&&s.All(x=>x is >= 'A' and <= 'Z' or '_')?s:null;
    private static string? Validar(PassportPaymentResponse p,string expected,string account)
    {
        if(TryCanonical(p.Id)!=expected)return "PAYMENT_ID_NO_COINCIDE";
        if(p.AccountId is not null&&TryCanonical(p.AccountId)!=account)return "CUENTA_NO_COINCIDE";
        if(p.Direction is not null&&p.Direction!="INBOUND")return "DIRECCION_NO_VALIDA";
        if(p.Amount?.Currency is not null&&p.Amount.Currency!="COP")return "MONEDA_NO_VALIDA";
        if(p.Amount?.Value is decimal v&&(v<=0||v>Maximo||decimal.Round(v,2)!=v))return "MONTO_NO_VALIDO";
        if(p.Status=="REJECTED")return "PAGO_RECHAZADO";
        if(p.Status!="SETTLED")return "PAGO_NO_LIQUIDADO";
        if(p.AccountId is null||p.Direction is null||p.Amount?.Value is null||p.Amount.Currency is null)return "DATOS_INCOMPLETOS";
        return null;
    }
    private async Task Lock(string payment,CancellationToken ct){await ownership.LockAsync(payment,ct);if(await AppLockHelper.AdquirirAsync(db,$"XPAY:WALLET_RECARGA_PAGO:{payment}",ct)<0)throw new InvalidOperationException("La recarga está siendo revisada. Intenta de nuevo.");}
    private static ResultadoRecargaBrebInbox Resultado(WalletRecargaBrebInbox r)=>new(r.IdInbox,r.Estado,r.IdRecarga,r.IdWallet);
}
