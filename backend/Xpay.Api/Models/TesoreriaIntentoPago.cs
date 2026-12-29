namespace Xpay.Api.Models;

// Durable provider intent. Raw configured account identifiers are never browser input.
public sealed class TesoreriaIntentoPago
{
    public Guid IdIntento { get; set; }
    public Guid IdOperacion { get; set; }
    public Guid IdGasto { get; set; }
    public Guid IdPreparacion { get; set; }
    public long IdCuentaOperativa { get; set; }
    public long IdUsuarioActor { get; set; }
    public byte[] RequestHash { get; set; } = [];
    public long VersionGasto { get; set; }
    public string Estado { get; set; } = "PENDIENTE_ENVIO_PASSPORT";
    public decimal NetoProveedor { get; set; }
    public string Moneda { get; set; } = "COP";
    public string PassportResolutionId { get; set; } = "";
    public DateTime PassportResolutionExpiresAtUtc { get; set; }
    public string AccountIdFingerprint { get; set; } = "";
    public string ConfigKeyReference { get; set; } = "";
    public string Ambiente { get; set; } = "";
    public string? PassportPaymentId { get; set; }
    public string? CodigoError { get; set; }
    public long? IdTransaccionLedger { get; set; }
    public DateTime FechaCreacion { get; set; }
    public DateTime? FechaEnvioPassport { get; set; }
    public DateTime? FechaFinalizacion { get; set; }
    public DateTime FechaActualizacion { get; set; }
}

public sealed class TesoreriaReserva
{
    public Guid IdIntento { get; set; }
    public long IdCuentaOperativa { get; set; }
    public decimal Bruto { get; set; }
    public decimal Neto { get; set; }
    public decimal Retenido { get; set; }
    public string Estado { get; set; } = "ACTIVA";
    public DateTime FechaCreacion { get; set; }
    public DateTime? FechaFinalizacion { get; set; }
}

// This first delivery has no release or manual settlement path for withholding.
public sealed class TesoreriaRetencion
{
    public Guid IdIntento { get; set; }
    public long IdCuentaOperativa { get; set; }
    public decimal Valor { get; set; }
    public string Estado { get; set; } = "PENDIENTE";
    public DateTime FechaCreacion { get; set; }
}
