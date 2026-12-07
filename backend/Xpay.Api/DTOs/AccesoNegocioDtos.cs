namespace Xpay.Api.DTOs;

public sealed record AccesoNegocioAdminResponse(
    long? IdAcceso, long? IdUsuario, string Tipo, string Estado, long? IdComercioAliado,
    long? IdSolicitudUsuarioComercio, long? IdConvenio, long? IdEstablecimiento,
    string? NombreEstablecimiento, string NombreNegocio, string? Usuario, string? Correo,
    string? Nombres, string Rol, string Mensaje, string Revision, bool PuedeInvitar,
    bool PuedeReenviar, bool PuedeDesactivar, bool PuedeReactivar, string? EstadoEnvio);
public sealed record AccesosEmpresaResponse(string Tipo,long IdConvenio,string NombreNegocio,
    string Revision,bool PuedeInvitar,IReadOnlyList<AccesoNegocioAdminResponse> Accesos);
public sealed record InvitarAdministradorComercioRequest(string NombreUsuario,string Revision);
public sealed record InvitarAdministradorEmpresaRequest(string NombreUsuario,string Correo,string Nombres,string Revision)
{ public override string ToString() => "InvitarAdministradorEmpresaRequest { Correo = ***, Nombres = *** }"; }
public sealed record RevisionAccesoNegocioRequest(string Revision);
public sealed record ConsultarInvitacionNegocioRequest(string? Token)
{ public override string ToString() => "ConsultarInvitacionNegocioRequest { Token = *** }"; }
public sealed record AceptarInvitacionNegocioRequest(string? Token,string? ClaveNueva,string? ConfirmacionClaveNueva,
    bool AceptaTerminos,bool AceptaDatos,string? VersionTerminos,string? VersionDatos)
{ public override string ToString() => "AceptarInvitacionNegocioRequest { Token = ***, ClaveNueva = ***, ConfirmacionClaveNueva = *** }"; }
public sealed record InvitacionNegocioPublicaResponse(bool Valida,string Estado,string? Usuario,string? Tipo,
    string? NombreNegocio,string? CorreoEnmascarado,string Mensaje,
    RegistroPublicoDocumentoResponse? Terminos,RegistroPublicoDocumentoResponse? PoliticaDatos);
public sealed record AceptacionInvitacionNegocioResponse(bool Activado,string Mensaje);
