using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

// Local persistence only. The caller validates the current administrator and the
// configured operational account. This store has no provider, bank or HTTP client.
public sealed class TesoreriaRegistroStore(XpayDbContext db, TimeProvider clock)
{
    public const string Modo = "DECLARACION_ADMINISTRADOR";
    public const string CoberturaPendiente = "COBERTURA_PENDIENTE";
    public static string ClaveCuenta(long cuenta) => $"XPAY:CUENTA_OPERATIVA:{cuenta}";
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<TesoreriaPresupuestoResponse> LeerPresupuestoAsync(long actor, long cuenta, CancellationToken ct = default)
    {
        return await Transaccion(async () =>
        {
            await ExigirCuenta(actor, cuenta, ct);
            await BloquearCuenta(cuenta, ct);
            return await Resumen(await Presupuesto(cuenta, ct), ct);
        }, ct);
    }

    public async Task<IdempotentOperationResult<TesoreriaPresupuestoResponse>> PlanificarAsync(
        long actor, long cuenta, PlanificarTesoreriaPresupuestoRequest request, CancellationToken ct = default)
    {
        var normalized = NormalizarPlan(actor, cuenta, request);
        var hash = HashPlan(actor, cuenta, normalized);
        return await Transaccion(async () =>
        {
            await ExigirCuenta(actor, cuenta, ct); await BloquearCuenta(cuenta, ct);
            await BloquearOperacion("PRESUPUESTO", normalized.IdOperacion, ct);
            var previous = await Revision(normalized.IdOperacion, ct);
            if (previous is not null)
            {
                ExigirReplay(previous, actor, cuenta, hash);
                return new IdempotentOperationResult<TesoreriaPresupuestoResponse>(await Resumen(await Presupuesto(cuenta, ct), ct), true);
            }
            var p = await Presupuesto(cuenta, ct);
            ExigirVersion(p, normalized.VersionEsperada);
            if (normalized.TopeSolicitado < p.FondosAsignados)
                throw new InvalidOperationException("El tope no puede ser menor que los fondos ya asignados. La planificación no reduce la asignación.");
            var revision = NuevaRevision(p, actor, normalized, hash, "PLANIFICACION", p.FondosAsignados);
            p.TopeSolicitado = normalized.TopeSolicitado; p.Version = revision.VersionResultante; p.FechaActualizacion = Now;
            db.TesoreriaPresupuestoRevisiones.Add(revision);
            await db.SaveChangesAsync(ct);
            return new IdempotentOperationResult<TesoreriaPresupuestoResponse>(await Resumen(p, ct), false);
        }, ct);
    }

    public async Task<TesoreriaPresupuestoRevisionResponse> ObtenerRevisionAsync(
        long actor, long cuenta, Guid idOperacion, CancellationToken ct = default)
    {
        if (idOperacion == Guid.Empty) throw new ArgumentException("La operación no es válida.");
        return await Transaccion(async () =>
        {
            await ExigirCuenta(actor, cuenta, ct); await BloquearCuenta(cuenta, ct);
            var r = await Revision(idOperacion, ct);
            if (r is null || r.IdUsuarioActor != actor || r.IdCuentaOperativa != cuenta) throw new KeyNotFoundException();
            var p = await Resumen(await Presupuesto(cuenta, ct), ct);
            return new TesoreriaPresupuestoRevisionResponse(r.IdOperacion, r.Tipo, r.VersionResultante, p,
                r.IdCuentaOperativa, r.Origen, r.Observacion, r.TopeAnterior, r.TopeResultante,
                r.FondosAnteriores, r.FondosResultantes, r.VersionAnterior, r.VersionResultante, r.FechaOperacion, r.VersionCobertura);
        }, ct);
    }

