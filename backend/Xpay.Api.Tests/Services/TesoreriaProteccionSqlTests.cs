using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class TesoreriaProteccionSqlTests
{
    [TesoreriaSqlFact]
    public async Task Instalacion_y_reentrada_preservan_activacion_y_no_permiten_retira_la_proteccion()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var isolated = await Isolated.Create(cs);
        await using var connection = await isolated.Open();
        var ddl = await Ddl();
        await Execute(connection, ddl);
        Assert.False((bool)(await Scalar(connection, "SELECT activada FROM dbo.tesoreria_enforcement WHERE id_control=1"))!);
        await Execute(connection, "UPDATE dbo.tesoreria_enforcement SET activada=1,fecha_activacion=SYSUTCDATETIME() WHERE id_control=1");
        var first = await Scalar(connection, "SELECT fecha_activacion FROM dbo.tesoreria_enforcement WHERE id_control=1");
        await Execute(connection, ddl);
        Assert.Equal(first, await Scalar(connection, "SELECT fecha_activacion FROM dbo.tesoreria_enforcement WHERE id_control=1"));
        Assert.True((bool)(await Scalar(connection, "SELECT activada FROM dbo.tesoreria_enforcement WHERE id_control=1"))!);
        foreach (var invalid in new[] { "UPDATE dbo.tesoreria_enforcement SET activada=0,fecha_activacion=NULL WHERE id_control=1", "DELETE FROM dbo.tesoreria_enforcement WHERE id_control=1" })
        {
            var error = await Assert.ThrowsAsync<SqlException>(() => Execute(connection, invalid));
            Assert.Equal(51174, error.Number);
        }
        Assert.Equal(first, await Scalar(connection, "SELECT fecha_activacion FROM dbo.tesoreria_enforcement WHERE id_control=1"));
    }

    [TesoreriaSqlTheory]
    [InlineData("check_unico")]
    [InlineData("check_fecha")]
    [InlineData("trigger_noop")]
    [InlineData("trigger_disabled")]
    [InlineData("pk_sin_unicidad")]
    public async Task Esquema_debilitado_se_rechaza_sin_repararlo_o_reinicializarlo(string scenario)
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var isolated = await Isolated.Create(cs);
        await using var connection = await isolated.Open();
        var ddl = await Ddl(); await Execute(connection, ddl);
        await Execute(connection, scenario switch
        {
            "check_unico" => "ALTER TABLE dbo.tesoreria_enforcement DROP CONSTRAINT CK_tesoreria_enforcement_unico; ALTER TABLE dbo.tesoreria_enforcement ADD CONSTRAINT CK_tesoreria_enforcement_unico CHECK(1=1)",
            "check_fecha" => "ALTER TABLE dbo.tesoreria_enforcement DROP CONSTRAINT CK_tesoreria_enforcement_fecha; ALTER TABLE dbo.tesoreria_enforcement ADD CONSTRAINT CK_tesoreria_enforcement_fecha CHECK(1=1)",
            "trigger_noop" => "ALTER TRIGGER dbo.TR_tesoreria_enforcement_irreversible ON dbo.tesoreria_enforcement AFTER UPDATE,DELETE AS BEGIN SET NOCOUNT ON; END",
            "trigger_disabled" => "DISABLE TRIGGER dbo.TR_tesoreria_enforcement_irreversible ON dbo.tesoreria_enforcement",
            "pk_sin_unicidad" => "ALTER TABLE dbo.tesoreria_enforcement DROP CONSTRAINT PK_tesoreria_enforcement; CREATE INDEX PK_tesoreria_enforcement ON dbo.tesoreria_enforcement(id_control)",
            _ => throw new ArgumentException("Escenario sintético desconocido.")
        });
        var priorDefinition = await Scalar(connection, "SELECT OBJECT_DEFINITION(OBJECT_ID('dbo.TR_tesoreria_enforcement_irreversible'))");
        var error = await Assert.ThrowsAsync<SqlException>(() => Execute(connection, ddl));
        Assert.Equal(51174, error.Number);
        Assert.Equal(priorDefinition, await Scalar(connection, "SELECT OBJECT_DEFINITION(OBJECT_ID('dbo.TR_tesoreria_enforcement_irreversible'))"));
        Assert.False((bool)(await Scalar(connection, "SELECT activada FROM dbo.tesoreria_enforcement WHERE id_control=1"))!);
    }

    [TesoreriaSqlFact]
    public async Task Sin_tabla_persistente_un_proceso_nuevo_no_desprotege_compromisos_previos()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var isolated = await Isolated.Create(cs);
        await using var connection = await isolated.Open();
        // Minimal old schema only in this disposable catalog: enough to prove
        // history detection without touching the shared QA financial fixtures.
        await Execute(connection, "CREATE TABLE dbo.tesoreria_presupuestos(fondos_asignados decimal(18,2) NOT NULL); CREATE TABLE dbo.tesoreria_reservas(estado nvarchar(20)); CREATE TABLE dbo.tesoreria_retenciones(estado nvarchar(20)); CREATE TABLE dbo.tesoreria_intentos_pago(estado nvarchar(30)); INSERT dbo.tesoreria_presupuestos VALUES(1)");
        var latch = new TesoreriaEnforcementLatch();
        var guard = new TesoreriaConexionInterceptor(new ConfigurationManager { [TesoreriaCoberturaService.ClaveCobertura] = "false" }, latch);
        await Assert.ThrowsAsync<InvalidOperationException>(() => guard.VerificarAsync(connection, default));
        Assert.False(latch.Active);
    }

    [TesoreriaSqlFact]
    public async Task Instalacion_cerrada_sin_historia_puede_abrir_antes_de_las_migraciones()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var isolated = await Isolated.Create(cs);
        await using var connection = await isolated.Open();
        var latch = new TesoreriaEnforcementLatch();
        var guard = new TesoreriaConexionInterceptor(new ConfigurationManager { [TesoreriaCoberturaService.ClaveCobertura] = "false" }, latch);
        await guard.VerificarAsync(connection, default);
        Assert.False(latch.Active);
    }

    private static async Task<string> Ddl()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "database"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return await File.ReadAllTextAsync(Path.Combine(dir!.FullName, "database", "074_tesoreria_proteccion.sql"));
    }
    private static async Task Execute(SqlConnection connection, string sql)
    { await using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 }; await command.ExecuteNonQueryAsync(); }
    private static async Task<object?> Scalar(SqlConnection connection, string sql)
    { await using var command = new SqlCommand(sql, connection) { CommandTimeout = 60 }; return await command.ExecuteScalarAsync(); }

    private sealed class Isolated(string connection, SqlConnection admin) : IAsyncDisposable
    {
        private const string Name = "XPAY_CONTINUIDAD_QA_TESORERIA_LATCH";
        internal static async Task<Isolated> Create(string validatedConnection)
        {
            var builder = new SqlConnectionStringBuilder(validatedConnection);
            Assert.Equal("XPAY_CONTINUIDAD_QA_TESORERIA", builder.InitialCatalog);
            // Caller already enforces loopback, exact parent catalog and QA/CI.
            builder.InitialCatalog = "master";
            var admin = new SqlConnection(builder.ConnectionString); await admin.OpenAsync();
            try { await Execute(admin, $"IF DB_ID(N'{Name}') IS NOT NULL THROW 51174,N'El catálogo aislado de protección ya está en uso.',1; CREATE DATABASE [{Name}]"); }
            catch { await admin.DisposeAsync(); throw; }
            builder.InitialCatalog = Name;
            return new(builder.ConnectionString, admin);
        }
        internal async Task<SqlConnection> Open()
        { var sql = new SqlConnection(connection); await sql.OpenAsync(); return sql; }
        public async ValueTask DisposeAsync()
        {
            // No pre-existing catalog is ever dropped: Create refused it and
            // this object is returned only after creating this exact QA name.
            try { await Execute(admin, $"ALTER DATABASE [{Name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Name}]"); }
            finally { await admin.DisposeAsync(); }
        }
    }
}
