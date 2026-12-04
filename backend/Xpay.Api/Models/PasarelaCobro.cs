namespace Xpay.Api.Models;

public sealed class PasarelaCobro
{
    public long IdCobro { get; set; }
    public Guid IdPublico { get; set; }
    public long IdComercio { get; set; }
    public long IdComercioAliado { get; set; }
    public long IdEstablecimiento { get; set; }
    public long IdUsuarioCreador { get; set; }
    public long IdWallet { get; set; }
    public long? IdIntegracion { get; set; }
    public Guid IdempotencyKey { get; set; }
    public byte[] RequestHash { get; set; } = [];
    public string ReferenciaPedido { get; set; } = "";
    public string ReferenciaQr { get; set; } = "";
    public string? Descripcion { get; set; }
    public decimal Monto { get; set; }
    public string Moneda { get; set; } = "COP";
    public string Estado { get; set; } = "CREATING";
    public byte[] TokenHash { get; set; } = [];
    public string TokenProtegido { get; set; } = "";
    public string ComercioNombre { get; set; } = "";
    public string? CompradorNombre { get; set; }
    public string? CompradorEmail { get; set; }
    public string? RetornoUrl { get; set; }
    public string PassportAccountId { get; set; } = "";
    public string PassportCustomerId { get; set; } = "";
    public string PassportKeyId { get; set; } = "";
    public string? PassportQrId { get; set; }
    public string? QrData { get; set; }
    public string? Motivo { get; set; }
    public long? IdPago { get; set; }
    public DateTime CreadoUtc { get; set; }
    public DateTime ActualizadoUtc { get; set; }
    public DateTime VenceUtc { get; set; }
}
