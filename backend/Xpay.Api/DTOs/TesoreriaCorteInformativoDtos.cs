namespace Xpay.Api.DTOs;

// Informative server cut only, never an authorization or browser input.
public sealed record TesoreriaCorteInformativoResponse(
    long IdCuentaOperativa, long VersionCobertura, string Moneda,
    decimal SaldoBancario, decimal SaldoPendiente, long WalletsCantidad,
    decimal WalletsDisponible, decimal WalletsRetenido, decimal WalletsTransito, decimal WalletsContingencia,
    decimal? ObligacionesProtegidas, decimal PresupuestoNoConsumido, decimal? MargenFueraCompromisos,
    bool CoberturaConocida, bool Coherente, string? MotivoBloqueo, DateTime ConsultadoUtc);
