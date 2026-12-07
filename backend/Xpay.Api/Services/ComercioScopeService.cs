using Microsoft.EntityFrameworkCore;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

public class ComercioScopeService
{
    private readonly XpayDbContext _db;
    private readonly ILogger<ComercioScopeService> _logger;

    public ComercioScopeService(XpayDbContext db, ILogger<ComercioScopeService> logger)
    {
        _db     = db;
        _logger = logger;
    }

    // ── Scope ─────────────────────────────────────────────────────────────────

    public async Task<ComercioScope?> GetScopeAsync(long idUsuario)
    {
        var cu = await _db.ComercioUsuarios
            .FirstOrDefaultAsync(u => u.IdUsuario == idUsuario && u.Estado == "ACTIVO");

        if (cu == null) return null;

        return BuildScope(cu);
    }

    public async Task<ComercioScope> RequireScopeAsync(long idUsuario)
    {
        var scope = await GetScopeAsync(idUsuario);
        if (scope == null)
            throw new UnauthorizedAccessException(
                "El usuario no tiene acceso operativo a ningún comercio aliado activo.");
        return scope;
    }

    // Valida que el comercio operativo del scope coincida con el solicitado
    public async Task<ComercioScope> RequireScopeForComercioAsync(long idUsuario, long idComercioExistente)
    {
        var scope = await RequireScopeAsync(idUsuario);
        if (scope.IdComercioExistente != idComercioExistente)
            throw new UnauthorizedAccessException(
                $"El usuario no tiene acceso al comercio {idComercioExistente}.");
        return scope;
    }

    // ── Usuarios operativos ───────────────────────────────────────────────────

    public async Task<List<ComercioUsuarioOperativoResponse>> ListarUsuariosOperativosAsync(long idComercioAliado)
    {
        var rows = await _db.ComercioUsuarios
            .Where(u => u.IdComercioAliado == idComercioAliado)
            .OrderBy(u => u.RolComercio)
            .ThenBy(u => u.IdUsuario)
            .ToListAsync();

        var userIds = rows.Select(r => r.IdUsuario).Distinct().ToList();
        var estIds  = rows.Where(r => r.IdEstablecimiento.HasValue)
                          .Select(r => r.IdEstablecimiento!.Value).Distinct().ToList();

        var usuarios = await _db.Usuarios
            .Where(u => userIds.Contains(u.IdUsuario))
            .Select(u => new { u.IdUsuario, u.NombreUsuario })
            .ToDictionaryAsync(u => u.IdUsuario, u => u.NombreUsuario);

        var establecimientos = await _db.ComercioEstablecimientos
            .Where(e => estIds.Contains(e.IdEstablecimiento))
            .Select(e => new { e.IdEstablecimiento, e.NombreEstablecimiento })
            .ToDictionaryAsync(e => e.IdEstablecimiento, e => e.NombreEstablecimiento);

        return rows.Select(r => new ComercioUsuarioOperativoResponse(
            r.IdComercioUsuario,
            r.IdComercioAliado,
            r.IdComercioExistente,
            r.IdEstablecimiento,
            r.IdEstablecimiento.HasValue ? establecimientos.GetValueOrDefault(r.IdEstablecimiento.Value) : null,
            r.IdUsuario,
            usuarios.GetValueOrDefault(r.IdUsuario, "—"),
            r.RolComercio,
            r.Estado,
            r.CreatedAt.ToString("o")
        )).ToList();
    }