    // Only the server coverage gate can provide the authorization. It must do
    // so inside this same transaction and shared operational-account exclusion.
    internal async Task<IdempotentOperationResult<TesoreriaPresupuestoResponse>> AsignarEnTransaccionAsync(
        long actor, long cuenta, AsignarTesoreriaPresupuestoRequest request,
        PruebaPinTransaccional proof, TesoreriaAsignacionAutorizada autorizacion, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(proof); ArgumentNullException.ThrowIfNull(autorizacion);
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("La asignación exige el corte de cobertura y la transacción activa.");
        var normalized = NormalizarPlan(actor, cuenta, request);
        TesoreriaGastoCalculadora.ExigirImporte(request.FondosAsignados, "Los fondos asignados");
        if (request.FondosAsignados > normalized.TopeSolicitado)
            throw new ArgumentException("Los fondos asignados no pueden superar el tope planificado.");
        await ExigirCuenta(actor, cuenta, ct); await BloquearCuenta(cuenta, ct);
        await BloquearOperacion("PRESUPUESTO", normalized.IdOperacion, ct);
        autorizacion.Exigir(actor, cuenta, request.FondosAsignados, normalized.VersionEsperada);
        if (autorizacion.VersionCobertura < 0) throw new InvalidOperationException("El corte de cobertura no es válido.");
        var hash = HashPlan(actor, cuenta, normalized, request.FondosAsignados);
        var previous = await Revision(normalized.IdOperacion, ct);
        if (previous is not null)
        {
            ExigirReplay(previous, actor, cuenta, hash);
            return new(await Resumen(await Presupuesto(cuenta, ct), ct), true);
        }
        proof.ExigirActor(actor); await proof.RevalidarAsync(db, actor, ct);
        var p = await Presupuesto(cuenta, ct); ExigirVersion(p, normalized.VersionEsperada);
        var before = await Resumen(p, ct);
        var committed = checked(before.ReservasBrutasActivas + before.NetoLiquidado + before.RetencionesPendientes);
        if (request.FondosAsignados < committed)
            throw new InvalidOperationException("La asignación no puede ser menor que los pagos, reservas y retenciones comprometidos.");
        var revision = NuevaRevision(p, actor, normalized, hash, "ASIGNACION", request.FondosAsignados);
        revision.VersionCobertura = autorizacion.VersionCobertura;
        p.TopeSolicitado = normalized.TopeSolicitado; p.FondosAsignados = request.FondosAsignados;
        p.Version = revision.VersionResultante; p.FechaActualizacion = Now;
        db.TesoreriaPresupuestoRevisiones.Add(revision); await db.SaveChangesAsync(ct);
        return new(await Resumen(p, ct), false);
    }

