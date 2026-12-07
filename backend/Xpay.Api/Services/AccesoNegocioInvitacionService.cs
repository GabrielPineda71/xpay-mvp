using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

// Dedicated operational accounts. No personal registration marker, personal
// Wallet, KYC assertion, credit, payment or user-provided role is ever created.
public sealed partial class AccesoNegocioInvitacionService(
    XpayDbContext db, IConfiguration config, IEmailSender emailSender,
    IAmbienteXpay ambiente, TimeProvider reloj, ILogger<AccesoNegocioInvitacionService> logger)
{
    public const string Modulo = "ACCESOS_NEGOCIO";
    public const string AccionInvitar = "INVITAR_OPERADOR";
    public const string AccionAceptar = "ACTIVAR_OPERADOR";
    public const string AccionDesactivar = "DESACTIVAR_OPERADOR";
    public const string AccionReactivar = "REACTIVAR_OPERADOR";
    internal const string AccionTerminos = "ACEPTAR_TERMINOS_OPERADOR";
    internal const string AccionDatos = "AUTORIZAR_DATOS_OPERADOR";
    internal const string RutaAceptacion = "/activar-acceso-negocio";
    internal static readonly TimeSpan Vigencia = TimeSpan.FromHours(24);

    private sealed record Fuente(string Tipo,long Unidad,string Nombre,string Correo,string Nombres,
        long? Ally,long? Solicitud,long? Sede,string? NombreSede,long? Convenio,
        ComercioAliado? Comercio,ComercioUsuarioSolicitado? Pedido,LibranzaEmpresaConvenio? Empresa);
    private sealed record Emision(long Invitacion,string Token,string Correo,string Negocio,DateTime Expira)
    { public override string ToString() => "Emision { Token = ***, Correo = *** }"; }
    private DateTime Ahora => reloj.GetUtcNow().UtcDateTime;
    internal static string HashRevision(object value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value)))).ToLowerInvariant();
    internal static bool RevisionValida(string expected,string? actual) =>
        actual is {Length:64} && string.Equals(expected,actual,StringComparison.Ordinal);

    internal static string NormalizarUsuario(string? value,IAmbienteXpay ambiente)
    {
        var name=NombreUsuarioReservado.Normalizar(value);
        if (!Regex.IsMatch(name,@"\A[a-z0-9][a-z0-9._-]{2,99}\z",RegexOptions.CultureInvariant)
            || !NombreUsuarioReservado.PermiteCrear(name,ambiente))
            throw new InvalidOperationException("Usa un nombre de usuario de 3 a 100 caracteres: letras, números, punto, guion o guion bajo.");
        return name;
    }
    private static string Correo(string? value) => EmailNormalizador.TryNormalizar(value,out var result)
        ? result : throw new InvalidOperationException("Registra un correo electrónico válido para este acceso.");
    private static string Nombres(string? value)
    {
        var name=value?.Trim()??"";
        if(name.Length is <1 or >100 || name.Any(char.IsControl))
            throw new InvalidOperationException("Registra el nombre del administrador, con máximo 100 caracteres.");
        return name;
    }
    private string Frontend()
    {
        if(!Uri.TryCreate(config[PlantillasEmailIdentidad.ClaveUrlFrontend],UriKind.Absolute,out var u)
            ||u.Scheme!="https"||!u.IsDefaultPort||u.UserInfo.Length!=0||u.AbsolutePath!="/"||u.Query.Length!=0||u.Fragment.Length!=0
            || ambiente.EsProductivo&&u.Host!="app.xpaycol.com")
            throw new AccesoNegocioNoDisponibleException();
        return u.GetLeftPart(UriPartial.Authority);
    }
    private DocumentosRegistroPublico Documentos()
    {
        var origin=Frontend();var docs=DocumentosRegistroPublico.Desde(config);
        if(docs is null)throw new AccesoNegocioNoDisponibleException();
        foreach(var (d,file,sha) in new[]{
            (docs.Terminos,"terminos.pdf",PreparacionWalletConfiguracion.TerminosSha256),
            (docs.PoliticaDatos,"politica.pdf",PreparacionWalletConfiguracion.PoliticaDatosSha256)})
            if(d.DatosPublicos.Version!=PreparacionWalletConfiguracion.Version||d.Sha256!=sha
                ||d.DatosPublicos.Fecha.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)!=PreparacionWalletConfiguracion.Fecha
                ||d.DatosPublicos.Url!=origin+"/legal/v1.3/"+file)throw new AccesoNegocioNoDisponibleException();
        return docs;
    }
    private void ExigirCorreoDisponible()
    {
        _=Documentos();
        if(emailSender is EmailSenderNoConfigurado || ambiente.EsProductivo&&emailSender is not EmailSenderAcs)
            throw new AccesoNegocioNoDisponibleException();
    }
    private async Task<T> Tx<T>(Func<Task<T>> action,CancellationToken ct)
    {
        if(db.Database.CurrentTransaction is not null)throw new InvalidOperationException("La operación requiere su propia transacción.");
        await using var tx=await db.Database.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        try
        {
            if(await AppLockHelper.AdquirirAsync(db,SeguridadAccesoNegocio.ClaveLock,ct)<0)
                throw new InvalidOperationException("Hay otra revisión en curso. Consulta el estado antes de repetir.");
            var result=await action();await tx.CommitAsync(ct);db.ChangeTracker.Clear();return result;
        }
        catch{db.ChangeTracker.Clear();throw;}
    }
    private async Task<long> Actor(long actor,CancellationToken ct)
    {
        var x=await(from u in db.Usuarios.AsNoTracking() join p in db.Personas.AsNoTracking() on u.IdPersona equals p.IdPersona
            where u.IdUsuario==actor select new{u.Estado,u.FechaBloqueo,u.RequiereCambioClave,p.IdUnidadNegocio,PersonaEstado=p.Estado}).SingleOrDefaultAsync(ct);
        if(actor<=0||x is null||x.Estado!="ACTIVO"||x.FechaBloqueo.HasValue||x.RequiereCambioClave||x.PersonaEstado!="ACTIVA"
            ||await db.AccesosNegocio.AnyAsync(a=>a.IdUsuario==actor,ct)
            ||await RegistroPublicoService.EsCuentaLimitadaAsync(db,actor))throw new UnauthorizedAccessException();
        var roles=await(from ur in db.UsuarioRoles.AsNoTracking() join r in db.Roles.AsNoTracking() on ur.IdRol equals r.IdRol
            where ur.IdUsuario==actor&&ur.Estado=="ACTIVO"&&r.Estado=="ACTIVO"select r.Codigo).ToListAsync(ct);
        if(roles.Any(r=>string.Equals(r.Trim(),"CONSULTA_CONTABLE_XPAY",StringComparison.OrdinalIgnoreCase))
            ||!roles.Any(r=>r is "ADMIN_XPAY" or "SUPERUSUARIO"))throw new UnauthorizedAccessException();
        var unit=await db.Database.SqlQueryRaw<long>("SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE codigo='XPAY_COL' AND estado='ACTIVA'").SingleOrDefaultAsync(ct);
        if(unit<=0||unit!=x.IdUnidadNegocio)throw new UnauthorizedAccessException();
        return unit;
    }
    private async Task<Fuente> Comercio(long ally,long request,long unit,CancellationToken ct)
    {
        var a=await db.ComerciosAliados.AsNoTracking().SingleOrDefaultAsync(x=>x.IdComercioAliado==ally,ct)??throw new KeyNotFoundException();
        var s=await db.ComercioUsuariosSolicitados.AsNoTracking().SingleOrDefaultAsync(x=>x.IdUsuarioSolicitado==request&&x.IdComercioAliado==ally,ct)
            ??throw new KeyNotFoundException();
        var site=s.IdEstablecimiento.HasValue?await db.ComercioEstablecimientos.AsNoTracking()
            .SingleOrDefaultAsync(x=>x.IdEstablecimiento==s.IdEstablecimiento,ct):null;
        return new("COMERCIO",unit,a.NombreComercial,s.Correo??"",s.Nombres,ally,request,s.IdEstablecimiento,site?.NombreEstablecimiento,null,a,s,null);
    }
    private async Task<Fuente> Empresa(long convenio,long unit,string? email,string? names,CancellationToken ct)
    {
        var a=await db.LibranzaEmpresasConvenio.AsNoTracking().SingleOrDefaultAsync(x=>x.IdConvenio==convenio,ct)??throw new KeyNotFoundException();
        return new("EMPRESA",unit,a.NombreEmpresa,email??"",names??"",null,null,null,null,convenio,null,null,a);
    }
    private async Task<Fuente> ParaAcceso(AccesoNegocio a,long unit,CancellationToken ct)
    {
        if(a.Tipo=="COMERCIO"&&a.IdComercioAliado.HasValue&&a.IdSolicitudUsuarioComercio.HasValue)
            return await Comercio(a.IdComercioAliado.Value,a.IdSolicitudUsuarioComercio.Value,unit,ct);
        if(a.Tipo=="EMPRESA"&&a.IdConvenio.HasValue)
        {
            var name=await(from u in db.Usuarios.AsNoTracking()join p in db.Personas.AsNoTracking()on u.IdPersona equals p.IdPersona
                where u.IdUsuario==a.IdUsuario select p.PrimerNombre).SingleOrDefaultAsync(ct);
            return await Empresa(a.IdConvenio.Value,unit,a.Correo,name,ct);
        }
        throw new InvalidOperationException("El acceso requiere revisión de XPAY.");
    }
    private async Task<string> ValidarFuente(Fuente f,bool conContacto,CancellationToken ct)
    {
        var today=DateOnly.FromDateTime(ColombiaTime.DesdeUtc(Ahora));
        if(f.Tipo=="COMERCIO")
        {
            var a=f.Comercio!;var r=f.Pedido!;
            if(r.RolSolicitado!="ADMIN_COMERCIO"||r.Estado is not("PENDIENTE_CREACION"or"CREADO"or"INACTIVO"))
                throw new InvalidOperationException("Esta solicitud requiere revisión de XPAY.");
            ComercioHabilitacionOperativaService.ValidarConvenio(a,today);
            var m=await db.Comercios.AsNoTracking().SingleOrDefaultAsync(x=>x.IdComercio==a.IdComercioExistente,ct);
            if(m is null||m.Estado!="ACTIVO"||m.IdUnidadNegocio!=f.Unidad||m.IdWalletComercio is not long w
                ||ComercioHabilitacionOperativaService.NormalizarNit(m.Nit)!=ComercioHabilitacionOperativaService.NormalizarNit(a.Nit)
                ||await db.ComerciosAliados.AnyAsync(x=>x.IdComercioAliado!=a.IdComercioAliado&&x.IdComercioExistente==m.IdComercio,ct))
                throw new InvalidOperationException("Revisa primero la Wallet y el convenio del comercio.");
            var wallets=await db.Wallets.AsNoTracking().Where(x=>x.IdComercio==m.IdComercio).Take(2).ToListAsync(ct);
            if(wallets.Count!=1||wallets[0].IdWallet!=w||wallets[0].TipoWallet!="COMERCIO"||wallets[0].Estado!="ACTIVA"
                ||wallets[0].IdPersona.HasValue||wallets[0].IdUnidadNegocio!=f.Unidad
                ||!await db.WalletSaldos.AnyAsync(x=>x.IdWallet==w&&x.SaldoDisponible>=0&&x.SaldoRetenido>=0&&x.SaldoTransito>=0&&x.SaldoContingencia>=0,ct))
                throw new InvalidOperationException("La Wallet del comercio requiere revisión de XPAY.");
            if(f.Sede.HasValue&&!await db.ComercioEstablecimientos.AnyAsync(x=>x.IdEstablecimiento==f.Sede&&x.IdComercioAliado==f.Ally&&x.Estado=="ACTIVO",ct))
                throw new InvalidOperationException("La sede debe estar activa y pertenecer al comercio.");
            if(conContacto){_=Correo(f.Correo);_=Nombres(f.Nombres);}
            return HashRevision(new{f.Tipo,f.Unidad,f.Ally,f.Solicitud,f.Sede,f.NombreSede,f.Nombre,email=conContacto?Correo(f.Correo):null,
                names=conContacto?Nombres(f.Nombres):null,a.Nit,allyState=a.Estado,a.FechaInicioConvenio,a.FechaFinConvenio,m.IdComercio,w,merchantState=m.Estado});
        }
        var e=f.Empresa!;
        if(e.Estado!="ACTIVO"||DateOnly.FromDateTime(e.FechaInicio)>today||e.FechaFin.HasValue&&DateOnly.FromDateTime(e.FechaFin.Value)<today)
            throw new InvalidOperationException("El convenio de la empresa debe estar activo y vigente.");
        if(conContacto){_=Correo(f.Correo);_=Nombres(f.Nombres);}
        return HashRevision(new{f.Tipo,f.Unidad,f.Convenio,f.Nombre,e.Nit,e.Estado,e.FechaInicio,e.FechaFin,
            email=conContacto?Correo(f.Correo):null,names=conContacto?Nombres(f.Nombres):null});
    }
    private async Task<AccesoNegocio?> AccesoComercio(long ally,long request,CancellationToken ct)
        =>await db.AccesosNegocio.AsNoTracking().SingleOrDefaultAsync(x=>x.Tipo=="COMERCIO"&&x.IdComercioAliado==ally&&x.IdSolicitudUsuarioComercio==request,ct);
    private async Task<AccesoNegocio> AccesoEmpresa(long convenio,long access,CancellationToken ct)
        =>await db.AccesosNegocio.AsNoTracking().SingleOrDefaultAsync(x=>x.IdAcceso==access&&x.Tipo=="EMPRESA"&&x.IdConvenio==convenio,ct)
            ??throw new KeyNotFoundException();
    private async Task<AccesoNegocioAdminResponse> Estado(Fuente f,AccesoNegocio? a,CancellationToken ct)
    {
        var invalid=false;string message="";
        try{_=await ValidarFuente(f,a is not null||f.Tipo=="COMERCIO",ct);}
        catch(InvalidOperationException ex){invalid=true;message=ex.Message;}
        Usuario? u=a is null?null:await db.Usuarios.AsNoTracking().SingleOrDefaultAsync(x=>x.IdUsuario==a.IdUsuario,ct);
        var invite=a is null?null:await db.InvitacionesAccesoNegocio.AsNoTracking().Where(x=>x.IdAcceso==a.IdAcceso).OrderByDescending(x=>x.IdInvitacion).FirstOrDefaultAsync(ct);
        if(a is not null)
        {
            var person=u is null?null:await db.Personas.AsNoTracking().SingleOrDefaultAsync(x=>x.IdPersona==u.IdPersona,ct);
            if(u is null||person is null||person.IdUnidadNegocio!=f.Unidad||person.Estado!="ACTIVA"||u.FechaBloqueo.HasValue
                ||!EmailNormalizador.TryNormalizar(person.Email,out var email)||email!=a.Correo
                ||!EmailNormalizador.TryNormalizar(f.Correo,out var original)||original!=a.Correo
                ||f.Tipo=="COMERCIO"&&f.Pedido!.IdUsuario!=a.IdUsuario)
            {invalid=true;message="El acceso requiere revisión de XPAY.";}
            if(a.Estado=="ACTIVO")
            {
                try{_=await SeguridadAccesoNegocio.ValidarIngresoAsync(db,a.IdUsuario,ct);}
                catch(CredencialesInvalidasException){invalid=true;message="El acceso requiere revisión de XPAY.";}
            }
        }
        else if(f.Tipo=="COMERCIO"&&f.Pedido!.IdUsuario.HasValue)
        {invalid=true;message="La solicitud ya tiene una cuenta previa que XPAY debe revisar.";}
        // A completed revocation is authoritative even when the business later
        // needs review. It never grants reactivation while its source is invalid.
        var state=a?.Estado=="INACTIVO"?"INACTIVO":invalid?"REQUIERE_REVISION":a?.Estado??"SIN_CUENTA";
        if(message.Length==0)message=state switch{
            "SIN_CUENTA"=>"Revisa los datos y envía la invitación para crear un acceso de negocio.",
            "PENDIENTE_CORREO"=>"Invitación enviada: falta que el administrador confirme el correo y cree su contraseña.",
            "ACTIVO"=>"Acceso al negocio activo. El administrador puede ingresar con su usuario.",
            "INACTIVO"=>"Acceso al negocio desactivado.",_=>"Revisa este acceso con XPAY."};
        if(state=="PENDIENTE_CORREO"&&invite?.EstadoEnvio is "ERROR" or "INCIERTO")
            message="Acceso creado. No se confirmó el envío del correo; puedes solicitar un reenvío de la invitación.";
        else if(state=="PENDIENTE_CORREO"&&invite?.EstadoEnvio=="PENDIENTE")
            message="Invitación creada. Estamos confirmando el envío del correo.";
        var puedeReenviar=!invalid&&a?.Estado=="PENDIENTE_CORREO"
            &&await db.InvitacionesAccesoNegocio.CountAsync(x=>x.IdAcceso==a.IdAcceso&&x.FechaCreacion>Ahora.AddHours(-1),ct)<3;
        var revision=HashRevision(new{f.Tipo,f.Ally,f.Solicitud,f.Convenio,f.Nombre,f.Correo,f.Nombres,f.Sede,
            a?.IdAcceso,accessState=a?.Estado,a?.UpdatedAt,userId=u?.IdUsuario,u?.VersionSeguridad,u?.Estado,u?.EmailVerificado,
            invitationId=invite?.IdInvitacion,invite?.FechaCreacion,invite?.FechaUso,invite?.FechaInvalidacion,invite?.EstadoEnvio,
            source=invalid?"INVALID":await ValidarFuente(f,a is not null||f.Tipo=="COMERCIO",ct)});
        return new(a?.IdAcceso,a?.IdUsuario,f.Tipo,state,f.Ally,f.Solicitud,f.Convenio,f.Sede,f.NombreSede,f.Nombre,u?.NombreUsuario,
            a?.Correo??(f.Tipo=="COMERCIO"?f.Correo:null),f.Nombres,f.Tipo=="COMERCIO"?"ADMIN_COMERCIO":"ADMIN_EMPRESA",message,revision,
            !invalid&&a is null,puedeReenviar,a is not null&&a.Estado!="INACTIVO",!invalid&&a?.Estado=="INACTIVO",invite?.EstadoEnvio);
    }
}
public sealed class AccesoNegocioNoDisponibleException : Exception { }
