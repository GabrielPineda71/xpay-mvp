using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

// Manual operational setup only. Never activates an agreement, creates identities,
// assigns permissions or records a financial transaction. The sole new balance is zero.
public sealed class ComercioHabilitacionOperativaService(XpayDbContext db)
{
    public const string AuditAction="COMERCIO_HABILITAR_OPERATIVO";
    public Task<HabilitacionOperativaComercioResponse> ConsultarAsync(long id,long actor,CancellationToken ct=default)=>Execute(id,actor,false,ct);
    public Task<HabilitacionOperativaComercioResponse> HabilitarAsync(long id,long actor,CancellationToken ct=default)=>Execute(id,actor,true,ct);

    private async Task<HabilitacionOperativaComercioResponse> Execute(long id,long actor,bool create,CancellationToken ct)
    {
        if(id<=0)throw new KeyNotFoundException("Comercio aliado no encontrado.");
        await RequireActor(actor,ct);
        var preview=await db.ComerciosAliados.AsNoTracking().Where(x=>x.IdComercioAliado==id).Select(x=>x.Nit).SingleOrDefaultAsync(ct)
            ??throw new KeyNotFoundException("Comercio aliado no encontrado.");
        var nit=NormalizarNit(preview);
        try
        {
            await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
            // Normalized tax-ID predicates span legacy catalogs without a normalized
            // unique index. Serialize this rare manual setup to avoid cross-file scan deadlocks.
            await Lock("XPAY:COMERCIO_HABILITAR:CATALOGO",ct);
            // Same lock order across different commercial files. Never place the raw tax ID in logs/lock resources.
            await Lock("XPAY:COMERCIO_HABILITAR:NIT:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(nit))),ct);
            await Lock("XPAY:COMERCIO_HABILITAR:ALIADO:"+id.ToString(CultureInfo.InvariantCulture),ct);
            var unit=await RequireActor(actor,ct);
            var aliado=await db.ComerciosAliados.FromSqlInterpolated($"SELECT * FROM dbo.comercios_aliados WITH(UPDLOCK,HOLDLOCK) WHERE id_comercio_aliado={id}")
                .AsNoTracking().SingleOrDefaultAsync(ct)??throw new KeyNotFoundException("Comercio aliado no encontrado.");
            if(NormalizarNit(aliado.Nit)!=nit)throw new InvalidOperationException("El NIT cambió. Actualiza la ficha antes de continuar.");
            if(await db.ComerciosAliados.AsNoTracking().AnyAsync(x=>x.IdComercioAliado!=id&&x.Nit.Replace(".","").Replace("-","").Replace(" ","")==nit,ct))
                throw new InvalidOperationException("Hay más de una ficha comercial para este NIT. XPAY debe revisarlas antes de habilitar.");
            var candidates=await db.Comercios.AsNoTracking().Where(x=>x.Nit!=null&&x.Nit.Replace(".","").Replace("-","").Replace(" ","")==nit)
                .Select(x=>x.IdComercio).Take(2).ToListAsync(ct);
            if(aliado.IdComercioExistente is long linked)
            {
                ValidarConvenio(aliado,DateOnly.FromDateTime(ColombiaTime.DesdeUtc(DateTime.UtcNow)));
                if(candidates.Count!=1||candidates[0]!=linked)throw Conflict();
                if(await db.ComerciosAliados.AsNoTracking().AnyAsync(x=>x.IdComercioAliado!=id&&x.IdComercioExistente==linked,ct))throw Conflict();
                var comercio=await db.Comercios.AsNoTracking().SingleOrDefaultAsync(x=>x.IdComercio==linked,ct);
                if(comercio is null||comercio.Estado!="ACTIVO"||comercio.IdUnidadNegocio!=unit||NormalizarNit(comercio.Nit)!=nit
                    ||comercio.IdWalletComercio is not long walletId||walletId<=0)throw Conflict();
                var wallets=await db.Wallets.AsNoTracking().Where(x=>x.IdComercio==linked).Take(2).ToListAsync(ct);
                if(wallets.Count!=1)throw Conflict();var wallet=wallets[0];
                if(wallet.IdWallet!=walletId||wallet.IdUnidadNegocio!=unit||wallet.TipoWallet!="COMERCIO"||wallet.Estado!="ACTIVA"||wallet.IdPersona.HasValue)throw Conflict();
                var saldo=await db.WalletSaldos.AsNoTracking().SingleOrDefaultAsync(x=>x.IdWallet==walletId,ct);
                if(saldo is null||saldo.SaldoDisponible<0||saldo.SaldoRetenido<0||saldo.SaldoTransito<0||saldo.SaldoContingencia<0)throw Conflict();
                await tx.CommitAsync(ct);return new(id,true,linked,walletId,false,"ACTIVO");
            }
            // Same-NIT records without a persisted ownership link are never adopted or repaired automatically.
            if(candidates.Count!=0)throw new InvalidOperationException("Ya existe un comercio operativo para este NIT sin vínculo verificado. XPAY debe revisarlo.");
            if(!create){await tx.CommitAsync(ct);return new(id,false,null,null,false,aliado.Estado);}
            ValidarConvenio(aliado,DateOnly.FromDateTime(ColombiaTime.DesdeUtc(DateTime.UtcNow)));
            if(string.IsNullOrWhiteSpace(aliado.RazonSocial)||string.IsNullOrWhiteSpace(aliado.NombreComercial)
                ||aliado.RazonSocial.Length>200||aliado.NombreComercial.Trim().Length>150
                ||aliado.RazonSocial.Any(char.IsControl)||aliado.NombreComercial.Any(char.IsControl))
                throw new InvalidOperationException("Completa la razón social y el nombre comercial antes de habilitar.");
            var now=DateTime.UtcNow;
            var nuevo=new Comercio{IdUnidadNegocio=unit,NombreComercial=aliado.NombreComercial.Trim(),RazonSocial=aliado.RazonSocial.Trim(),
                Nit=nit,Estado="ACTIVO",FechaCreacion=now};
            db.Comercios.Add(nuevo);await db.SaveChangesAsync(ct);
            var nuevaWallet=new Wallet{IdUnidadNegocio=unit,IdComercio=nuevo.IdComercio,TipoWallet="COMERCIO",NombreWallet=aliado.NombreComercial.Trim(),Estado="ACTIVA",FechaCreacion=now};
            db.Wallets.Add(nuevaWallet);await db.SaveChangesAsync(ct);
            db.WalletSaldos.Add(new(){IdWallet=nuevaWallet.IdWallet,SaldoDisponible=0,SaldoRetenido=0,SaldoTransito=0,SaldoContingencia=0,FechaActualizacion=now});
            nuevo.IdWalletComercio=nuevaWallet.IdWallet;
            db.ComerciosAliados.Attach(aliado);aliado.IdComercioExistente=nuevo.IdComercio;aliado.UpdatedAt=now;aliado.UpdatedByUsuario=actor;
            db.Auditorias.Add(new(){IdUsuario=actor,Modulo="COMERCIOS_ADMIN",Accion=AuditAction,Entidad="comercios_aliados",IdEntidad=id.ToString(CultureInfo.InvariantCulture),
                ValorAnterior=null,ValorNuevo=JsonSerializer.Serialize(new{idComercio=nuevo.IdComercio,idWallet=nuevaWallet.IdWallet,idUnidadNegocio=unit,saldoInicial=0}),
                Resultado="EXITOSO",Observacion="Habilitación manual de comercio y Wallet con saldo cero; conserva el convenio vigente.",FechaEvento=now});
            await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);
            return new(id,true,nuevo.IdComercio,nuevaWallet.IdWallet,true,"ACTIVO");
        }
        catch{db.ChangeTracker.Clear();throw;}
    }
    private async Task<long> RequireActor(long actor,CancellationToken ct)
    {
        if(actor<=0)throw new UnauthorizedAccessException();
        var user=await (from u in db.Usuarios.AsNoTracking() join p in db.Personas.AsNoTracking() on u.IdPersona equals p.IdPersona
            where u.IdUsuario==actor select new{u.Estado,u.FechaBloqueo,u.RequiereCambioClave,p.IdUnidadNegocio,PersonaEstado=p.Estado}).SingleOrDefaultAsync(ct);
        if(user is null||user.Estado!="ACTIVO"||user.FechaBloqueo.HasValue||user.RequiereCambioClave||user.PersonaEstado!="ACTIVA"
            ||await RegistroPublicoService.EsCuentaLimitadaAsync(db,actor))throw new UnauthorizedAccessException();
        var roles=await(from ur in db.UsuarioRoles.AsNoTracking() join r in db.Roles.AsNoTracking() on ur.IdRol equals r.IdRol
            where ur.IdUsuario==actor&&ur.Estado=="ACTIVO"&&r.Estado=="ACTIVO" select r.Codigo).ToListAsync(ct);
        if(roles.Any(r=>string.Equals(r.Trim(),"CONSULTA_CONTABLE_XPAY",StringComparison.OrdinalIgnoreCase))||!roles.Any(r=>r is "ADMIN_XPAY" or "SUPERUSUARIO"))throw new UnauthorizedAccessException();
        var unit=await db.Database.SqlQueryRaw<long>("SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE codigo={0} AND estado='ACTIVA'","XPAY_COL").SingleOrDefaultAsync(ct);
        if(unit<=0||unit!=user.IdUnidadNegocio)throw new UnauthorizedAccessException();return unit;
    }
    private async Task Lock(string resource,CancellationToken ct)
    {var result=await AppLockHelper.AdquirirAsync(db,resource,ct);if(result<0)throw new InvalidOperationException("Otra operación está revisando este comercio. Consulta su habilitación antes de repetir.");}
    internal static string NormalizarNit(string? raw)
    {
        if(string.IsNullOrWhiteSpace(raw)||raw.Length>50||raw.Any(c=>c is not (>= '0' and <= '9') and not '.' and not '-' and not ' '))
            throw new InvalidOperationException("Revisa el NIT de la ficha comercial.");
        var value=raw.Replace(".","").Replace("-","").Replace(" ","");
        if(value.Length is <5 or >15||value.All(c=>c=='0'))throw new InvalidOperationException("Revisa el NIT de la ficha comercial.");return value;
    }
    internal static void ValidarConvenio(ComercioAliado a,DateOnly hoy)
    {
        if(a.Estado!="ACTIVO"||a.FechaInicioConvenio is not DateOnly start||a.FechaFinConvenio is not DateOnly end||start>end||hoy<start||hoy>end)
            throw new InvalidOperationException("El comercio aliado debe estar ACTIVO y tener un convenio vigente con fechas completas.");
    }
    private static InvalidOperationException Conflict()=>new("El vínculo operativo no es consistente. XPAY debe revisarlo sin modificar sus saldos.");
}