    public Task<ComercioUsuarioOperativoResponse> CrearUsuarioOperativoAsync(long idComercioAliado, CrearComercioUsuarioRequest req, long adminId)
        => SeguridadAccesoNegocio.EdicionPermisosLegadaAsync(_db, () => CrearUsuarioOperativoCoreAsync(idComercioAliado, req, adminId));
    private async Task<ComercioUsuarioOperativoResponse> CrearUsuarioOperativoCoreAsync(
        long idComercioAliado, CrearComercioUsuarioRequest req, long adminId)
    {
        await SeguridadAccesoNegocio.ExigirUsuarioNoTipadoAsync(_db, req.IdUsuario);
        var rol = (req.RolComercio ?? string.Empty).Trim().ToUpperInvariant();
        if (!new[] {"ADMIN_COMERCIO","ADMIN_SEDE_COMERCIO","CAJERO"}.Contains(rol))
            throw new InvalidOperationException($"rol_comercio inválido: {rol}.");

        if (rol is "ADMIN_SEDE_COMERCIO" or "CAJERO" && !req.IdEstablecimiento.HasValue)
            throw new InvalidOperationException($"id_establecimiento es obligatorio para rol {rol}.");

        if (req.IdEstablecimiento.HasValue)
        {
            var est = await _db.ComercioEstablecimientos
                .FirstOrDefaultAsync(e => e.IdEstablecimiento == req.IdEstablecimiento && e.IdComercioAliado == idComercioAliado)
                ?? throw new InvalidOperationException("La sede no pertenece a este comercio aliado.");
        }

        _ = await _db.Usuarios.FindAsync(req.IdUsuario)
            ?? throw new KeyNotFoundException($"Usuario {req.IdUsuario} no encontrado.");

        var aliado = await _db.ComerciosAliados.FindAsync(idComercioAliado)
            ?? throw new KeyNotFoundException($"Comercio aliado {idComercioAliado} no encontrado.");

        var exists = await _db.ComercioUsuarios
            .AnyAsync(u => u.IdUsuario == req.IdUsuario && u.IdComercioAliado == idComercioAliado && u.Estado == "ACTIVO");
        if (exists)
            throw new InvalidOperationException("El usuario ya tiene un rol activo en este comercio aliado.");

        var cu = new ComercioUsuario
        {
            IdComercioAliado    = idComercioAliado,
            IdComercioExistente = aliado.IdComercioExistente,
            IdEstablecimiento   = req.IdEstablecimiento,
            IdUsuario           = req.IdUsuario,
            RolComercio         = rol,
            Estado              = "ACTIVO",
            CreatedAt           = DateTime.UtcNow,
            CreatedByUsuario    = adminId,
        };
        _db.ComercioUsuarios.Add(cu);
        await _db.SaveChangesAsync();
        _logger.LogInformation("COMERCIO_USUARIO_OPERATIVO_CREAR id={Id} usuario={U} rol={R}", cu.IdComercioUsuario, req.IdUsuario, rol);

        return (await ListarUsuariosOperativosAsync(idComercioAliado))
            .First(r => r.IdComercioUsuario == cu.IdComercioUsuario);
    }

    public Task<ComercioUsuarioOperativoResponse> ActualizarUsuarioOperativoAsync(long idComercioUsuario, ActualizarComercioUsuarioRequest req, long adminId)
        => SeguridadAccesoNegocio.EdicionPermisosLegadaAsync(_db, () => ActualizarUsuarioOperativoCoreAsync(idComercioUsuario, req, adminId));
    private async Task<ComercioUsuarioOperativoResponse> ActualizarUsuarioOperativoCoreAsync(
        long idComercioUsuario, ActualizarComercioUsuarioRequest req, long adminId)
    {
        var cu = await _db.ComercioUsuarios.FindAsync(idComercioUsuario)
            ?? throw new KeyNotFoundException($"Registro {idComercioUsuario} no encontrado.");
        await SeguridadAccesoNegocio.ExigirUsuarioNoTipadoAsync(_db, cu.IdUsuario);

        if (!string.IsNullOrWhiteSpace(req.RolComercio))
        {
            var rol = req.RolComercio.Trim().ToUpperInvariant();
            if (!new[] {"ADMIN_COMERCIO","ADMIN_SEDE_COMERCIO","CAJERO"}.Contains(rol))
                throw new InvalidOperationException($"rol_comercio inválido: {rol}.");
            cu.RolComercio = rol;
        }
        if (req.IdEstablecimiento.HasValue) cu.IdEstablecimiento = req.IdEstablecimiento;
        if (!string.IsNullOrWhiteSpace(req.Estado))
        {
            var est = req.Estado.Trim().ToUpperInvariant();
            if (!new[] {"ACTIVO","INACTIVO"}.Contains(est))
                throw new InvalidOperationException($"Estado inválido: {est}.");
            cu.Estado = est;
        }
        cu.UpdatedAt          = DateTime.UtcNow;
        cu.UpdatedByUsuario   = adminId;
        await _db.SaveChangesAsync();
        return (await ListarUsuariosOperativosAsync(cu.IdComercioAliado))
            .First(r => r.IdComercioUsuario == idComercioUsuario);
    }

