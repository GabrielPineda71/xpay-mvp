using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.DTOs;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

public sealed partial class AccesoNegocioInvitacionService
{
    internal static string TokenNuevo()=>Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+','-').Replace('/','_');
    internal static byte[]? TokenHash(string? token)
    {
        if(token is not{Length:43}||token.Any(c=>!(char.IsAsciiLetterOrDigit(c)||c is '-'or'_')))return null;
        try
        {
            var raw=Convert.FromBase64String(token.Replace('-','+').Replace('_','/')+"=");
            var canonical=Convert.ToBase64String(raw).TrimEnd('=').Replace('+','-').Replace('/','_');
            return raw.Length==32&&canonical==token?SHA256.HashData(raw):null;
        }
        catch(FormatException){return null;}
    }
    private static InvitacionNegocioPublicaResponse NoDisponible(bool used=false)=>new(false,used?"UTILIZADA":"NO_DISPONIBLE",null,null,null,null,
        used?"Este enlace ya fue utilizado. Puedes intentar ingresar con tu usuario.":"El enlace no está disponible. Solicita una nueva invitación a XPAY.",null,null);
    private async Task<(InvitacionAccesoNegocio I,AccesoNegocio A,Fuente F,Usuario U)?> CargarInvitacion(string? token,CancellationToken ct)
    {
        var hash=TokenHash(token);if(hash is null)return null;
        var i=await db.InvitacionesAccesoNegocio.AsNoTracking().SingleOrDefaultAsync(x=>x.TokenHash==hash,ct);
        if(i is null||i.FechaUso.HasValue||i.FechaInvalidacion.HasValue||i.FechaExpiracion<=Ahora)return null;
        var a=await db.AccesosNegocio.AsNoTracking().SingleOrDefaultAsync(x=>x.IdAcceso==i.IdAcceso,ct);
        if(a is null||a.Estado!="PENDIENTE_CORREO"||i.EmailDestino!=a.Correo)return null;
        var u=await db.Usuarios.AsNoTracking().SingleOrDefaultAsync(x=>x.IdUsuario==a.IdUsuario,ct);
        var p=u is null?null:await db.Personas.AsNoTracking().SingleOrDefaultAsync(x=>x.IdPersona==u.IdPersona,ct);
        if(u is null||p is null||p.Estado!="ACTIVA"||u.FechaBloqueo.HasValue||u.Estado is not("ACTIVO"or"PENDIENTE_VERIFICACION")
            ||!EmailNormalizador.TryNormalizar(p.Email,out var email)||email!=a.Correo
            ||p.TipoDocumento is not null||p.NumeroDocumento is not null||p.IdentidadVerificada
            ||u.EstadoKycActual!="NO_INICIADO"||await db.Wallets.AnyAsync(x=>x.IdPersona==p.IdPersona,ct)
            ||await RegistroPublicoService.EsAutorregistroAsync(db,u.IdUsuario,ct))return null;
        long unit;
        try{unit=await Actor(i.IdUsuarioSolicitante,ct);}
        catch(UnauthorizedAccessException){return null;}
        if(unit!=p.IdUnidadNegocio)return null;
        var f=await ParaAcceso(a,unit,ct);
        if(f.Tipo=="COMERCIO"&&(f.Pedido!.IdUsuario!=u.IdUsuario||f.Pedido.Estado!="PENDIENTE_CREACION"))return null;
        try
        {
            if(!RevisionValida(await ValidarFuente(f,true,ct),i.RevisionScope)||Correo(f.Correo)!=a.Correo)return null;
        }
        catch(InvalidOperationException){return null;}
        // A generic email/recovery token cannot prove this business invitation.
        // This record must still be the sole current invitation of its own type.
        if(await db.InvitacionesAccesoNegocio.AnyAsync(x=>x.IdAcceso==a.IdAcceso&&x.IdInvitacion>i.IdInvitacion
            &&x.FechaUso==null&&x.FechaInvalidacion==null,ct))return null;
        var roles=await(from ur in db.UsuarioRoles.AsNoTracking()join r in db.Roles.AsNoTracking()on ur.IdRol equals r.IdRol
            where ur.IdUsuario==u.IdUsuario select new{ur.Estado,r.Codigo}).ToListAsync(ct);
        if(roles.Any(x=>x.Codigo!=a.Tipo||x.Estado=="ACTIVO"))return null;
        if(a.Tipo=="COMERCIO")
        {
            var rows=await db.ComercioUsuarios.AsNoTracking().Where(x=>x.IdUsuario==u.IdUsuario).Take(2).ToListAsync(ct);
            if(rows.Count!=1||rows[0].Estado!="INACTIVO"||rows[0].IdComercioAliado!=a.IdComercioAliado
                ||rows[0].IdComercioExistente!=f.Comercio!.IdComercioExistente||rows[0].IdEstablecimiento!=a.IdEstablecimiento
                ||rows[0].RolComercio!="ADMIN_COMERCIO"||await db.LibranzaUsuariosEmpresa.AnyAsync(x=>x.IdUsuario==u.IdUsuario,ct))return null;
        }
        else
        {
            var rows=await db.LibranzaUsuariosEmpresa.AsNoTracking().Where(x=>x.IdUsuario==u.IdUsuario).Take(2).ToListAsync(ct);
            if(rows.Count!=1||rows[0].Estado!="INACTIVO"||rows[0].IdConvenio!=a.IdConvenio||rows[0].RolEmpresa!="ADMIN_EMPRESA"
                ||await db.ComercioUsuarios.AnyAsync(x=>x.IdUsuario==u.IdUsuario,ct))return null;
        }
        return(i,a,f,u);
    }
    public async Task<InvitacionNegocioPublicaResponse> ConsultarInvitacionAsync(string? token,CancellationToken ct=default)
    {
        var docs=Documentos();
        // Read-only preview is not an authorization decision. Unknown public
        // tokens never contend the global permission-write lock. Acceptance
        // below repeats every check inside its own serializable transaction.
        if(TokenHash(token) is null)return NoDisponible();
        var x=await CargarInvitacion(token,ct);
        if(x is null)
        {
            var hash=TokenHash(token);
            var used=hash is not null&&await db.InvitacionesAccesoNegocio.AnyAsync(i=>i.TokenHash==hash&&i.FechaUso!=null,ct);
            return NoDisponible(used);
        }
        return new InvitacionNegocioPublicaResponse(true,"VALIDA",x.Value.U.NombreUsuario,x.Value.A.Tipo,x.Value.F.Nombre,
            MensajeEmail.EnmascararDestinatario(x.Value.A.Correo),
            "Confirma este acceso de negocio y crea tu contraseña.",docs.Terminos.DatosPublicos,docs.PoliticaDatos.DatosPublicos);
    }
    public async Task<AceptacionInvitacionNegocioResponse> AceptarInvitacionAsync(AceptarInvitacionNegocioRequest request,string? ip,CancellationToken ct=default)
    {
        ArgumentNullException.ThrowIfNull(request);var docs=Documentos();
        if(!request.AceptaTerminos||!request.AceptaDatos||request.VersionTerminos!=docs.Terminos.DatosPublicos.Version
            ||request.VersionDatos!=docs.PoliticaDatos.DatosPublicos.Version)
            throw new InvalidOperationException("Revisa y acepta los términos y el tratamiento de datos para este acceso.");
        if(request.ClaveNueva!=request.ConfirmacionClaveNueva)throw new InvalidOperationException("Las contraseñas no coinciden.");
        var candidateHash=TokenHash(request.Token);
        if(candidateHash is null||!await db.InvitacionesAccesoNegocio.AsNoTracking().AnyAsync(x=>x.TokenHash==candidateHash
            &&x.FechaUso==null&&x.FechaInvalidacion==null&&x.FechaExpiracion>Ahora,ct))
            throw new InvalidOperationException("El enlace no está disponible. Solicita una nueva invitación a XPAY.");
        return await Tx(async()=>
        {
            var x=await CargarInvitacion(request.Token,ct)
                ??throw new InvalidOperationException("El enlace no está disponible. Solicita una nueva invitación a XPAY.");
            var(i,a,f,u)=x;
            AuthService.ValidarPoliticaClave(request.ClaveNueva??"",u.NombreUsuario);
            var hash=BCrypt.Net.BCrypt.HashPassword(request.ClaveNueva!);var now=Ahora;
            var consumed=await db.InvitacionesAccesoNegocio.Where(t=>t.IdInvitacion==i.IdInvitacion&&t.FechaUso==null
                &&t.FechaInvalidacion==null&&t.FechaExpiracion>now)
                .ExecuteUpdateAsync(s=>s.SetProperty(t=>t.FechaUso,(DateTime?)now),ct);
            if(consumed!=1)throw new InvalidOperationException("El enlace ya fue utilizado. Vuelve a ingresar.");
            db.Usuarios.Attach(u);u.PasswordHash=hash;u.EmailVerificado=true;u.Estado=EstadosUsuario.Activo;
            u.RequiereCambioClave=false;u.IntentosFallidos=0;u.FechaActualizacion=now;
            db.AccesosNegocio.Attach(a);a.Estado="ACTIVO";a.UpdatedAt=now;a.UpdatedByUsuario=i.IdUsuarioSolicitante;
            await EscribirVinculo(a,f,true,i.IdUsuarioSolicitante,ct);
            await CambiarRol(a,true,i.IdUsuarioSolicitante,ct);
            if(f.Pedido is not null){db.ComercioUsuariosSolicitados.Attach(f.Pedido);f.Pedido.Estado="CREADO";f.Pedido.UpdatedAt=now;}
            foreach(var(term,d,action)in new[]{(true,docs.Terminos,AccionTerminos),(false,docs.PoliticaDatos,AccionDatos)})
                db.Auditorias.Add(new(){IdUsuario=u.IdUsuario,IdPersona=u.IdPersona,Modulo=Modulo,Accion=action,
                    Entidad="cuentas_operativas_negocio",IdEntidad=a.IdAcceso.ToString(CultureInfo.InvariantCulture),Resultado="EXITOSO",
                    FechaEvento=now,ValorNuevo=JsonSerializer.Serialize(new{tipoDocumento=term?"TERMINOS_Y_CONDICIONES":"POLITICA_TRATAMIENTO_DATOS",
                        version=d.DatosPublicos.Version,sha256=d.Sha256,canal="INVITACION_OPERADOR_NEGOCIO",proposito="ACCESO_OPERATIVO_NEGOCIO"}),
                    Observacion="Consentimiento para acceso de negocio. No autoriza KYC ni crea una Wallet personal."});
            db.Auditorias.Add(Auditoria(a,u.IdUsuario,AccionAceptar,new{correoConfirmado=true,rol=a.Tipo,aprobacionManual=i.IdUsuarioSolicitante},now));
            await db.InvitacionesAccesoNegocio.Where(t=>t.IdAcceso==a.IdAcceso&&t.IdInvitacion!=i.IdInvitacion
                &&t.FechaUso==null&&t.FechaInvalidacion==null).ExecuteUpdateAsync(s=>s.SetProperty(t=>t.FechaInvalidacion,(DateTime?)now),ct);
            await db.SaveChangesAsync(ct);await VersionSeguridadUsuario.IncrementarAsync(db,u.IdUsuario,ct);
            return new AceptacionInvitacionNegocioResponse(true,"Acceso activado. Inicia sesión con tu usuario y contraseña.");
        },ct);
    }
    private async Task<bool> TieneAceptaciones(AccesoNegocio a,Usuario u,CancellationToken ct)
    {
        var docs=Documentos();
        foreach(var(doc,action)in new[]{(docs.Terminos,AccionTerminos),(docs.PoliticaDatos,AccionDatos)})
        {
            var rows=await db.Auditorias.AsNoTracking().Where(x=>x.IdUsuario==u.IdUsuario&&x.IdPersona==u.IdPersona
                &&x.Modulo==Modulo&&x.Accion==action&&x.Entidad=="cuentas_operativas_negocio"
                &&x.IdEntidad==a.IdAcceso.ToString()&&x.Resultado=="EXITOSO").Select(x=>x.ValorNuevo).ToListAsync(ct);
            var valid=false;
            foreach(var raw in rows)
            {
                try
                {
                    using var json=JsonDocument.Parse(raw??"");var e=json.RootElement;
                    if(e.GetProperty("version").GetString()==doc.DatosPublicos.Version&&e.GetProperty("sha256").GetString()==doc.Sha256
                        &&e.GetProperty("proposito").GetString()=="ACCESO_OPERATIVO_NEGOCIO"){valid=true;break;}
                }
                catch(Exception ex)when(ex is JsonException or KeyNotFoundException or InvalidOperationException){ }
            }
            if(!valid)return false;
        }
        return true;
    }
}
