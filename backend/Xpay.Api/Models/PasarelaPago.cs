namespace Xpay.Api.Models;

public sealed class PasarelaPago
{
    public long IdPago { get; set; }
    public Guid IdPublico { get; set; }
    public string PassportPaymentId { get; set; } = "";
    public long? IdCobro { get; set; }
    public long? IdQrFijo { get; set; }
    public long IdComercio { get; set; }
    public long IdComercioAliado { get; set; }
    public long IdEstablecimiento { get; set; }
    public long IdWallet { get; set; }
    public string ReferenciaQr { get; set; } = "";
    public string PassportAccountId { get; set; } = "";
    public decimal Monto { get; set; }
    public string Moneda { get; set; } = "COP";
    public string Estado { get; set; } = "REVIEW";
    public string Fuente { get; set; } = "";
    public bool FondosRecibidosCop { get; set; }
    public string? Motivo { get; set; }
    public long? IdEventoFirmado { get; set; }
    public long? IdTransaccionLedger { get; set; }
    public DateTime Fecha { get; set; }
    public DateTime CreadoUtc { get; set; }
}
