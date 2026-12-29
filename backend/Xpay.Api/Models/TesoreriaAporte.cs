namespace Xpay.Api.Models;

// Immutable receipt of a specifically identified bank inflow. It never credits
// a Wallet or a treasury budget. The business origin is the operator's declaration.
public sealed class TesoreriaAporte
{
    public long IdAporte { get; set; }
    public Guid IdOperacion { get; set; }
    public long IdInbox { get; set; }
    public long IdCuentaOperativa { get; set; }
    public long IdUsuarioActor { get; set; }
    public byte[] RequestHash { get; set; } = [];
    public string PassportPaymentId { get; set; } = "";
    public string AccountIdFingerprint { get; set; } = "";
    public string Ambiente { get; set; } = "";
    public string Origen { get; set; } = "PRESTAMO_SOCIOS";
    public decimal Valor { get; set; }
    public string Moneda { get; set; } = "COP";
    public string ReferenciaSoporte { get; set; } = "";
    public long IdTransaccionLedger { get; set; }
    public DateTime FechaAplicacion { get; set; }
    public string Estado { get; set; } = "APLICADO";
}