    // ── Contexto de ventas ────────────────────────────────────────────────────

    public async Task<List<VentaQrContextoResponse>> ListarVentasContextoAsync(long idComercioAliado)
    {
        var rows = await _db.ComercioVentasQrContexto
            .Where(c => c.IdComercioAliado == idComercioAliado)
            .OrderByDescending(c => c.IdVentaQr)
            .ToListAsync();

        var estIds   = rows.Where(r => r.IdEstablecimiento.HasValue).Select(r => r.IdEstablecimiento!.Value).Distinct().ToList();
        var cajIds   = rows.Where(r => r.IdCajeroUsuario.HasValue).Select(r => r.IdCajeroUsuario!.Value).Distinct().ToList();

        var establecimientos = await _db.ComercioEstablecimientos
            .Where(e => estIds.Contains(e.IdEstablecimiento))
            .Select(e => new { e.IdEstablecimiento, e.NombreEstablecimiento })
            .ToDictionaryAsync(e => e.IdEstablecimiento, e => e.NombreEstablecimiento);

        var cajeros = await _db.Usuarios
            .Where(u => cajIds.Contains(u.IdUsuario))
            .Select(u => new { u.IdUsuario, u.NombreUsuario })
            .ToDictionaryAsync(u => u.IdUsuario, u => u.NombreUsuario);

        return rows.Select(r => new VentaQrContextoResponse(
            r.IdContexto, r.IdVentaQr, r.IdComercioAliado, r.IdComercioExistente,
            r.IdEstablecimiento,
            r.IdEstablecimiento.HasValue ? establecimientos.GetValueOrDefault(r.IdEstablecimiento.Value) : null,
            r.IdCajeroUsuario,
            r.IdCajeroUsuario.HasValue ? cajeros.GetValueOrDefault(r.IdCajeroUsuario.Value) : null,
            r.CreatedAt.ToString("o")
        )).ToList();
    }

    public async Task<int> BackfillDemoContextoAsync(long idComercioAliado, long idComercioExistente, long idEstablecimiento)
    {
        var existing = await _db.ComercioVentasQrContexto
            .Where(c => c.IdComercioAliado == idComercioAliado)
            .Select(c => c.IdVentaQr)
            .ToListAsync();

        var ventas = await _db.VentasQr
            .Where(v => v.IdComercio == idComercioExistente && !existing.Contains(v.IdVentaQr))
            .ToListAsync();

        var nuevos = ventas.Select(v => new ComercioVentaQrContexto
        {
            IdVentaQr           = v.IdVentaQr,
            IdComercioAliado    = idComercioAliado,
            IdComercioExistente = idComercioExistente,
            IdEstablecimiento   = idEstablecimiento,
            IdCajeroUsuario     = null,
            CreatedAt           = DateTime.UtcNow,
        }).ToList();

        _db.ComercioVentasQrContexto.AddRange(nuevos);
        await _db.SaveChangesAsync();
        return nuevos.Count;
    }

    // ── Dashboard / totales / ventas ──────────────────────────────────────────

