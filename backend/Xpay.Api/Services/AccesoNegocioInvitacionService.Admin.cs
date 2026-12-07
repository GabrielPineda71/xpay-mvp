using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

public sealed partial class AccesoNegocioInvitacionService
{
    public async Task<AccesoNegocioAdminResponse> ConsultarComercioAsync(long ally,long request,long actor,CancellationToken ct=default)
    {
        await Actor(actor,ct);
        return await Tx(async()=>{var unit=await Actor(actor,ct);var f=await Comercio(ally,request,unit,ct);return await Estado(f,await AccesoComercio(ally,request,ct),ct);},ct);
    }
    public async Task<AccesosEmpresaResponse> ConsultarEmpresaAsync(long convenio,long actor,CancellationToken ct=default)
    {
        await Actor(actor,ct);
        return await Tx(async()=>
        {
            var unit=await Actor(actor,ct);var f=await Empresa(convenio,unit,null,null,ct);
            var context=await Estado(f,null,ct);
            var rows=await db.AccesosNegocio.AsNoTracking().Where(x=>x.Tipo=="EMPRESA"&&x.IdConvenio==convenio).OrderBy(x=>x.IdAcceso).ToListAsync(ct);
            var result=new List<AccesoNegocioAdminResponse>();
            foreach(var a in rows)result.Add(await Estado(await ParaAcceso(a,unit,ct),a,ct));
            return new AccesosEmpresaResponse("EMPRESA",convenio,f.Nombre,context.Revision,context.PuedeInvitar,result);
        },ct);
    }
    public async Task<AccesoNegocioAdminResponse> ConsultarAccesoEmpresaAsync(long convenio,long access,long actor,CancellationToken ct=default)
    {
        await Actor(actor,ct);
        return await Tx(async()=>{var unit=await Actor(actor,ct);var a=await AccesoEmpresa(convenio,access,ct);return await Estado(await ParaAcceso(a,unit,ct),a,ct);},ct);
    }
    public async Task<AccesoNegocioAdminResponse> InvitarComercioAsync(long ally,long request,long actor,InvitarAdministradorComercioRequest body,CancellationToken ct=default)
    {
        ArgumentNullException.ThrowIfNull(body);ExigirCorreoDisponible();await Actor(actor,ct);
        Emision? emission=null;
        await Tx(async()=>
        {
            var unit=await Actor(actor,ct);var f=await Comercio(ally,request,unit,ct);var a=await AccesoComercio(ally,request,ct);
            var name=NormalizarUsuario(body.NombreUsuario,ambiente);
            if(a is not null)
            {
                var current=await Estado(f,a,ct);
                if(current.Usuario!=name||current.Estado=="REQUIERE_REVISION")throw new InvalidOperationException("La solicitud ya tiene otro acceso. Revisa el estado antes de continuar.");
                return true; // lost response: never reissue or resend automatically
            }
            var preview=await Estado(f,null,ct);
            if(!preview.PuedeInvitar||!RevisionValida(preview.Revision,body.Revision))
                throw new InvalidOperationException("La solicitud cambió. Consulta y revisa nuevamente antes de invitar.");
            emission=await Crear(f,name,actor,ct);return true;
        },ct);
        if(emission is not null)await Enviar(emission,ct);
        return await ConsultarComercioAsync(ally,request,actor,ct);
    }
    public async Task<AccesoNegocioAdminResponse> InvitarEmpresaAsync(long convenio,long actor,InvitarAdministradorEmpresaRequest body,CancellationToken ct=default)
    {
        ArgumentNullException.ThrowIfNull(body);ExigirCorreoDisponible();await Actor(actor,ct);
        var name=NormalizarUsuario(body.NombreUsuario,ambiente);var email=Correo(body.Correo);var names=Nombres(body.Nombres);
        Emision? emission=null;long access=0;
        await Tx(async()=>
        {
            var unit=await Actor(actor,ct);var f=await Empresa(convenio,unit,email,names,ct);
            var existing=await(from a in db.AccesosNegocio.AsNoTracking()join u in db.Usuarios.AsNoTracking()on a.IdUsuario equals u.IdUsuario
                where a.Tipo=="EMPRESA"&&a.IdConvenio==convenio&&u.NombreUsuario==name select a).SingleOrDefaultAsync(ct);
            if(existing is not null)
            {
                var current=await Estado(await ParaAcceso(existing,unit,ct),existing,ct);
                if(existing.Correo!=email||current.Nombres!=names||current.Estado=="REQUIERE_REVISION")
                    throw new InvalidOperationException("Ese nombre de usuario ya tiene otro acceso. Revisa los datos.");
                access=existing.IdAcceso;return true;
            }
            var preview=await Estado(await Empresa(convenio,unit,null,null,ct),null,ct);
            if(!preview.PuedeInvitar||!RevisionValida(preview.Revision,body.Revision))
                throw new InvalidOperationException("El convenio cambió. Consulta y revisa nuevamente antes de invitar.");
            emission=await Crear(f,name,actor,ct);
            access=await db.InvitacionesAccesoNegocio.Where(x=>x.IdInvitacion==emission.Invitacion).Select(x=>x.IdAcceso).SingleAsync(ct);
            return true;
        },ct);
        if(emission is not null)await Enviar(emission,ct);
        return await ConsultarAccesoEmpresaAsync(convenio,access,actor,ct);
    }
    private async Task<Emision> Crear(Fuente f,string username,long actor,CancellationToken ct)
    {
        _=await ValidarFuente(f,true,ct);var email=Correo(f.Correo);var names=Nombres(f.Nombres);
        if(await db.Usuarios.AnyAsync(u=>u.NombreUsuario==username,ct))
            throw new InvalidOperationException("Ese nombre de usuario ya existe. Usa otro para el acceso del negocio.");
        if(f.Pedido?.IdUsuario is not null)throw new InvalidOperationException("La solicitud ya tiene una cuenta que XPAY debe revisar.");
        // A separate person prevents a shared email from adopting a customer's
        // identity, personal Wallet, documents, KYC state or authorizations.
        var now=Ahora;var person=new Persona{IdUnidadNegocio=f.Unidad,Email=email,PrimerNombre=names,Celular="",
            Estado="ACTIVA",FechaCreacion=now};
        db.Personas.Add(person);await db.SaveChangesAsync(ct);
        var user=new Usuario{IdPersona=person.IdPersona,NombreUsuario=username,
            PasswordHash=BCrypt.Net.BCrypt.HashPassword(Convert.ToBase64String(RandomNumberGenerator.GetBytes(48))),
            Estado=EstadosUsuario.PendienteVerificacion,EmailVerificado=false,EstadoKycActual="NO_INICIADO",FechaCreacion=now};
        db.Usuarios.Add(user);await db.SaveChangesAsync(ct);
        var a=new AccesoNegocio{IdUsuario=user.IdUsuario,Tipo=f.Tipo,IdComercioAliado=f.Ally,IdSolicitudUsuarioComercio=f.Solicitud,
            IdEstablecimiento=f.Sede,IdConvenio=f.Convenio,Correo=email,Estado="PENDIENTE_CORREO",CreatedAt=now,CreatedByUsuario=actor};
        db.AccesosNegocio.Add(a);await db.SaveChangesAsync(ct);
        await EscribirVinculo(a,f,false,actor,ct);
        if(f.Pedido is not null)
        {
            db.ComercioUsuariosSolicitados.Attach(f.Pedido);f.Pedido.IdUsuario=user.IdUsuario;f.Pedido.UpdatedAt=now;
        }
        db.Auditorias.Add(Auditoria(a,actor,AccionInvitar,new{tipo=f.Tipo,rol=f.Tipo=="COMERCIO"?"ADMIN_COMERCIO":"ADMIN_EMPRESA",aprobacionManual=true},now));
        await db.SaveChangesAsync(ct);
        return await Emitir(a,f,actor,ct);
    }
    private async Task<Emision> Emitir(AccesoNegocio a,Fuente f,long actor,CancellationToken ct)
    {
        var now=Ahora;
        if(await db.InvitacionesAccesoNegocio.CountAsync(x=>x.IdAcceso==a.IdAcceso&&x.FechaCreacion>now.AddHours(-1),ct)>=3)
            throw new InvalidOperationException("Ya se enviaron tres invitaciones en una hora. Intenta más tarde.");
        var scope=await ValidarFuente(f,true,ct);
        await db.InvitacionesAccesoNegocio.Where(x=>x.IdAcceso==a.IdAcceso&&x.FechaUso==null&&x.FechaInvalidacion==null)
            .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.FechaInvalidacion,(DateTime?)now),ct);
        var token=TokenNuevo();var invite=new InvitacionAccesoNegocio{IdAcceso=a.IdAcceso,TokenHash=TokenHash(token)!,
            EmailDestino=a.Correo,FechaCreacion=now,FechaExpiracion=now+Vigencia,EstadoEnvio="PENDIENTE",
            RevisionScope=scope,IdUsuarioSolicitante=actor};
        db.InvitacionesAccesoNegocio.Add(invite);await db.SaveChangesAsync(ct);
        return new(invite.IdInvitacion,token,a.Correo,f.Nombre,invite.FechaExpiracion);
    }
    private async Task Enviar(Emision emission,CancellationToken ct)
    {
        var status="ENVIADO";
        try
        {
            // Plain text message. Names are never interpreted as HTML. The token
            // is in a fragment, absent from webserver access URLs and admin DTOs.
            var link=Frontend()+RutaAceptacion+"#token="+emission.Token;
            await emailSender.EnviarAsync(new(emission.Correo,"Activa tu acceso de negocio en XPAY",
                "XPAY te invita a administrar "+emission.Negocio+".\n\nConfirma tu correo y crea tu contraseña:\n"+link+
                "\n\nEnlace de un solo uso. Vence "+emission.Expira.ToString("yyyy-MM-dd HH:mm",CultureInfo.InvariantCulture)+
                " UTC.\nEste acceso pertenece al negocio y no crea una Wallet personal ni un crédito.\nSi no reconoces esta invitación, ignórala."),ct);
        }
        catch(OperationCanceledException){status="INCIERTO";logger.LogWarning("Resultado de envío de invitación de negocio incierto.");}
        catch(Exception ex){status="ERROR";logger.LogWarning("No se confirmó el envío de invitación de negocio ({Tipo}).",ex.GetType().Name);}
        try
        {
            await db.InvitacionesAccesoNegocio.Where(x=>x.IdInvitacion==emission.Invitacion&&x.EstadoEnvio=="PENDIENTE")
                .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.EstadoEnvio,status),CancellationToken.None);
        }
        catch(Exception ex)when(ex is not OperationCanceledException)
        {logger.LogWarning("No se confirmó el estado de envío de invitación ({Tipo}).",ex.GetType().Name);}
    }
    public Task<AccesoNegocioAdminResponse> AccionComercioAsync(long ally,long request,long actor,string action,RevisionAccesoNegocioRequest body,CancellationToken ct=default)
        =>Accion(async(unit,c)=>{var f=await Comercio(ally,request,unit,c);var a=await AccesoComercio(ally,request,c)??throw new KeyNotFoundException();return(f,a);},actor,action,body,ct);
    public Task<AccesoNegocioAdminResponse> AccionEmpresaAsync(long convenio,long access,long actor,string action,RevisionAccesoNegocioRequest body,CancellationToken ct=default)
        =>Accion(async(unit,c)=>{var a=await AccesoEmpresa(convenio,access,c);return(await ParaAcceso(a,unit,c),a);},actor,action,body,ct);
    private async Task<AccesoNegocioAdminResponse> Accion(Func<long,CancellationToken,Task<(Fuente F,AccesoNegocio A)>> load,
        long actor,string action,RevisionAccesoNegocioRequest body,CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(body);
        if(action is not("reenviar"or"desactivar"or"reactivar"))throw new InvalidOperationException("Acción inválida.");
        if(action=="reenviar")ExigirCorreoDisponible();
        await Actor(actor,ct);Emision? emission=null;long access=0;
        await Tx(async()=>
        {
            var unit=await Actor(actor,ct);var(f,a)=await load(unit,ct);access=a.IdAcceso;var preview=await Estado(f,a,ct);
            if(action=="desactivar"&&a.Estado=="INACTIVO"||action=="reactivar"&&a.Estado!="INACTIVO")return true;
            if(!RevisionValida(preview.Revision,body.Revision))throw new InvalidOperationException("El acceso cambió. Consulta y revisa nuevamente.");
            if(action=="reenviar")
            {
                if(!preview.PuedeReenviar)throw new InvalidOperationException("Este acceso no permite reenviar la invitación.");
                emission=await Emitir(a,f,actor,ct);return true;
            }
            var user=await db.Usuarios.SingleAsync(x=>x.IdUsuario==a.IdUsuario,ct);
            if(action=="desactivar")
            {
                db.AccesosNegocio.Attach(a);a.Estado="INACTIVO";a.UpdatedAt=Ahora;a.UpdatedByUsuario=actor;
                user.Estado=EstadosUsuario.Inactivo;user.FechaActualizacion=Ahora;
                await EscribirVinculo(a,f,false,actor,ct,soloRetirar:true);await CambiarRol(a,false,actor,ct);
                await db.InvitacionesAccesoNegocio.Where(x=>x.IdAcceso==a.IdAcceso&&x.FechaUso==null&&x.FechaInvalidacion==null)
                    .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.FechaInvalidacion,(DateTime?)Ahora),ct);
                if(f.Pedido is not null){db.ComercioUsuariosSolicitados.Attach(f.Pedido);f.Pedido.Estado="INACTIVO";f.Pedido.UpdatedAt=Ahora;}
                db.Auditorias.Add(Auditoria(a,actor,AccionDesactivar,new{accesoRetirado=true},Ahora));
            }
            else
            {
                if(!preview.PuedeReactivar)throw new InvalidOperationException("Revisa el negocio antes de reactivar.");
                _=await ValidarFuente(f,true,ct);
                var confirmed=user.EmailVerificado&&await TieneAceptaciones(a,user,ct);
                db.AccesosNegocio.Attach(a);a.Estado=confirmed?"ACTIVO":"PENDIENTE_CORREO";a.UpdatedAt=Ahora;a.UpdatedByUsuario=actor;
                user.Estado=confirmed?EstadosUsuario.Activo:EstadosUsuario.PendienteVerificacion;user.FechaActualizacion=Ahora;
                await EscribirVinculo(a,f,confirmed,actor,ct);await CambiarRol(a,confirmed,actor,ct);
                if(f.Pedido is not null){db.ComercioUsuariosSolicitados.Attach(f.Pedido);f.Pedido.Estado=confirmed?"CREADO":"PENDIENTE_CREACION";f.Pedido.UpdatedAt=Ahora;}
                db.Auditorias.Add(Auditoria(a,actor,AccionReactivar,new{correoConfirmado=confirmed},Ahora));
                if(!confirmed){ExigirCorreoDisponible();emission=await Emitir(a,f,actor,ct);}
            }
            await db.SaveChangesAsync(ct);await VersionSeguridadUsuario.IncrementarAsync(db,a.IdUsuario,ct);return true;
        },ct);
        if(emission is not null)await Enviar(emission,ct);
        var current=await db.AccesosNegocio.AsNoTracking().SingleAsync(x=>x.IdAcceso==access,ct);
        return current.Tipo=="COMERCIO"
            ?await ConsultarComercioAsync(current.IdComercioAliado!.Value,current.IdSolicitudUsuarioComercio!.Value,actor,ct)
            :await ConsultarAccesoEmpresaAsync(current.IdConvenio!.Value,access,actor,ct);
    }
    private async Task EscribirVinculo(AccesoNegocio a,Fuente f,bool active,long actor,CancellationToken ct,bool soloRetirar=false)
    {
        var now=Ahora;var state=active?"ACTIVO":"INACTIVO";
        if(a.Tipo=="COMERCIO")
        {
            if(soloRetirar)
            {
                // Removing access does not depend on a still-valid contract or
                // pointer, and never creates or repairs a missing binding.
                await db.ComercioUsuarios.Where(x=>x.IdUsuario==a.IdUsuario).ExecuteUpdateAsync(s=>s
                    .SetProperty(x=>x.Estado,"INACTIVO").SetProperty(x=>x.UpdatedAt,(DateTime?)now).SetProperty(x=>x.UpdatedByUsuario,(long?)actor),ct);
                return;
            }
            var rows=await db.ComercioUsuarios.Where(x=>x.IdUsuario==a.IdUsuario).Take(2).ToListAsync(ct);
            if(rows.Count>1||rows.Count==1&&(rows[0].IdComercioAliado!=a.IdComercioAliado||rows[0].IdEstablecimiento!=a.IdEstablecimiento
                ||rows[0].IdComercioExistente!=f.Comercio!.IdComercioExistente||rows[0].RolComercio!="ADMIN_COMERCIO"))
                throw new InvalidOperationException("La vinculación del administrador requiere revisión de XPAY.");
            if(rows.Count==0)
                db.ComercioUsuarios.Add(new(){IdUsuario=a.IdUsuario,IdComercioAliado=a.IdComercioAliado!.Value,
                    IdComercioExistente=f.Comercio!.IdComercioExistente,IdEstablecimiento=a.IdEstablecimiento,
                    RolComercio="ADMIN_COMERCIO",Estado=state,CreatedAt=now,CreatedByUsuario=actor});
            else{rows[0].Estado=state;rows[0].UpdatedAt=now;rows[0].UpdatedByUsuario=actor;}
        }
        else
        {
            if(soloRetirar)
            {
                await db.LibranzaUsuariosEmpresa.Where(x=>x.IdUsuario==a.IdUsuario).ExecuteUpdateAsync(s=>s
                    .SetProperty(x=>x.Estado,"INACTIVO").SetProperty(x=>x.UpdatedAt,(DateTime?)now).SetProperty(x=>x.UpdatedByUsuario,(long?)actor),ct);
                return;
            }
            var rows=await db.LibranzaUsuariosEmpresa.Where(x=>x.IdUsuario==a.IdUsuario).Take(2).ToListAsync(ct);
            if(rows.Count>1||rows.Count==1&&(rows[0].IdConvenio!=a.IdConvenio||rows[0].RolEmpresa!="ADMIN_EMPRESA"))
                throw new InvalidOperationException("La vinculación del administrador requiere revisión de XPAY.");
            if(rows.Count==0)db.LibranzaUsuariosEmpresa.Add(new(){IdUsuario=a.IdUsuario,IdConvenio=a.IdConvenio!.Value,
                RolEmpresa="ADMIN_EMPRESA",Estado=state,CreatedAt=now,CreatedByUsuario=actor});
            else{rows[0].Estado=state;rows[0].UpdatedAt=now;rows[0].UpdatedByUsuario=actor;}
        }
    }
    private async Task CambiarRol(AccesoNegocio a,bool active,long actor,CancellationToken ct)
    {
        var role=await db.Roles.SingleOrDefaultAsync(x=>x.Codigo==a.Tipo&&(!active||x.Estado=="ACTIVO"),ct);
        if(role is null)
        {
            if(!active)return;
            throw new InvalidOperationException("El perfil de negocio no está disponible.");
        }
        var all=await db.UsuarioRoles.Where(x=>x.IdUsuario==a.IdUsuario).ToListAsync(ct);
        if(active&&all.Any(x=>x.IdRol!=role.IdRol))throw new InvalidOperationException("El acceso tiene perfiles incompatibles que XPAY debe revisar.");
        var row=all.SingleOrDefault(x=>x.IdRol==role.IdRol);
        if(row is null)
        {
            if(!active)return;
            row=new(){IdUsuario=a.IdUsuario,IdRol=role.IdRol};db.UsuarioRoles.Add(row);
        }
        row.Estado=active?"ACTIVO":"INACTIVO";
        if(active){row.FechaAsignacion=Ahora;row.AsignadoPor=actor;row.FechaRevocacion=null;row.RevocadoPor=null;}
        else{row.FechaRevocacion=Ahora;row.RevocadoPor=actor;}
        row.Observacion="Acceso operativo del negocio aprobado por XPAY.";
    }
    private static Auditoria Auditoria(AccesoNegocio a,long actor,string action,object data,DateTime now) =>
        new(){IdUsuario=actor,Modulo=Modulo,Accion=action,Entidad="cuentas_operativas_negocio",
            IdEntidad=a.IdAcceso.ToString(CultureInfo.InvariantCulture),Resultado="EXITOSO",FechaEvento=now,
            ValorNuevo=JsonSerializer.Serialize(data),Observacion="Acceso operativo de negocio; sin Wallet personal, crédito ni autorización biométrica."};
}
