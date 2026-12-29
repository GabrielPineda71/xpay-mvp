namespace Xpay.Api.Models;

// An administrator's declared allocation, never a Wallet or an inferred bank balance.
public sealed class TesoreriaPresupuesto
{
    public long IdCuentaOperativa { get; set; }
    public decimal TopeSolicitado { get; set; }
    public decimal FondosAsignados { get; set; }
    public long Version { get; set; }
    public DateTime FechaCreacion { get; set; }
    public DateTime FechaActualizacion { get; set; }
}

// Append-only receipt: a UUID identifies one actor, account and exact request forever.
public sealed class TesoreriaPresupuestoRevision
{
    public Guid IdOperacion { get; set; }
    public long IdCuentaOperativa { get; set; }
    public long IdUsuarioActor { get; set; }
    public byte[] RequestHash { get; set; } = [];
    public string Tipo { get; set; } = "PLANIFICACION";
    public string Origen { get; set; } = "";
    public string Observacion { get; set; } = "";
    public decimal TopeAnterior { get; set; }
    public decimal TopeResultante { get; set; }
    public decimal FondosAnteriores { get; set; }
    public decimal FondosResultantes { get; set; }
    public long VersionAnterior { get; set; }
    public long VersionResultante { get; set; }
    public long? VersionCobertura { get; set; }
    public DateTime FechaOperacion { get; set; }
}
