namespace Xpay.Api.Models;

public sealed class PasarelaQrRecuperacion
{
    public long IdRecuperacion { get; set; }
    public long? IdCobro { get; set; }
    public long? IdQrFijo { get; set; }
    public int Pagina { get; set; } = 1;
    public string? Snapshot { get; set; }
    public int? TotalPaginas { get; set; }
    public int? TotalElementos { get; set; }
    public string? CandidatoId { get; set; }
    public int Coincidencias { get; set; }
    public int RecorridosVacios { get; set; }
    public string Estado { get; set; } = "PENDING";
    public Guid? LeaseId { get; set; }
    public DateTime? LeaseHastaUtc { get; set; }
    public DateTime? ProximaConsultaUtc { get; set; }
    public DateTime ActualizadoUtc { get; set; }
}
