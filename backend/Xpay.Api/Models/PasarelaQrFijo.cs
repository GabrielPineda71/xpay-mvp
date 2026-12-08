namespace Xpay.Api.Models;

public sealed class PasarelaQrFijo
{
    public long IdQrFijo { get; set; }
    public Guid IdPublico { get; set; }
    public long IdComercio { get; set; }
    public long IdComercioAliado { get; set; }
    public long IdEstablecimiento { get; set; }
    public long IdUsuarioCreador { get; set; }
    public long IdWallet { get; set; }
    public Guid IdempotencyKey { get; set; }
    public byte[] RequestHash { get; set; } = [];
    public string Nombre { get; set; } = "";
    public string ReferenciaQr { get; set; } = "";
    public string Estado { get; set; } = "CREATING";
    public string PassportAccountId { get; set; } = "";
    public string PassportCustomerId { get; set; } = "";
    public string PassportKeyId { get; set; } = "";
    public string? PassportQrId { get; set; }
    public string? QrData { get; set; }
    public string? Motivo { get; set; }
    public DateTime CreadoUtc { get; set; }
    public DateTime ActualizadoUtc { get; set; }
}
