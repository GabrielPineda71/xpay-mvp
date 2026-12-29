namespace Xpay.Api.DTOs;

// All taxes and withholdings are explicit monetary amounts. This preview does
// not select tax rules, infer rates, reserve funds or authorize a bank payment.
public sealed class TesoreriaGastoCalculoRequest
{
    public IReadOnlyList<TesoreriaGastoLineaRequest>? Lineas { get; set; }
}

public sealed class TesoreriaGastoLineaRequest
{
    public string Concepto { get; set; } = "";
    public decimal Base { get; set; }
    public decimal Impuestos { get; set; }
    public decimal Retenciones { get; set; }
}

public sealed record TesoreriaGastoLineaCalculada(
    string Concepto, decimal Base, decimal Impuestos, decimal Retenciones,
    decimal Bruto, decimal Neto);

public sealed record TesoreriaGastoCalculoResponse(
    string Moneda, IReadOnlyList<TesoreriaGastoLineaCalculada> Lineas,
    decimal TotalBase, decimal TotalImpuestos, decimal TotalRetenciones,
    decimal NetoProveedor, decimal ReservaBruta);

// A snapshot is evidence supplied by a future reconciliation component, never
// by the browser. Null amounts mean unknown, not zero. These buckets must be
// disjoint: customer/merchant withdrawal holds belong to ObligacionesProtegidas;
// ReservasGastosBrutas includes both supplier net and pending withholdings;
// RetencionesProtegidas contains only withholdings no longer in that reserve.
public sealed record TesoreriaFondosSnapshot
{
    public long Version { get; init; }
    public string? Moneda { get; init; }
    public bool ConciliacionVerificada { get; init; }
    public DateTimeOffset? ConciliadaEnUtc { get; init; }
    public bool CoberturaCompletaVerificada { get; init; }
    public bool FondosPropiosAutorizadosVerificados { get; init; }
    public decimal? SaldoBancarioConciliado { get; init; }
    // Current authorized own funds before the two expense commitment buckets.
    // This amount must be evidenced independently of the bank residual.
    public decimal? FondosPropiosAutorizados { get; init; }
    public decimal? ObligacionesProtegidas { get; init; }
    public decimal? ReservasGastosBrutas { get; init; }
    public decimal? RetencionesProtegidas { get; init; }
}

public sealed record TesoreriaDisponibilidadResultado(
    bool Evaluada, decimal? FondosDisponibles, string? MotivoBloqueo, long Version);

// This is a calculation plan, not a persisted reservation. The future writer
// must atomically verify VersionEsperada under the shared operational-account
// lock and persist the monetary intent, all commitments and SiguienteVersion.
public sealed record TesoreriaReservaPlan(
    long VersionEsperada, long SiguienteVersion, decimal ReservaBruta,
    decimal ReservasGastosBrutasResultantes, decimal FondosDisponiblesResultantes);
