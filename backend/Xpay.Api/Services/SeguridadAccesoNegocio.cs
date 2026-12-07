using Microsoft.EntityFrameworkCore;
using System.Data;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

public sealed record ContextoAccesoNegocio(string Tipo, bool EsTipado, long? IdComercioAliado, long? IdConvenio);

// Database truth, shared by login and the restricted business-action boundary.
// No credentials, identity decisions, KYC flags, personal wallets or money writes.
public static class SeguridadAccesoNegocio
{
    public const string ClaveLock = "XPAY:ACCESO_NEGOCIO";
    internal static bool EsRolXpay(string role) => role is "SUPERUSUARIO" or "ADMIN_XPAY" or "OPERADOR_XPAY"
        or "CARTERA_XPAY" or "COMERCIAL_XPAY" or "GERENTE_XPAY" or "TESORERIA_XPAY" or "SOPORTE_XPAY" or "CONSULTA_CONTABLE_XPAY";
    internal static bool RolesTipadosValidos(IEnumerable<string> roles, string kind)
        => kind is "COMERCIO" or "EMPRESA" && roles.OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(new[] { kind });
    // Compatibility only: these catalog roles never establish a business scope.
    // The actual active merchant/company membership is still proved below.
    internal static bool RolesLegadosValidos(IEnumerable<string> roles, string kind)
        => kind is "COMERCIO" or "EMPRESA" && roles.All(role => role == "USUARIO_FINAL" || (kind == "COMERCIO"
            ? role is "COMERCIO" or "GERENTE_COMERCIO" or "ADMIN_TIENDA" or "CAJERO" or "CONSULTA_COMERCIO"
            : role is "EMPRESA" or "GERENTE_EMPRESA" or "AUXILIAR_NOMINA" or "PAGADOR_EMPRESA" or "CONSULTA_EMPRESA"));
    internal static bool CorreoConfirmado(string? current, string approved, bool verified)
        => verified && EmailNormalizador.TryNormalizar(current, out var email) && email == approved
            && EmailNormalizador.TryNormalizar(approved, out var normalized) && normalized == approved;

    public static async Task<ContextoAccesoNegocio?> ValidarIngresoAsync(XpayDbContext db, long userId, CancellationToken ct = default)
    {
        try { return await ComprobarAsync(db, userId, ct); }
        catch (UnauthorizedAccessException)
        {
            if (await EsNegocioLegadoPendienteCorreoAsync(db, userId, ct)) throw new CorreoNegocioPendienteException();
            throw new CredencialesInvalidasException();
        }
    }

    internal static Task<ContextoAccesoNegocio?> ComprobarAsync(XpayDbContext db, long userId, CancellationToken ct = default)
        => ComprobarInternoAsync(db, userId, true, ct);

