using System.Data;
using Microsoft.Data.SqlClient;
using Xpay.Api.Tests.Common;
using Xpay.Tools;
using Xunit;
using Xunit.Abstractions;

namespace Xpay.Api.Tests.Services;

// The identical shared source is compiled into the private fixed-DDL operator.
// This test never uses cloud configuration, provider data or a live connection.
[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class TesoreriaInstalacionPreservacionSqlTests(ITestOutputHelper output)
{
    [TesoreriaSqlFact]
    public async Task Nucleo_exacto_reentrada_070_074_preserva_filas_y_esquema_y_detecta_deriva_antes_de_revertir()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var sharedSha = TesoreriaSchemaAudit.SourceSha256();
        Assert.Matches("^[0-9a-f]{64}$", sharedSha);
        output.WriteLine("Shared schema audit source SHA-256: " + sharedSha);
        await using var connection = new SqlConnection(cs); await connection.OpenAsync();
        var batches = await ReviewedBatches();
        var original = await TesoreriaSchemaAudit.ReadAsync(connection, null, default);
        Assert.True(original.Rows.ContainsKey("wallet_saldos"));
        await using (var tx = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable))
        {
            if (original.Rows["wallet_saldos"].Count == 0)
            {
                // This synthetic zero-balance row is also rolled back. The
                // case does not rely on test ordering or a user's fixture.
                await using var seed = new SqlCommand("DECLARE @w bigint; INSERT dbo.wallets(id_unidad_negocio,tipo_wallet,nombre_wallet,estado) SELECT id_unidad_negocio,'XPAY','Preservacion sintetica QA','ACTIVA' FROM dbo.unidades_negocio WHERE codigo='XPAY_COL'; SET @w=SCOPE_IDENTITY(); INSERT dbo.wallet_saldos(id_wallet) VALUES(@w);", connection, tx);
                await seed.ExecuteNonQueryAsync();
            }
            var before = await TesoreriaSchemaAudit.ReadAsync(connection, tx, default);
            Assert.True(before.Rows["wallet_saldos"].Count > 0);
            await TesoreriaSchemaAudit.EjecutarBatchesAsync(connection, tx, batches, default);
            // The installed API inserts ownership with SQL OUTPUT. The new
            // immutability trigger applies only to UPDATE/DELETE; prove that
            // incoming claims remain compatible during the schema/API window.
            var compatibilityId = Guid.NewGuid().ToString("D");
            await using (var insert = new SqlCommand("INSERT dbo.passport_inbound_asignaciones(passport_payment_id,producto,id_recurso,creado_utc) OUTPUT inserted.passport_payment_id VALUES(@id,'WALLET_PERSONA',1,SYSUTCDATETIME())", connection, tx))
            {
                insert.Parameters.AddWithValue("@id", compatibilityId);
                Assert.Equal(compatibilityId, await insert.ExecuteScalarAsync());
            }
            await using (var remove = new SqlCommand("DELETE FROM dbo.passport_inbound_asignaciones WHERE passport_payment_id=@id AND producto='WALLET_PERSONA'", connection, tx))
            {
                remove.Parameters.AddWithValue("@id", compatibilityId);
                Assert.Equal(1, await remove.ExecuteNonQueryAsync());
            }
            var after = await TesoreriaSchemaAudit.ReadAsync(connection, tx, default);
            // Historical Treasury fixtures can already have reservations; this
            // case verifies the shared preservation kernel, not live admission.
            TesoreriaSchemaAudit.ExigirPreservacion(before, after, requireClosed: false);
            Assert.Equal(before.BusinessRows, after.BusinessRows);
            Assert.Equal(before.BootstrapRows, after.BootstrapRows);
            Assert.Equal(before.Generation, after.Generation);
            Assert.Equal(before.Latch, after.Latch);
            Assert.Equal(before.CatalogRows, after.CatalogRows);
            await TesoreriaSchemaAudit.ValidateCataloguesAsync(connection, tx, default);
            await using var mutation = new SqlCommand("UPDATE TOP(1) dbo.wallet_saldos SET saldo_disponible=saldo_disponible+0.01", connection, tx);
            Assert.Equal(1, await mutation.ExecuteNonQueryAsync());
            var drifted = await TesoreriaSchemaAudit.ReadAsync(connection, tx, default);
            var rejected = Assert.Throws<TesoreriaSchemaAudit.SchemaRejected>(() =>
                TesoreriaSchemaAudit.ExigirPreservacion(before, drifted, requireClosed: false));
            Assert.Equal("PREEXISTING_DATA_CHANGED_ROLLBACK_REQUIRED", rejected.Code);
            await tx.RollbackAsync();
        }
        var restored = await TesoreriaSchemaAudit.ReadAsync(connection, null, default);
        TesoreriaSchemaAudit.ExigirPreservacion(original, restored, requireClosed: false);
        Assert.Equal(original.Rows["wallet_saldos"], restored.Rows["wallet_saldos"]);
        Assert.Equal(original.CatalogRows, restored.CatalogRows);
        Assert.Equal(original.BusinessRows, restored.BusinessRows);
        Assert.Equal(original.BootstrapRows, restored.BootstrapRows);
        Assert.Equal(original.Generation, restored.Generation);
        Assert.Equal(original.Latch, restored.Latch);
    }

    private static async Task<string[]> ReviewedBatches()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "database"))) dir = dir.Parent;
        Assert.NotNull(dir);
        string[] names = ["070_tesoreria_gastos.sql", "071_tesoreria_control_cuenta.sql", "072_tesoreria_cuentas_ledger.sql", "073_tesoreria_aportes_empresa.sql", "074_tesoreria_proteccion.sql"];
        var values = new List<string>();
        foreach (var name in names) values.Add(await File.ReadAllTextAsync(Path.Combine(dir!.FullName, "database", name)));
        return values.ToArray();
    }
}
