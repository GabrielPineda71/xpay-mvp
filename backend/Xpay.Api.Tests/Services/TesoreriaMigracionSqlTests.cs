using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Data;
using Xunit;
using Xpay.Api.Tests.Common;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class TesoreriaMigracionSqlTests
{
    [TesoreriaSqlFact]
    public async Task Reentrada_preserva_wallets_historia_y_no_siembra_presupuesto_o_asignacion()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var db = Open(cs);
        var ddl = await Ddl();
        var before = (await db.Wallets.CountAsync(), await db.WalletMovimientos.CountAsync(), await db.LedgerTransacciones.CountAsync(),
            await db.LedgerMovimientos.CountAsync(), await db.PassportBrebRetiros.CountAsync());
        await db.Database.ExecuteSqlRawAsync(ddl);
        var treasuryBefore = (await db.TesoreriaPresupuestos.CountAsync(), await db.TesoreriaPresupuestoRevisiones.CountAsync(), await db.TesoreriaGastos.CountAsync());
        await db.Database.ExecuteSqlRawAsync(ddl);
        var after = (await db.Wallets.CountAsync(), await db.WalletMovimientos.CountAsync(), await db.LedgerTransacciones.CountAsync(),
            await db.LedgerMovimientos.CountAsync(), await db.PassportBrebRetiros.CountAsync());
        Assert.Equal(before, after);
        Assert.Equal(treasuryBefore, (await db.TesoreriaPresupuestos.CountAsync(), await db.TesoreriaPresupuestoRevisiones.CountAsync(), await db.TesoreriaGastos.CountAsync()));
    }

    [TesoreriaSqlTheory]
    [InlineData("importe_sin_control")]
    [InlineData("id_operacion_sin_unicidad")]
    [InlineData("destino_sin_actor_scope")]
    [InlineData("retencion_mutable")]
    public async Task Esquema_debilitado_no_se_repara_en_silencio(string escenario)
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var ddl = await Ddl();
        await using (var prepare = Open(cs)) await prepare.Database.ExecuteSqlRawAsync(ddl);
        await using var db = Open(cs);
        await using var tx = await db.Database.BeginTransactionAsync();
        var mutation = escenario switch
        {
            "importe_sin_control" => "ALTER TABLE dbo.tesoreria_reservas DROP CONSTRAINT CK_tes_reserva_importes; ALTER TABLE dbo.tesoreria_reservas ADD CONSTRAINT CK_tes_reserva_importes CHECK(1=1)",
            "id_operacion_sin_unicidad" => "ALTER TABLE dbo.tesoreria_intentos_pago DROP CONSTRAINT UQ_tes_intento_operacion; CREATE INDEX UQ_tes_intento_operacion ON dbo.tesoreria_intentos_pago(id_operacion)",
            "destino_sin_actor_scope" => "ALTER TABLE dbo.tesoreria_intentos_pago DROP CONSTRAINT FK_tes_intento_destino_actor; ALTER TABLE dbo.tesoreria_intentos_pago ADD CONSTRAINT FK_tes_intento_destino_actor FOREIGN KEY(id_preparacion) REFERENCES dbo.tesoreria_destinos(id_preparacion)",
            "retencion_mutable" => "DISABLE TRIGGER dbo.TR_tes_retencion_inmutable ON dbo.tesoreria_retenciones",
            _ => throw new ArgumentException("Escenario sintético desconocido.")
        };
        await db.Database.ExecuteSqlRawAsync(mutation);
        var error = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlRawAsync(ddl));
        Assert.Equal(59701, error.Number);
        try { await tx.RollbackAsync(); } catch (InvalidOperationException) { }
        await using var restored = Open(cs);
        await restored.Database.ExecuteSqlRawAsync(ddl);
    }

    private static XpayDbContext Open(string cs) => new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs).Options);
    private static async Task<string> Ddl()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "database"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return await File.ReadAllTextAsync(Path.Combine(dir!.FullName, "database", "070_tesoreria_gastos.sql"));
    }
}