    // Eligibility only for sending/consuming the existing generic confirmation
    // token of an ALREADY approved legacy business member. Never authorizes an
    // API action, login, personal Wallet or a purpose-isolated invitation.
    internal static async Task<bool> EsNegocioLegadoPendienteCorreoAsync(XpayDbContext db, long userId, CancellationToken ct = default)
    {
        if (userId <= 0 || await db.AccesosNegocio.AsNoTracking().AnyAsync(a => a.IdUsuario == userId, ct)) return false;
        if (!await db.Usuarios.AsNoTracking().AnyAsync(u => u.IdUsuario == userId && u.Estado == "ACTIVO" && !u.EmailVerificado, ct)) return false;
        try { return await ComprobarInternoAsync(db, userId, false, ct) is { EsTipado: false, Tipo: "COMERCIO" or "EMPRESA" }; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static async Task<ContextoAccesoNegocio?> ComprobarInternoAsync(XpayDbContext db, long userId, bool requireEmail, CancellationToken ct)
    {
        if (userId <= 0) throw new UnauthorizedAccessException();
        var account = await db.AccesosNegocio.AsNoTracking().Where(a => a.IdUsuario == userId).Take(2).ToListAsync(ct);
        if (account.Count > 1) throw new UnauthorizedAccessException();
        var user = await db.Usuarios.AsNoTracking().SingleOrDefaultAsync(u => u.IdUsuario == userId, ct)
            ?? throw new UnauthorizedAccessException();
        var person = await db.Personas.AsNoTracking().SingleOrDefaultAsync(p => p.IdPersona == user.IdPersona, ct)
            ?? throw new UnauthorizedAccessException();
        var assignments = await (from ur in db.UsuarioRoles.AsNoTracking() join r in db.Roles.AsNoTracking() on ur.IdRol equals r.IdRol
            where ur.IdUsuario == userId && ur.Estado == "ACTIVO" select new { r.Codigo, r.Estado }).ToListAsync(ct);
        var roles = assignments.Select(x => x.Codigo).ToArray();
        // XPAY employees are not reclassified as company operators because of a
        // historical association. Typed accounts, however, may never be mixed.
        if (account.Count == 0 && roles.Any(EsRolXpay)) return null;
        if (account.Count == 1 && (!RolesTipadosValidos(roles, account[0].Tipo) || assignments.Any(a => a.Estado != "ACTIVO")))
            throw new UnauthorizedAccessException();
        var merchantMaps = await db.ComercioUsuarios.AsNoTracking().Where(x => x.IdUsuario == userId && x.Estado == "ACTIVO").Take(3).ToListAsync(ct);
        var companyMaps = await db.LibranzaUsuariosEmpresa.AsNoTracking().Where(x => x.IdUsuario == userId && x.Estado == "ACTIVO").ToListAsync(ct);
        var typed = account.SingleOrDefault();
        var kind = typed?.Tipo ?? (roles.Contains("COMERCIO", StringComparer.Ordinal) || merchantMaps.Count > 0 ? "COMERCIO"
            : roles.Contains("EMPRESA", StringComparer.Ordinal) || companyMaps.Count > 0 ? "EMPRESA" : null);
        if (kind is null) return null;
        if (kind is not ("COMERCIO" or "EMPRESA") || user.Estado != "ACTIVO" || user.FechaBloqueo.HasValue
            || person.Estado != "ACTIVA" || requireEmail && !user.EmailVerificado || assignments.Any(a => a.Estado != "ACTIVO"))
            throw new UnauthorizedAccessException();
        if (!await db.Database.SqlQueryRaw<long>("SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE id_unidad_negocio={0} AND codigo='XPAY_COL' AND estado='ACTIVA'", person.IdUnidadNegocio).AnyAsync(ct))
            throw new UnauthorizedAccessException();
        if (typed is not null)
        {
            if (typed.Estado != "ACTIVO" || !CorreoConfirmado(person.Email, typed.Correo, user.EmailVerificado)
                || await db.Usuarios.AnyAsync(u => u.IdPersona == user.IdPersona && u.IdUsuario != userId, ct)
                || await db.Wallets.AnyAsync(w => w.IdPersona == user.IdPersona, ct)
                || await RegistroPublicoService.EsAutorregistroAsync(db, userId, ct))
                throw new UnauthorizedAccessException();
        }
        else
        {
            // Legacy business memberships keep their personal-domain gates on
            // personal endpoints. Only the exact approved business action can
            // use the business context returned here.
            if (!RolesLegadosValidos(roles, kind) || !EmailNormalizador.TryNormalizar(person.Email, out _))
                throw new UnauthorizedAccessException();
        }
        if (kind == "COMERCIO")
        {
            if ((typed is not null && !roles.Contains("COMERCIO", StringComparer.Ordinal)) || merchantMaps.Count != 1 || companyMaps.Count != 0)
                throw new UnauthorizedAccessException();
            var map = merchantMaps[0];
            if (map.RolComercio is not ("ADMIN_COMERCIO" or "ADMIN_SEDE_COMERCIO" or "CAJERO")
                || typed is not null && (typed.IdComercioAliado != map.IdComercioAliado || typed.IdConvenio.HasValue || typed.IdEstablecimiento != map.IdEstablecimiento))
                throw new UnauthorizedAccessException();
            var ally = await db.ComerciosAliados.AsNoTracking().SingleOrDefaultAsync(a => a.IdComercioAliado == map.IdComercioAliado, ct)
                ?? throw new UnauthorizedAccessException();
            try { ComercioHabilitacionOperativaService.ValidarConvenio(ally, DateOnly.FromDateTime(ColombiaTime.DesdeUtc(DateTime.UtcNow))); }
            catch (InvalidOperationException) { throw new UnauthorizedAccessException(); }
            if (map.IdComercioExistente is not long merchantId || ally.IdComercioExistente != merchantId)
                throw new UnauthorizedAccessException();
            var merchant = await db.Comercios.AsNoTracking().SingleOrDefaultAsync(c => c.IdComercio == merchantId, ct)
                ?? throw new UnauthorizedAccessException();
            if (merchant.Estado != "ACTIVO" || merchant.IdUnidadNegocio != person.IdUnidadNegocio || merchant.IdWalletComercio is not long walletId
                || !await db.Wallets.AnyAsync(w => w.IdWallet == walletId && w.IdComercio == merchantId
                    && w.TipoWallet == "COMERCIO" && w.IdUnidadNegocio == person.IdUnidadNegocio && w.Estado == "ACTIVA" && w.IdPersona == null, ct))
                throw new UnauthorizedAccessException();
            if (map.IdEstablecimiento.HasValue && !await db.ComercioEstablecimientos.AnyAsync(s => s.IdEstablecimiento == map.IdEstablecimiento
                && s.IdComercioAliado == map.IdComercioAliado && s.Estado == "ACTIVO", ct))
                throw new UnauthorizedAccessException();
            if (map.RolComercio != "ADMIN_COMERCIO" && !map.IdEstablecimiento.HasValue) throw new UnauthorizedAccessException();
            if (typed is not null)
            {
                var requested = await db.ComercioUsuariosSolicitados.AsNoTracking().SingleOrDefaultAsync(s => s.IdUsuarioSolicitado == typed.IdSolicitudUsuarioComercio, ct);
                if (requested is null || requested.IdComercioAliado != map.IdComercioAliado || requested.IdUsuario != userId
                    || requested.Estado != "CREADO" || requested.RolSolicitado != map.RolComercio
                    || requested.IdEstablecimiento != map.IdEstablecimiento || !EmailNormalizador.TryNormalizar(requested.Correo, out var requestedEmail) || requestedEmail != typed.Correo)
                    throw new UnauthorizedAccessException();
            }
            return new(kind, typed is not null, map.IdComercioAliado, null);
        }
        if (companyMaps.Count == 0 || typed is not null && companyMaps.Count != 1 || merchantMaps.Count != 0) throw new UnauthorizedAccessException();
        if (typed is null)
        {
            if (companyMaps.Any(x => !LibranzaEmpresaPermisos.PuedeLeer(x.RolEmpresa))) throw new UnauthorizedAccessException();
            var owned = companyMaps.Select(x => x.IdConvenio).Distinct().ToList();
            if (owned.Count != companyMaps.Count) throw new UnauthorizedAccessException();
            var agreements = await db.LibranzaEmpresasConvenio.AsNoTracking().Where(c => owned.Contains(c.IdConvenio)).ToListAsync(ct);
            if (agreements.Count != owned.Count || !agreements.Any(ConvenioEmpresaVigente)) throw new UnauthorizedAccessException();
            return new(kind, false, null, owned.Count == 1 ? owned[0] : null);
        }
        var company = companyMaps[0];
        if (!LibranzaEmpresaPermisos.PuedeLeer(company.RolEmpresa) || typed is not null
            && (typed.IdConvenio != company.IdConvenio || typed.IdComercioAliado.HasValue || typed.IdSolicitudUsuarioComercio.HasValue || typed.IdEstablecimiento.HasValue))
            throw new UnauthorizedAccessException();
        var agreement = await db.LibranzaEmpresasConvenio.AsNoTracking().SingleOrDefaultAsync(c => c.IdConvenio == company.IdConvenio, ct)
            ?? throw new UnauthorizedAccessException();
        if (!ConvenioEmpresaVigente(agreement)) throw new UnauthorizedAccessException();
        return new(kind, typed is not null, null, company.IdConvenio);
    }

    internal static bool ConvenioEmpresaVigente(LibranzaEmpresaConvenio agreement)
    {
        var today = DateOnly.FromDateTime(ColombiaTime.DesdeUtc(DateTime.UtcNow));
        return agreement.Estado == "ACTIVO" && today >= DateOnly.FromDateTime(agreement.FechaInicio)
            && (agreement.FechaFin is not DateTime end || today <= DateOnly.FromDateTime(end));
    }
    internal static async Task<bool> EmpresaSeleccionadaVigenteAsync(XpayDbContext db, long user, long? selected, CancellationToken ct)
    {
        var own = db.LibranzaUsuariosEmpresa.AsNoTracking().Where(x => x.IdUsuario == user && x.Estado == "ACTIVO");
        if (selected.HasValue) own = own.Where(x => x.IdConvenio == selected.Value);
        var association = await own.OrderByDescending(x => x.IdUsuarioEmpresa).FirstOrDefaultAsync(ct);
        if (association is null || !LibranzaEmpresaPermisos.PuedeLeer(association.RolEmpresa)) return false;
        var agreement = await db.LibranzaEmpresasConvenio.AsNoTracking().SingleOrDefaultAsync(c => c.IdConvenio == association.IdConvenio, ct);
        return agreement is not null && ConvenioEmpresaVigente(agreement);
    }

    // Existing editors cannot turn an invitation or typed membership into an
    // arbitrary account/merchant/company/permission mutation.
    internal static async Task ExigirUsuarioNoTipadoAsync(XpayDbContext db, long userId, CancellationToken ct = default)
    {
        if (await db.AccesosNegocio.AnyAsync(a => a.IdUsuario == userId, ct))
            throw new InvalidOperationException("El acceso de este usuario se administra desde su invitacion de negocio.");
    }
    internal static async Task ExigirSolicitudNoTipadaAsync(XpayDbContext db, long requestId, CancellationToken ct = default)
    {
        if (await db.AccesosNegocio.AnyAsync(a => a.IdSolicitudUsuarioComercio == requestId, ct))
            throw new InvalidOperationException("Esta solicitud tiene una invitacion de negocio y no puede reasignarse desde esta edicion.");
    }
    internal static async Task<T> EdicionPermisosLegadaAsync<T>(XpayDbContext db, Func<Task<T>> action, CancellationToken ct = default)
    {
        await using var own = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
        try
        {
            if (await AppLockHelper.AdquirirAsync(db, ClaveLock, ct) < 0)
                throw new InvalidOperationException("Hay una revision de acceso en curso. Consulta su estado antes de repetir.");
            var result = await action(); if (own is not null) await own.CommitAsync(ct); return result;
        }
        catch { if (own is not null) await own.RollbackAsync(CancellationToken.None); db.ChangeTracker.Clear(); throw; }
    }
}
