namespace Xpay.Api.DTOs;

public sealed record RecargaBrebCasoResponse(
    long IdCaso, string PagoEnmascarado, DateTime Fecha, decimal? Valor, string? Moneda,
    string Estado, string Motivo, string Fuente, string? ReferenciaQr, DateTime? UltimaConsulta,
    string HuellaRevision, bool PuedeAsignar, long? IdUsuarioDestino, string? UsuarioDestino,
    long? IdRecarga);

public sealed record RecargaBrebBandejaResponse(
    IReadOnlyList<RecargaBrebCasoResponse> Items, int Total, int Pagina, int Tamanio);

public sealed record RecargaBrebDestinatarioResponse(
    long IdUsuario, string Usuario, string NombreCompleto, string DocumentoEnmascarado);

public sealed record AsignarRecargaBrebRequest(
    long IdUsuarioDestino, string ReferenciaSoporte, string HuellaRevision, bool ConfirmaTitularidad);
