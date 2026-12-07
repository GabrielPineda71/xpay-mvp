namespace Xpay.Api.Models;

// Purpose-isolated invitation. Only the hash is persisted; never log its plaintext.
public sealed class InvitacionAccesoNegocio
{
    public long IdInvitacion { get; set; }
    public long IdAcceso { get; set; }
    public byte[] TokenHash { get; set; } = Array.Empty<byte>();
    public string EmailDestino { get; set; } = string.Empty;
    public DateTime FechaCreacion { get; set; }
    public DateTime FechaExpiracion { get; set; }
    public DateTime? FechaUso { get; set; }
    public DateTime? FechaInvalidacion { get; set; }
    public string EstadoEnvio { get; set; } = "PENDIENTE";
    public string RevisionScope { get; set; } = string.Empty;
    public long IdUsuarioSolicitante { get; set; }
}
