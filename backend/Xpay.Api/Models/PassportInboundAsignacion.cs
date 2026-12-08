namespace Xpay.Api.Models;

// One bank payment has one owner across every incoming-money product.
public sealed class PassportInboundAsignacion
{
    public string PassportPaymentId { get; set; } = "";
    public string Producto { get; set; } = "";
    public long IdRecurso { get; set; }
    public DateTime CreadoUtc { get; set; }
}
