namespace Xpay.Api.Models;

// One immutable charge quote; IdPago is attached only when its bank receipt commits.
public sealed class PasarelaTarifaAplicada
{
    public long IdTarifaAplicada { get; set; }
    public long? IdCobro { get; set; }
    public long? IdPago { get; set; }
    public long? IdVersion { get; set; }
    public string Origen { get; set; } = "";
    public string TipoTarifa { get; set; } = "";
    public decimal ValorFijo { get; set; }
    public decimal Porcentaje { get; set; }
    public string ModoIva { get; set; } = "";
    public decimal PorcentajeIva { get; set; }
    public decimal MontoBruto { get; set; }
    public decimal Comision { get; set; }
    public decimal ValorIva { get; set; }
    public decimal TotalDescuento { get; set; }
    public decimal Neto { get; set; }
    public DateTime CreadoUtc { get; set; }
}
