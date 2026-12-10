using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

public sealed class ComercioTarifaNoConfiguradaException() : InvalidOperationException(
    "XPAY debe configurar una tarifa de cobro para este comercio.");
public sealed class ComercioTarifaConflictoException() : InvalidOperationException(
    "La tarifa cambió mientras la editabas. Actualiza la información antes de guardar.");

public sealed class ComercioTarifaService(XpayDbContext db)
{
    public const string ClaveLock = "XPAY:COMERCIO:TARIFAS";
    private static readonly ComercioTarifaFormula Cero = new("FIJO", 0, 0, "SIN_IVA", 0);

    public async Task<ComercioTarifaResuelta> ResolverAsync(long idComercioAliado, long idUnidadNegocio,
        DateTime fechaUtc, bool permitirLegado = false, CancellationToken ct = default)
    {
        if (idComercioAliado <= 0 || idUnidadNegocio <= 0 || fechaUtc.Kind == DateTimeKind.Local)
            throw new ArgumentException("El contexto de la tarifa no es válido.");
        await LockAsync(ct); // Caller owns the financial transaction, including the snapshot.
        var all = await VersionesAsync(idUnidadNegocio, idComercioAliado, ct);
        var general = Activa(all, null, fechaUtc);
        var propia = Activa(all, idComercioAliado, fechaUtc);
        var efectiva = propia is { HeredarGeneral: false } ? propia : general;
        if (efectiva is null)
        {
            // Caller may use this only for a pre-existing QR, never new issuance.
            if (permitirLegado && !all.Any(v => !v.HeredarGeneral && v.VigenteDesdeUtc <= fechaUtc))
                return new(null, "LEGADO", Cero);
            throw new ComercioTarifaNoConfiguradaException();
        }
        var formula = Formula(efectiva); ComercioTarifaCalculador.Validar(formula);
        return new(efectiva.IdVersion, efectiva.IdComercioAliado.HasValue ? "COMERCIO" : "GENERAL", formula);
    }

    public static PasarelaTarifaAplicada CrearAplicacion(ComercioTarifaResuelta tarifa, decimal monto,
        long? idCobro = null, long? idPago = null, DateTime? creadoUtc = null)
    {
        if (tarifa.Origen is not ("GENERAL" or "COMERCIO" or "LEGADO")
            || (tarifa.Origen == "LEGADO") != !tarifa.IdVersion.HasValue
            || tarifa.IdVersion is <= 0 || idCobro is <= 0 || idPago is <= 0)
            throw new ArgumentException("El origen de la tarifa no es válido.");
        if (tarifa.Origen == "LEGADO" && tarifa.Formula != Cero)
            throw new ArgumentException("Un pago legado no admite una comisión retroactiva.");
        var c = ComercioTarifaCalculador.Calcular(monto, tarifa.Formula);
        return new PasarelaTarifaAplicada
        {
            IdCobro = idCobro, IdPago = idPago, IdVersion = tarifa.IdVersion, Origen = tarifa.Origen,
            TipoTarifa = tarifa.Formula.TipoTarifa, ValorFijo = tarifa.Formula.ValorFijo,
            Porcentaje = tarifa.Formula.Porcentaje, ModoIva = tarifa.Formula.ModoIva,
            PorcentajeIva = tarifa.Formula.PorcentajeIva, MontoBruto = c.MontoBruto,
            Comision = c.Comision, ValorIva = c.ValorIva, TotalDescuento = c.TotalDescuento,
            Neto = c.Neto, CreadoUtc = creadoUtc ?? DateTime.UtcNow,
        };
    }

    public async Task<ComercioTarifaConfiguracionResponse> ObtenerAsync(long actor, long? aliado,
        CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var unit = await ExigirAdminAsync(actor, ct); await ValidarAliadoAsync(aliado, unit, ct);
        await LockAsync(ct);
        var result = await ConfiguracionAsync(unit, aliado, DateTime.UtcNow, ct);
        await tx.CommitAsync(ct); return result;
    }

