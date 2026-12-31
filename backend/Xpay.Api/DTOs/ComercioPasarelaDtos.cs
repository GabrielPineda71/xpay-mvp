namespace Xpay.Api.DTOs;

public sealed record CrearCobroPasarelaRequest(decimal Monto, string ReferenciaPedido,
    string? Descripcion = null, long? IdEstablecimiento = null,
    string? CompradorNombre = null, string? CompradorEmail = null, string? RetornoUrl = null,
    string Moneda = "COP");
public sealed record CrearQrFijoPasarelaRequest(string Nombre, long? IdEstablecimiento = null);

// PAID is emitted only after the bank proof, balanced ledger, wallet credit and
// durable receipt commit together. Buyer fields are store metadata, not bank identity.
public sealed record PagoPasarelaResponse(Guid IdPublico, string Estado, decimal Monto,
    string Moneda, DateTime Fecha, string? Motivo = null);
// Commercial settlement is private to the scoped merchant/server API. The bank
// receipt and buyer checkout keep the original gross amount.
public sealed record LiquidacionPasarelaResponse(decimal Comision, decimal Iva,
    decimal TotalDescuento, decimal Neto, string Origen, long? IdVersion);
public sealed record CobroPasarelaResponse(Guid IdPublico, string ReferenciaPedido,
    string? Descripcion, decimal Monto, string Moneda, string Estado, string CheckoutUrl,
    string? QrData, DateTime VenceUtc, DateTime CreadoUtc,
    string? CompradorNombre, string? CompradorEmail, PagoPasarelaResponse? Pago,
    string Canal = "POS", long? IdEstablecimiento = null, string? NombreEstablecimiento = null,
    LiquidacionPasarelaResponse? Liquidacion = null, bool QrRequiereRenovacion = false);
public sealed record CobroPasarelaPublicoResponse(Guid IdPublico, string Comercio,
    string ReferenciaPedido, string? Descripcion, decimal Monto, string Moneda,
    string Estado, string? QrData, DateTime VenceUtc, PagoPasarelaResponse? Pago,
    string? RetornoUrl = null, bool QrRequiereRenovacion = false);
public sealed record QrFijoPasarelaResponse(Guid IdPublico, string Nombre, string Estado,
    string? QrData, long IdEstablecimiento, DateTime CreadoUtc, bool QrRequiereRenovacion = false);
public sealed record PaginaCobrosPasarelaResponse(IReadOnlyList<CobroPasarelaResponse> Items,
    int Pagina, int Tamano, int Total);
public sealed record ResumenPasarelaResponse(int CobrosPagados, decimal TotalCobros,
    int IngresosQrFijo, decimal TotalQrFijo, int PagosEnRevision, decimal FondosEnRevision,
    int CobrosPendientes, decimal TotalPendiente,
    string Moneda = "COP", bool PuedeCrearCobros = false, bool PuedeCrearQrFijos = false,
    decimal TotalComisiones = 0, decimal TotalIva = 0, decimal TotalDescuentos = 0, decimal TotalNeto = 0);
public sealed record IngresoPasarelaResponse(Guid IdPublico, Guid? IdCobroPublico,
    Guid? IdQrFijoPublico, string Estado, decimal Monto, string Moneda, DateTime Fecha,
    string? Motivo, LiquidacionPasarelaResponse? Liquidacion = null);
public sealed record FiltrosCobrosPasarela(DateOnly? Desde = null, DateOnly? Hasta = null,
    string? Estado = null, string? ReferenciaPedido = null, string? Canal = null, long? IdEstablecimiento = null);
