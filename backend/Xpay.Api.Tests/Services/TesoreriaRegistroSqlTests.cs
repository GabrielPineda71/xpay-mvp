using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;
using Xpay.Api.Tests.Common;

namespace Xpay.Api.Tests.Services;

// Opt-in disposable loopback SQL, synthetic rows, no provider client. Every test
// rolls back its entire fixture, including the append-only receipt and lines.
[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class TesoreriaRegistroSqlTests
{
    [TesoreriaSqlFact]
    public async Task Planificar_es_versionado_y_replay_no_asigna_dinero_ni_crea_wallet()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var f = await Fixture.Start(cs);
        var beforeWallet = await f.Db.Wallets.CountAsync(); var beforeLedger = await f.Db.LedgerTransacciones.CountAsync();
        var zero = await f.Store.LeerPresupuestoAsync(f.Actor, f.Cuenta);
        Assert.Equal(0m, zero.FondosAsignados); Assert.Equal(0m, zero.TopeSolicitado); Assert.Equal(0, zero.Version);
        var r = new PlanificarTesoreriaPresupuestoRequest { IdOperacion = Guid.NewGuid(), VersionEsperada = 0,
            TopeSolicitado = 1000m, Origen = "APORTE_CAPITAL", Observacion = "Plan de fondos sintéticos" };
        var first = await f.Store.PlanificarAsync(f.Actor, f.Cuenta, r);
        var replay = await f.Store.PlanificarAsync(f.Actor, f.Cuenta, r);
        Assert.False(first.Replayed); Assert.True(replay.Replayed); Assert.Equal(first.Data, replay.Data);
        Assert.Equal(1, first.Data.Version); Assert.Equal(1000m, first.Data.TopeSolicitado);
        Assert.Equal(0m, first.Data.FondosAsignados); Assert.Equal(0m, first.Data.DisponiblePresupuesto);
        Assert.False(first.Data.AsignacionHabilitada);
        var receipt = await f.Store.ObtenerRevisionAsync(f.Actor, f.Cuenta, r.IdOperacion);
        Assert.Equal(r.IdOperacion, receipt.IdOperacion); Assert.Equal(1, receipt.VersionResultado); Assert.Equal(first.Data, receipt.Presupuesto);
        Assert.Equal(1, await f.Db.TesoreriaPresupuestoRevisiones.CountAsync(x => x.IdCuentaOperativa == f.Cuenta));
        Assert.Equal(beforeWallet, await f.Db.Wallets.CountAsync()); Assert.Equal(beforeLedger, await f.Db.LedgerTransacciones.CountAsync());
    }

    [TesoreriaSqlFact]
    public async Task UUID_reutilizado_o_version_obsoleta_no_sobrescribe_plan_ni_recibo()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var f = await Fixture.Start(cs);
        var r = new PlanificarTesoreriaPresupuestoRequest { IdOperacion = Guid.NewGuid(), VersionEsperada = 0,
            TopeSolicitado = 1000m, Origen = "PRESTAMO_SOCIOS", Observacion = "Documento sintético" };
        await f.Store.PlanificarAsync(f.Actor, f.Cuenta, r);
        r.TopeSolicitado = 2000m;
        await Assert.ThrowsAsync<IdempotencyConflictException>(() => f.Store.PlanificarAsync(f.Actor, f.Cuenta, r));
        r.IdOperacion = Guid.NewGuid();
        await Assert.ThrowsAsync<IdempotencyConflictException>(() => f.Store.PlanificarAsync(f.Actor, f.Cuenta, r));
        var p = await f.Store.LeerPresupuestoAsync(f.Actor, f.Cuenta);
        Assert.Equal(1000m, p.TopeSolicitado); Assert.Equal(1, p.Version);
        Assert.Equal(1, await f.Db.TesoreriaPresupuestoRevisiones.CountAsync(x => x.IdCuentaOperativa == f.Cuenta));
    }

    [TesoreriaSqlFact]
    public async Task Borrador_persiste_lineas_calculadas_una_sola_vez_y_no_crea_compromiso()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var f = await Fixture.Start(cs);
        var request = new CrearTesoreriaGastoRequest { IdGasto = Guid.NewGuid(), Lineas = [new() {
            Concepto = " Servicio sintético ", Base = 100m, Impuestos = 19m, Retenciones = 4m }] };
        var first = await f.Store.CrearGastoAsync(f.Actor, f.Cuenta, request);
        var replay = await f.Store.CrearGastoAsync(f.Actor, f.Cuenta, request);
        Assert.False(first.Replayed); Assert.True(replay.Replayed); Assert.Equal(first.Data.IdGasto, replay.Data.IdGasto);
        Assert.Equal("BORRADOR", first.Data.Estado); Assert.Equal(1, first.Data.Version);
        Assert.Equal(119m, first.Data.ReservaBruta); Assert.Equal(115m, first.Data.NetoProveedor); Assert.Equal(4m, first.Data.TotalRetenciones);
        Assert.Equal("Servicio sintético", Assert.Single(first.Data.Lineas).Concepto);
        Assert.Null(first.Data.Destino); Assert.Null(first.Data.Intento);
        Assert.Equal(1, await f.Db.TesoreriaGastos.CountAsync(x => x.IdCuentaOperativa == f.Cuenta));
        Assert.False(await f.Db.TesoreriaReservas.AnyAsync(x => x.IdCuentaOperativa == f.Cuenta));
        Assert.False(await f.Db.TesoreriaIntentosPago.AnyAsync(x => x.IdCuentaOperativa == f.Cuenta));
        request.Lineas = [new() { Concepto = "Otro", Base = 100m }];
        await Assert.ThrowsAsync<IdempotencyConflictException>(() => f.Store.CrearGastoAsync(f.Actor, f.Cuenta, request));
        Assert.Equal(119m, (await f.Store.ObtenerGastoAsync(f.Actor, f.Cuenta, request.IdGasto)).ReservaBruta);
    }

    [TesoreriaSqlFact]
    public async Task SQL_impide_mutar_linea_monetaria_persistida()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var f = await Fixture.Start(cs);
        var id = Guid.NewGuid();
        await f.Store.CrearGastoAsync(f.Actor, f.Cuenta, new() { IdGasto = id, Lineas = [new() { Concepto = "Sintético", Base = 100m }] });
        var error = await Assert.ThrowsAsync<SqlException>(() => f.Db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE dbo.tesoreria_gasto_lineas SET concepto=N'Otro concepto' WHERE id_gasto={id}"));
        Assert.Equal(59702, error.Number);
    }

    private sealed class Fixture(XpayDbContext db, IDbContextTransaction tx, long actor, long cuenta) : IAsyncDisposable
    {
        internal XpayDbContext Db => db;
        internal long Actor => actor;
        internal long Cuenta => cuenta;
        internal TesoreriaRegistroStore Store => new(db, TimeProvider.System);
        internal static async Task<Fixture> Start(string cs)
        {
            var db = new XpayDbContext(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs).Options);
            var tx = await db.Database.BeginTransactionAsync();
            try
            {
                var unit = await db.Database.SqlQueryRaw<long>("SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE codigo='XPAY_COL'").SingleAsync();
                var ledger = await db.LedgerCuentas.Where(x => x.IdUnidadNegocio == unit && x.Codigo == "110103").Select(x => x.IdCuenta).SingleAsync();
                var suffix = Guid.NewGuid().ToString("N"); var now = DateTime.UtcNow;
                var p = new Persona { IdUnidadNegocio = unit, TipoDocumento = "CC", NumeroDocumento = "TES-" + suffix[..16],
                    PrimerNombre = "TESORERIA", PrimerApellido = "SINTETICA", Estado = "ACTIVA", FechaCreacion = now };
                db.Personas.Add(p); await db.SaveChangesAsync();
                var u = new Usuario { IdPersona = p.IdPersona, NombreUsuario = "tes_sql_" + suffix, PasswordHash = "synthetic-no-login", Estado = "ACTIVO", FechaCreacion = now };
                db.Usuarios.Add(u);
                var c = new CuentaOperativa { Proveedor = "SYNTHETIC", Institucion = "QA_" + suffix, Moneda = "COP", Ambiente = "SANDBOX",
                    AccountIdFingerprint = "000000000000", ConfigKeyReference = "SYNTHETIC_NO_NETWORK", IdCuentaLedger = ledger, Estado = "ACTIVA", FechaCreacion = now };
                db.CuentasOperativas.Add(c); await db.SaveChangesAsync();
                return new(db, tx, u.IdUsuario, c.IdCuentaOperativa);
            }
            catch { await tx.RollbackAsync(); await tx.DisposeAsync(); await db.DisposeAsync(); throw; }
        }
        public async ValueTask DisposeAsync()
        {
            try { await tx.RollbackAsync(); } catch (InvalidOperationException) { }
            await tx.DisposeAsync(); await db.DisposeAsync();
        }
    }
}