    public async Task<DashboardComercioResponse> GetDashboardAsync(ComercioScope scope)
    {
        decimal saldo = 0;
        if (scope.PuedeVerTodoComercio && scope.IdComercioExistente.HasValue)
        {
            var comercio = await _db.Comercios.FindAsync(scope.IdComercioExistente.Value);
            if (comercio?.IdWalletComercio != null)
            {
                var ws = await _db.WalletSaldos.FindAsync(comercio.IdWalletComercio.Value);
                saldo = ws?.SaldoDisponible ?? 0;
            }
        }

        var ventasQuery = BuildVentasQuery(scope);
        var ventas = await ventasQuery.ToListAsync();

        var totalVentas     = ventas.Count;
        var valorTotal      = ventas.Sum(v => v.ValorBruto);
        var contingencia    = ventas.Count(v => v.Estado == "CONTINGENCIA");
        var liquidadas      = ventas.Count(v => v.Estado == "LIQUIDADA");

        var dispQuery = _db.ComercioVentasQrDisponibilidad
            .Where(d => d.IdComercioAliado == scope.IdComercioAliado && d.Estado == "NO_DISPONIBLE");
        if (!scope.PuedeVerTodoComercio && scope.IdEstablecimiento.HasValue)
            dispQuery = _db.ComercioVentasQrDisponibilidad
                .Join(_db.ComercioVentasQrContexto.Where(c => c.IdEstablecimiento == scope.IdEstablecimiento),
                      d => d.IdVentaQr, c => c.IdVentaQr, (d, c) => d)
                .Where(d => d.IdComercioAliado == scope.IdComercioAliado && d.Estado == "NO_DISPONIBLE");

        var noDisp     = await dispQuery.CountAsync();
        var valorNoDisp = await dispQuery.SumAsync(d => (decimal?)d.ValorNetoProgramado) ?? 0;

        var proxima = await dispQuery
            .OrderBy(d => d.FechaDisponibleProgramada)
            .Select(d => (DateTime?)d.FechaDisponibleProgramada)
            .FirstOrDefaultAsync();

        return new DashboardComercioResponse(
            scope, saldo, totalVentas, valorTotal, contingencia, liquidadas,
            noDisp, valorNoDisp,
            proxima?.ToString("yyyy-MM-dd HH:mm")
        );
    }

    public async Task<TotalesComercioResponse> GetTotalesAsync(
        ComercioScope scope, string? fechaDesde, string? fechaHasta)
    {
        var desde = string.IsNullOrEmpty(fechaDesde)
            ? DateTime.UtcNow.AddMonths(-1)
            : DateTime.Parse(fechaDesde);
        var hasta = string.IsNullOrEmpty(fechaHasta)
            ? DateTime.UtcNow
            : DateTime.Parse(fechaHasta).AddDays(1);

        var q = BuildVentasQuery(scope)
            .Where(v => v.FechaVenta >= desde && v.FechaVenta < hasta);

        var ventasIds = await q.Select(v => v.IdVentaQr).ToListAsync();

        var contextos = await _db.ComercioVentasQrContexto
            .Where(c => ventasIds.Contains(c.IdVentaQr) && c.IdComercioAliado == scope.IdComercioAliado)
            .ToListAsync();

        var ventas = await q.ToListAsync();

        var totalBruto    = ventas.Sum(v => v.ValorBruto);
        var totalComision = ventas.Sum(v => v.ValorComision + v.ValorIvaComision);
        var totalNeto     = ventas.Sum(v => v.ValorNetoComercio);

        var estIds = contextos.Where(c => c.IdEstablecimiento.HasValue)
                              .Select(c => c.IdEstablecimiento!.Value).Distinct().ToList();
        var cajIds = contextos.Where(c => c.IdCajeroUsuario.HasValue)
                              .Select(c => c.IdCajeroUsuario!.Value).Distinct().ToList();

        var nombres = await _db.Usuarios.Where(u => cajIds.Contains(u.IdUsuario))
            .Select(u => new { u.IdUsuario, u.NombreUsuario })
            .ToDictionaryAsync(u => u.IdUsuario, u => u.NombreUsuario);

        var estNombres = await _db.ComercioEstablecimientos
            .Where(e => estIds.Contains(e.IdEstablecimiento))
            .Select(e => new { e.IdEstablecimiento, e.NombreEstablecimiento })
            .ToDictionaryAsync(e => e.IdEstablecimiento, e => e.NombreEstablecimiento);

        var porSede = contextos
            .Where(c => c.IdEstablecimiento.HasValue)
            .GroupBy(c => c.IdEstablecimiento!.Value)
            .Select(g => new TotalesPorSede(
                g.Key,
                estNombres.GetValueOrDefault(g.Key, "—"),
                g.Count(),
                ventas.Where(v => g.Select(c => c.IdVentaQr).Contains(v.IdVentaQr)).Sum(v => v.ValorBruto)
            )).ToList();

        var porCajero = contextos
            .Where(c => c.IdCajeroUsuario.HasValue)
            .GroupBy(c => c.IdCajeroUsuario!.Value)
            .Select(g => new TotalesPorCajero(
                g.Key,
                nombres.GetValueOrDefault(g.Key, "—"),
                g.Count(),
                ventas.Where(v => g.Select(c => c.IdVentaQr).Contains(v.IdVentaQr)).Sum(v => v.ValorBruto)
            )).ToList();

        return new TotalesComercioResponse(
            $"{desde:yyyy-MM-dd} / {hasta.AddDays(-1):yyyy-MM-dd}",
            ventas.Count, totalBruto, totalComision, totalNeto,
            porSede, porCajero
        );
    }

