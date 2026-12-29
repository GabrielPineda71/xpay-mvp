using Xpay.Api.Integrations.Passport;

namespace Xpay.Api.Services;

// Implementations persist the provider identity and apply final accounting
// atomically under the shared operational-account exclusion. Unknown and
// transient states keep the gross reservation unchanged.
public interface ITesoreriaContabilidadPago
{
    Task AplicarAsync(Guid idIntento, PassportPaymentResponse response, string estadoNormalizado, CancellationToken ct = default);
}
