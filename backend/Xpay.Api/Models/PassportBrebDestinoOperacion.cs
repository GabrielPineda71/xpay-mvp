namespace Xpay.Api.Models;

// Operation-bound destination. Never a registered/owned key and never a bearer
// credential. All beneficiary data is masked; raw key exists only during resolve.
public sealed class PassportBrebDestinoOperacion
{
    public Guid IdDestinoOperacion { get; set; }
    public long IdUsuarioActor { get; set; }
    public long IdWallet { get; set; }
    public string TipoSujeto { get; set; } = "";
    public long? IdComercio { get; set; }
    public decimal Monto { get; set; }
    public string Moneda { get; set; } = "COP";
    public string KeyType { get; set; } = "";
    public string KeyValueHash { get; set; } = "";
    public string KeyValueMasked { get; set; } = "";
    public string TitularNombreMasked { get; set; } = "";
    public string EntidadFinanciera { get; set; } = "";
    public string CuentaMasked { get; set; } = "";
    public string PassportResolutionId { get; set; } = "";
    public DateTime FechaCreacion { get; set; }
    public DateTime FechaExpiracion { get; set; }
    public DateTime? FechaConsumo { get; set; }
}
