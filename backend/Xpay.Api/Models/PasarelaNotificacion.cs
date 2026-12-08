namespace Xpay.Api.Models;

public sealed class PasarelaNotificacion
{
    public long IdNotificacion { get; set; }
    public long IdIntegracion { get; set; }
    public long IdCobro { get; set; }
    public Guid IdEvento { get; set; }
    public string TipoEvento { get; set; } = "payment.paid";
    public string CuerpoJson { get; set; } = "";
    public string Estado { get; set; } = "PENDING";
    public int Intentos { get; set; }
    public DateTime ProximoIntentoUtc { get; set; }
    public Guid? LeaseToken { get; set; }
    public DateTime? LeaseHastaUtc { get; set; }
    public string? UltimoCodigo { get; set; }
    public DateTime FechaCreacionUtc { get; set; }
    public DateTime? FechaEntregaUtc { get; set; }
}
