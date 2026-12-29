using System.Data;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Models;
using Xpay.Api.Exceptions;

namespace Xpay.Api.Services;

// The durable intent is the command. PENDIENTE has never crossed the committed
// send CAS; the same sender may dispatch it once after a process restart.
// ENVIADO never becomes sendable again, even when it has no provider identity.
public sealed class TesoreriaRecuperacionService(XpayDbContext db, IConfiguration config,
    TesoreriaAutorizacionService autorizacion, TesoreriaPagoBancarioService pagos,
    ControlOperacionesFinancieras control, TimeProvider clock)
{
    internal const string DestinoVencido = "NO_ENVIADO_DESTINO_VENCIDO";
    internal const string AutorizacionRevocada = "NO_ENVIADO_AUTORIZACION_REVOCADA";
    internal const string LimiteActual = "NO_ENVIADO_LIMITE_ACTUAL";

    public async Task ProcesarAsync(Guid idIntento, CancellationToken ct = default)
    {
        if (!Habilitado(config, control)) return;
        var row = await db.TesoreriaIntentosPago.AsNoTracking().SingleOrDefaultAsync(x => x.IdIntento == idIntento, ct);
        if (row is null) return;
        if (row.Estado == "ENVIADO_PASSPORT")
        {
            // No lookup by resolution, and no POST when a reply was lost.
            if (!string.IsNullOrWhiteSpace(row.PassportPaymentId)) await pagos.ActualizarAsync(idIntento, ct);
            return;
        }
        if (row.Estado != "PENDIENTE_ENVIO_PASSPORT") return;
        if (await CancelarSiNoEnviadoAsync(idIntento, ct)) return;
        if (!Habilitado(config, control)) return;
        await pagos.EnviarAsync(idIntento, ct); // The existing committed CAS is the only admission to POST.
    }

    // A cancellation races against the same account/row lock as first-send CAS.
    // It cannot release an uncertain HTTP instruction or a previously sent one.
    internal async Task<bool> CancelarSiNoEnviadoAsync(Guid idIntento, CancellationToken ct = default)
    {
        if (!Habilitado(config, control)) return false;
        if (db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("La recuperación necesita una transacción propia.");
        var account = await db.TesoreriaIntentosPago.AsNoTracking().Where(x => x.IdIntento == idIntento)
            .Select(x => (long?)x.IdCuentaOperativa).SingleOrDefaultAsync(ct);
        if (!account.HasValue) return false;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        AppLockHelper.ValidarResultado(await AppLockHelper.AdquirirAsync(db,
            TesoreriaRegistroStore.ClaveCuenta(account.Value), ct), "Tesorería");
        var row = await db.TesoreriaIntentosPago
            .FromSqlInterpolated($"SELECT * FROM dbo.tesoreria_intentos_pago WITH (UPDLOCK,HOLDLOCK) WHERE id_intento={idIntento}")
            .SingleOrDefaultAsync(ct);
        if (row is null) return false;
        await db.Entry(row).ReloadAsync(ct);
        if (!PuedeCancelarAntesEnvio(row)) { await tx.CommitAsync(ct); return false; }
        var now = clock.GetUtcNow().UtcDateTime;
        string? reason = row.PassportResolutionExpiresAtUtc <= now ? DestinoVencido : null;
        if (reason is null)
        {
            var destination = await db.TesoreriaDestinos.AsNoTracking().SingleOrDefaultAsync(x => x.IdPreparacion == row.IdPreparacion, ct);
            // A missing/mismatched row is a data inconsistency, not proof that
            // a bank operation failed. Keep its reservation for review.
            if (destination is null || destination.IdGasto != row.IdGasto || destination.IdUsuarioActor != row.IdUsuarioActor)
                throw new InvalidOperationException("La preparación requiere revisión; se conserva la reserva.");
            try
            {
                var current = await autorizacion.ExigirAsync(row.IdUsuarioActor, ct);
                if (current != destination.VersionSeguridadActor) reason = AutorizacionRevocada;
            }
            catch (UnauthorizedAccessException) { reason = AutorizacionRevocada; }
        }
        if (reason is null)
        {
            try { await TesoreriaLimiteEnvio.ExigirAsync(db, control, row, now, ct); }
            catch (OperacionFinancieraBloqueadaException ex) when (ex.EsLimite) { reason = LimiteActual; }
        }
        if (reason is null) { await tx.CommitAsync(ct); return false; }
        var expense = await db.TesoreriaGastos.SingleAsync(x => x.IdGasto == row.IdGasto, ct);
        var reserve = await db.TesoreriaReservas.SingleAsync(x => x.IdIntento == row.IdIntento, ct);
        await db.Entry(expense).ReloadAsync(ct); await db.Entry(reserve).ReloadAsync(ct);
        ExigirCancelacionCoherente(row, expense, reserve);
        if (!Habilitado(config, control)) throw new InvalidOperationException("La recuperación está pausada.");
        row.Estado = "ERROR"; row.CodigoError = reason; row.FechaFinalizacion = now; row.FechaActualizacion = now;
        expense.Estado = "ERROR"; expense.FechaActualizacion = now;
        reserve.Estado = "LIBERADA"; reserve.FechaFinalizacion = now;
        db.Auditorias.Add(new() { IdUsuario = row.IdUsuarioActor, Modulo = "TESORERIA", Accion = "CANCELACION_ANTES_ENVIO",
            Entidad = "tesoreria_gastos", IdEntidad = row.IdGasto.ToString("D"), Resultado = "EXITOSO", FechaEvento = now,
            Observacion = reason + "; el marcador de envío no existía y se liberó la reserva bruta." });
        await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return true;
    }

    internal static bool Habilitado(IConfiguration config, ControlOperacionesFinancieras control) =>
        config[TesoreriaPagoBancarioService.ClavePagos] == "true"
        && config[TesoreriaPagoBancarioService.ClaveCobertura] == "true" && control.EstaHabilitado();

    internal static bool PuedeCancelarAntesEnvio(TesoreriaIntentoPago row) =>
        row.Estado == "PENDIENTE_ENVIO_PASSPORT" && !row.FechaEnvioPassport.HasValue
        && row.PassportPaymentId is null && !row.IdTransaccionLedger.HasValue && !row.FechaFinalizacion.HasValue;

    internal static void ExigirCancelacionCoherente(TesoreriaIntentoPago row, TesoreriaGasto expense, TesoreriaReserva reserve)
    {
        if (!PuedeCancelarAntesEnvio(row) || row.IdGasto != expense.IdGasto || row.IdIntento != reserve.IdIntento
            || row.IdCuentaOperativa != expense.IdCuentaOperativa || row.IdCuentaOperativa != reserve.IdCuentaOperativa
            || row.VersionGasto != expense.Version || expense.Estado != "RESERVADO" || reserve.Estado != "ACTIVA"
            || expense.NetoProveedor != row.NetoProveedor || expense.Moneda != "COP" || row.Moneda != "COP"
            || reserve.Neto != row.NetoProveedor || reserve.Bruto != expense.ReservaBruta || reserve.Retenido != expense.TotalRetenciones
            || reserve.Bruto != reserve.Neto + reserve.Retenido || reserve.Bruto <= 0 || reserve.Neto <= 0 || reserve.Retenido < 0)
            throw new InvalidOperationException("No se pudo demostrar una reserva sin envío; se conserva para revisión.");
    }
}

public sealed class TesoreriaRecuperacionWorker(IServiceScopeFactory scopes, IConfiguration config,
    ControlOperacionesFinancieras control, ILogger<TesoreriaRecuperacionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        do
        {
            if (TesoreriaRecuperacionService.Habilitado(config, control))
            {
                try { await BarridoAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
                catch { logger.LogWarning("TESORERIA_RECUPERACION_PENDIENTE: el barrido se conserva para el próximo ciclo."); }
            }
        } while (!stoppingToken.IsCancellationRequested && await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task BarridoAsync(CancellationToken ct)
    {
        if (!TesoreriaRecuperacionService.Habilitado(config, control)) return;
        List<Guid> pending;
        using (var scope = scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<XpayDbContext>();
            pending = await db.TesoreriaIntentosPago.AsNoTracking()
                .Where(x => x.Estado == "PENDIENTE_ENVIO_PASSPORT" || x.Estado == "ENVIADO_PASSPORT" && x.PassportPaymentId != null)
                .OrderBy(x => x.FechaCreacion).ThenBy(x => x.IdIntento).Select(x => x.IdIntento).Take(100).ToListAsync(ct);
        }
        foreach (var id in pending)
        {
            if (ct.IsCancellationRequested || !TesoreriaRecuperacionService.Habilitado(config, control)) return;
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<TesoreriaRecuperacionService>().ProcesarAsync(id, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch { logger.LogWarning("TESORERIA_RECUPERACION_PENDIENTE: intento={Intento}; reserva conservada para revisión.", id); }
        }
    }
}
