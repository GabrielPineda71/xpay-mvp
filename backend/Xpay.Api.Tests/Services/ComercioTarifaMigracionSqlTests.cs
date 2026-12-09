using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Data;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class ComercioTarifaMigracionSqlTests
{
    [Fact]
    public async Task Repetir_migracion_no_cambia_precios_historial_saldos_o_pagos()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs); await f.SembrarAsync();
        var cobro = await f.CrearAsync(); var inbox = await f.InboxAsync(cobro.IdPublico);
        await using var db = f.Abrir(); await f.Aplicacion(db).ProcesarInboxAsync(inbox.IdInbox);
        async Task<string> Estado() => JsonSerializer.Serialize(new {
            Versiones = await db.ComercioTarifaVersiones.AsNoTracking().OrderBy(x => x.IdVersion).ToListAsync(),
            Tarifas = await db.PasarelaTarifasAplicadas.AsNoTracking().OrderBy(x => x.IdTarifaAplicada).ToListAsync(),
            Pagos = await db.PasarelaPagos.AsNoTracking().Where(x => x.IdComercio == f.Comercio).ToListAsync(),
            Saldo = await db.WalletSaldos.AsNoTracking().SingleAsync(x => x.IdWallet == f.Wallet),
            Movimientos = await db.WalletMovimientos.AsNoTracking().Where(x => x.IdWallet == f.Wallet).ToListAsync()
        });
        var before = await Estado(); var script = await Script();
        await Ejecutar(db, script); await Ejecutar(db, script);
        Assert.Equal(before, await Estado());
    }

    [Theory]
    [InlineData("columna_adicional")]
    [InlineData("nullable")]
    [InlineData("escala")]
    [InlineData("check_deshabilitado")]
    [InlineData("check_formula")]
    [InlineData("indice_omitido")]
    [InlineData("indice_otra_clave")]
    [InlineData("filtro_ampliado")]
    [InlineData("fk_deshabilitada")]
    public async Task Esquema_incompatible_falla_sin_reparacion(string caso)
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var db = new XpayDbContext(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs).Options);
        var script = await Script();
        await using var tx = await db.Database.BeginTransactionAsync();
        var sql = caso switch {
            "columna_adicional" => "ALTER TABLE dbo.pasarela_tarifas_aplicadas ADD inesperada INT NULL;",
            "nullable" => "ALTER TABLE dbo.comercio_tarifa_versiones ALTER COLUMN creado_utc DATETIME2(7) NULL;",
            "escala" => "ALTER TABLE dbo.pasarela_tarifas_aplicadas ALTER COLUMN creado_utc DATETIME2(3) NOT NULL;",
            "check_deshabilitado" => "ALTER TABLE dbo.pasarela_tarifas_aplicadas NOCHECK CONSTRAINT ck_pta_totales;",
            "check_formula" => "ALTER TABLE dbo.pasarela_tarifas_aplicadas DROP CONSTRAINT ck_pta_calculo; ALTER TABLE dbo.pasarela_tarifas_aplicadas WITH CHECK ADD CONSTRAINT ck_pta_calculo CHECK(comision>=0);",
            "indice_omitido" => "DROP INDEX uq_pta_pago ON dbo.pasarela_tarifas_aplicadas;",
            "indice_otra_clave" => "DROP INDEX uq_pta_pago ON dbo.pasarela_tarifas_aplicadas; CREATE UNIQUE INDEX uq_pta_pago ON dbo.pasarela_tarifas_aplicadas(id_tarifa_aplicada) WHERE id_pago IS NOT NULL;",
            "filtro_ampliado" => "DROP INDEX uq_ctv_general_actual ON dbo.comercio_tarifa_versiones; CREATE UNIQUE INDEX uq_ctv_general_actual ON dbo.comercio_tarifa_versiones(id_unidad_negocio) WHERE id_comercio_aliado IS NULL;",
            _ => "ALTER TABLE dbo.pasarela_tarifas_aplicadas NOCHECK CONSTRAINT fk_pta_version;"
        };
        try {
            await db.Database.ExecuteSqlRawAsync(sql);
            var ex = await Assert.ThrowsAsync<SqlException>(() => Ejecutar(db, script));
            Assert.Equal(51069, ex.Number);
        }
        finally { try { await tx.RollbackAsync(); } catch (InvalidOperationException) { } }
    }

    public static IEnumerable<object[]> Precision() {
        yield return [1m, 0.02m, 0m, 33.3334m];
        yield return [5000m, 123.45m, 1.2345m, 33.3334m];
        yield return [ComercioTarifaCalculador.Maximo, 0m, 1.2345m, 33.3334m];
    }
    [Theory, MemberData(nameof(Precision))]
    public async Task Restriccion_SQL_y_decimal_CSharp_coinciden_sin_doble_redondeo(
        decimal monto, decimal fijo, decimal porcentaje, decimal iva)
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs); await f.SembrarAsync();
        await using (var db = f.Abrir()) {
            // Fixture setup only, before any quote exists. The application API
            // creates a new immutable version rather than updating old formulas.
            await db.ComercioTarifaVersiones.Where(x => x.IdComercioAliado == f.Aliado).ExecuteUpdateAsync(x => x
                .SetProperty(t => t.TipoTarifa, "MIXTO").SetProperty(t => t.ValorFijo, fijo)
                .SetProperty(t => t.Porcentaje, porcentaje).SetProperty(t => t.ModoIva, "INCLUIDO")
                .SetProperty(t => t.PorcentajeIva, iva));
        }
        var result = await f.CrearAsync(monto);
        var esperado = ComercioTarifaCalculador.Calcular(monto, new("MIXTO", fijo, porcentaje, "INCLUIDO", iva));
        await using var verify = f.Abrir();
        var cobroId = await verify.PasarelaCobros.Where(x => x.IdPublico == result.IdPublico).Select(x => x.IdCobro).SingleAsync();
        var snapshot = await verify.PasarelaTarifasAplicadas.AsNoTracking().SingleAsync(x => x.IdCobro == cobroId);
        Assert.Equal(esperado.Comision, snapshot.Comision); Assert.Equal(esperado.ValorIva, snapshot.ValorIva);
        Assert.Equal(esperado.Neto, snapshot.Neto); Assert.Equal(esperado.TotalDescuento, snapshot.TotalDescuento);
    }

    [Fact]
    public async Task Restriccion_SQL_rechaza_snapshot_desbalanceado()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs); await f.SembrarAsync(); var result = await f.CrearAsync();
        await using var db = f.Abrir();
        var id = await db.PasarelaCobros.Where(x => x.IdPublico == result.IdPublico).Select(x => x.IdCobro).SingleAsync();
        var ex = await Assert.ThrowsAsync<SqlException>(() => db.PasarelaTarifasAplicadas.Where(x => x.IdCobro == id)
            .ExecuteUpdateAsync(x => x.SetProperty(t => t.Neto, 5001m)));
        Assert.Equal(547, ex.Number);
        Assert.Equal(5000m, await db.PasarelaTarifasAplicadas.Where(x => x.IdCobro == id).Select(x => x.Neto).SingleAsync());
    }

    private static async Task<string> Script() {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "database"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return await File.ReadAllTextAsync(Path.Combine(dir!.FullName, "database", "069_comercio_tarifas_cobro.sql"));
    }
    private static async Task Ejecutar(XpayDbContext db, string script) {
        foreach (var batch in Regex.Split(script, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            if (!string.IsNullOrWhiteSpace(batch)) await db.Database.ExecuteSqlRawAsync(batch);
    }
}