    public async Task<List<VentaConContextoResponse>> ListarVentasAsync(
        ComercioScope scope, long? filtroSede, long? filtroCajero, string? fechaDesde, string? fechaHasta,
        long? desdeIdVentaQr = null)
    {
        // XPAY-438 — MODO NOTIFICACIÓN OPERACIONAL COMMERCE-WIDE (no es un
        // workaround del bug de scope histórico CAJERO/ADMIN_SEDE_COMERCIO
        // documentado en XPAY-437 — es una regla de producto deliberada: la
        // notificación QR es a nivel comercio, nunca por cajero/caja/sede).
        // Rama completamente separada: ignora filtroSede/filtroCajero/
        // fechaDesde/fechaHasta si llegan combinados (sección 3 del ticket),
        // y no toca en absoluto el modo histórico de abajo.
        if (desdeIdVentaQr.HasValue)
            return await ListarVentasIncrementalAsync(scope, desdeIdVentaQr.Value);

        var desde = string.IsNullOrEmpty(fechaDesde)
            ? (DateTime?)null : DateTime.Parse(fechaDesde);
        var hasta = string.IsNullOrEmpty(fechaHasta)
            ? (DateTime?)null : DateTime.Parse(fechaHasta).AddDays(1);

        var q = BuildVentasQuery(scope);
        if (desde.HasValue) q = q.Where(v => v.FechaVenta >= desde.Value);
        if (hasta.HasValue) q = q.Where(v => v.FechaVenta < hasta.Value);

        var ventasIds = await q.OrderByDescending(v => v.FechaVenta)
                               .Take(200)
                               .Select(v => v.IdVentaQr).ToListAsync();

        var ctxQ = _db.ComercioVentasQrContexto
            .Where(c => ventasIds.Contains(c.IdVentaQr) && c.IdComercioAliado == scope.IdComercioAliado);

        if (filtroSede.HasValue) ctxQ = ctxQ.Where(c => c.IdEstablecimiento == filtroSede);
        if (filtroCajero.HasValue) ctxQ = ctxQ.Where(c => c.IdCajeroUsuario == filtroCajero);

        var contextos = await ctxQ.ToDictionaryAsync(c => c.IdVentaQr);

        if (filtroSede.HasValue || filtroCajero.HasValue)
            ventasIds = contextos.Keys.ToList();

        var ventas = await _db.VentasQr
            .Where(v => ventasIds.Contains(v.IdVentaQr))
            .OrderByDescending(v => v.FechaVenta)
            .ToListAsync();

        var estIds = contextos.Values.Where(c => c.IdEstablecimiento.HasValue)
                              .Select(c => c.IdEstablecimiento!.Value).Distinct().ToList();
        var cajIds = contextos.Values.Where(c => c.IdCajeroUsuario.HasValue)
                              .Select(c => c.IdCajeroUsuario!.Value).Distinct().ToList();

        var estNombres = await _db.ComercioEstablecimientos
            .Where(e => estIds.Contains(e.IdEstablecimiento))
            .Select(e => new { e.IdEstablecimiento, e.NombreEstablecimiento })
            .ToDictionaryAsync(e => e.IdEstablecimiento, e => e.NombreEstablecimiento);

        var cajNombres = await _db.Usuarios
            .Where(u => cajIds.Contains(u.IdUsuario))
            .Select(u => new { u.IdUsuario, u.NombreUsuario })
            .ToDictionaryAsync(u => u.IdUsuario, u => u.NombreUsuario);

        // XPAY-438 §4 — nombres de tienda, estructural desde ComercioTiendas,
        // nunca inferido. Se resuelve también en el modo histórico para que
        // el DTO quede completo en ambos modos.
        var tiendaIds = ventas.Select(v => v.IdTienda).Distinct().ToList();
        var tiendaNombres = await _db.ComercioTiendas
            .Where(t => tiendaIds.Contains(t.IdTienda))
            .Select(t => new { t.IdTienda, t.NombreTienda })
            .ToDictionaryAsync(t => t.IdTienda, t => t.NombreTienda);

        // XPAY-451 §10 — identidad mínima del pagador, misma resolución que
        // el modo incremental (ver ObtenerPagadorDisplayPorWalletAsync).
        var pagadorPorWallet = await ObtenerPagadorDisplayPorWalletAsync(ventas.Select(v => v.IdWalletUsuario));

        return ventas.Select(v => {
            contextos.TryGetValue(v.IdVentaQr, out var ctx);
            return new VentaConContextoResponse(
                v.IdVentaQr, v.ValorBruto, v.Estado, v.FechaVenta.ToString("o"),
                ctx?.IdEstablecimiento,
                ctx?.IdEstablecimiento.HasValue == true ? estNombres.GetValueOrDefault(ctx.IdEstablecimiento!.Value) : null,
                ctx?.IdCajeroUsuario,
                ctx?.IdCajeroUsuario.HasValue == true ? cajNombres.GetValueOrDefault(ctx.IdCajeroUsuario!.Value) : null,
                v.IdTienda,
                tiendaNombres.GetValueOrDefault(v.IdTienda),
                pagadorPorWallet.GetValueOrDefault(v.IdWalletUsuario, PagadorDisplayFallback)
            );
        }).ToList();
    }

