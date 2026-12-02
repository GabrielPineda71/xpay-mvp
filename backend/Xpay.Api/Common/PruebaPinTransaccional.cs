using Microsoft.EntityFrameworkCore;
using Xpay.Api.Data;
using Xpay.Api.Models;
using Xpay.Api.Services;

namespace Xpay.Api.Common;

// Server-only capability: a caller must actually authenticate a persisted
// PIN to obtain it. It is never a request field, serialized receipt or log.
public sealed class PruebaPinTransaccional
{
    private static readonly object ContextKey = new();
    private readonly long usuario, idPin;
    private readonly string hash;
    private readonly byte? longitud;
    private PruebaPinTransaccional(long usuario, long idPin, string hash, byte? longitud)
    { this.usuario = usuario; this.idPin = idPin; this.hash = hash; this.longitud = longitud; }
    public override string ToString() => "PIN proof omitted";

    public static async Task<(VerificacionPin Verificacion, PruebaPinTransaccional? Prueba)> AutenticarAsync(
        XpayDbContext db, long usuario, string? pin, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("La verificación del PIN requiere su propia confirmación.");
        var antes = await db.PinesTransaccionales.AsNoTracking().SingleOrDefaultAsync(p => p.IdUsuario == usuario, ct);
        var resultado = await new PinTransaccionalService(db).VerificarAsync(usuario, pin, ct);
        if (resultado.Resultado != ResultadoPin.Correcto) return (resultado, null);
        return antes is null ? (new(ResultadoPin.CambiadoConcurrentemente), null)
            : (resultado, new(usuario, antes.IdPin, antes.PinHash, antes.LongitudPin));
    }

    internal void Guardar(HttpContext http) => http.Items[ContextKey] = this;
    internal static PruebaPinTransaccional? Obtener(HttpContext http) => http.Items.TryGetValue(ContextKey, out var value)
        ? value as PruebaPinTransaccional : null;
    internal void ExigirActor(long actor)
    { if (usuario != actor) throw new PruebaPinTransaccionalException(ResultadoPin.CambiadoConcurrentemente); }

    internal async Task RevalidarAsync(XpayDbContext db, long actor, CancellationToken ct = default)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("El PIN requiere la transacción financiera activa.");
        ExigirActor(actor);
        var vigente = await db.PinesTransaccionales
            .FromSqlInterpolated($"SELECT * FROM pin_transaccional WITH (UPDLOCK, ROWLOCK) WHERE id_usuario = {actor}")
            .AsNoTracking().SingleOrDefaultAsync(ct);
        if (vigente is null || vigente.Estado != EstadosPin.Activo) throw new PruebaPinTransaccionalException(ResultadoPin.NoConfigurado);
        if (vigente.Bloqueado) throw new PruebaPinTransaccionalException(ResultadoPin.Bloqueado);
        if (vigente.IdPin != idPin || vigente.PinHash != hash || vigente.LongitudPin != longitud)
            throw new PruebaPinTransaccionalException(ResultadoPin.CambiadoConcurrentemente);
    }
}

public sealed class PruebaPinTransaccionalException(ResultadoPin resultado) : Exception("La autorización del PIN requiere una nueva verificación.")
{ public ResultadoPin Resultado { get; } = resultado; }
