using System.Data;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

public interface ITesoreriaPagoIntentoStore
{
    Task<TesoreriaIntentoPago> ObtenerAsync(Guid idIntento, CancellationToken ct = default);
    // True means that the send marker committed in its own transaction.
    Task<bool> IntentarMarcarEnviadoAsync(Guid idIntento, PassportCreatePaymentRequest request, CancellationToken ct = default);
    Task MarcarInciertoAsync(Guid idIntento, string codigo, CancellationToken ct = default);
}

// A replay only retrieves the durable receipt. Recovery may dispatch a durable
// PENDIENTE intent through the same CAS; ENVIADO never permits another POST.
// There is no resolution search or path through a personal Wallet.
public sealed class TesoreriaPagoBancarioService(
    ITesoreriaPagoIntentoStore store, IPassportPaymentClient passport,
    IConfiguration config, ControlOperacionesFinancieras control,
    ITesoreriaContabilidadPago contabilidad, ILogger<TesoreriaPagoBancarioService> logger)
{
    public const string ClavePagos = "XPAY_TESORERIA_PAGOS_HABILITADOS";
    public const string ClaveCobertura = "XPAY_TESORERIA_COBERTURA_HABILITADA";

    public async Task<TesoreriaIntentoPago> EnviarAsync(Guid idIntento, CancellationToken ct = default)
    {
        var intento = await store.ObtenerAsync(idIntento, ct);
        if (intento.Estado != "PENDIENTE_ENVIO_PASSPORT") return intento;

        ExigirInterruptores();
        var request = TesoreriaPaymentRequestBuilder.Build(intento,
            config[PassportOptions.EnvOperationalAccountId], config[PassportOptions.EnvBaseUrl], DateTime.UtcNow);
        if (!await store.IntentarMarcarEnviadoAsync(idIntento, request, ct))
            return await store.ObtenerAsync(idIntento, ct);

        // The CAS transaction has already committed before the only POST.
        // Even cancellation or loss of the HTTP response cannot make it sendable again.
        PassportPaymentResponse response;
        try
        {
            response = await passport.CreateBrebPaymentAsync(request, ct);
        }
        catch (Exception ex) when (ex is PassportException or HttpRequestException or OperationCanceledException or TimeoutException)
        {
            await ConservarIncierto(idIntento, "ENVIO_INCIERTO");
            return await store.ObtenerAsync(idIntento, CancellationToken.None);
        }

        return await AplicarRespuestaAsync(intento, response, request.AccountId, ct);
    }

    public async Task<TesoreriaIntentoPago> ActualizarAsync(Guid idIntento, CancellationToken ct = default)
    {
        var intento = await store.ObtenerAsync(idIntento, ct);
        if (intento.Estado is "LIQUIDADO" or "RECHAZADO" or "ERROR") return intento;
        // An uncertain outbound instruction without an ID stays reserved for
        // review. Looking up by resolution or sending again is never allowed.
        if (string.IsNullOrWhiteSpace(intento.PassportPaymentId)) return intento;
        if (intento.Estado != "ENVIADO_PASSPORT")
            throw new InvalidOperationException("La intención no permite consultar un pago bancario.");
        if (!Guid.TryParse(intento.PassportPaymentId, out var paymentId) || paymentId == Guid.Empty)
        {
            await ConservarIncierto(idIntento, "IDENTIDAD_REQUIERE_REVISION");
            return await store.ObtenerAsync(idIntento, ct);
        }

        ExigirInterruptores();
        var accountId = config[PassportOptions.EnvOperationalAccountId];
        TesoreriaPaymentRequestBuilder.ExigirOrigen(intento, accountId, config[PassportOptions.EnvBaseUrl]);
        PassportPaymentResponse response;
        try
        {
            response = await passport.RetrievePaymentAsync(intento.PassportPaymentId, ct);
        }
        catch (Exception ex) when (ex is PassportException or HttpRequestException or OperationCanceledException or TimeoutException)
        {
            await ConservarIncierto(idIntento, "CONSULTA_INCIERTA");
            return await store.ObtenerAsync(idIntento, CancellationToken.None);
        }

        return await AplicarRespuestaAsync(intento, response, accountId!, ct);
    }

    private async Task<TesoreriaIntentoPago> AplicarRespuestaAsync(
        TesoreriaIntentoPago intento, PassportPaymentResponse response, string accountId, CancellationToken ct)
    {
        string estado;
        try { estado = TesoreriaPaymentResponseValidator.Validar(intento, response, accountId); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentNullException)
        {
            await ConservarIncierto(intento.IdIntento, "RESPUESTA_REQUIERE_REVISION");
            return await store.ObtenerAsync(intento.IdIntento, CancellationToken.None);
        }
        // Both transient identity capture and final accounting use the same
        // locked, idempotent application; polling cannot bypass it.
        await contabilidad.AplicarAsync(intento.IdIntento, response, estado, ct);
        return await store.ObtenerAsync(intento.IdIntento, ct);
    }

    private void ExigirInterruptores()
    {
        if (!string.Equals(config[ClavePagos], "true", StringComparison.Ordinal)
            || !string.Equals(config[ClaveCobertura], "true", StringComparison.Ordinal))
            throw new InvalidOperationException("Los pagos de tesorería no están habilitados.");
        control.ExigirInterruptor();
    }

    private async Task ConservarIncierto(Guid idIntento, string codigo)
    {
        logger.LogWarning("TESORERIA_PAGO_REQUIERE_REVISION: intento={Intento} codigo={Codigo}", idIntento, codigo);
        // Request cancellation must not turn a completed POST into a new attempt.
        // The durable ENVIADO marker survives even if saving this diagnostic fails.
        await store.MarcarInciertoAsync(idIntento, codigo, CancellationToken.None);
    }
}

