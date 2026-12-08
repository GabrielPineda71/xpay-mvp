using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Integrations.Pasarela;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

public sealed record CrearPasarelaIntegracionRequest(string Nombre, string TiendaOrigen,
    string CallbackPath, long? IdEstablecimiento = null);
public sealed record PasarelaIntegracionResponse(Guid IdIntegracion, string Nombre,
    string TiendaOrigen, string CallbackPath, long? IdEstablecimiento, string Estado, DateTime FechaCreacionUtc);
public sealed record PasarelaIntegracionCreadaResponse(Guid IdIntegracion, string Nombre,
    string TiendaOrigen, string CallbackPath, long? IdEstablecimiento, string Estado, DateTime FechaCreacionUtc,
    string ApiKey, string WebhookSecret);
public sealed class PasarelaNoHabilitadaException() : InvalidOperationException("La pasarela no está habilitada.");

public sealed class PasarelaIntegracionService(XpayDbContext db, IDataProtectionProvider protection,
    IPasarelaCallbackTransport transport, IConfiguration configuration, ComercioPasarelaCobrosService cobros)
{
    public const string FeatureFlag = "XPAY_PASARELA_QR_ENABLED";
    private IDataProtector Protector(Guid id) => protection.CreateProtector("XPAY.Pasarela.WebhookSecret.v1", id.ToString("D"));
    public void RequireEnabled()
    {
        if (!bool.TryParse(configuration[FeatureFlag], out var enabled) || !enabled)
            throw new PasarelaNoHabilitadaException();
    }

    public async Task<ComercioScope> RequireAdminAsync(long uid, CancellationToken ct)
    {
        // The core resolver checks current DB role, agreement dates, wallet and merchant binding.
        var actual = await cobros.ResolverScopeAsync(uid, ct);
        // ResolverScope proves the approved email-only business account.
        // Personal onboarding/KYC restrictions continue on personal APIs.
        if (uid <= 0 || !await db.Usuarios.AnyAsync(x => x.IdUsuario == uid && x.Estado == "ACTIVO" && x.FechaBloqueo == null, ct))
            throw new UnauthorizedAccessException("El usuario no está habilitado.");
        var memberships = await db.ComercioUsuarios.AsNoTracking()
            .Where(x => x.IdUsuario == uid && x.Estado == "ACTIVO").Take(2).ToListAsync(ct);
        if (memberships.Count != 1 || memberships[0].RolComercio != "ADMIN_COMERCIO"
            || memberships[0].IdComercioExistente is not > 0)
            throw new UnauthorizedAccessException("Se requiere un administrador de comercio habilitado.");
        var member = memberships[0];
        var merchantId = member.IdComercioExistente!.Value;
        if (actual.IdComercioExistente != merchantId || actual.IdComercioAliado != member.IdComercioAliado
            || actual.IdUsuario != uid || actual.RolComercio != "ADMIN_COMERCIO")
            throw new UnauthorizedAccessException("El administrador no tiene permiso para generar cobros.");
        if (!await db.Comercios.AnyAsync(x => x.IdComercio == merchantId && x.Estado == "ACTIVO", ct)
            || !await db.ComerciosAliados.AnyAsync(x => x.IdComercioAliado == member.IdComercioAliado
                && x.IdComercioExistente == merchantId && x.Estado == "ACTIVO", ct))
            throw new UnauthorizedAccessException("El comercio no está habilitado.");
        return actual;
    }

    public async Task<IReadOnlyList<PasarelaIntegracionResponse>> ListarAsync(long uid, CancellationToken ct)
    {
        var scope = await RequireAdminAsync(uid, ct);
        var rows = await db.PasarelaIntegraciones.AsNoTracking().Where(x => x.IdComercio == scope.IdComercioExistente
            && x.IdComercioAliado == scope.IdComercioAliado).OrderByDescending(x => x.IdIntegracion).Take(100).ToListAsync(ct);
        return rows.Select(ToResponse).ToList();
    }

    public async Task<PasarelaIntegracionCreadaResponse> CrearAsync(long uid, CrearPasarelaIntegracionRequest request, CancellationToken ct)
    {
        var scope = await RequireAdminAsync(uid, ct);
        RequireEnabled();
        cobros.ExigirPuedeConfigurarIntegracion(scope);
        var name = request.Nombre?.Trim() ?? "";
        if (name.Length is < 2 or > 100 || name.Any(char.IsControl)
            || request.TiendaOrigen?.Length > 500 || request.CallbackPath?.Length > 500)
            throw new InvalidOperationException("Revisa el nombre y las URLs de la integración.");
        var destination = PasarelaCallbackPolicy.ValidateRegistration(request.TiendaOrigen ?? "", request.CallbackPath ?? "");
        var locations = await db.ComercioEstablecimientos.AsNoTracking().Where(x => x.IdComercioAliado == scope.IdComercioAliado
            && x.Estado == "ACTIVO" && (!request.IdEstablecimiento.HasValue || x.IdEstablecimiento == request.IdEstablecimiento))
            .Select(x => x.IdEstablecimiento).Take(2).ToListAsync(ct);
        if (locations.Count != 1) throw new InvalidOperationException("Selecciona una sede activa del comercio.");
        if (await db.PasarelaIntegraciones.CountAsync(x => x.IdComercio == scope.IdComercioExistente && x.Estado != "REVOKED", ct) >= 20)
            throw new InvalidOperationException("El comercio ya tiene el máximo de integraciones activas o pendientes.");
        var id = Guid.NewGuid();
        var apiKey = "xpay_sk_" + RandomSecret();
        var webhookSecret = RandomSecret();
        var row = new PasarelaIntegracion
        {
            IdPublico = id, IdActorUsuario = uid, IdComercioAliado = scope.IdComercioAliado,
            IdComercio = scope.IdComercioExistente!.Value, IdEstablecimiento = locations[0], Nombre = name,
            TiendaOrigen = destination.Store, CallbackPath = destination.Path, ApiKeyHash = HashKey(apiKey),
            WebhookSecretProtected = Protector(id).Protect(webhookSecret), Estado = "PENDING", FechaCreacionUtc = DateTime.UtcNow
        };
        db.PasarelaIntegraciones.Add(row);
        await db.SaveChangesAsync(ct);
        return new(id, name, row.TiendaOrigen, row.CallbackPath, row.IdEstablecimiento, row.Estado,
            row.FechaCreacionUtc, apiKey, webhookSecret);
    }

    public async Task<PasarelaIntegracionResponse> VerificarCallbackAsync(long uid, Guid id, CancellationToken ct)
    {
        var row = await OwnAsync(uid, id, ct);
        RequireEnabled();
        cobros.ExigirPuedeConfigurarIntegracion(await RequireAdminAsync(uid, ct));
        if (row.Estado == "REVOKED") throw new InvalidOperationException("La integración está revocada.");
        if (row.Estado == "ACTIVE") return ToResponse(row);
        var secret = Unprotect(row);
        var challenge = RandomSecret();
        var eventId = Guid.NewGuid();
        var body = JsonSerializer.Serialize(new { type = "integration.challenge", eventId, createdAt = DateTime.UtcNow, challenge });
        var target = PasarelaCallbackPolicy.ValidateRegistration(row.TiendaOrigen, row.CallbackPath).Target;
        var result = await transport.SendAsync(target, eventId, body, secret, ct);
        if (!ValidChallengeResponse(result, challenge, secret))
            throw new InvalidOperationException("El servidor de tu tienda no confirmó el callback firmado. Revisa su configuración.");
        // Re-evaluate ownership after the network call, and never resurrect a concurrently revoked key.
        await RequireAdminAsync(uid, ct);
        var now = DateTime.UtcNow;
        var changed = await db.PasarelaIntegraciones.Where(x => x.IdIntegracion == row.IdIntegracion
            && x.IdComercio == row.IdComercio && x.Estado == "PENDING")
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Estado, "ACTIVE").SetProperty(x => x.FechaVerificacionUtc, now), ct);
        if (changed != 1) throw new InvalidOperationException("La integración cambió. Actualiza su estado.");
        row.Estado = "ACTIVE";
        row.FechaVerificacionUtc = now;
        return ToResponse(row);
    }

    public async Task RevocarAsync(long uid, Guid id, CancellationToken ct)
    {
        var row = await OwnAsync(uid, id, ct);
        await db.PasarelaIntegraciones.Where(x => x.IdIntegracion == row.IdIntegracion)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Estado, "REVOKED")
                .SetProperty(x => x.FechaRevocacionUtc, DateTime.UtcNow), ct);
    }

    public async Task<(PasarelaIntegracion Integration, ComercioScope Scope)> AutenticarAsync(string? key, CancellationToken ct)
    {
        if (key is null || !Regex.IsMatch(key, @"^xpay_sk_[A-Za-z0-9_-]{43}$", RegexOptions.CultureInvariant))
            throw new UnauthorizedAccessException("Credencial de integración inválida.");
        var hash = HashKey(key);
        var row = await db.PasarelaIntegraciones.AsNoTracking().SingleOrDefaultAsync(x => x.ApiKeyHash == hash && x.Estado == "ACTIVE", ct)
            ?? throw new UnauthorizedAccessException("Credencial de integración inválida.");
        var scope = await RequireAdminAsync(row.IdActorUsuario, ct);
        if (!MatchesScope(row, scope) || !row.IdEstablecimiento.HasValue
            || !await db.ComercioEstablecimientos.AnyAsync(x => x.IdEstablecimiento == row.IdEstablecimiento
                && x.IdComercioAliado == row.IdComercioAliado && x.Estado == "ACTIVO", ct))
            throw new UnauthorizedAccessException("La integración no tiene un comercio habilitado.");
        return (row, scope);
    }

    public async Task<bool> PuedeEntregarAsync(PasarelaIntegracion row, CancellationToken ct)
    {
        if (row.Estado != "ACTIVE") return false;
        try
        {
            var scope = await RequireAdminAsync(row.IdActorUsuario, ct);
            return MatchesScope(row, scope) && row.IdEstablecimiento.HasValue
                && await db.ComercioEstablecimientos.AnyAsync(x => x.IdEstablecimiento == row.IdEstablecimiento
                    && x.IdComercioAliado == row.IdComercioAliado && x.Estado == "ACTIVO", ct);
        }
        catch (UnauthorizedAccessException) { return false; }
    }

    private async Task<PasarelaIntegracion> OwnAsync(long uid, Guid id, CancellationToken ct)
    {
        var scope = await RequireAdminAsync(uid, ct);
        return await db.PasarelaIntegraciones.AsNoTracking().SingleOrDefaultAsync(x => x.IdPublico == id
            && x.IdComercio == scope.IdComercioExistente && x.IdComercioAliado == scope.IdComercioAliado, ct)
            ?? throw new KeyNotFoundException("La integración no existe.");
    }
    public string Unprotect(PasarelaIntegracion row) => Protector(row.IdPublico).Unprotect(row.WebhookSecretProtected);
    public static bool MatchesScope(PasarelaIntegracion row, ComercioScope scope) => scope.RolComercio == "ADMIN_COMERCIO"
        && row.IdComercio == scope.IdComercioExistente && row.IdComercioAliado == scope.IdComercioAliado;
    public static string HashKey(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
    private static string RandomSecret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static PasarelaIntegracionResponse ToResponse(PasarelaIntegracion x) => new(x.IdPublico, x.Nombre,
        x.TiendaOrigen, x.CallbackPath, x.IdEstablecimiento, x.Estado, x.FechaCreacionUtc);
    public static string ChallengeSignature(string secret, string challenge) => Convert.ToHexString(
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes("XPAY-CHALLENGE\n" + challenge))).ToLowerInvariant();
    internal static bool ValidChallengeResponse(PasarelaCallbackResult result, string challenge, string secret)
    {
        if (!result.Success || result.StatusCode != 200) return false;
        try
        {
            using var document = JsonDocument.Parse(result.Body);
            if (!document.RootElement.TryGetProperty("challenge", out var c) || c.GetString() != challenge
                || !document.RootElement.TryGetProperty("signature", out var s) || s.GetString() is not { Length: 64 } received) return false;
            return CryptographicOperations.FixedTimeEquals(Convert.FromHexString(received), Convert.FromHexString(ChallengeSignature(secret, challenge)));
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException) { return false; }
    }
}
