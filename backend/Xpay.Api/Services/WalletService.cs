using Microsoft.EntityFrameworkCore;
using Xpay.Api.Data;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

public class WalletService
{
    private readonly XpayDbContext _db;
    public WalletService(XpayDbContext db) => _db = db;

    public Task<Wallet?> ObtenerWalletPersonaAsync(long idPersona) => _db.Wallets.FirstOrDefaultAsync(w => w.IdPersona == idPersona && w.TipoWallet == "PERSONA" && w.Estado == "ACTIVA");
    public async Task<string?> ObtenerNombresPersonaAsync(long idPersona)
    {
        var persona = await _db.Personas.AsNoTracking().Where(p => p.IdPersona == idPersona)
            .Select(p => new { p.PrimerNombre, p.SegundoNombre, p.IdentidadVerificada, p.NombreVerificadoCompleto })
            .SingleOrDefaultAsync();
        return persona is null ? null : NombresParaSaludo(persona.PrimerNombre, persona.SegundoNombre,
            persona.IdentidadVerificada ? persona.NombreVerificadoCompleto : null);
    }

    // Veriff guarda FirstName separado de LastName. Nunca dividir nombreWallet
    // o nombre completo: esas cadenas pueden contener apellidos o un usuario.
    internal static string? NombresParaSaludo(string? primerNombre, string? segundoNombre, string? nombresVerificados)
    {
        var nombres = !string.IsNullOrWhiteSpace(nombresVerificados) ? nombresVerificados
            : string.Join(' ', new[] { primerNombre, segundoNombre }.Where(n => !string.IsNullOrWhiteSpace(n)));
        var normalizados = string.Join(' ', nombres.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return normalizados.Length == 0 ? null : normalizados;
    }
    public Task<WalletSaldo?> ObtenerSaldoAsync(long idWallet) => _db.WalletSaldos.FirstOrDefaultAsync(s => s.IdWallet == idWallet);
    public Task<List<WalletMovimiento>> ObtenerMovimientosAsync(long idWallet) => _db.WalletMovimientos.Where(m => m.IdWallet == idWallet).OrderByDescending(m => m.FechaMovimiento).Take(100).ToListAsync();
}
