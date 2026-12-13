using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Authorization;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
namespace Xpay.Api.Services;

// Destination preview never reserves funds. Confirm commits destination consumption,
// the monetary intent, reservation and ledger together, before the shared sender runs.
public sealed class BrebEnvioService(XpayDbContext db, IPassportKeyClient keys, BrebPaymentService payments,
    ComercioScopeService scopes, IConfiguration config, IAmbienteXpay ambiente,
    ControlOperacionesFinancieras control, TimeProvider clock, RequisitoContactosVerificados contacts)
{
    public const string Flag="XPAY_BREB_DESTINOS_OPERACION_HABILITADO";
    public const string EndpointUsuario="breb.envio_usuario.v2";
    public const string EndpointComercio="breb.envio_comercio.v2";
    public bool Habilitado=>string.Equals(config[Flag],"true",StringComparison.Ordinal);
    private DateTime Now=>clock.GetUtcNow().UtcDateTime;
    private sealed record Source(long Actor,long Wallet,long Unidad,long? Merchant,int Version)
    { public string Kind=>Merchant.HasValue?"COMERCIO":"USUARIO"; public string Endpoint=>Merchant.HasValue?EndpointComercio:EndpointUsuario; }
    private sealed record Receipt(long IdRetiro,Guid IdPreparacion);
    private void ExigirNuevo(){if(!Habilitado)throw new BrebEnviosNoDisponiblesException();control.ExigirInterruptor();}
    internal static byte[] Hash(long actor,long wallet,long? merchant,Guid destination,decimal amount)=>SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
        new SortedDictionary<string,object?>(StringComparer.Ordinal){["op"]="breb.envio.v2",["actor"]=actor,["wallet"]=wallet,
            ["comercio"]=merchant,["destino"]=destination.ToString("D"),["monto"]=amount.ToString("0.00",CultureInfo.InvariantCulture)}));
    private async Task<Source> Fuente(long actor,long? merchant,CancellationToken ct)
    {
        var u=await db.Usuarios.AsNoTracking().SingleOrDefaultAsync(x=>x.IdUsuario==actor,ct)??throw new UnauthorizedAccessException();
        var p=await db.Personas.AsNoTracking().SingleOrDefaultAsync(x=>x.IdPersona==u.IdPersona,ct)??throw new UnauthorizedAccessException();
        if(u.Estado!="ACTIVO"||u.FechaBloqueo.HasValue||u.RequiereCambioClave||!u.EmailVerificado||p.Estado!="ACTIVA")throw new UnauthorizedAccessException();
        if(!await db.Database.SqlQueryRaw<long>("SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE id_unidad_negocio={0} AND codigo='XPAY_COL' AND estado='ACTIVA'",p.IdUnidadNegocio).AnyAsync(ct))throw new UnauthorizedAccessException();
        if(await(from ur in db.UsuarioRoles.AsNoTracking() join r in db.Roles.AsNoTracking() on ur.IdRol equals r.IdRol
            where ur.IdUsuario==actor&&ur.Estado=="ACTIVO"&&r.Estado=="ACTIVO"&&r.Codigo=="CONSULTA_CONTABLE_XPAY" select ur.IdUsuario).AnyAsync(ct))throw new UnauthorizedAccessException();
        if(merchant.HasValue)
        {
            var business=await SeguridadAccesoNegocio.ComprobarAsync(db,actor,ct);
            if(business?.Tipo!="COMERCIO")throw new UnauthorizedAccessException();
            var scope=await scopes.RequireScopeForComercioAsync(actor,merchant.Value);
            if(!scope.PuedeEnviarBreb||!scope.PuedeDisponerRecursos||!await db.ComercioUsuarios.AsNoTracking().AnyAsync(x=>x.IdUsuario==actor
                &&x.Estado=="ACTIVO"&&x.IdComercioExistente==merchant&&x.IdComercioAliado==business.IdComercioAliado&&x.RolComercio=="ADMIN_COMERCIO",ct))
                throw new UnauthorizedAccessException();
            var m=await db.Comercios.AsNoTracking().SingleOrDefaultAsync(x=>x.IdComercio==merchant&&x.Estado=="ACTIVO",ct)??throw new UnauthorizedAccessException();
            var w=await db.Wallets.AsNoTracking().SingleOrDefaultAsync(x=>x.IdWallet==m.IdWalletComercio&&x.IdComercio==merchant
                &&x.TipoWallet=="COMERCIO"&&x.IdPersona==null&&x.Estado=="ACTIVA"&&x.IdUnidadNegocio==p.IdUnidadNegocio,ct)??throw new UnauthorizedAccessException();
            return new(actor,w.IdWallet,w.IdUnidadNegocio,merchant,u.VersionSeguridad);
        }
        if(await db.AccesosNegocio.AnyAsync(x=>x.IdUsuario==actor,ct)||await RegistroPublicoService.EsCuentaLimitadaAsync(db,actor))throw new UnauthorizedAccessException();
        var current=await db.KycVerificaciones.AsNoTracking().Where(x=>x.IdUsuario==actor&&x.EsActual).Take(2).ToListAsync(ct);
        if(!KycAprobadoRegla.Cumple(new(){EstadoKycActual=u.EstadoKycActual,IdentidadVerificada=p.IdentidadVerificada,
            ProveedorIdentidad=p.IdentidadVerificadaProveedor,FilasKycActuales=current.Count,
            ProveedorKycActual=current.Count==1?current[0].Proveedor:null,EstadoKycFilaActual=current.Count==1?current[0].EstadoKyc:null},ambiente)
            ||contacts.Efectivo&&!u.CelularVerificado)throw new UnauthorizedAccessException();
        var wallet=await db.Wallets.AsNoTracking().SingleOrDefaultAsync(x=>x.IdPersona==p.IdPersona&&x.TipoWallet=="PERSONA"&&x.Estado=="ACTIVA"&&x.IdUnidadNegocio==p.IdUnidadNegocio,ct)??throw new UnauthorizedAccessException();
        return new(actor,wallet.IdWallet,wallet.IdUnidadNegocio,null,u.VersionSeguridad);
    }
    public async Task<PreparacionEnvioBrebResponse> PrepararAsync(long actor,long? merchant,PrepararEnvioBrebRequest request,CancellationToken ct=default)
    {
        ExigirNuevo();ArgumentNullException.ThrowIfNull(request);
        if(request.Monto<=0||request.Monto>9999999999999999.99m||decimal.Round(request.Monto,2)!=request.Monto)
            throw new InvalidOperationException("El monto debe ser positivo y tener máximo dos decimales.");
        var automatic=string.IsNullOrWhiteSpace(request.KeyType);
        var typed=automatic?((PassportKeyType Type,string Value)?)null:BrebDestinoOperacionResolver.Normalizar(request.KeyType,request.KeyValue);
        var value=typed?.Value??BrebDestinoOperacionResolver.NormalizarValorAutomatico(request.KeyValue);
        var source=await Fuente(actor,merchant,ct);
        var customer=config[PassportOptions.EnvOperationalCustomerId];
        if(string.IsNullOrWhiteSpace(customer))throw new PassportConfigurationException("La consulta de llaves no está disponible.");
        await Presupuesto(source,ct);
        ExigirNuevo();
        var response=automatic
            ?await keys.ResolveKeyValueAsync(new(customer,new(value)),ct)
            :await keys.ResolveKeyAsync(new(customer,new(typed!.Value.Type,value)),ct);
        var d=automatic
            ?BrebDestinoOperacionResolver.ConstruirAutomatico(response,value,customer,actor,source.Wallet,source.Kind,merchant,request.Monto,Now)
            :BrebDestinoOperacionResolver.Construir(response,typed!.Value.Type,value,customer,actor,source.Wallet,source.Kind,merchant,request.Monto,Now);
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        try
        {
            if(await Fuente(actor,merchant,ct)!=source)throw new UnauthorizedAccessException();
            ExigirNuevo();db.PassportBrebDestinosOperacion.Add(d);await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
        }
        catch{await tx.RollbackAsync(ct);throw;}
        return BrebDestinoOperacionResolver.Response(d);
    }
    // Durable budgets, committed BEFORE the external lookup. Includes failures,
    // multiple instances and multiple operators of the same merchant wallet.
    private async Task Presupuesto(Source s,CancellationToken ct)
    {
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        try
        {
            if(await AppLockHelper.AdquirirAsync(db,"XPAY:BREB_DESTINO:CONSULTAS",ct)<0)throw new BrebConsultaLimitadaException();
            var since=Now.AddMinutes(-1);var wallet=s.Wallet.ToString(CultureInfo.InvariantCulture);
            var q=db.Auditorias.Where(x=>x.Modulo=="BREB_DESTINO"&&x.Accion=="PREPARAR_INTENTO"&&x.FechaEvento>since);
            if(await q.CountAsync(ct)>=120||await q.CountAsync(x=>x.IdUsuario==s.Actor,ct)>=10||await q.CountAsync(x=>x.IdEntidad==wallet,ct)>=10)
                throw new BrebConsultaLimitadaException();
            db.Auditorias.Add(new(){IdUsuario=s.Actor,Modulo="BREB_DESTINO",Accion="PREPARAR_INTENTO",Entidad="wallets",IdEntidad=wallet,
                Resultado="INTENTO",FechaEvento=Now,Observacion="Consulta de destinatario; sin reserva de dinero ni datos de la llave."});
            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
        }
        catch{await tx.RollbackAsync(ct);throw;}
    }
    private async Task<PassportBrebDestinoOperacion> Destino(Source s,Guid id,CancellationToken ct)
        =>await db.PassportBrebDestinosOperacion.AsNoTracking().SingleOrDefaultAsync(x=>x.IdDestinoOperacion==id&&x.IdUsuarioActor==s.Actor
            &&x.IdWallet==s.Wallet&&x.TipoSujeto==s.Kind&&x.IdComercio==s.Merchant,ct)??throw new KeyNotFoundException();
    public async Task<PreparacionEnvioBrebResponse> ObtenerPreparacionAsync(long actor,long? merchant,Guid id,CancellationToken ct=default)
    {
        var source=await Fuente(actor,merchant,ct);
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        try
        {
            var d=await db.PassportBrebDestinosOperacion.FromSqlInterpolated($"SELECT * FROM dbo.passport_breb_destinos_operacion WITH(UPDLOCK,HOLDLOCK) WHERE id_destino_operacion={id}")
                .AsNoTracking().SingleOrDefaultAsync(ct);
            if(d is null||d.IdUsuarioActor!=actor||d.IdWallet!=source.Wallet||d.TipoSujeto!=source.Kind||d.IdComercio!=merchant)throw new KeyNotFoundException();
            if(d.FechaConsumo.HasValue||await db.PassportBrebRetiros.AnyAsync(r=>r.IdDestinoOperacion==id,ct))
                throw new IdempotencyConflictException("Esta preparación ya tiene un envío. Consulta el intento.");
            // With the destination lock held, an expired/no-withdrawal answer is
            // definitive: a waiting confirmation must reread and reject expiry.
            Vigente(d);await tx.CommitAsync(ct);return BrebDestinoOperacionResolver.Response(d);
        }
        catch{await tx.RollbackAsync(ct);throw;}
    }
    private void Vigente(PassportBrebDestinoOperacion d)
    {
        if(d.FechaExpiracion<=Now)throw new BrebPaymentRequestBuilder.ResolutionExpiradaException("La validación venció. Consulta el intento antes de preparar otro envío.");
    }
    public async Task<IdempotentOperationResult<PassportBrebRetiro>> ConfirmarAsync(long actor,long? merchant,Guid preparation,Guid idem,PruebaPinTransaccional proof,CancellationToken ct=default)
    {
        ArgumentNullException.ThrowIfNull(proof);proof.ExigirActor(actor);
        if(idem==Guid.Empty||preparation==Guid.Empty)throw new ArgumentException("La intención y la preparación deben ser válidas.");
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        try
        {
            if(await AppLockHelper.AdquirirAsync(db,$"XPAY:BREB_ENVIO:{actor}:{(merchant.HasValue?"C":"U")}:{idem:D}",ct)<0)
                throw new IdempotencyUnavailableException("El envío está en curso. Consulta el estado.");
            if(merchant.HasValue&&await AppLockHelper.AdquirirAsync(db,SeguridadAccesoNegocio.ClaveLock,ct)<0)
                throw new IdempotencyUnavailableException("Los permisos del comercio se están actualizando.");
            var s=await Fuente(actor,merchant,ct);var d=await Destino(s,preparation,ct);var hash=Hash(actor,s.Wallet,merchant,preparation,d.Monto);
            var prior=await Replay(s,idem,hash,ct);
            if(prior is not null){await tx.CommitAsync(ct);return new(prior,true);}
            ExigirNuevo();
            await proof.RevalidarAsync(db,actor,ct);
            // Same source lock as legacy user withdrawals; merchant budget is
            // shared across all its operators, before the destination/balance.
            var lockKey=merchant.HasValue?$"XPAY:BREB_RETIRO_COMERCIO:{s.Wallet}":BrebPaymentService.ClaveLockRetiroUsuario(actor);
            if(await AppLockHelper.AdquirirAsync(db,lockKey,ct)<0)throw new IdempotencyUnavailableException("Hay otro envío en curso.");
            var fresh=await Fuente(actor,merchant,ct);if(fresh!=s)throw new UnauthorizedAccessException();
            var locked=await db.PassportBrebDestinosOperacion.FromSqlInterpolated($"SELECT * FROM dbo.passport_breb_destinos_operacion WITH(UPDLOCK,ROWLOCK) WHERE id_destino_operacion={preparation}").SingleAsync(ct);
            await db.Entry(locked).ReloadAsync(ct);d=locked;
            if(d.IdUsuarioActor!=actor||d.IdWallet!=s.Wallet||d.TipoSujeto!=s.Kind||d.IdComercio!=merchant
                ||!CryptographicOperations.FixedTimeEquals(hash,Hash(actor,s.Wallet,merchant,preparation,d.Monto)))throw new UnauthorizedAccessException();
            if(d.FechaConsumo.HasValue||await db.PassportBrebRetiros.AnyAsync(x=>x.PassportResolutionId==d.PassportResolutionId,ct))
                throw new IdempotencyConflictException("Esta validación ya se utilizó. Consulta el envío anterior.");
            Vigente(d);
            var saldo=await db.WalletSaldos.FromSqlInterpolated($"SELECT * FROM dbo.wallet_saldos WITH(UPDLOCK,ROWLOCK) WHERE id_wallet={s.Wallet}").SingleAsync(ct);
            await db.Entry(saldo).ReloadAsync(ct);
            var start=ControlOperacionesFinancieras.InicioDiaColombiaUtc(Now);var end=start.AddDays(1);
            var today=db.PassportBrebRetiros.Where(x=>x.TipoSujeto==s.Kind&&x.FechaSolicitud>=start&&x.FechaSolicitud<end&&!BrebPaymentService.EstadosSinSalidaDeDinero.Contains(x.Estado));
            today=merchant.HasValue?today.Where(x=>x.IdWallet==s.Wallet):today.Where(x=>x.IdUsuario==actor);
            control.ExigirRetiro(d.Monto,await today.SumAsync(x=>(decimal?)x.Valor,ct)??0m,Now);
            var reserve=WalletReservationCalculator.TryReserve(saldo.SaldoDisponible,saldo.SaldoRetenido,d.Monto);
            if(!reserve.Success)throw new InvalidOperationException(reserve.MotivoRechazo);
            var accounts=BrebPaymentService.CodigosLedger(s.Kind);
            var obligation=await Cuenta(s.Unidad,accounts.Obligacion,ct);var pending=await Cuenta(s.Unidad,accounts.Pendiente,ct);
            var timestamp=Now;
            var ledger=new LedgerTransaccion{IdUnidadNegocio=s.Unidad,TipoTransaccion="BREB_RETIRO_REAL_RESERVA",ReferenciaTipo="passport_breb_retiros",
                ValorTotal=d.Monto,Descripcion="Reserva de envío Bre-B a destino confirmado.",Estado="REGISTRADA",CreadoPor=actor,FechaTransaccion=timestamp};
            db.LedgerTransacciones.Add(ledger);await db.SaveChangesAsync(ct);
            db.LedgerMovimientos.AddRange(new LedgerMovimiento{IdTransaccionLedger=ledger.IdTransaccionLedger,IdCuenta=obligation,Naturaleza="D",Valor=d.Monto,
                Concepto="BREB_RETIRO_REAL_RESERVA",ReferenciaTipo="wallets",ReferenciaId=s.Wallet,Descripcion="Reserva de envío Bre-B.",FechaMovimiento=timestamp},
                new LedgerMovimiento{IdTransaccionLedger=ledger.IdTransaccionLedger,IdCuenta=pending,Naturaleza="C",Valor=d.Monto,
                    Concepto="BREB_RETIRO_REAL_RESERVA",ReferenciaTipo="wallets",ReferenciaId=s.Wallet,Descripcion="Envío Bre-B pendiente.",FechaMovimiento=timestamp});
            db.WalletMovimientos.Add(new(){IdWallet=s.Wallet,IdTransaccionLedger=ledger.IdTransaccionLedger,TipoMovimiento="RETIRO_BREB_REAL_RESERVA",Naturaleza="D",Valor=d.Monto,
                SaldoAntes=saldo.SaldoDisponible,SaldoDespues=reserve.SaldoDisponibleResultante,Descripcion="Reserva de envío Bre-B.",Estado="APLICADO",CreadoPor=actor,FechaMovimiento=timestamp});
            saldo.SaldoDisponible=reserve.SaldoDisponibleResultante;saldo.SaldoRetenido=reserve.SaldoRetenidoResultante;saldo.FechaActualizacion=timestamp;
            var retiro=new PassportBrebRetiro{TipoSujeto=s.Kind,IdUsuario=merchant.HasValue?null:actor,IdComercio=merchant,IdWallet=s.Wallet,IdDestinoOperacion=preparation,
                Valor=d.Monto,Moneda="COP",Estado="PENDIENTE_ENVIO_PASSPORT",PassportResolutionId=d.PassportResolutionId,PassportResolutionExpiresAtUtc=d.FechaExpiracion,
                ReferenciaInterna=Guid.NewGuid().ToString("N"),IdempotencyKey="ENV-"+Guid.NewGuid().ToString("N"),FechaSolicitud=timestamp,
                IdTransaccionLedger=ledger.IdTransaccionLedger,CreatedByUsuario=actor};
            Vigente(d);db.PassportBrebRetiros.Add(retiro);d.FechaConsumo=timestamp;await db.SaveChangesAsync(ct);ledger.ReferenciaId=retiro.IdBrebRetiro;
            var intent=IdempotencyStore.NuevaReserva(actor,s.Endpoint,idem,hash);intent.FechaExpiracion=IdempotencyStore.ExpiracionFinanciera;
            IdempotencyStore.MarcarCompletada(intent,200,retiro.IdBrebRetiro,ledger.IdTransaccionLedger,JsonSerializer.Serialize(new Receipt(retiro.IdBrebRetiro,preparation)));
            db.WalletIdempotencias.Add(intent);
            db.Auditorias.Add(new(){IdUsuario=actor,Modulo="BREB_DESTINO",Accion="CONFIRMAR_ENVIO",Entidad="passport_breb_retiros",IdEntidad=retiro.IdBrebRetiro.ToString(CultureInfo.InvariantCulture),
                Resultado="EXITOSO",FechaEvento=timestamp,Observacion="Destino confirmado y reserva registrados de forma atómica."});
            await db.SaveChangesAsync(ct);
            var movement=await db.LedgerMovimientos.Where(x=>x.IdTransaccionLedger==ledger.IdTransaccionLedger).ToListAsync(ct);
            if(movement.Sum(x=>x.Naturaleza=="D"?x.Valor:-x.Valor)!=0m)throw new InvalidOperationException("No se pudo comprobar la reserva contable.");
            await tx.CommitAsync(ct);return new(retiro,false);
        }
        catch{await tx.RollbackAsync(ct);throw;}
    }
    private async Task<long> Cuenta(long unit,string code,CancellationToken ct)=>await db.LedgerCuentas.Where(x=>x.IdUnidadNegocio==unit&&x.Codigo==code&&x.Estado=="ACTIVA")
        .Select(x=>x.IdCuenta).SingleOrDefaultAsync(ct) is var id&&id>0?id:throw new InvalidOperationException("Falta una cuenta contable del envío.");
    private async Task<PassportBrebRetiro?> Replay(Source s,Guid idem,byte[]? expected,CancellationToken ct)
    {
        var i=await db.WalletIdempotencias.AsNoTracking().SingleOrDefaultAsync(x=>x.IdUsuario==s.Actor&&x.Endpoint==s.Endpoint&&x.IdempotencyKey==idem,ct);
        if(i is null)return null;
        if(expected is not null&&!CryptographicOperations.FixedTimeEquals(i.RequestHash,expected))throw new IdempotencyConflictException("La intención ya corresponde a otro destino o monto.");
        if(i.Estado!="COMPLETADA"||i.IdRecurso is null||i.IdTransaccionLedger is null)throw new IdempotencyUnavailableException("El envío está en curso. Consulta el estado.");
        var r=await Retiro(s,i.IdRecurso.Value,ct);
        if(r.IdDestinoOperacion is not Guid dest||!CryptographicOperations.FixedTimeEquals(i.RequestHash,Hash(s.Actor,s.Wallet,s.Merchant,dest,r.Valor))
            ||!await db.LedgerTransacciones.AnyAsync(x=>x.IdTransaccionLedger==i.IdTransaccionLedger&&x.CreadoPor==s.Actor&&x.ReferenciaTipo=="passport_breb_retiros"
                &&x.ReferenciaId==r.IdBrebRetiro&&x.TipoTransaccion=="BREB_RETIRO_REAL_RESERVA"&&x.ValorTotal==r.Valor,ct))
            throw new IdempotencyUnavailableException("El envío requiere revisión. Conserva esta intención.");
        return r;
    }
    private async Task<PassportBrebRetiro> Retiro(Source s,long id,CancellationToken ct)=>await db.PassportBrebRetiros.AsNoTracking().SingleOrDefaultAsync(x=>x.IdBrebRetiro==id
        &&x.IdWallet==s.Wallet&&x.CreatedByUsuario==s.Actor&&x.TipoSujeto==s.Kind&&x.IdComercio==s.Merchant&&x.IdDestinoOperacion!=null,ct)??throw new KeyNotFoundException();
    public async Task<PassportBrebRetiro?> ObtenerIntentoAsync(long actor,long? merchant,Guid idem,CancellationToken ct=default)
        =>await Replay(await Fuente(actor,merchant,ct),idem,null,ct);
    public async Task<PassportBrebRetiro> ActualizarEstadoAsync(long actor,long? merchant,long id,CancellationToken ct=default)
    {
        var r=await Retiro(await Fuente(actor,merchant,ct),id,ct);
        if(r.Estado is "LIQUIDADO"or"RECHAZADO"or"ERROR"or"CANCELADO"||string.IsNullOrWhiteSpace(r.PassportPaymentId))return r;
        control.ExigirInterruptor();
        return await payments.ConsultarEstadoAsync(r.IdBrebRetiro,ct);
    }
}
public sealed class BrebEnviosNoDisponiblesException:Exception;
public sealed class BrebConsultaLimitadaException:Exception;
