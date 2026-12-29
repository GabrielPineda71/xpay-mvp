using System.Globalization;

namespace Xpay.Api.Services;

// Capacidad compartida por alta administrativa, activación de Wallet y
// habilitación de cartera. Una política ausente no habilita ningún recorrido;
// Limite=null representa apertura expresa, sin inventar un máximo numérico.
internal sealed class CapacidadUsuariosPiloto
{
    internal const string ClaveSinLimite = "XPAY_USUARIOS_SIN_LIMITE";
    internal const int MaximoPiloto = 50;

    private CapacidadUsuariosPiloto(int? limite) => Limite = limite;

    internal int? Limite { get; }
    internal bool SinLimite => Limite is null;

    internal bool Admite(int plazas, bool ocupaPlaza = false) =>
        Limite is not { } limite || ocupaPlaza || plazas < limite;

    internal static CapacidadUsuariosPiloto? Desde(IConfiguration config) =>
        Desde(config[AltaUsuarioPilotoService.ClaveHabilitada],
            config[AltaUsuarioPilotoService.ClaveMaxUsuarios], config[ClaveSinLimite]);

    internal static CapacidadUsuariosPiloto? Desde(string? altaHabilitada, string? maximo, string? sinLimite)
    {
        if (!string.Equals(altaHabilitada, "true", StringComparison.Ordinal)) return null;
        if (string.Equals(sinLimite, "true", StringComparison.Ordinal)) return new(null);

        // Ausente, false o cualquier valor ambiguo del nuevo flag conserva
        // exactamente la capacidad histórica del piloto (fail-closed).
        return int.TryParse(maximo?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var limite) && limite > 0
            ? new(Math.Min(limite, MaximoPiloto))
            : null;
    }
}
