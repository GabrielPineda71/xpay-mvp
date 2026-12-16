using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Data;
using Xpay.Api.Integrations.Pasarela;
using Xpay.Api.Models;
using Xpay.Api.Common;

namespace Xpay.Api.Services;

public interface IPasarelaNotificacionWriter
{
    Task EncolarPagoAsync(PasarelaCobro cobro, PasarelaPago pago, CancellationToken ct);
}

/// <summary>Called inside the payment/ledger transaction. Never saves, commits or contacts another server.</summary>
public sealed class PasarelaNotificacionWriter(XpayDbContext db) : IPasarelaNotificacionWriter
{
    public async Task EncolarPagoAsync(PasarelaCobro cobro, PasarelaPago pago, CancellationToken ct)
    {
        if (!cobro.IdIntegracion.HasValue) return;
        if (cobro.IdCobro <= 0 || pago.IdPago <= 0 || cobro.IdPago != pago.IdPago
            || cobro.Estado != "PAID" || pago.Estado != "PAID" || !pago.IdTransaccionLedger.HasValue
            || cobro.Monto != pago.Monto || cobro.Moneda != "COP" || pago.Moneda != "COP"
            || cobro.IdComercio != pago.IdComercio || cobro.IdEstablecimiento != pago.IdEstablecimiento)
            throw new InvalidOperationException("No se puede notificar un pago sin confirmación final.");
        var integration = await db.PasarelaIntegraciones.SingleAsync(x => x.IdIntegracion == cobro.IdIntegracion
            && x.IdComercio == cobro.IdComercio && x.IdComercioAliado == cobro.IdComercioAliado
            && x.IdEstablecimiento == cobro.IdEstablecimiento, ct);
        if (db.PasarelaNotificaciones.Local.Any(x => x.IdIntegracion == integration.IdIntegracion && x.IdCobro == cobro.IdCobro && x.TipoEvento == "payment.paid")
            || await db.PasarelaNotificaciones.AnyAsync(x => x.IdIntegracion == integration.IdIntegracion
                && x.IdCobro == cobro.IdCobro && x.TipoEvento == "payment.paid", ct)) return;
        var id = Guid.NewGuid();
        var now = DateTime.UtcNow;
        var body = JsonSerializer.Serialize(new
        {
            type = "payment.paid", eventId = id, createdAt = now,
            data = new { idCobro = cobro.IdPublico, idIntegracion = integration.IdPublico,
                idComercio = cobro.IdComercio, tiendaOrigen = integration.TiendaOrigen,
                referenciaPedido = cobro.ReferenciaPedido, monto = pago.Monto, moneda = pago.Moneda,
                estado = "PAID", idPago = pago.IdPublico }
        });
        db.PasarelaNotificaciones.Add(new PasarelaNotificacion
        {
            IdIntegracion = integration.IdIntegracion, IdCobro = cobro.IdCobro, IdEvento = id,
            TipoEvento = "payment.paid", CuerpoJson = body, FechaCreacionUtc = now,
            ProximoIntentoUtc = now, Estado = "PENDING"
        });
    }
}