    // XPAY-438 — modo incremental commerce-wide para la notificación
    // operacional de venta QR (sección 1-4 del ticket). Deliberadamente NO
    // reutiliza BuildVentasQuery (esa función se ramifica por rol vía
    // ComercioVentasQrContexto.IdEstablecimiento/IdCajeroUsuario, que
    // XPAY-436/437 confirmaron que siempre está en null en producción — ver
    // el bug histórico documentado ahí, que este ticket NO corrige). Aquí se
    // filtra exclusivamente por IdComercio == scope.IdComercioExistente,
    // igual para los 3 roles (ADMIN_COMERCIO/ADMIN_SEDE_COMERCIO/CAJERO) —
    // coherente con la decisión de producto de que la notificación es a
    // nivel comercio, nunca por cajero/sede/caja.
    private async Task<List<VentaConContextoResponse>> ListarVentasIncrementalAsync(
        ComercioScope scope, long desdeIdVentaQr)
    {
        var idComercio = scope.IdComercioExistente
            ?? throw new InvalidOperationException("Tu comercio operativo no tiene un comercio existente asociado.");

        var cursor = desdeIdVentaQr < 0 ? 0 : desdeIdVentaQr;

        var ventas = await _db.VentasQr
            .Where(v => v.IdComercio == idComercio && v.IdVentaQr > cursor)
            .OrderBy(v => v.IdVentaQr)
            .Take(100)
            .ToListAsync();

        var tiendaIds = ventas.Select(v => v.IdTienda).Distinct().ToList();
        var tiendaNombres = await _db.ComercioTiendas
            .Where(t => tiendaIds.Contains(t.IdTienda))
            .Select(t => new { t.IdTienda, t.NombreTienda })
            .ToDictionaryAsync(t => t.IdTienda, t => t.NombreTienda);

        // XPAY-451 §10/P3 — identidad mínima y segura del pagador (hallazgo
        // de XPAY-450: la notificación no identificaba quién pagó). Filtro
        // por IdComercio ya aplicado arriba (server-side, scope) ANTES de
        // resolver esto — nunca se expone identidad fuera del propio scope
        // ya autorizado del comercio.
        var pagadorPorWallet = await ObtenerPagadorDisplayPorWalletAsync(ventas.Select(v => v.IdWalletUsuario));

        // IdEstablecimiento/NombreEstablecimiento/IdCajeroUsuario/NombreCajero
        // deliberadamente null aquí — no aplican al modo commerce-wide (no se
        // consulta ComercioVentasQrContexto en esta rama, por diseño).
        return ventas.Select(v => new VentaConContextoResponse(
            v.IdVentaQr, v.ValorBruto, v.Estado, v.FechaVenta.ToString("o"),
            null, null, null, null,
            v.IdTienda, tiendaNombres.GetValueOrDefault(v.IdTienda),
            pagadorPorWallet.GetValueOrDefault(v.IdWalletUsuario, PagadorDisplayFallback)
        )).ToList();
    }