    public async Task<IdempotentOperationResult<TesoreriaGastoResponse>> CrearGastoAsync(
        long actor, long cuenta, CrearTesoreriaGastoRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.IdGasto == Guid.Empty) throw new ArgumentException("El identificador del gasto no es válido.");
        var calculated = TesoreriaGastoCalculadora.Calcular(new() { Lineas = request.Lineas });
        var hash = HashGasto(actor, cuenta, request.IdGasto, calculated);
        return await Transaccion(async () =>
        {
            await ExigirCuenta(actor, cuenta, ct); await BloquearCuenta(cuenta, ct);
            await BloquearOperacion("GASTO", request.IdGasto, ct);
            var previous = await db.TesoreriaGastos.AsNoTracking().SingleOrDefaultAsync(x => x.IdGasto == request.IdGasto, ct);
            if (previous is not null)
            {
                if (previous.IdUsuarioActor != actor || previous.IdCuentaOperativa != cuenta
                    || !CryptographicOperations.FixedTimeEquals(previous.RequestHash, hash))
                    throw new IdempotencyConflictException("El identificador ya corresponde a otro gasto, cuenta o administrador.");
                return new IdempotentOperationResult<TesoreriaGastoResponse>(await Respuesta(previous, ct), true);
            }
            _ = await Presupuesto(cuenta, ct);
            var now = Now;
            var g = new TesoreriaGasto { IdGasto = request.IdGasto, IdCuentaOperativa = cuenta, IdUsuarioActor = actor,
                RequestHash = hash, Version = 1, Estado = "BORRADOR", Moneda = "COP", TotalBase = calculated.TotalBase,
                TotalImpuestos = calculated.TotalImpuestos, TotalRetenciones = calculated.TotalRetenciones,
                NetoProveedor = calculated.NetoProveedor, ReservaBruta = calculated.ReservaBruta, FechaCreacion = now, FechaActualizacion = now };
            db.TesoreriaGastos.Add(g);
            db.TesoreriaGastoLineas.AddRange(calculated.Lineas.Select((x, n) => new TesoreriaGastoLinea { IdGasto = g.IdGasto,
                Orden = n + 1, Concepto = x.Concepto, Base = x.Base, Impuestos = x.Impuestos, Retenciones = x.Retenciones, Bruto = x.Bruto, Neto = x.Neto }));
            await db.SaveChangesAsync(ct);
            return new IdempotentOperationResult<TesoreriaGastoResponse>(await Respuesta(g, ct), false);
        }, ct);
    }

    public async Task<IReadOnlyList<TesoreriaGastoResponse>> ListarGastosAsync(long actor, long cuenta, CancellationToken ct = default)
    {
        await ExigirCuenta(actor, cuenta, ct);
        var rows = await db.TesoreriaGastos.AsNoTracking().Where(x => x.IdCuentaOperativa == cuenta)
            .OrderByDescending(x => x.FechaCreacion).ThenBy(x => x.IdGasto).Take(100).ToListAsync(ct);
        var result = new List<TesoreriaGastoResponse>(rows.Count);
        foreach (var row in rows) result.Add(await Respuesta(row, ct));
        return result;
    }

    public async Task<TesoreriaGastoResponse> ObtenerGastoAsync(long actor, long cuenta, Guid idGasto, CancellationToken ct = default)
    {
        await ExigirCuenta(actor, cuenta, ct);
        var row = await db.TesoreriaGastos.AsNoTracking().SingleOrDefaultAsync(x => x.IdGasto == idGasto && x.IdCuentaOperativa == cuenta, ct)
            ?? throw new KeyNotFoundException();
        return await Respuesta(row, ct);
    }

    internal static PlanificarTesoreriaPresupuestoRequest NormalizarPlan(long actor, long cuenta, PlanificarTesoreriaPresupuestoRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (actor <= 0 || cuenta <= 0 || request.IdOperacion == Guid.Empty || request.VersionEsperada < 0)
            throw new ArgumentException("La cuenta, la operación o la versión no es válida.");
        TesoreriaGastoCalculadora.ExigirImporte(request.TopeSolicitado, "El tope solicitado");
        var origen = request.Origen?.Trim().ToUpperInvariant() ?? "";
        if (origen is not ("PRESTAMO_SOCIOS" or "APORTE_CAPITAL" or "INGRESOS_OPERACION" or "OTRO_DOCUMENTADO"))
            throw new ArgumentException("Selecciona un origen documentado de los fondos propios.");
        var obs = request.Observacion?.Trim() ?? "";
        if (obs.Length is < 1 or > 1000 || obs.Any(char.IsControl))
            throw new ArgumentException("La observación debe contener entre 1 y 1000 caracteres sin controles.");
        return new() { IdOperacion = request.IdOperacion, VersionEsperada = request.VersionEsperada,
            TopeSolicitado = request.TopeSolicitado, Origen = origen, Observacion = obs };
    }

    internal static byte[] HashPlan(long actor, long cuenta, PlanificarTesoreriaPresupuestoRequest r, decimal? fondos = null) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new SortedDictionary<string, object?>(StringComparer.Ordinal) {
            ["tipo"] = fondos.HasValue ? "ASIGNACION" : "PLANIFICACION", ["actor"] = actor, ["cuenta"] = cuenta,
            ["operacion"] = r.IdOperacion.ToString("D"), ["version"] = r.VersionEsperada,
            ["tope"] = Money(r.TopeSolicitado), ["fondos"] = fondos.HasValue ? Money(fondos.Value) : null,
            ["origen"] = r.Origen, ["observacion"] = r.Observacion }));

    internal static byte[] HashGasto(long actor, long cuenta, Guid id, TesoreriaGastoCalculoResponse c) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Actor = actor, Cuenta = cuenta, Id = id.ToString("D"),
            Lineas = c.Lineas.Select(x => new { x.Concepto, Base = Money(x.Base), Impuestos = Money(x.Impuestos), Retenciones = Money(x.Retenciones) }).ToArray() }));
    private static string Money(decimal x) => x.ToString("0.00", CultureInfo.InvariantCulture);

    private async Task ExigirCuenta(long actor, long cuenta, CancellationToken ct)
    {
        if (actor <= 0 || cuenta <= 0) throw new UnauthorizedAccessException();
        if (!await db.CuentasOperativas.AsNoTracking().AnyAsync(x => x.IdCuentaOperativa == cuenta && x.Estado == "ACTIVA" && x.Moneda == "COP", ct))
            throw new InvalidOperationException("No hay una cuenta operativa activa para este presupuesto.");
    }
    private async Task BloquearCuenta(long cuenta, CancellationToken ct)
    {
        if (await AppLockHelper.AdquirirAsync(db, ClaveCuenta(cuenta), ct) < 0)
            throw new IdempotencyUnavailableException("La cuenta operativa está actualizándose. Conserva la misma operación.");
    }
    private async Task BloquearOperacion(string tipo, Guid id, CancellationToken ct)
    {
        if (await AppLockHelper.AdquirirAsync(db, $"XPAY:TESORERIA:{tipo}:{id:D}", ct) < 0)
            throw new IdempotencyUnavailableException("La operación está en curso. Conserva el mismo identificador.");
    }
    private async Task<TesoreriaPresupuesto> Presupuesto(long cuenta, CancellationToken ct)
    {
        var p = await db.TesoreriaPresupuestos.SingleOrDefaultAsync(x => x.IdCuentaOperativa == cuenta, ct);
        if (p is not null) { await db.Entry(p).ReloadAsync(ct); return p; }
        p = new() { IdCuentaOperativa = cuenta, Version = 0, TopeSolicitado = 0m, FondosAsignados = 0m, FechaCreacion = Now, FechaActualizacion = Now };
        db.TesoreriaPresupuestos.Add(p); await db.SaveChangesAsync(ct); return p;
    }
    private Task<TesoreriaPresupuestoRevision?> Revision(Guid id, CancellationToken ct) =>
        db.TesoreriaPresupuestoRevisiones.AsNoTracking().SingleOrDefaultAsync(x => x.IdOperacion == id, ct);
    private static void ExigirReplay(TesoreriaPresupuestoRevision r, long actor, long cuenta, byte[] hash)
    {
        if (r.IdUsuarioActor != actor || r.IdCuentaOperativa != cuenta || !CryptographicOperations.FixedTimeEquals(r.RequestHash, hash))
            throw new IdempotencyConflictException("Esta operación ya corresponde a otra planificación o asignación.");
    }
    private static void ExigirVersion(TesoreriaPresupuesto p, long version)
    {
        if (p.Version != version) throw new IdempotencyConflictException("El presupuesto cambió. Consulta su versión antes de continuar.");
        if (p.Version == long.MaxValue) throw new InvalidOperationException("La versión del presupuesto requiere revisión.");
    }
    private TesoreriaPresupuestoRevision NuevaRevision(TesoreriaPresupuesto p, long actor,
        PlanificarTesoreriaPresupuestoRequest r, byte[] hash, string tipo, decimal fondos) => new() {
        IdOperacion = r.IdOperacion, IdCuentaOperativa = p.IdCuentaOperativa, IdUsuarioActor = actor, RequestHash = hash,
        Tipo = tipo, Origen = r.Origen, Observacion = r.Observacion, TopeAnterior = p.TopeSolicitado, TopeResultante = r.TopeSolicitado,
        FondosAnteriores = p.FondosAsignados, FondosResultantes = fondos, VersionAnterior = p.Version, VersionResultante = p.Version + 1, FechaOperacion = Now };

    private async Task<TesoreriaPresupuestoResponse> Resumen(TesoreriaPresupuesto p, CancellationToken ct)
    {
        var reserved = await db.TesoreriaReservas.Where(x => x.IdCuentaOperativa == p.IdCuentaOperativa && x.Estado == "ACTIVA").SumAsync(x => (decimal?)x.Bruto, ct) ?? 0m;
        var paid = await db.TesoreriaIntentosPago.Where(x => x.IdCuentaOperativa == p.IdCuentaOperativa && x.Estado == "LIQUIDADO").SumAsync(x => (decimal?)x.NetoProveedor, ct) ?? 0m;
        var held = await db.TesoreriaRetenciones.Where(x => x.IdCuentaOperativa == p.IdCuentaOperativa && x.Estado == "PENDIENTE").SumAsync(x => (decimal?)x.Valor, ct) ?? 0m;
        var available = p.FondosAsignados - reserved - paid - held;
        if (available < 0m) throw new InvalidOperationException("Los compromisos del presupuesto requieren revisión.");
        return new(p.IdCuentaOperativa, p.Version, p.TopeSolicitado, p.FondosAsignados, reserved, paid, held, available,
            "COP", Modo, false, CoberturaPendiente);
    }
    private async Task<TesoreriaGastoResponse> Respuesta(TesoreriaGasto g, CancellationToken ct)
    {
        var lines = await db.TesoreriaGastoLineas.AsNoTracking().Where(x => x.IdGasto == g.IdGasto).OrderBy(x => x.Orden)
            .Select(x => new TesoreriaGastoLineaResponse(x.Orden, x.Concepto, x.Base, x.Impuestos, x.Retenciones, x.Bruto, x.Neto)).ToListAsync(ct);
        var d = await db.TesoreriaDestinos.AsNoTracking().Where(x => x.IdGasto == g.IdGasto).OrderByDescending(x => x.FechaCreacion).FirstOrDefaultAsync(ct);
        var i = await db.TesoreriaIntentosPago.AsNoTracking().SingleOrDefaultAsync(x => x.IdGasto == g.IdGasto, ct);
        return new(g.IdGasto, g.IdCuentaOperativa, g.Version, g.Estado, g.Moneda, g.TotalBase, g.TotalImpuestos, g.TotalRetenciones,
            g.NetoProveedor, g.ReservaBruta, lines, Utc(g.FechaCreacion), Utc(g.FechaActualizacion),
            d is null ? null : new(d.IdPreparacion, d.IdGasto, d.VersionGasto, d.NetoProveedor, d.Moneda, d.KeyType, d.KeyValueMasked,
                d.TitularNombreMasked, d.EntidadFinanciera, d.CuentaMasked, Utc(d.FechaExpiracion)),
            i is null ? null : IntentoResponse(i));
    }
    internal static TesoreriaIntentoResponse IntentoResponse(TesoreriaIntentoPago i) =>
        new(i.IdIntento, i.IdOperacion, i.IdGasto, i.IdPreparacion, i.Estado, i.NetoProveedor, i.Moneda,
            string.IsNullOrEmpty(i.PassportPaymentId) ? null : Fingerprint.Compute(i.PassportPaymentId),
            i.CodigoError, Utc(i.FechaCreacion), i.FechaEnvioPassport.HasValue ? Utc(i.FechaEnvioPassport.Value) : null,
            i.FechaFinalizacion.HasValue ? Utc(i.FechaFinalizacion.Value) : null);
    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
    private async Task<T> Transaccion<T>(Func<Task<T>> action, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null) return await action();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try { var result = await action(); await tx.CommitAsync(ct); return result; }
        catch { await tx.RollbackAsync(ct); db.ChangeTracker.Clear(); throw; }
    }
}
