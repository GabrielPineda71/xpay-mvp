namespace Xpay.Api.Models;

// Evidencia mínima del proveedor. Nunca almacena titulares, números bancarios ni payload crudo.
public sealed class WalletRecargaBrebInbox
{
    public long IdInbox { get; set; }
    public string PassportPaymentId { get; set; } = string.Empty;
    public string? PassportAccountId { get; set; }
    public string? ReferenciaQr { get; set; }
    public decimal? Valor { get; set; }
    public string? Moneda { get; set; }
    public string? Direccion { get; set; }
    public string? EstadoPassport { get; set; }
    public string Fuente { get; set; } = "CONSULTA_PASSPORT";
    public string Estado { get; set; } = "PENDIENTE";
    public string? Motivo { get; set; }
    public bool Conflicto { get; set; }
    public long? IdWallet { get; set; }
    public long? IdRecarga { get; set; }
    public long? IdEventoFirmado { get; set; }
    public DateTime FechaCreacion { get; set; }
    public DateTime? FechaUltimaConsulta { get; set; }
    public DateTime? FechaLiquidacionPassport { get; set; }
    public DateTime? FechaUltimoIntento { get; set; }
    public DateTime FechaActualizacion { get; set; }
    public long? IdUsuarioAsignado { get; set; }
    public long? AsignadoPor { get; set; }
    public string? ReferenciaSoporte { get; set; }
}

public sealed class WalletRecargaBrebCursor
{
    public string PassportAccountId { get; set; } = string.Empty;
    public DateTime DesdeUtc { get; set; }
    public DateTime? VentanaHastaUtc { get; set; }
    public int Pagina { get; set; } = 1;
    public string? PrimerTimestamp { get; set; }
    public DateTime? LeaseHastaUtc { get; set; }
    public Guid? LeaseId { get; set; }
    public DateTime? ProximaConsultaUtc { get; set; }
    public string? UltimoError { get; set; }
    public DateTime FechaActualizacion { get; set; }
}