    // XPAY-451 §10 — "Cliente XPAY" es el único fallback permitido cuando la
    // persona no tiene PrimerNombre registrado. NUNCA usar NombreUsuario
    // (username técnico) como fallback — instrucción explícita del ticket.
    private const string PagadorDisplayFallback = "Cliente XPAY";

    // Resuelve IdWalletUsuario → Wallet.IdPersona → Persona, y formatea
    // "PrimerNombre + inicial de PrimerApellido" (p.ej. "Gabriel P."). Nunca
    // expone NombreUsuario/documento/email/teléfono/IdUsuario/IdWallet — ni
    // siquiera internamente en este método, que solo lee PrimerNombre y
    // PrimerApellido de Personas.
    private async Task<Dictionary<long, string>> ObtenerPagadorDisplayPorWalletAsync(IEnumerable<long> idsWalletUsuario)
    {
        var walletIds = idsWalletUsuario.Distinct().ToList();

        var wallets = await _db.Wallets
            .Where(w => walletIds.Contains(w.IdWallet))
            .Select(w => new { w.IdWallet, w.IdPersona })
            .ToListAsync();

        var personaIds = wallets.Where(w => w.IdPersona.HasValue).Select(w => w.IdPersona!.Value).Distinct().ToList();
        var personas = await _db.Personas
            .Where(p => personaIds.Contains(p.IdPersona))
            .Select(p => new { p.IdPersona, p.PrimerNombre, p.PrimerApellido })
            .ToDictionaryAsync(p => p.IdPersona);

        return wallets.ToDictionary(
            w => w.IdWallet,
            w =>
            {
                var persona = w.IdPersona.HasValue ? personas.GetValueOrDefault(w.IdPersona.Value) : null;
                return FormatearPagadorDisplay(persona?.PrimerNombre, persona?.PrimerApellido);
            });
    }

    private static string FormatearPagadorDisplay(string? primerNombre, string? primerApellido)
    {
        if (string.IsNullOrWhiteSpace(primerNombre)) return PagadorDisplayFallback;
        var inicial = !string.IsNullOrWhiteSpace(primerApellido) ? $" {primerApellido.Trim()[0]}." : "";
        return $"{primerNombre.Trim()}{inicial}";
    }

    // XPAY-438A §2 — baseline de primer uso de la notificación operacional
    // QR SIN descargar historial. Una sola consulta MAX(id_venta_qr) WHERE
    // id_comercio (misma condición de scope commerce-wide que
    // ListarVentasIncrementalAsync — nunca depende de
    // ComercioVentasQrContexto), acotada por índice, indiferente a que el
    // comercio tenga 0, 2.000 o 100.000 VentaQr. 0 = el comercio no tiene
    // ninguna VentaQr todavía (mismo significado que "sin baseline previo"
    // ya usa el cliente).
    public async Task<long> ObtenerUltimoIdVentaQrAsync(ComercioScope scope)
    {
        var idComercio = scope.IdComercioExistente
            ?? throw new InvalidOperationException("Tu comercio operativo no tiene un comercio existente asociado.");

        return await _db.VentasQr
            .Where(v => v.IdComercio == idComercio)
            .OrderByDescending(v => v.IdVentaQr)
            .Select(v => v.IdVentaQr)
            .FirstOrDefaultAsync();
    }

