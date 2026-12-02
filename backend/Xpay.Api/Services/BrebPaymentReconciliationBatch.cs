using Microsoft.Extensions.Logging;
using Xpay.Api.Common;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

// XPAY-381 — orquestación de UN barrido de reconciliación, extraída de
// BrebPaymentReconciliationService (BackgroundService) para que sea
// testeable con fakes (sin DbContext real, sin HttpClient real) — mismo
// criterio de "extracción de función pura para testabilidad" ya aplicado a
// HarnessOrchestrator.Prepare/CreateQrStaticEvidenceBuilder en este
// repositorio. NO decide nada financiero por sí misma: cada retiro se
// resuelve consultando el servicio que ya valida la respuesta completa de
// Passport antes de aplicar un estado. El lote no recibe un cliente HTTP ni
// un callback con Id/Status/Error: esa reducción perdía monto, moneda,
// cuenta y resolución, y omitía las validaciones de la consulta manual.
// No se duplica aquí ninguna lógica financiera ni validación del protocolo.
public interface IBrebPaymentStatusReconciler
{
    Task<PassportBrebRetiro> ConsultarEstadoAsync(
        long idBrebRetiro, CancellationToken cancellationToken = default);
}

public static class BrebPaymentReconciliationBatch
{
    public sealed record ItemResultado(long IdBrebRetiro, bool Exitoso, string? ErrorTipo);

    public static async Task<IReadOnlyList<ItemResultado>> ProcesarLoteAsync(
        IReadOnlyList<PassportBrebRetiro> candidatos,
        IBrebPaymentStatusReconciler reconciliador,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var resultados = new List<ItemResultado>(candidatos.Count);

        foreach (var retiro in candidatos)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Aislamiento por retiro — un fallo (Passport transitorio,
            // timeout, excepción de aplicación) en UNO no debe impedir que
            // los demás del mismo barrido se procesen. El retiro fallido
            // simplemente no avanza en este ciclo; el siguiente tick lo
            // reintentará automáticamente porque su Estado no cambió.
            try
            {
                await reconciliador.ConsultarEstadoAsync(retiro.IdBrebRetiro, cancellationToken)
                    .ConfigureAwait(false);

                resultados.Add(new ItemResultado(retiro.IdBrebRetiro, Exitoso: true, ErrorTipo: null));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw; // apagado normal del host — no es un error de este retiro
            }
            catch (Exception ex)
            {
                // Saneado por construcción: PassportException nunca incluye
                // secretos/tokens/PII en Message (ver PassportExceptions.cs);
                // cualquier otra excepción sólo registra su tipo, nunca su
                // Message crudo (podría venir de una capa que no garantiza
                // lo mismo). Nunca se libera saldo ni se cambia estado local
                // aquí. El servicio exige una respuesta validada antes de
                // llegar a la función que aplica el estado financiero.
                logger.LogWarning(
                    "BREB_RECONCILIACION_ITEM_ERROR: retiro={Retiro} paymentFingerprint={Fp} errorTipo={ErrorTipo}",
                    retiro.IdBrebRetiro, Fingerprint.Compute(retiro.PassportPaymentId), ex.GetType().Name);
                resultados.Add(new ItemResultado(retiro.IdBrebRetiro, Exitoso: false, ErrorTipo: ex.GetType().Name));
            }
        }

        return resultados;
    }
}
