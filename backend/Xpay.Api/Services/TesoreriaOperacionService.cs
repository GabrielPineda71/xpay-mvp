using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

// A directory preview has no monetary effect. Confirmation commits the immutable
// provider intent and gross reservation before invoking the dedicated sender.
public sealed class TesoreriaOperacionService(
    XpayDbContext db, IPassportKeyClient keys, TesoreriaPagoBancarioService pagos,
    TesoreriaAutorizacionService autorizacion, TesoreriaCuentaService cuentas,
    TesoreriaCoberturaService cobertura, TesoreriaRegistroStore registro,
    IConfiguration config, ControlOperacionesFinancieras control, TimeProvider clock)
{
    public const string ClavePreparacion = "XPAY_TESORERIA_PREPARACION_HABILITADA";
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<TesoreriaDestinoResponse> PrepararDestinoAsync(
        long actor, Guid idGasto, PrepararTesoreriaDestinoRequest request, CancellationToken ct = default)
    {
        ExigirPreparacion(); ArgumentNullException.ThrowIfNull(request);
        if (idGasto == Guid.Empty) throw new ArgumentException("El gasto no es válido.");
        var value = BrebDestinoOperacionResolver.NormalizarValorAutomatico(request.Llave);
        var versionActor = await autorizacion.ExigirAsync(actor, ct);
        var source = await cuentas.ExigirAsync(ct);
        var gasto = await GastoPreparables(idGasto, source.IdCuentaOperativa, ct);
        var customer = config[PassportOptions.EnvOperationalCustomerId]!;
        await RegistrarConsultaAsync(actor, idGasto, ct);
        ExigirPreparacion();
        var response = await keys.ResolveKeyValueAsync(new(customer, new(value)), ct);
        var destino = ConstruirDestino(response, value, customer, actor, versionActor, gasto, Now);

        if (db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("La preparación requiere una transacción propia.");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            await BloquearCuenta(source.IdCuentaOperativa, ct);
            ExigirPreparacion();
            if (await autorizacion.ExigirAsync(actor, ct) != versionActor
                || !MismaCuenta(source, await cuentas.ExigirAsync(ct))
                || config[PassportOptions.EnvOperationalCustomerId] != customer)
                throw new UnauthorizedAccessException();
            var fresh = await GastoPreparables(idGasto, source.IdCuentaOperativa, ct);
            if (fresh.Version != gasto.Version || fresh.NetoProveedor != gasto.NetoProveedor
                || fresh.Moneda != gasto.Moneda || destino.FechaExpiracion <= Now)
                throw new IdempotencyConflictException("El gasto o la validación del destinatario cambió.");
            db.TesoreriaDestinos.Add(destino);
            var changed = await db.TesoreriaGastos.Where(x => x.IdGasto == idGasto && x.Version == gasto.Version
                    && (x.Estado == "BORRADOR" || x.Estado == "PREPARADO"))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Estado, "PREPARADO").SetProperty(x => x.FechaActualizacion, Now), ct);
            if (changed != 1) throw new IdempotencyConflictException("El gasto cambió. Consulta su expediente.");
            db.Auditorias.Add(Auditoria(actor, idGasto, "DESTINO_PREPARADO", "Destinatario consultado; no se reservó dinero.", Now));
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        }
        catch { await tx.RollbackAsync(ct); db.ChangeTracker.Clear(); throw; }
        return DestinoResponse(destino);
    }

    public async Task<IdempotentOperationResult<TesoreriaGastoResponse>> ConfirmarAsync(
        long actor, Guid idGasto, ConfirmarTesoreriaGastoRequest request,
        PruebaPinTransaccional? prueba, CancellationToken ct = default)
    {
        ValidarConfirmacion(idGasto, request);
        // Plaintext PIN is consumed by the PIN filter; it is never part of the
        // durable request hash, provider request, audit or receipt.
        request.Pin = null;
        await autorizacion.ExigirAsync(actor, ct);
        var previous = await ReplayAsync(actor, idGasto, request, ct);
        if (previous is not null)
            return new(await registro.ObtenerGastoAsync(actor, previous.IdCuentaOperativa, idGasto, ct), true);
        if (!request.TitularConfirmado) throw new ArgumentException("Confirma expresamente el titular del destinatario.");
        ExigirPagos();
        var source = await cuentas.ExigirAsync(ct);

        IdempotentOperationResult<TesoreriaIntentoPago> committed;
        try
        {
        committed = await cobertura.EjecutarCoherenteAsync(actor, source.IdCuentaOperativa, async snapshot =>
        {
            if (db.Database.CurrentTransaction is null || snapshot.IdCuentaOperativa != source.IdCuentaOperativa)
                throw new InvalidOperationException("La reserva requiere el corte de cobertura y su transacción activa.");
            // A concurrent identical confirmation wins without consuming another
            // PIN capability or reserving again. UUID ownership lasts indefinitely.
            var replay = await ReplayAsync(actor, idGasto, request, ct);
            if (replay is not null) return new IdempotentOperationResult<TesoreriaIntentoPago>(replay, true);
            ExigirPagos();
            var versionActor = await autorizacion.ExigirAsync(actor, ct);
            if (!MismaCuenta(source, await cuentas.ExigirAsync(ct)))
                throw new InvalidOperationException("La cuenta operativa cambió antes de reservar.");
            if (prueba is null) throw new UnauthorizedAccessException("Se requiere un PIN transaccional vigente.");
            prueba.ExigirActor(actor); await prueba.RevalidarAsync(db, actor, ct);

            var gasto = await db.TesoreriaGastos
                .FromSqlInterpolated($"SELECT * FROM dbo.tesoreria_gastos WITH (UPDLOCK,HOLDLOCK) WHERE id_gasto={idGasto}")
                .AsNoTracking().SingleOrDefaultAsync(ct) ?? throw new KeyNotFoundException("Gasto no encontrado.");
            if (gasto.IdCuentaOperativa != source.IdCuentaOperativa) throw new KeyNotFoundException("Gasto no encontrado.");
            if (gasto.Version != request.VersionEsperada || gasto.Estado is not ("BORRADOR" or "PREPARADO")
                || await db.TesoreriaIntentosPago.AsNoTracking().AnyAsync(x => x.IdGasto == idGasto, ct))
                throw new IdempotencyConflictException("El gasto ya tiene una intención o cambió. Consulta su expediente.");
            var destino = await db.TesoreriaDestinos
                .FromSqlInterpolated($"SELECT * FROM dbo.tesoreria_destinos WITH (UPDLOCK,HOLDLOCK) WHERE id_preparacion={request.IdPreparacion}")
                .AsNoTracking().SingleOrDefaultAsync(ct) ?? throw new KeyNotFoundException("Preparación no encontrada.");
            var now = Now;
            ExigirDestino(destino, gasto, actor, versionActor, now);
            var start = ControlOperacionesFinancieras.InicioDiaColombiaUtc(now); var end = start.AddDays(1);
            var daily = await db.TesoreriaIntentosPago.Where(x => x.IdCuentaOperativa == source.IdCuentaOperativa
                    && x.IdUsuarioActor == actor && x.FechaCreacion >= start && x.FechaCreacion < end
                    && x.Estado != "RECHAZADO" && x.Estado != "ERROR")
                .SumAsync(x => (decimal?)x.NetoProveedor, ct) ?? 0m;
            control.ExigirPagoTesoreria(gasto.NetoProveedor, daily, now);
            snapshot.ExigirMargen(gasto.ReservaBruta);
            await ExigirPresupuesto(gasto, ct);

            var intento = new TesoreriaIntentoPago
            {
                IdIntento = request.IdOperacion, IdOperacion = request.IdOperacion, IdGasto = idGasto,
                IdPreparacion = destino.IdPreparacion, IdCuentaOperativa = source.IdCuentaOperativa, IdUsuarioActor = actor,
                RequestHash = HashConfirmacion(actor, source.IdCuentaOperativa, idGasto, request, gasto.NetoProveedor, gasto.ReservaBruta),
                VersionGasto = gasto.Version, Estado = "PENDIENTE_ENVIO_PASSPORT", NetoProveedor = gasto.NetoProveedor, Moneda = gasto.Moneda,
                PassportResolutionId = destino.PassportResolutionId, PassportResolutionExpiresAtUtc = destino.FechaExpiracion,
                AccountIdFingerprint = source.AccountIdFingerprint, ConfigKeyReference = source.ConfigKeyReference, Ambiente = source.Ambiente,
                FechaCreacion = now, FechaActualizacion = now
            };
            db.TesoreriaIntentosPago.Add(intento);
            db.TesoreriaReservas.Add(new() { IdIntento = intento.IdIntento, IdCuentaOperativa = source.IdCuentaOperativa,
                Bruto = gasto.ReservaBruta, Neto = gasto.NetoProveedor, Retenido = gasto.TotalRetenciones, Estado = "ACTIVA", FechaCreacion = now });
            var consumed = await db.TesoreriaDestinos.Where(x => x.IdPreparacion == destino.IdPreparacion && x.FechaConsumo == null)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.FechaConsumo, now), ct);
            var reserved = await db.TesoreriaGastos.Where(x => x.IdGasto == idGasto && x.Version == gasto.Version
                    && (x.Estado == "BORRADOR" || x.Estado == "PREPARADO"))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Estado, "RESERVADO").SetProperty(x => x.FechaActualizacion, now), ct);
            if (consumed != 1 || reserved != 1) throw new IdempotencyConflictException("El gasto ya está en confirmación. Consulta su expediente.");
            ExigirDestino(destino, gasto, actor, versionActor, Now);
            db.Auditorias.Add(AuditoriaReserva(actor, gasto, intento, snapshot.VersionCobertura, now));
            await db.SaveChangesAsync(ct);
            return new IdempotentOperationResult<TesoreriaIntentoPago>(intento, false);
        }, ct);
        }
        catch { db.ChangeTracker.Clear(); throw; }

        if (!committed.Replayed)
        {
            if (db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
                throw new InvalidOperationException("La reserva aún no está confirmada; no se envió al banco.");
            await pagos.EnviarAsync(committed.Data.IdIntento, ct);
        }
        return new(await registro.ObtenerGastoAsync(actor, committed.Data.IdCuentaOperativa, idGasto, ct), committed.Replayed);
    }

    public async Task<TesoreriaGastoResponse> ConsultarAsync(long actor, Guid idGasto, CancellationToken ct = default)
    {
        await autorizacion.ExigirAsync(actor, ct);
        var source = await cuentas.ExigirAsync(ct);
        return await registro.ObtenerGastoAsync(actor, source.IdCuentaOperativa, idGasto, ct);
    }

    // Recovery by the original UUID reads local persisted evidence first. It
    // never performs a directory lookup, sends a payment or needs another PIN.
    public async Task<TesoreriaGastoResponse?> ObtenerIntentoAsync(long actor, Guid idOperacion, CancellationToken ct = default)
    {
        if (idOperacion == Guid.Empty) throw new ArgumentException("La operación no es válida.");
        await autorizacion.ExigirAsync(actor, ct);
        var intento = await db.TesoreriaIntentosPago.AsNoTracking()
            .SingleOrDefaultAsync(x => x.IdOperacion == idOperacion && x.IdUsuarioActor == actor, ct);
        return intento is null ? null : await registro.ObtenerGastoAsync(actor, intento.IdCuentaOperativa, intento.IdGasto, ct);
    }

    public async Task<TesoreriaGastoResponse> ActualizarAsync(long actor, Guid idGasto, CancellationToken ct = default)
    {
        await autorizacion.ExigirAsync(actor, ct);
        var source = await cuentas.ExigirAsync(ct);
        var intento = await db.TesoreriaIntentosPago.AsNoTracking()
            .SingleOrDefaultAsync(x => x.IdGasto == idGasto && x.IdCuentaOperativa == source.IdCuentaOperativa, ct);
        if (intento is not null) await pagos.ActualizarAsync(intento.IdIntento, ct);
        return await registro.ObtenerGastoAsync(actor, source.IdCuentaOperativa, idGasto, ct);
    }

    internal static void ValidarConfirmacion(Guid idGasto, ConfirmarTesoreriaGastoRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (idGasto == Guid.Empty || request.IdOperacion == Guid.Empty || request.IdPreparacion == Guid.Empty || request.VersionEsperada < 1)
            throw new ArgumentException("El gasto, la operación, la preparación o la versión no es válida.");
    }

    internal static byte[] HashConfirmacion(long actor, long cuenta, Guid idGasto, ConfirmarTesoreriaGastoRequest r, decimal neto, decimal bruto) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new SortedDictionary<string, object?>(StringComparer.Ordinal) {
            ["tipo"] = "tesoreria.confirmar.v1", ["actor"] = actor, ["cuenta"] = cuenta, ["gasto"] = idGasto.ToString("D"),
            ["operacion"] = r.IdOperacion.ToString("D"), ["preparacion"] = r.IdPreparacion.ToString("D"),
            ["version"] = r.VersionEsperada, ["titularConfirmado"] = r.TitularConfirmado,
            ["neto"] = neto.ToString("0.00", CultureInfo.InvariantCulture), ["bruto"] = bruto.ToString("0.00", CultureInfo.InvariantCulture) }));

    internal static void ExigirDestino(TesoreriaDestino d, TesoreriaGasto g, long actor, int versionActor, DateTime now)
    {
        if (d.IdGasto != g.IdGasto || d.IdUsuarioActor != actor || d.VersionSeguridadActor != versionActor
            || d.VersionGasto != g.Version || d.NetoProveedor != g.NetoProveedor || d.Moneda != g.Moneda
            || d.FechaConsumo.HasValue || d.FechaExpiracion <= now || string.IsNullOrWhiteSpace(d.PassportResolutionId))
            throw new IdempotencyConflictException("La preparación no es vigente para este administrador y gasto.");
    }

    internal static TesoreriaDestino ConstruirDestino(PassportResolveKeyResponse r, string value, string customer,
        long actor, int versionActor, TesoreriaGasto gasto, DateTime now)
    {
        // Reuse only pure key normalization, without inventing a Wallet or a
        // Wallet withdrawal to host this expense's destination.
        ArgumentNullException.ThrowIfNull(gasto);
        if (actor <= 0 || versionActor < 0 || gasto.IdGasto == Guid.Empty || gasto.Version < 1
            || gasto.Moneda != "COP" || gasto.NetoProveedor <= 0 || decimal.Round(gasto.NetoProveedor, 2) != gasto.NetoProveedor
            || string.IsNullOrWhiteSpace(customer) || r is null || r.CustomerId != customer || r.Key?.KeyType is null
            || !Enum.GetNames<PassportKeyType>().Contains(r.Key.KeyType, StringComparer.Ordinal)
            || string.IsNullOrWhiteSpace(r.Id) || r.Id.Length > 100 || r.Owner is null || r.Account is null || r.Participant is null
            || string.IsNullOrWhiteSpace(r.Owner.IdentificationNumber) || string.IsNullOrWhiteSpace(r.Owner.IdentificationType)
            || string.IsNullOrWhiteSpace(r.Participant.Name) || r.Participant.Name.Length > 150
            || string.IsNullOrWhiteSpace(r.Account.AccountNumber) || string.IsNullOrWhiteSpace(r.Account.AccountType)
            || r.ExpiresAt is null || !Regex.IsMatch(r.ExpiresAt, @"\A\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?(Z|[+-]\d{2}:\d{2})\z", RegexOptions.CultureInvariant)
            || !DateTime.TryParse(r.ExpiresAt, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var expiry)
            || expiry <= now)
            throw new InvalidOperationException("No pudimos confirmar el destinatario de esta llave.");
        var original = BrebDestinoOperacionResolver.Normalizar(r.Key.KeyType, BrebDestinoOperacionResolver.NormalizarValorAutomatico(value)).Value;
        var echoed = BrebDestinoOperacionResolver.Normalizar(r.Key.KeyType, r.Key.KeyValue).Value;
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(BrebKeyValue.ComputeHash(original)), Convert.FromHexString(BrebKeyValue.ComputeHash(echoed))))
            throw new InvalidOperationException("La respuesta no corresponde a la llave consultada.");
        var name = string.IsNullOrWhiteSpace(r.Owner.BusinessName) ? r.Owner.FirstName : r.Owner.BusinessName;
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("No pudimos confirmar el titular del destinatario.");
        var first = name.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
        return new() { IdPreparacion = Guid.NewGuid(), IdGasto = gasto.IdGasto, VersionGasto = gasto.Version,
            IdUsuarioActor = actor, VersionSeguridadActor = versionActor, NetoProveedor = gasto.NetoProveedor, Moneda = gasto.Moneda,
            KeyType = r.Key.KeyType, KeyValueHash = BrebKeyValue.ComputeHash(original), KeyValueMasked = Mask(original),
            TitularNombreMasked = first[..Math.Min(first.Length, 90)] + " ***", EntidadFinanciera = r.Participant.Name.Trim(),
            CuentaMasked = Mask(r.Account.AccountNumber), PassportResolutionId = r.Id,
            FechaCreacion = now, FechaExpiracion = expiry < now.AddMinutes(5) ? expiry : now.AddMinutes(5) };
    }

    internal static TesoreriaDestinoResponse DestinoResponse(TesoreriaDestino d) => new(d.IdPreparacion, d.IdGasto,
        d.VersionGasto, d.NetoProveedor, d.Moneda, d.KeyType, d.KeyValueMasked, d.TitularNombreMasked, d.EntidadFinanciera,
        d.CuentaMasked, DateTime.SpecifyKind(d.FechaExpiracion, DateTimeKind.Utc));

    internal static Auditoria AuditoriaReserva(long actor, TesoreriaGasto gasto, TesoreriaIntentoPago intento, long versionCobertura, DateTime now)
    {
        var audit = Auditoria(actor, gasto.IdGasto, "PAGO_RESERVADO", "Intención y reserva bruta confirmadas; pendiente del único envío bancario.", now);
        audit.ValorNuevo = JsonSerializer.Serialize(new { intento.IdIntento, intento.VersionGasto, gasto.ReservaBruta,
            gasto.NetoProveedor, gasto.TotalRetenciones, VersionCobertura = versionCobertura });
        return audit;
    }

    private async Task<TesoreriaIntentoPago?> ReplayAsync(long actor, Guid idGasto, ConfirmarTesoreriaGastoRequest request, CancellationToken ct)
    {
        var prior = await db.TesoreriaIntentosPago.AsNoTracking().SingleOrDefaultAsync(x => x.IdOperacion == request.IdOperacion, ct);
        if (prior is null) return null;
        var gasto = await db.TesoreriaGastos.AsNoTracking().SingleOrDefaultAsync(x => x.IdGasto == prior.IdGasto && x.IdCuentaOperativa == prior.IdCuentaOperativa, ct);
        if (gasto is null) throw new IdempotencyUnavailableException("No pudimos recuperar la intención. Conserva la misma operación.");
        var expected = HashConfirmacion(actor, prior.IdCuentaOperativa, idGasto, request, gasto.NetoProveedor, gasto.ReservaBruta);
        if (prior.IdUsuarioActor != actor || prior.IdGasto != idGasto || prior.IdPreparacion != request.IdPreparacion
            || prior.VersionGasto != request.VersionEsperada || !CryptographicOperations.FixedTimeEquals(prior.RequestHash, expected))
            throw new IdempotencyConflictException("La operación ya corresponde a otro contenido, gasto o administrador.");
        return prior;
    }

    private async Task<TesoreriaGasto> GastoPreparables(Guid idGasto, long cuenta, CancellationToken ct)
    {
        var g = await db.TesoreriaGastos.AsNoTracking().SingleOrDefaultAsync(x => x.IdGasto == idGasto && x.IdCuentaOperativa == cuenta, ct)
            ?? throw new KeyNotFoundException("Gasto no encontrado.");
        if (g.Estado is not ("BORRADOR" or "PREPARADO") || await db.TesoreriaIntentosPago.AsNoTracking().AnyAsync(x => x.IdGasto == idGasto, ct))
            throw new IdempotencyConflictException("El gasto ya tiene una intención. Consulta su expediente.");
        return g;
    }

    private async Task ExigirPresupuesto(TesoreriaGasto gasto, CancellationToken ct)
    {
        var p = await db.TesoreriaPresupuestos.AsNoTracking().SingleOrDefaultAsync(x => x.IdCuentaOperativa == gasto.IdCuentaOperativa, ct)
            ?? throw new InvalidOperationException("El presupuesto no tiene fondos asignados.");
        var reserved = await db.TesoreriaReservas.Where(x => x.IdCuentaOperativa == gasto.IdCuentaOperativa && x.Estado == "ACTIVA").SumAsync(x => (decimal?)x.Bruto, ct) ?? 0m;
        var paid = await db.TesoreriaIntentosPago.Where(x => x.IdCuentaOperativa == gasto.IdCuentaOperativa && x.Estado == "LIQUIDADO").SumAsync(x => (decimal?)x.NetoProveedor, ct) ?? 0m;
        var held = await db.TesoreriaRetenciones.Where(x => x.IdCuentaOperativa == gasto.IdCuentaOperativa && x.Estado == "PENDIENTE").SumAsync(x => (decimal?)x.Valor, ct) ?? 0m;
        if (checked(p.FondosAsignados - reserved - paid - held) < gasto.ReservaBruta)
            throw new InvalidOperationException("Los fondos propios asignados no cubren la reserva bruta del gasto.");
    }

    private async Task RegistrarConsultaAsync(long actor, Guid idGasto, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("La consulta del destinatario requiere su propio registro previo.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            if (await AppLockHelper.AdquirirAsync(db, "XPAY:TESORERIA:DESTINOS:CONSULTAS", ct) < 0) throw new BrebConsultaLimitadaException();
            var since = Now.AddMinutes(-1); var id = idGasto.ToString("D");
            var q = db.Auditorias.Where(x => x.Modulo == "TESORERIA" && x.Accion == "PREPARAR_INTENTO" && x.FechaEvento > since);
            if (await q.CountAsync(ct) >= 120 || await q.CountAsync(x => x.IdUsuario == actor, ct) >= 10 || await q.CountAsync(x => x.IdEntidad == id, ct) >= 10)
                throw new BrebConsultaLimitadaException();
            db.Auditorias.Add(Auditoria(actor, idGasto, "PREPARAR_INTENTO", "Consulta de destinatario; sin llave en claro ni reserva de dinero.", Now));
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        }
        catch { await tx.RollbackAsync(ct); db.ChangeTracker.Clear(); throw; }
    }

    private async Task BloquearCuenta(long cuenta, CancellationToken ct)
    {
        if (await AppLockHelper.AdquirirAsync(db, TesoreriaRegistroStore.ClaveCuenta(cuenta), ct) < 0)
            throw new IdempotencyUnavailableException("La cuenta operativa está actualizándose. Conserva la misma operación.");
    }
    private void ExigirPreparacion()
    { if (config[ClavePreparacion] != "true") throw new InvalidOperationException("La preparación de gastos no está habilitada."); }
    private void ExigirPagos()
    {
        if (config[TesoreriaPagoBancarioService.ClavePagos] != "true" || config[TesoreriaPagoBancarioService.ClaveCobertura] != "true")
            throw new InvalidOperationException("Los pagos de tesorería no están habilitados.");
        control.ExigirInterruptor();
    }
    private static bool MismaCuenta(CuentaOperativa x, CuentaOperativa y) => x.IdCuentaOperativa == y.IdCuentaOperativa
        && x.AccountIdFingerprint == y.AccountIdFingerprint && x.ConfigKeyReference == y.ConfigKeyReference && x.Ambiente == y.Ambiente;
    private static string Mask(string x) => x.Length <= 4 ? "***" : "***" + x[^4..];
    private static Auditoria Auditoria(long actor, Guid gasto, string accion, string obs, DateTime now) => new()
    { IdUsuario = actor, Modulo = "TESORERIA", Accion = accion, Entidad = "tesoreria_gastos", IdEntidad = gasto.ToString("D"),
        Resultado = "EXITOSO", Observacion = obs, FechaEvento = now };
}