    // XPAY-447 — QR(es) ACTIVO(s) reales del comercio del scope (fix del bug
    // confirmado en XPAY-446: MiComercioPage.tsx mostraba un código QR
    // hardcodeado, ajeno al comercio autenticado). IdComercio sale
    // EXCLUSIVAMENTE de scope.IdComercioExistente (server-side, nunca de un
    // parámetro del cliente — mismo criterio que el resto de este archivo).
    // Devuelve TODOS los QR activos, nunca "el primero": el esquema permite
    // varias tiendas y varios QR por comercio (incluso por tienda) sin
    // ninguna restricción de unicidad — decidir cuál mostrar es una decisión
    // de UI, no algo que este método deba ocultar eligiendo por su cuenta.
    public async Task<List<QrComercioResponse>> ObtenerQrComercioAsync(ComercioScope scope)
    {
        var idComercio = scope.IdComercioExistente
            ?? throw new InvalidOperationException("Tu comercio operativo no tiene un comercio existente asociado.");

        var qrs = await _db.QrComercios
            .Where(q => q.IdComercio == idComercio && q.Estado == "ACTIVO")
            .ToListAsync();

        var tiendaIds = qrs.Select(q => q.IdTienda).Distinct().ToList();
        var tiendaNombres = await _db.ComercioTiendas
            .Where(t => tiendaIds.Contains(t.IdTienda))
            .Select(t => new { t.IdTienda, t.NombreTienda })
            .ToDictionaryAsync(t => t.IdTienda, t => t.NombreTienda);

        return qrs
            .Select(q => new QrComercioResponse(
                q.IdQr, q.CodigoQr, q.IdTienda, tiendaNombres.GetValueOrDefault(q.IdTienda), q.Estado))
            .OrderBy(r => r.NombreTienda, StringComparer.Ordinal)
            .ThenBy(r => r.IdQr)
            .ToList();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private IQueryable<VentaQr> BuildVentasQuery(ComercioScope scope)
    {
        if (scope.PuedeVerTodoComercio && scope.IdComercioExistente.HasValue)
            return _db.VentasQr.Where(v => v.IdComercio == scope.IdComercioExistente.Value);

        if (scope.IdEstablecimiento.HasValue)
        {
            // Sede: ventas via contexto con id_establecimiento
            var ventasEnSede = _db.ComercioVentasQrContexto
                .Where(c => c.IdEstablecimiento == scope.IdEstablecimiento && c.IdComercioAliado == scope.IdComercioAliado)
                .Select(c => c.IdVentaQr);
            return _db.VentasQr.Where(v => ventasEnSede.Contains(v.IdVentaQr));
        }

        // CAJERO: solo sus propias ventas por id_cajero_usuario en contexto
        var ventasCajero = _db.ComercioVentasQrContexto
            .Where(c => c.IdCajeroUsuario == scope.IdUsuario && c.IdComercioAliado == scope.IdComercioAliado)
            .Select(c => c.IdVentaQr);
        return _db.VentasQr.Where(v => ventasCajero.Contains(v.IdVentaQr));
    }

    private static ComercioScope BuildScope(ComercioUsuario cu) => cu.RolComercio switch
    {
        "ADMIN_COMERCIO" => new ComercioScope(
            cu.IdUsuario, cu.RolComercio, cu.IdComercioAliado, cu.IdComercioExistente, null,
            PuedeVerTodoComercio: true, PuedeDisponerRecursos: true,
            PuedeLiquidarAnticipado: true, PuedeEnviarBreb: true,
            PuedeAnularVentasDiaActual: true, PuedeGenerarQr: false),

        "ADMIN_SEDE_COMERCIO" => new ComercioScope(
            cu.IdUsuario, cu.RolComercio, cu.IdComercioAliado, cu.IdComercioExistente, cu.IdEstablecimiento,
            PuedeVerTodoComercio: false, PuedeDisponerRecursos: false,
            PuedeLiquidarAnticipado: false, PuedeEnviarBreb: false,
            PuedeAnularVentasDiaActual: true, PuedeGenerarQr: false),

        "CAJERO" => new ComercioScope(
            cu.IdUsuario, cu.RolComercio, cu.IdComercioAliado, cu.IdComercioExistente, cu.IdEstablecimiento,
            PuedeVerTodoComercio: false, PuedeDisponerRecursos: false,
            PuedeLiquidarAnticipado: false, PuedeEnviarBreb: false,
            PuedeAnularVentasDiaActual: false, PuedeGenerarQr: true),

        _ => throw new InvalidOperationException($"Rol desconocido: {cu.RolComercio}"),
    };
}
