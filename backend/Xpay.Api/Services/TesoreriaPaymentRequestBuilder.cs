using System.Globalization;
using Xpay.Api.Common;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

// The source is reconstructed only from server configuration matching the
// immutable binding saved with the committed intent. No Wallet participates.
public static class TesoreriaPaymentRequestBuilder
{
    public static PassportCreatePaymentRequest Build(
        TesoreriaIntentoPago intento, string? configuredAccountId, string? configuredBaseUrl, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(intento);
        ExigirOrigen(intento, configuredAccountId, configuredBaseUrl);
        if (intento.IdIntento == Guid.Empty || intento.IdGasto == Guid.Empty || intento.IdPreparacion == Guid.Empty
            || intento.NetoProveedor <= 0 || decimal.Round(intento.NetoProveedor, 2) != intento.NetoProveedor
            || intento.Moneda != PassportPaymentClient.CopCurrency)
            throw new InvalidOperationException("La intención de pago requiere revisión.");
        if (string.IsNullOrWhiteSpace(intento.PassportResolutionId)
            || intento.PassportResolutionExpiresAtUtc <= nowUtc)
            throw new BrebPaymentRequestBuilder.ResolutionExpiradaException(
                "La preparación del destinatario venció antes del envío.");

        return new(configuredAccountId!, intento.PassportResolutionId,
            new(intento.NetoProveedor.ToString("0.00", CultureInfo.InvariantCulture), PassportPaymentClient.CopCurrency));
    }

    public static void ExigirOrigen(TesoreriaIntentoPago intento, string? configuredAccountId, string? configuredBaseUrl)
    {
        ArgumentNullException.ThrowIfNull(intento);
        if (string.IsNullOrWhiteSpace(configuredAccountId)
            || !Uri.TryCreate(configuredBaseUrl, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http")
            || intento.ConfigKeyReference != PassportOptions.EnvOperationalAccountId
            || intento.AccountIdFingerprint != Fingerprint.Compute(configuredAccountId)
            || intento.Ambiente != PassportEnvironmentClassifier.Clasificar(configuredBaseUrl))
            throw new PassportConfigurationException("La cuenta configurada no coincide con el origen de la intención.");
    }
}
