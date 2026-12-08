namespace Xpay.Api.Models;

public sealed class PasarelaIntegracion
{
    public long IdIntegracion { get; set; }
    public Guid IdPublico { get; set; }
    public long IdComercioAliado { get; set; }
    public long IdComercio { get; set; }
    public long? IdEstablecimiento { get; set; }
    public long IdActorUsuario { get; set; }
    public string Nombre { get; set; } = "";
    public string TiendaOrigen { get; set; } = "";
    public string CallbackPath { get; set; } = "";
    public string ApiKeyHash { get; set; } = "";
    public string WebhookSecretProtected { get; set; } = "";
    public string Estado { get; set; } = "PENDING";
    public DateTime FechaCreacionUtc { get; set; }
    public DateTime? FechaVerificacionUtc { get; set; }
    public DateTime? FechaRevocacionUtc { get; set; }
}
