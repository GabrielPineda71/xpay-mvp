namespace Xpay.Api.DTOs;

public sealed record ComercioTarifaFormula(string TipoTarifa, decimal ValorFijo,
    decimal Porcentaje, string ModoIva, decimal PorcentajeIva);
public sealed record ComercioTarifaResuelta(long? IdVersion, string Origen, ComercioTarifaFormula Formula);
public sealed record ComercioTarifaCalculo(decimal MontoBruto, decimal Comision,
    decimal ValorIva, decimal TotalDescuento, decimal Neto);
public sealed record ComercioTarifaVersionResponse(long IdVersion, long? IdComercioAliado,
    DateTime VigenteDesdeUtc, DateTime? VigenteHastaUtc, bool HeredarGeneral,
    string TipoTarifa, decimal ValorFijo, decimal Porcentaje, string ModoIva, decimal PorcentajeIva);
public sealed record ComercioTarifaConfiguracionResponse(long? VersionScope,
    ComercioTarifaVersionResponse? General, ComercioTarifaVersionResponse? Propia,
    ComercioTarifaVersionResponse? Efectiva);

public sealed class GuardarComercioTarifaRequest
{
    public long? VersionEsperada { get; init; }
    public required bool HeredarGeneral { get; init; }
    public required string TipoTarifa { get; init; }
    public required decimal ValorFijo { get; init; }
    public required decimal Porcentaje { get; init; }
    public required string ModoIva { get; init; }
    public required decimal PorcentajeIva { get; init; }
    public ComercioTarifaFormula Formula() => new(TipoTarifa, ValorFijo, Porcentaje, ModoIva, PorcentajeIva);
}
public sealed class SimularComercioTarifaRequest
{
    public required decimal Monto { get; init; }
    public required bool HeredarGeneral { get; init; }
    public required string TipoTarifa { get; init; }
    public required decimal ValorFijo { get; init; }
    public required decimal Porcentaje { get; init; }
    public required string ModoIva { get; init; }
    public required decimal PorcentajeIva { get; init; }
    public ComercioTarifaFormula Formula() => new(TipoTarifa, ValorFijo, Porcentaje, ModoIva, PorcentajeIva);
}
