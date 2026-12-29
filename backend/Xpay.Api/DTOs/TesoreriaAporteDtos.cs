namespace Xpay.Api.DTOs;

public sealed class RegistrarTesoreriaAporteRequest : IConPinTransaccional
{
    public Guid IdOperacion { get; set; }
    public long IdCaso { get; set; }
    public string HuellaRevision { get; set; } = "";
    public decimal ValorEsperado { get; set; }
    public string Origen { get; set; } = "PRESTAMO_SOCIOS";
    public string ReferenciaSoporte { get; set; } = "";
    public bool ConfirmoFondosEmpresa { get; set; }
    public string? Pin { get; set; }
}

public sealed record TesoreriaAporteCasoResponse(long IdCaso, string HuellaRevision, decimal? Valor,
    string? Moneda, string PagoEnmascarado, DateTime Fecha, string Estado, string Motivo, bool PuedeRegistrar);
public sealed record TesoreriaAporteBandejaResponse(IReadOnlyList<TesoreriaAporteCasoResponse> Items,
    int Total, int Pagina, int Tamanio, bool RegistroHabilitado);
public sealed record TesoreriaAporteResponse(long IdAporte, Guid IdOperacion, long IdCaso, decimal Valor,
    string Moneda, string Origen, string ReferenciaSoporte, DateTime FechaAplicacion, string Estado, bool YaAplicado);
