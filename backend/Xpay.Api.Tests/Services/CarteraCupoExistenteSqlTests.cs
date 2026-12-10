using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Datos exclusivamente sintéticos. En CI la base SQL efímera es obligatoria.
// No invoca MiDecisor, no aprueba cupos ni ejecuta movimientos financieros.
[Collection("SqlIntegration")]
public sealed class CarteraCupoExistenteSqlTests
{
    [Theory]
    [InlineData("ACTIVO")]
    [InlineData("SUSPENDIDO")]
    [InlineData("CANCELADO")]
    public async Task Cualquier_estado_se_muestra_y_bloquea_una_originacion_nueva(string estado)
    {
        if (!Conexion(out var cs)) return;
        var s = new Semilla();
        try
        {
            await CrearUsuarioAsync(cs, s);
            await using var db = Contexto(cs);
            await CrearCupoAsync(db, s, estado);
            var svc = Servicio(db);
            var visible = await svc.GetMiCupoAsync(s.Usuario);
            Assert.NotNull(visible); Assert.Equal(s.Wallet, visible.IdWallet);
            Assert.Equal(estado, visible.Estado); Assert.Equal(450000m, visible.CupoDisponible);

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => svc.CrearSolicitudCupoAsync(s.Usuario, Guid.NewGuid(), "sintetico-cupo-existente"));
            Assert.Equal("Ya tienes un cupo ordinario registrado. Consulta su estado.", error.Message);
            await using var lectura = Contexto(cs);
            Assert.False(await lectura.CarteraSolicitudesCupo.AnyAsync(x => x.IdUsuario == s.Usuario));
            Assert.Equal(estado, (await lectura.CarteraCuposOrdinarios.SingleAsync(x => x.IdUsuario == s.Usuario)).Estado);
            Assert.False(await lectura.WalletMovimientos.AnyAsync(x => x.IdWallet == s.Wallet));
        }
        finally { await LimpiarAsync(cs, s); }
    }

    [Fact]
    public async Task Un_cupo_posterior_no_rompe_el_replay_de_la_solicitud_original()
    {
        if (!Conexion(out var cs)) return;
        var s = new Semilla();
        try
        {
            await CrearUsuarioAsync(cs, s);
            await using var db = Contexto(cs);
            var svc = Servicio(db); var key = Guid.NewGuid();
            var original = await svc.CrearSolicitudCupoAsync(s.Usuario, key, "sintetico-original");
            await CrearCupoAsync(db, s, "SUSPENDIDO");
            var replay = await svc.CrearSolicitudCupoAsync(s.Usuario, key, "sintetico-recuperacion");
            Assert.Equal(original.IdSolicitud, replay.IdSolicitud);
            Assert.Equal(original.EstadoSolicitud, replay.EstadoSolicitud);
            Assert.Equal(1, await db.CarteraSolicitudesCupo.CountAsync(x => x.IdUsuario == s.Usuario));
            Assert.Equal(1, await db.CarteraSolicitudCupoIntentos.CountAsync(x => x.IdSolicitud == original.IdSolicitud));
            await Assert.ThrowsAsync<InvalidOperationException>(() => svc.CrearSolicitudCupoAsync(s.Usuario, Guid.NewGuid(), "sintetico-diferente"));
        }
        finally { await LimpiarAsync(cs, s); }
    }

    private sealed class Semilla { public long Persona; public long Usuario; public long Wallet; }
    private static bool Conexion(out string cs) => BrebContinuidadFixture.Conexion(out cs);
    private static XpayDbContext Contexto(string cs) => new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs).Options);
    private static CarteraOrdinariaService Servicio(XpayDbContext db) => new(db, new PagoQrService(db, NullLogger<PagoQrService>.Instance), NullLogger<CarteraOrdinariaService>.Instance);
    private static async Task CrearUsuarioAsync(string cs, Semilla s)
    {
        await using var db = Contexto(cs); var now = DateTime.UtcNow; var tag = Guid.NewGuid().ToString("N")[..12];
        var unidad = await db.Database.SqlQueryRaw<long>("SELECT id_unidad_negocio AS Value FROM unidades_negocio WHERE codigo={0}", "XPAY_COL").SingleAsync();
        var persona = new Persona { IdUnidadNegocio=unidad, TipoDocumento="CC", NumeroDocumento=$"78{(uint)Guid.NewGuid().GetHashCode()%10000000:D7}",
            PrimerNombre="Cupo", PrimerApellido="Sintetico", Celular="3000000000", Pais="Colombia", Estado="ACTIVA", FechaCreacion=now };
        db.Personas.Add(persona); await db.SaveChangesAsync(); s.Persona=persona.IdPersona;
        var usuario = new Usuario { IdPersona=s.Persona, NombreUsuario="cupo_ux_"+tag, PasswordHash="sintetico-no-valido", Estado="ACTIVO", FechaCreacion=now };
        db.Usuarios.Add(usuario); await db.SaveChangesAsync(); s.Usuario=usuario.IdUsuario;
        var wallet = new Wallet { IdUnidadNegocio=unidad, IdPersona=s.Persona, TipoWallet="PERSONA", Estado="ACTIVA", FechaCreacion=now };
        db.Wallets.Add(wallet); await db.SaveChangesAsync(); s.Wallet=wallet.IdWallet;
    }
    private static async Task CrearCupoAsync(XpayDbContext db, Semilla s, string estado)
    {
        db.CarteraCuposOrdinarios.Add(new() { IdUsuario=s.Usuario, IdWallet=s.Wallet, CupoAprobado=500000, CupoUsado=50000,
            Estado=estado, FechaAprobacion=DateTime.UtcNow, CreatedAt=DateTime.UtcNow });
        await db.SaveChangesAsync();
    }
    private static async Task LimpiarAsync(string cs, Semilla s)
    {
        await using var db = Contexto(cs);
        if (s.Usuario>0)
        {
            await db.Database.ExecuteSqlAsync($"DELETE FROM dbo.cartera_solicitud_cupo_intentos WHERE id_solicitud IN(SELECT id_solicitud FROM dbo.cartera_solicitudes_cupo WHERE id_usuario={s.Usuario})");
            await db.Database.ExecuteSqlAsync($"DELETE FROM dbo.cartera_solicitudes_cupo WHERE id_usuario={s.Usuario}");
            await db.Database.ExecuteSqlAsync($"DELETE FROM dbo.cartera_cupos_ordinarios WHERE id_usuario={s.Usuario}");
        }
        if (s.Wallet>0) await db.Database.ExecuteSqlAsync($"DELETE FROM dbo.wallets WHERE id_wallet={s.Wallet}");
        if (s.Usuario>0) await db.Database.ExecuteSqlAsync($"DELETE FROM dbo.usuarios WHERE id_usuario={s.Usuario}");
        if (s.Persona>0) await db.Database.ExecuteSqlAsync($"DELETE FROM dbo.personas WHERE id_persona={s.Persona}");
    }
}