public sealed class TesoreriaPagoIntentoStore(
    XpayDbContext db, IConfiguration config, ControlOperacionesFinancieras control,
    TesoreriaAutorizacionService autorizacion, TesoreriaCuentaService cuenta) : ITesoreriaPagoIntentoStore
{
    public async Task<TesoreriaIntentoPago> ObtenerAsync(Guid idIntento, CancellationToken ct = default) =>
        await db.TesoreriaIntentosPago.AsNoTracking().SingleOrDefaultAsync(x => x.IdIntento == idIntento, ct)
            ?? throw new KeyNotFoundException("Intención de pago no encontrada.");

    public async Task<bool> IntentarMarcarEnviadoAsync(Guid idIntento, PassportCreatePaymentRequest request, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("La intención y su reserva deben estar confirmadas antes del envío.");

        var accountId = await db.TesoreriaIntentosPago.AsNoTracking().Where(x => x.IdIntento == idIntento)
            .Select(x => (long?)x.IdCuentaOperativa).SingleOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException("Intención de pago no encontrada.");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        if (await AppLockHelper.AdquirirAsync(db, TesoreriaRegistroStore.ClaveCuenta(accountId), ct) < 0)
            throw new InvalidOperationException("La cuenta operativa está actualizándose. Conserva la misma operación.");
        var intento = await db.TesoreriaIntentosPago
            .FromSqlInterpolated($"SELECT * FROM dbo.tesoreria_intentos_pago WITH (UPDLOCK,HOLDLOCK) WHERE id_intento={idIntento}")
            .AsNoTracking().SingleOrDefaultAsync(ct) ?? throw new KeyNotFoundException("Intención de pago no encontrada.");
        if (intento.Estado != "PENDIENTE_ENVIO_PASSPORT")
        {
            await tx.CommitAsync(ct);
            return false;
        }

        if (config[TesoreriaPagoBancarioService.ClavePagos] != "true"
            || config[TesoreriaPagoBancarioService.ClaveCobertura] != "true")
            throw new InvalidOperationException("Los pagos de tesorería no están habilitados.");
        control.ExigirInterruptor();
        var actorVersion = await autorizacion.ExigirAsync(intento.IdUsuarioActor, ct);
        var origin = await cuenta.ExigirAsync(ct);
        if (intento.IdCuentaOperativa != accountId || origin.IdCuentaOperativa != intento.IdCuentaOperativa
            || origin.AccountIdFingerprint != intento.AccountIdFingerprint
            || origin.ConfigKeyReference != intento.ConfigKeyReference || origin.Ambiente != intento.Ambiente)
            throw new InvalidOperationException("El origen del pago requiere revisión.");

        var now = DateTime.UtcNow;
        var freshRequest = TesoreriaPaymentRequestBuilder.Build(intento,
            config[PassportOptions.EnvOperationalAccountId], config[PassportOptions.EnvBaseUrl], now);
        if (request != freshRequest || intento.FechaEnvioPassport.HasValue || intento.PassportPaymentId is not null)
            throw new InvalidOperationException("La intención de pago cambió antes del envío.");
        var gasto = await db.TesoreriaGastos.AsNoTracking().SingleOrDefaultAsync(x => x.IdGasto == intento.IdGasto, ct);
        var destino = await db.TesoreriaDestinos.AsNoTracking().SingleOrDefaultAsync(x => x.IdPreparacion == intento.IdPreparacion, ct);
        var reserva = await db.TesoreriaReservas.AsNoTracking().SingleOrDefaultAsync(x => x.IdIntento == idIntento, ct);
        if (gasto is null || destino is null || reserva is null
            || gasto.Estado != "RESERVADO" || gasto.Version != intento.VersionGasto
            || gasto.IdCuentaOperativa != intento.IdCuentaOperativa || gasto.NetoProveedor != intento.NetoProveedor
            || gasto.Moneda != intento.Moneda || gasto.ReservaBruta != reserva.Bruto
            || reserva.Estado != "ACTIVA" || reserva.IdCuentaOperativa != intento.IdCuentaOperativa
            || reserva.Neto != intento.NetoProveedor || reserva.Bruto != reserva.Neto + reserva.Retenido
            || reserva.Retenido != gasto.TotalRetenciones || reserva.Bruto <= 0 || reserva.Retenido < 0
            || destino.IdGasto != intento.IdGasto || destino.VersionGasto != intento.VersionGasto
            || destino.IdUsuarioActor != intento.IdUsuarioActor || destino.FechaConsumo is null
            || destino.FechaExpiracion <= now || destino.PassportResolutionId != intento.PassportResolutionId
            || destino.FechaExpiracion != intento.PassportResolutionExpiresAtUtc
            || destino.NetoProveedor != intento.NetoProveedor || destino.Moneda != intento.Moneda
            || destino.VersionSeguridadActor != actorVersion)
            throw new InvalidOperationException("La preparación o la reserva del pago requiere revisión.");

        await TesoreriaLimiteEnvio.ExigirAsync(db, control, intento, now, ct);

        var changed = await db.TesoreriaIntentosPago.Where(x => x.IdIntento == idIntento && x.Estado == "PENDIENTE_ENVIO_PASSPORT")
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Estado, "ENVIADO_PASSPORT")
                .SetProperty(x => x.FechaEnvioPassport, now).SetProperty(x => x.FechaActualizacion, now), ct);
        if (changed != 1) { await tx.RollbackAsync(ct); return false; }
        var gastosChanged = await db.TesoreriaGastos.Where(x => x.IdGasto == intento.IdGasto && x.Estado == "RESERVADO")
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Estado, "ENVIADO_PASSPORT").SetProperty(x => x.FechaActualizacion, now), ct);
        if (gastosChanged != 1)
            throw new InvalidOperationException("El gasto cambió antes del envío bancario.");
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task MarcarInciertoAsync(Guid idIntento, string codigo, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("La actualización del envío incierto necesita su propia transacción.");
        // The bank request already ended. Persist only its diagnostic marker
        // under the common guard; the committed send marker stays irreversible.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.TesoreriaIntentosPago.Where(x => x.IdIntento == idIntento && x.Estado == "ENVIADO_PASSPORT")
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.CodigoError, codigo).SetProperty(x => x.FechaActualizacion, DateTime.UtcNow), ct);
        await tx.CommitAsync(ct);
    }
}