/// <summary>Durable leases; at-least-once delivery. Recipients must atomically deduplicate the stable event ID.</summary>
public sealed class PasarelaNotificacionWorker(XpayDbContext db, PasarelaIntegracionService integrations,
    IPasarelaCallbackTransport transport, IConfiguration configuration, IAmbienteXpay environment)
{
    public const string WorkerFlag = "XPAY_PASARELA_NOTIFICACIONES_ENABLED";
    public async Task<int> EjecutarLoteAsync(CancellationToken ct)
    {
        if (!Enabled(configuration[PasarelaIntegracionService.FeatureFlag]) || !Enabled(configuration[WorkerFlag])) return 0;
        // A malformed manual list closes every path, including the new policy.
        if(!PasarelaNotificacionDeliveryPolicy.ExplicitSelectionIsValid(configuration))return 0;
        var allowed = PasarelaNotificacionDeliveryPolicy.AllowedIds(configuration, environment);
        var approvedAdmins=ComercioPasarelaCobrosService.AdministradoresAprobadosHabilitados(configuration);
        if (allowed is { Length: 0 } && !approvedAdmins) return 0;
        var now = DateTime.UtcNow;
        var candidates = db.PasarelaNotificaciones.AsNoTracking().Where(x => x.Estado == "PENDING"
            && x.ProximoIntentoUtc <= now && (x.LeaseHastaUtc == null || x.LeaseHastaUtc < now));
        if (allowed is not null)
            candidates = candidates.Where(x => db.PasarelaIntegraciones.Any(i => i.IdIntegracion == x.IdIntegracion
                && (allowed.Contains(i.IdPublico) || approvedAdmins && i.Estado=="ACTIVE" && i.FechaVerificacionUtc!=null
                    && db.ComercioUsuarios.Any(m=>m.IdUsuario==i.IdActorUsuario && m.IdComercioExistente==i.IdComercio
                        && m.IdComercioAliado==i.IdComercioAliado && m.Estado=="ACTIVO" && m.RolComercio=="ADMIN_COMERCIO"))));
        var ids = await candidates
            .OrderBy(x => x.ProximoIntentoUtc).Select(x => x.IdNotificacion).Take(10).ToListAsync(ct);
        var delivered = 0;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            var lease = Guid.NewGuid();
            now = DateTime.UtcNow;
            var taken = await db.PasarelaNotificaciones.Where(x => x.IdNotificacion == id && x.Estado == "PENDING"
                && x.ProximoIntentoUtc <= now && (x.LeaseHastaUtc == null || x.LeaseHastaUtc < now))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.LeaseToken, lease)
                    .SetProperty(x => x.LeaseHastaUtc, now.AddMinutes(1))
                    .SetProperty(x => x.Intentos, x => x.Intentos + 1), ct);
            if (taken != 1) continue;
            var row = await db.PasarelaNotificaciones.AsNoTracking().SingleAsync(x => x.IdNotificacion == id && x.LeaseToken == lease, ct);
            var failure = "CALLBACK_UNAVAILABLE";
            var success = false;
            try
            {
                var integration = await db.PasarelaIntegraciones.AsNoTracking().SingleAsync(x => x.IdIntegracion == row.IdIntegracion, ct);
                // Recheck the selected row after taking its lease. Verified
                // callback ownership never comes from the stored event payload.
                var selected=allowed is null || allowed.Contains(integration.IdPublico);
                if(!selected && approvedAdmins && integration.Estado=="ACTIVE" && integration.FechaVerificacionUtc!=null)
                    selected=await db.ComercioUsuarios.AnyAsync(m=>m.IdUsuario==integration.IdActorUsuario
                        && m.IdComercioExistente==integration.IdComercio && m.IdComercioAliado==integration.IdComercioAliado
                        && m.Estado=="ACTIVO" && m.RolComercio=="ADMIN_COMERCIO",ct);
                if (!selected) failure = "INTEGRATION_NOT_SELECTED";
                else if (!await integrations.PuedeEntregarAsync(integration, ct)) failure = "INTEGRATION_UNAVAILABLE";
                else
                {
                    var cobro = await db.PasarelaCobros.AsNoTracking().SingleOrDefaultAsync(x => x.IdCobro == row.IdCobro
                        && x.IdIntegracion == integration.IdIntegracion && x.IdComercio == integration.IdComercio, ct);
                    var paid = cobro?.IdPago is long paymentId && await db.PasarelaPagos.AsNoTracking().AnyAsync(x => x.IdPago == paymentId
                        && x.IdCobro == row.IdCobro && x.Estado == "PAID" && x.IdTransaccionLedger != null
                        && x.IdComercio == integration.IdComercio && x.Monto == cobro.Monto && x.Moneda == "COP", ct);
                    if (cobro?.Estado != "PAID" || !paid) failure = "PAYMENT_NOT_CONFIRMED";
                    else
                    {
                        var target = PasarelaCallbackPolicy.ValidateRegistration(integration.TiendaOrigen, integration.CallbackPath).Target;
                        var result = await transport.SendAsync(target, row.IdEvento, row.CuerpoJson, integrations.Unprotect(integration), ct);
                        success = ValidAcknowledgement(result, row.IdEvento);
                        failure = success ? "" : result.Success ? "CALLBACK_ACK_INVALID" : result.FailureCode;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { failure = "CALLBACK_UNAVAILABLE"; } // Do not log URLs, credentials, payloads or response bodies.
            now = DateTime.UtcNow;
            var finalState = success ? "DELIVERED" : "PENDING";
            await db.PasarelaNotificaciones.Where(x => x.IdNotificacion == id && x.LeaseToken == lease && x.Estado == "PENDING")
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Estado, finalState)
                    .SetProperty(x => x.UltimoCodigo, success ? null : failure)
                    .SetProperty(x => x.FechaEntregaUtc, success ? now : null)
                    .SetProperty(x => x.ProximoIntentoUtc, now.AddSeconds(BackoffSeconds(row.Intentos)))
                    .SetProperty(x => x.LeaseToken, (Guid?)null).SetProperty(x => x.LeaseHastaUtc, (DateTime?)null), ct);
            if (success) delivered++;
        }
        return delivered;
    }
    internal static int BackoffSeconds(int attempts) => (int)Math.Min(21600, 15 * Math.Pow(2, Math.Clamp(attempts - 1, 0, 11)));
    internal static bool ValidAcknowledgement(PasarelaCallbackResult result, Guid eventId)
    {
        if (!result.Success || result.StatusCode != 200) return false;
        try
        {
            using var json = JsonDocument.Parse(result.Body);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.EnumerateObject().Count() == 2
                && json.RootElement.TryGetProperty("received", out var received) && received.ValueKind == JsonValueKind.True
                && json.RootElement.TryGetProperty("eventId", out var id) && id.ValueKind == JsonValueKind.String
                && id.GetString() == eventId.ToString("D");
        }
        catch (JsonException) { return false; }
    }
    private static bool Enabled(string? value) => bool.TryParse(value, out var flag) && flag;
}

public sealed class PasarelaNotificacionRunner(IServiceScopeFactory scopes, IConfiguration configuration,
    ILogger<PasarelaNotificacionRunner> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        do
        {
            if (bool.TryParse(configuration[PasarelaNotificacionWorker.WorkerFlag], out var enabled) && enabled
                && bool.TryParse(configuration[PasarelaIntegracionService.FeatureFlag], out var feature) && feature)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<PasarelaNotificacionWorker>().EjecutarLoteAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch (Exception) { logger.LogWarning("PASARELA_NOTIFICACIONES: lote pendiente; se recuperará en el siguiente ciclo."); }
            }
        } while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken));
    }
}
