namespace Xpay.Api.DTOs;

public class PlanificarTesoreriaPresupuestoRequest
{
    public Guid IdOperacion { get; set; }
    public long VersionEsperada { get; set; }
    public decimal TopeSolicitado { get; set; }
    public string Origen { get; set; } = "";
    public string Observacion { get; set; } = "";
}

public sealed class AsignarTesoreriaPresupuestoRequest : PlanificarTesoreriaPresupuestoRequest, IConPinTransaccional
{
    public decimal FondosAsignados { get; set; }
    public string? Pin { get; set; }
}

public sealed class CrearTesoreriaGastoRequest
{
    public Guid IdGasto { get; set; }
    public IReadOnlyList<TesoreriaGastoLineaRequest>? Lineas { get; set; }
}

public sealed class PrepararTesoreriaDestinoRequest
{
    public string Llave { get; set; } = "";
}

public sealed class ConfirmarTesoreriaGastoRequest : IConPinTransaccional
{
    public Guid IdOperacion { get; set; }
    public Guid IdPreparacion { get; set; }
    public long VersionEsperada { get; set; }
    public bool TitularConfirmado { get; set; }
    public string? Pin { get; set; }
}

public sealed record TesoreriaPresupuestoResponse(
    long IdCuentaOperativa, long Version, decimal TopeSolicitado, decimal FondosAsignados,
    decimal ReservasBrutasActivas, decimal NetoLiquidado, decimal RetencionesPendientes,
    decimal DisponiblePresupuesto, string Moneda, string Modo, bool AsignacionHabilitada, string? MotivoBloqueo);

public sealed record TesoreriaPresupuestoRevisionResponse(
    Guid IdOperacion, string Tipo, long VersionResultado, TesoreriaPresupuestoResponse Presupuesto,
    long IdCuentaOperativa, string Origen, string Observacion,
    decimal TopeAnterior, decimal TopeResultante, decimal FondosAnteriores, decimal FondosResultantes,
    long VersionAnterior, long VersionResultante, DateTime FechaOperacion, long? VersionCobertura = null);

public sealed record TesoreriaGastoLineaResponse(
    int Orden, string Concepto, decimal Base, decimal Impuestos, decimal Retenciones, decimal Bruto, decimal Neto);

public sealed record TesoreriaDestinoResponse(
    Guid IdPreparacion, Guid IdGasto, long VersionGasto, decimal NetoProveedor, string Moneda,
    string KeyType, string KeyValueMasked, string TitularNombreMasked,
    string EntidadFinanciera, string CuentaMasked, DateTime VigenteHasta);

public sealed record TesoreriaIntentoResponse(
    Guid IdIntento, Guid IdOperacion, Guid IdGasto, Guid IdPreparacion, string Estado,
    decimal NetoProveedor, string Moneda, string? PaymentIdFingerprint, string? CodigoError,
    DateTime FechaCreacion, DateTime? FechaEnvioPassport, DateTime? FechaFinalizacion);

public sealed record TesoreriaGastoResponse(
    Guid IdGasto, long IdCuentaOperativa, long Version, string Estado, string Moneda,
    decimal TotalBase, decimal TotalImpuestos, decimal TotalRetenciones, decimal NetoProveedor,
    decimal ReservaBruta, IReadOnlyList<TesoreriaGastoLineaResponse> Lineas,
    DateTime FechaCreacion, DateTime FechaActualizacion,
    TesoreriaDestinoResponse? Destino, TesoreriaIntentoResponse? Intento);
