using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Business-service path on real disposable SQL. No API host or external client.
// A RED invariant remains RED: these tests never turn a reproduced defect into PASS.
[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class ContinuidadCarteraSqlTests
{
    private const string Clave = "Continuidad-Sintetica-QA-2026!";
    private const string PinCorrecto = "258013";
    private const string PinIncorrecto = "999999";
    private const decimal Capital = 100_000m, Abono = 10_000m;

    [Fact]
    public async Task Control_pago_unico_con_PIN_correcto_debita_un_abono_y_asiento_balanceado()
    {
        if (!BrebContinuidadFixture.Conexion(out var connection)) return;
        await using var f = new Fixture(connection); await f.CrearPrestamoAsync();
        await using (var db = f.Abrir())
            Assert.Equal(ResultadoPin.Correcto, (await new PinTransaccionalService(db).VerificarAsync(f.Usuario, PinCorrecto)).Resultado);
        await using (var db = f.Abrir())
            await Servicio(db).PagarCuotaWalletAsync(new(f.Utilizacion, Abono, PinCorrecto), f.Usuario);
        var foto = await f.FotoAsync();
        Assert.Equal(1, foto.Pagos); Assert.Equal(Capital - Abono, foto.Saldo);
        Assert.Equal(Abono, foto.TotalPagado); Assert.Equal(foto.Debitos, foto.Creditos);
    }

    [Fact]
    public async Task Respuesta_perdida_tras_commit_y_reenvio_de_misma_solicitud_no_debe_duplicar_abono()
    {
        if (!BrebContinuidadFixture.Conexion(out var connection)) return;
        await using var f = new Fixture(connection); await f.CrearPrestamoAsync();
        var solicitud = new PagarCuotaWalletRequest(f.Utilizacion, Abono, PinCorrecto);
        // Commit succeeded, but the caller never receives/uses its result.
        await using (var db = f.Abrir()) _ = await Servicio(db).PagarCuotaWalletAsync(solicitud, f.Usuario);
        // New context/service models recovery after a lost reply or process restart.
        // The deployed payment DTO/service accepts no operation key for this retry.
        await using (var db = f.Abrir()) _ = await Servicio(db).PagarCuotaWalletAsync(solicitud, f.Usuario);
        var foto = await f.FotoAsync();
        Assert.Equal(1, foto.Pagos); Assert.Equal(Capital - Abono, foto.Saldo); Assert.Equal(Abono, foto.TotalPagado);
    }

    [Fact]
    public async Task PIN_incorrecto_real_de_seis_digitos_no_debe_crear_pago_ni_debitar_Wallet()
    {
        if (!BrebContinuidadFixture.Conexion(out var connection)) return;
        await using var f = new Fixture(connection); await f.CrearPrestamoAsync();
        await using (var db = f.Abrir())
        {
            // Compare against the real persisted BCrypt PIN hash first. Counting
            // this failed PIN attempt changes no balance, ledger or payment row.
            var comprobacion = await new PinTransaccionalService(db).VerificarAsync(f.Usuario, PinIncorrecto);
            Assert.Equal(ResultadoPin.Incorrecto, comprobacion.Resultado);
        }
        await using (var db = f.Abrir())
            _ = await Record.ExceptionAsync(() => Servicio(db).PagarCuotaWalletAsync(new(f.Utilizacion, Abono, PinIncorrecto), f.Usuario));
        var foto = await f.FotoAsync();
        Assert.Equal(0, foto.Pagos); Assert.Equal(Capital, foto.Saldo); Assert.Equal(0m, foto.TotalPagado);
    }

    private static CarteraOrdinariaService Servicio(XpayDbContext db) => new(db,
        new PagoQrService(db, NullLogger<PagoQrService>.Instance), NullLogger<CarteraOrdinariaService>.Instance);
    private sealed record Foto(int Pagos, decimal Saldo, decimal TotalPagado, decimal Debitos, decimal Creditos);

    private sealed class Fixture(string connection) : IAsyncDisposable
    {
        private readonly List<long> personas = new(), usuarios = new();
        internal long Usuario { get; private set; }
        internal long Wallet { get; private set; }
        internal long Cupo { get; private set; }
        internal long Utilizacion { get; private set; }
        internal XpayDbContext Abrir() => new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(connection).Options);

        internal async Task CrearPrestamoAsync()
        {
            await using var db = Abrir(); var ahora = DateTime.UtcNow;
            var unidad = await db.Database.SqlQueryRaw<long>(
                "SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE codigo={0}", "XPAY_COL").SingleAsync();
            Persona persona = null!;
            for (var intento = 1; ; intento++)
            {
                var suffix = Guid.NewGuid().ToString("N")[..12];
                persona = new() { IdUnidadNegocio = unidad, TipoDocumento = "CC", NumeroDocumento = "CONT-C-" + suffix,
                    PrimerNombre = "CONTINUIDAD", PrimerApellido = "SINTETICA", Celular = "3000000000",
                    Pais = "Colombia", Estado = "ACTIVA", FechaCreacion = ahora };
                db.Personas.Add(persona); await db.SaveChangesAsync(); personas.Add(persona.IdPersona);
                var usuario = new Usuario { IdPersona = persona.IdPersona, NombreUsuario = "continuidad_cartera_" + suffix,
                    PasswordHash = BCrypt.Net.BCrypt.HashPassword(Clave), Estado = "ACTIVO", FechaCreacion = ahora };
                db.Usuarios.Add(usuario); await db.SaveChangesAsync(); usuarios.Add(usuario.IdUsuario);
                // Preserve historical fixed-ID migration seeds; use a new actor.
                if (!await db.CarteraCuposOrdinarios.AsNoTracking().AnyAsync(c => c.IdUsuario == usuario.IdUsuario))
                { Usuario = usuario.IdUsuario; break; }
                Assert.True(intento < 3, "No hay actor sintético aislable sin cupo histórico preexistente.");
            }
            var wallet = new Wallet { IdUnidadNegocio = unidad, IdPersona = persona.IdPersona, TipoWallet = "PERSONA",
                Estado = "ACTIVA", NombreWallet = "Continuidad cartera sintética", FechaCreacion = ahora };
            db.Wallets.Add(wallet); await db.SaveChangesAsync(); Wallet = wallet.IdWallet;
            db.WalletSaldos.Add(new() { IdWallet = Wallet, FechaActualizacion = ahora });
            var cupo = new CarteraCupoOrdinario { IdUsuario = Usuario, IdWallet = Wallet, CupoAprobado = 700_000m,
                CupoUsado = 0m, Estado = "ACTIVO", FechaAprobacion = ahora, CreatedAt = ahora };
            db.CarteraCuposOrdinarios.Add(cupo); await db.SaveChangesAsync(); Cupo = cupo.IdCupo;
            await new PinTransaccionalService(db).CrearAsync(Usuario,
                new CrearPinRequest { ClaveActual = Clave, Pin = PinCorrecto, ConfirmacionPin = PinCorrecto });
            var r = await Servicio(db).ConfirmarAvanceWalletAsync(new("AVANCE_WALLET", Capital, 1, "MENSUAL"), Usuario, Guid.NewGuid());
            Assert.False(r.Replayed); Utilizacion = r.Data.IdUtilizacion;
        }

        internal async Task<Foto> FotoAsync()
        {
            await using var db = Abrir();
            var pagos = await db.CarteraPagos.AsNoTracking().Where(p => p.IdUtilizacion == Utilizacion).ToListAsync();
            var ids = pagos.Select(p => p.IdTransaccionLedger).ToArray();
            var mov = await db.LedgerMovimientos.AsNoTracking().Where(m => ids.Contains(m.IdTransaccionLedger)).ToListAsync();
            var saldo = await db.WalletSaldos.AsNoTracking().Where(s => s.IdWallet == Wallet).Select(s => s.SaldoDisponible).SingleAsync();
            return new(pagos.Count, saldo, pagos.Sum(p => p.ValorPago), mov.Where(m => m.Naturaleza == "D").Sum(m => m.Valor),
                mov.Where(m => m.Naturaleza == "C").Sum(m => m.Valor));
        }

        public async ValueTask DisposeAsync()
        {
            await using var db = Abrir();
            if (Cupo > 0)
            {
                var usos = await db.CarteraUtilizaciones.Where(u => u.IdCupo == Cupo).Select(u => u.IdUtilizacion).ToArrayAsync();
                var pagos = await db.CarteraPagos.Where(p => usos.Contains(p.IdUtilizacion)).Select(p => p.IdPago).ToArrayAsync();
                await db.CarteraPagosDetalle.Where(d => pagos.Contains(d.IdPago)).ExecuteDeleteAsync();
                await db.CarteraPagos.Where(p => usos.Contains(p.IdUtilizacion)).ExecuteDeleteAsync();
            }
            if (Wallet > 0) await db.WalletMovimientos.Where(m => m.IdWallet == Wallet).ExecuteDeleteAsync();
            if (Usuario > 0)
            {
                await db.WalletIdempotencias.Where(i => i.IdUsuario == Usuario).ExecuteDeleteAsync();
                var ids = await db.LedgerTransacciones.Where(t => t.CreadoPor == Usuario).Select(t => t.IdTransaccionLedger).ToArrayAsync();
                await db.LedgerMovimientos.Where(m => ids.Contains(m.IdTransaccionLedger)).ExecuteDeleteAsync();
                await db.LedgerTransacciones.Where(t => ids.Contains(t.IdTransaccionLedger)).ExecuteDeleteAsync();
            }
            if (Cupo > 0)
            {
                var usos = await db.CarteraUtilizaciones.Where(u => u.IdCupo == Cupo).Select(u => u.IdUtilizacion).ToArrayAsync();
                await db.CarteraCuotas.Where(c => usos.Contains(c.IdUtilizacion)).ExecuteDeleteAsync();
                await db.CarteraUtilizaciones.Where(u => u.IdCupo == Cupo).ExecuteDeleteAsync();
                await db.CarteraCuposOrdinarios.Where(c => c.IdCupo == Cupo).ExecuteDeleteAsync();
            }
            if (Wallet > 0)
            {
                await db.WalletSaldos.Where(s => s.IdWallet == Wallet).ExecuteDeleteAsync();
                await db.Wallets.Where(w => w.IdWallet == Wallet).ExecuteDeleteAsync();
            }
            foreach (var id in usuarios)
            {
                await db.Auditorias.Where(a => a.IdUsuario == id).ExecuteDeleteAsync();
                await db.PinesTransaccionales.Where(p => p.IdUsuario == id).ExecuteDeleteAsync();
                await db.Usuarios.Where(u => u.IdUsuario == id).ExecuteDeleteAsync();
            }
            foreach (var id in personas) await db.Personas.Where(p => p.IdPersona == id).ExecuteDeleteAsync();
        }
    }
}
