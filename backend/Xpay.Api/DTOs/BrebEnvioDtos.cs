namespace Xpay.Api.DTOs;

public sealed class PrepararEnvioBrebRequest
{
    // Optional for sending. Older clients may still supply an explicit type.
    public string? KeyType { get; set; }
    public string KeyValue { get; set; } = "";
    public decimal Monto { get; set; }
}
public sealed class ConfirmarEnvioBrebRequest : IConPinTransaccional
{
    public Guid IdPreparacion { get; set; }
    public string? Pin { get; set; }
}
public sealed record PreparacionEnvioBrebResponse(Guid IdPreparacion, decimal Monto, string Moneda,
    string KeyType, string KeyValueMasked, string TitularNombreMasked,
    string EntidadFinanciera, string CuentaMasked, DateTime VigenteHasta);
