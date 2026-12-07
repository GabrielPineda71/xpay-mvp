namespace Xpay.Api.Models;

// Separate operational identity. Does not confer a personal Wallet or KYC status.
public sealed class AccesoNegocio
{
    public long IdAcceso { get; set; }
    public long IdUsuario { get; set; }
    public string Tipo { get; set; } = string.Empty;
    public long? IdComercioAliado { get; set; }
    public long? IdSolicitudUsuarioComercio { get; set; }
    public long? IdEstablecimiento { get; set; }
    public long? IdConvenio { get; set; }
    public string Estado { get; set; } = "PENDIENTE_CORREO";
    public string Correo { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public long CreatedByUsuario { get; set; }
    public long? UpdatedByUsuario { get; set; }
}
