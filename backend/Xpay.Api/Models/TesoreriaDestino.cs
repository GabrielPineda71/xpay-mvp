namespace Xpay.Api.Models;

// One immutable, short-lived directory resolution for one actor and expense version.
public sealed class TesoreriaDestino
{
    public Guid IdPreparacion { get; set; }
    public Guid IdGasto { get; set; }
    public long VersionGasto { get; set; }
    public long IdUsuarioActor { get; set; }
    public int VersionSeguridadActor { get; set; }
    public decimal NetoProveedor { get; set; }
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
