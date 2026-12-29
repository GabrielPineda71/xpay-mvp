using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

public static class TesoreriaPaymentResponseValidator
{
    // Same exact status vocabulary as Bre-B: an unknown status cannot settle
    // or release the reservation. Optional transport fields may be absent;
    // fields that are present must describe this outbound intent exactly.
    public static string Validar(TesoreriaIntentoPago intento, PassportPaymentResponse response, string accountId)
    {
        ArgumentNullException.ThrowIfNull(intento);
        ArgumentNullException.ThrowIfNull(response);
        if (!Guid.TryParse(response.Id, out var paymentId) || paymentId == Guid.Empty
            || intento.PassportPaymentId is { Length: > 0 } anterior
                && (!Guid.TryParse(anterior, out var previousId) || previousId != paymentId)
            || response.Amount?.Value is { } amount && amount != intento.NetoProveedor
            || response.Amount?.Currency is { } currency && currency != intento.Moneda
            || response.AccountId is { } account && account != accountId
            || response.ResolutionId is { } resolution && resolution != intento.PassportResolutionId
            || response.Direction is { } direction && direction != "OUTBOUND"
            || !string.IsNullOrEmpty(response.QrCodeReference))
            throw new InvalidOperationException("La respuesta bancaria requiere revisión; se conserva la reserva.");

        return BrebPaymentStateMachine.Classify(response.Status) switch
        {
            BrebPaymentStateMachine.PaymentStatusClass.FinalExitoso => "LIQUIDADO",
            BrebPaymentStateMachine.PaymentStatusClass.FinalFallido => "RECHAZADO",
            _ => "ENVIADO_PASSPORT"
        };
    }
}