    public async Task<ComercioTarifaConfiguracionResponse> GuardarAsync(long actor, long? aliado,
        GuardarComercioTarifaRequest req, CancellationToken ct = default)
    {
        if (req.VersionEsperada is <= 0 || req.HeredarGeneral && !aliado.HasValue)
            throw new ArgumentException("La tarifa general no puede heredar otra configuración.");
        var formula = req.HeredarGeneral ? Cero : req.Formula();
        ComercioTarifaCalculador.Validar(formula);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            if (await AppLockHelper.AdquirirAsync(db, SeguridadAccesoNegocio.ClaveLock, ct) < 0)
                throw new ComercioTarifaConflictoException();
            var unit = await ExigirAdminAsync(actor, ct); await ValidarAliadoAsync(aliado, unit, ct);
            await LockAsync(ct);
            var latest = await db.ComercioTarifaVersiones.Where(v => v.IdUnidadNegocio == unit
                    && v.IdComercioAliado == aliado).OrderByDescending(v => v.IdVersion).FirstOrDefaultAsync(ct);
            if (latest?.IdVersion != req.VersionEsperada) throw new ComercioTarifaConflictoException();
            var now = DateTime.UtcNow;
            if (latest is not null)
            {
                if (latest.VigenteHastaUtc.HasValue) throw new ComercioTarifaConflictoException();
                if (now <= latest.VigenteDesdeUtc) now = latest.VigenteDesdeUtc.AddTicks(1);
                latest.VigenteHastaUtc = now;
            }
            var row = new ComercioTarifaVersion
            {
                IdUnidadNegocio = unit, IdComercioAliado = aliado, VigenteDesdeUtc = now,
                HeredarGeneral = req.HeredarGeneral, TipoTarifa = formula.TipoTarifa,
                ValorFijo = formula.ValorFijo, Porcentaje = formula.Porcentaje,
                ModoIva = formula.ModoIva, PorcentajeIva = formula.PorcentajeIva,
                CreadoPorUsuario = actor, CreadoUtc = now,
            };
            // Close first: the unique current-scope indexes remain true even before INSERT.
            await db.SaveChangesAsync(ct);
            db.ComercioTarifaVersiones.Add(row); await db.SaveChangesAsync(ct);
            db.Auditorias.Add(new Auditoria
            {
                IdUsuario = actor, Modulo = "COMERCIO", Accion = "TARIFA_COBRO_VERSIONADA",
                Entidad = "comercio_tarifa_versiones", IdEntidad = row.IdVersion.ToString(),
                ValorAnterior = req.VersionEsperada?.ToString(),
                ValorNuevo = JsonSerializer.Serialize(Response(row)),
                Resultado = "EXITOSO", FechaEvento = now,
            });
            await db.SaveChangesAsync(ct);
            var result = await ConfiguracionAsync(unit, aliado, now, ct);
            await tx.CommitAsync(ct); return result;
        }
        catch
        {
            await tx.RollbackAsync(ct); db.ChangeTracker.Clear(); throw;
        }
    }

    public async Task<ComercioTarifaCalculo> SimularAsync(long actor, long? aliado,
        SimularComercioTarifaRequest req, CancellationToken ct = default)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var unit = await ExigirAdminAsync(actor, ct); await ValidarAliadoAsync(aliado, unit, ct);
        var formula = req.Formula();
        if (req.HeredarGeneral)
        {
            if (!aliado.HasValue) throw new ArgumentException("Selecciona un comercio para heredar la tarifa general.");
            await LockAsync(ct);
            var rows = await VersionesAsync(unit, aliado, ct);
            var general = Activa(rows, null, DateTime.UtcNow) ?? throw new ComercioTarifaNoConfiguradaException();
            formula = Formula(general);
        }
        var result = ComercioTarifaCalculador.Calcular(req.Monto, formula);
        await tx.CommitAsync(ct); return result;
    }

    private async Task LockAsync(CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("La resolución de tarifa requiere una transacción activa.");
        if (await AppLockHelper.AdquirirAsync(db, ClaveLock, ct) < 0) throw new ComercioTarifaConflictoException();
    }
    private Task<List<ComercioTarifaVersion>> VersionesAsync(long unit, long? aliado, CancellationToken ct)
        => db.ComercioTarifaVersiones.AsNoTracking().Where(v => v.IdUnidadNegocio == unit
            && (v.IdComercioAliado == null || v.IdComercioAliado == aliado)).ToListAsync(ct);
    private static ComercioTarifaVersion? Activa(IEnumerable<ComercioTarifaVersion> rows, long? aliado, DateTime fecha)
        => rows.SingleOrDefault(v => v.IdComercioAliado == aliado && v.VigenteDesdeUtc <= fecha
            && (!v.VigenteHastaUtc.HasValue || fecha < v.VigenteHastaUtc));
    private async Task<ComercioTarifaConfiguracionResponse> ConfiguracionAsync(long unit, long? aliado, DateTime now, CancellationToken ct)
    {
        var rows = await VersionesAsync(unit, aliado, ct);
        var general = Activa(rows, null, now);
        var propia = aliado.HasValue ? Activa(rows, aliado, now) : null;
        var scope = rows.Where(v => v.IdComercioAliado == aliado).OrderByDescending(v => v.IdVersion).FirstOrDefault();
        var efectiva = propia is { HeredarGeneral: false } ? propia : general;
        return new(scope?.IdVersion, general is null ? null : Response(general),
            propia is null ? null : Response(propia), efectiva is null ? null : Response(efectiva));
    }
    private static ComercioTarifaFormula Formula(ComercioTarifaVersion row)
        => new(row.TipoTarifa, row.ValorFijo, row.Porcentaje, row.ModoIva, row.PorcentajeIva);
    private static ComercioTarifaVersionResponse Response(ComercioTarifaVersion row)
        => new(row.IdVersion, row.IdComercioAliado, DateTime.SpecifyKind(row.VigenteDesdeUtc, DateTimeKind.Utc),
            row.VigenteHastaUtc.HasValue ? DateTime.SpecifyKind(row.VigenteHastaUtc.Value, DateTimeKind.Utc) : null,
            row.HeredarGeneral, row.TipoTarifa, row.ValorFijo, row.Porcentaje, row.ModoIva, row.PorcentajeIva);
    private async Task ValidarAliadoAsync(long? aliado, long unit, CancellationToken ct)
    {
        if (aliado is <= 0) throw new ArgumentException("El comercio no es válido.");
        if (!aliado.HasValue) return;
        var row = await db.ComerciosAliados.AsNoTracking().SingleOrDefaultAsync(a => a.IdComercioAliado == aliado, ct)
            ?? throw new KeyNotFoundException("El comercio no existe.");
        if (row.IdComercioExistente is long existing && !await db.Comercios.AsNoTracking()
            .AnyAsync(c => c.IdComercio == existing && c.IdUnidadNegocio == unit, ct))
            throw new UnauthorizedAccessException();
    }
    private async Task<long> ExigirAdminAsync(long actor, CancellationToken ct)
    {
        if (actor <= 0) throw new UnauthorizedAccessException();
        var user = await (from u in db.Usuarios.AsNoTracking() join p in db.Personas.AsNoTracking() on u.IdPersona equals p.IdPersona
            where u.IdUsuario == actor select new { u.Estado, u.FechaBloqueo, u.RequiereCambioClave,
                p.IdUnidadNegocio, PersonaEstado = p.Estado }).SingleOrDefaultAsync(ct);
        if (user is null || user.Estado != "ACTIVO" || user.FechaBloqueo.HasValue || user.RequiereCambioClave
            || user.PersonaEstado != "ACTIVA" || await RegistroPublicoService.EsCuentaLimitadaAsync(db, actor))
            throw new UnauthorizedAccessException();
        var roles = await (from ur in db.UsuarioRoles.AsNoTracking() join r in db.Roles.AsNoTracking() on ur.IdRol equals r.IdRol
            where ur.IdUsuario == actor && ur.Estado == "ACTIVO" && r.Estado == "ACTIVO" select r.Codigo).ToListAsync(ct);
        if (roles.Any(r => string.Equals(r.Trim(), "CONSULTA_CONTABLE_XPAY", StringComparison.OrdinalIgnoreCase))
            || !roles.Any(r => r is "ADMIN_XPAY" or "SUPERUSUARIO")) throw new UnauthorizedAccessException();
        var unit = await db.Database.SqlQueryRaw<long>(
            "SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE codigo={0} AND estado='ACTIVA'", "XPAY_COL").SingleOrDefaultAsync(ct);
        if (unit <= 0 || unit != user.IdUnidadNegocio) throw new UnauthorizedAccessException();
        return unit;
    }
}
