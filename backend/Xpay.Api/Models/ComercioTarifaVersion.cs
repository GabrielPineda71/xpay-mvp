namespace Xpay.Api.Models;

// Append-only history; a replacement only closes the previous validity range.
public sealed class ComercioTarifaVersion
{
    public long IdVersion { get; set; }
    public long IdUnidadNegocio { get; set; }
    public long? IdComercioAliado { get; set; }
    public DateTime VigenteDesdeUtc { get; set; }
    public DateTime? VigenteHastaUtc { get; set; }
    public bool HeredarGeneral { get; set; }
    public string TipoTarifa { get; set; } = "";
    public decimal ValorFijo { get; set; }
    public decimal Porcentaje { get; set; }
    public string ModoIva { get; set; } = "";
    public decimal PorcentajeIva { get; set; }
    public long CreadoPorUsuario { get; set; }
    public DateTime CreadoUtc { get; set; }
}
