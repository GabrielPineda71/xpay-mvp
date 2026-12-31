using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Actual 052 -> 060 -> 075 upgrade on a dedicated synthetic schema in loopback
// SQL. No provider calls, EF startup, shared Wallets, balances or ledger writes.
[Collection("SqlIntegration")]
public sealed class WalletQrVigenciaSqlTests
{
    [Fact]
    public async Task Upgrade_y_reentrada_conservan_historial_abonos_y_compatibilidad_del_default()
    {
        if (!Connection(out var cs)) return;
        await using var f = await Fixture.Create(cs);
        var original = await f.Qrs();
        var payments = await f.Payments();
        await f.Apply("075_wallet_qr_vigencia.sql");
        await f.Apply("075_wallet_qr_vigencia.sql");
        Assert.Equal(original, await f.Qrs());
        Assert.Equal(payments, await f.Payments());
        Assert.Equal(1, await f.Scalar("SELECT COUNT(*) FROM dbo.wallet_recarga_breb_qrs WHERE es_vigente=1"));
        // An old API INSERT does not send es_vigente. The server default keeps
        // that emission current while schema and API roll out separately.
        await f.Execute(InsertQr(2, "W2234567890123456"));
        Assert.Equal(2, await f.Scalar("SELECT COUNT(*) FROM dbo.wallet_recarga_breb_qrs WHERE es_vigente=1"));
        await Assert.ThrowsAsync<SqlException>(() => f.Execute(InsertQr(1, "W3234567890123456")));
        // Replacement preserves the old row, its reference and its payment FK.
        await f.Execute("UPDATE dbo.wallet_recarga_breb_qrs SET es_vigente=0 WHERE id_recarga_qr=1;" + InsertQr(1, "W4234567890123456"));
        Assert.Equal(2, await f.Scalar("SELECT COUNT(*) FROM dbo.wallet_recarga_breb_qrs WHERE id_wallet=1"));
        Assert.Equal(1, await f.Scalar("SELECT COUNT(*) FROM dbo.wallet_recarga_breb_qrs WHERE id_wallet=1 AND es_vigente=1"));
        Assert.Equal(1, await f.Scalar("SELECT COUNT(*) FROM dbo.wallet_recargas_breb r JOIN dbo.wallet_recarga_breb_qrs q ON q.id_recarga_qr=r.id_recarga_qr AND q.id_wallet=r.id_wallet WHERE q.es_vigente=0"));
        await Assert.ThrowsAsync<SqlException>(() => f.Execute(InsertQr(3, "W1234567890123456")));
        await Assert.ThrowsAsync<SqlException>(() => f.Execute("INSERT dbo.wallet_recargas_breb(id_recarga_qr,id_wallet,passport_payment_id,valor,moneda,estado,id_transaccion_ledger,id_evento_settled,fecha) VALUES(1,3,'30000000-0000-4000-8000-000000000001',119,'COP','APLICADA',2,2,SYSUTCDATETIME());"));
        await f.Apply("075_wallet_qr_vigencia.sql");
        // Historic installers recognize only the exact additive 075 variant.
        await f.Apply("052_wallet_recarga_breb.sql");
        await f.Apply("060_wallet_recarga_breb_conciliacion.sql");
        Assert.Equal(payments, await f.Payments());
        Assert.Equal(2, await f.Scalar("SELECT COUNT(*) FROM dbo.wallet_recarga_breb_qrs WHERE es_vigente=1"));
        Assert.Equal(2, await f.Scalar("SELECT COUNT(*) FROM dbo.ledger_transacciones"));
        Assert.Equal(3, await f.Scalar("SELECT COUNT(*) FROM dbo.wallets"));
    }

    [Theory]
    [InlineData("columna_nula")]
    [InlineData("default_cero")]
    [InlineData("indice_sin_filtro")]
    [InlineData("indice_deshabilitado")]
    [InlineData("fk_sin_validar")]
    [InlineData("fk_desconocida")]
    [InlineData("check_debilitado")]
    [InlineData("columna_desconocida")]
    [InlineData("duplicados_previos")]
    [InlineData("dependencia_wallet_anterior")]
    public async Task Esquema_desconocido_o_debilitado_se_rechaza_sin_reparar_datos(string scenario)
    {
        if (!Connection(out var cs)) return;
        await using var f = await Fixture.Create(cs);
        var legacy = scenario is "duplicados_previos" or "dependencia_wallet_anterior";
        if (!legacy) await f.Apply("075_wallet_qr_vigencia.sql");
        var change = scenario switch
        {
            // SQL Server requires removing the dependent filtered index before
            // arranging the invalid column. Restore the same index so only the
            // nullability differs when migration075 validates the fixture.
            "columna_nula" => "DROP INDEX uq_wrbq_wallet ON dbo.wallet_recarga_breb_qrs;ALTER TABLE dbo.wallet_recarga_breb_qrs ALTER COLUMN es_vigente BIT NULL;CREATE UNIQUE INDEX uq_wrbq_wallet ON dbo.wallet_recarga_breb_qrs(id_wallet) WHERE es_vigente=1;",
            "default_cero" => "ALTER TABLE dbo.wallet_recarga_breb_qrs DROP CONSTRAINT df_wrbq_es_vigente;ALTER TABLE dbo.wallet_recarga_breb_qrs ADD CONSTRAINT df_wrbq_es_vigente DEFAULT(0) FOR es_vigente;",
            "indice_sin_filtro" => "DROP INDEX uq_wrbq_wallet ON dbo.wallet_recarga_breb_qrs;CREATE UNIQUE INDEX uq_wrbq_wallet ON dbo.wallet_recarga_breb_qrs(id_wallet);",
            "indice_deshabilitado" => "ALTER INDEX uq_wrbq_wallet ON dbo.wallet_recarga_breb_qrs DISABLE;",
            "fk_sin_validar" => "ALTER TABLE dbo.wallet_recargas_breb NOCHECK CONSTRAINT fk_wrb_qr_wallet;",
            "fk_desconocida" => "CREATE TABLE dbo.extra_reference(id BIGINT NOT NULL CONSTRAINT fk_extra_reference FOREIGN KEY REFERENCES dbo.wallet_recarga_breb_qrs(id_recarga_qr));",
            "check_debilitado" => "ALTER TABLE dbo.wallet_recarga_breb_qrs DROP CONSTRAINT ck_wrbq_activo;ALTER TABLE dbo.wallet_recarga_breb_qrs ADD CONSTRAINT ck_wrbq_activo CHECK(1=1);",
            "columna_desconocida" => "ALTER TABLE dbo.wallet_recarga_breb_qrs ADD unknown_column INT NULL;",
            "duplicados_previos" => "ALTER TABLE dbo.wallet_recarga_breb_qrs DROP CONSTRAINT uq_wrbq_wallet;CREATE INDEX uq_wrbq_wallet ON dbo.wallet_recarga_breb_qrs(id_wallet);" + InsertQr(1, "W5234567890123456"),
            "dependencia_wallet_anterior" => "CREATE TABLE dbo.extra_reference(id BIGINT NOT NULL CONSTRAINT fk_extra_reference FOREIGN KEY REFERENCES dbo.wallet_recarga_breb_qrs(id_wallet));",
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        await f.Execute(change);
        var original = await f.Qrs();
        var payments = await f.Payments();
        var error = await Assert.ThrowsAsync<SqlException>(() => f.Apply("075_wallet_qr_vigencia.sql"));
        Assert.Equal(59750, error.Number);
        Assert.Equal(original, await f.Qrs());
        Assert.Equal(payments, await f.Payments());
        Assert.Equal(legacy ? 0 : 1, await f.Scalar("SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.wallet_recarga_breb_qrs') AND name='es_vigente'"));
    }

    private static string InsertQr(int wallet, string reference) =>
        $"INSERT dbo.wallet_recarga_breb_qrs(id_wallet,id_usuario,referencia,estado,passport_account_id,passport_customer_id,passport_key_id,passport_qr_id,qr_code_data,fecha_creacion,fecha_generacion) VALUES({wallet},1,'{reference}','ACTIVO','10000000-0000-4000-8000-000000000001','20000000-0000-4000-8000-000000000001','30000000-0000-4000-8000-000000000001','synthetic-qr-{wallet}','0002016007PEREIRA',SYSUTCDATETIME(),SYSUTCDATETIME());";

    private static bool Connection(out string cs)
    {
        cs = Environment.GetEnvironmentVariable("ConnectionStrings__XpayConnection") ?? "";
        if (string.IsNullOrWhiteSpace(cs))
        {
            Assert.False(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GITHUB_ACTIONS")), "CI debe ejecutar las pruebas SQL de vigencia QR.");
            return false;
        }
        var connection = new SqlConnectionStringBuilder(cs);
        Assert.Contains(connection.DataSource.Replace("tcp:", "", StringComparison.OrdinalIgnoreCase).Split(',')[0], new[] { "127.0.0.1", "localhost", "::1" });
        Assert.Contains(connection.InitialCatalog, new[] { "XPAY_MVP", "XPAY_CONTINUIDAD_QA" });
        return true;
    }

    private sealed class Fixture(string cs) : IAsyncDisposable
    {
        private readonly string schema = "qr75_" + Guid.NewGuid().ToString("N");
        private string Scoped(string sql) => sql.Replace("dbo.", schema + ".", StringComparison.Ordinal);
        internal static async Task<Fixture> Create(string cs)
        {
            var f = new Fixture(cs);
            try
            {
                await f.ExecuteRaw($"CREATE SCHEMA [{f.schema}];");
                await f.Execute("""
CREATE TABLE dbo.wallets(id_wallet BIGINT NOT NULL PRIMARY KEY);
CREATE TABLE dbo.usuarios(id_usuario BIGINT NOT NULL PRIMARY KEY);
CREATE TABLE dbo.passport_webhook_events(id_event BIGINT NOT NULL PRIMARY KEY);
CREATE TABLE dbo.ledger_transacciones(id_transaccion_ledger BIGINT NOT NULL PRIMARY KEY);
CREATE TABLE dbo.ledger_cuentas(id_unidad_negocio BIGINT NOT NULL,codigo VARCHAR(6) NOT NULL);
INSERT dbo.ledger_cuentas VALUES(1,'110103'),(1,'210101');
INSERT dbo.wallets VALUES(1),(2),(3);INSERT dbo.usuarios VALUES(1);
INSERT dbo.passport_webhook_events VALUES(1),(2);INSERT dbo.ledger_transacciones VALUES(1),(2);
""");
                await f.Apply("052_wallet_recarga_breb.sql");
                await f.Apply("060_wallet_recarga_breb_conciliacion.sql");
                await f.Execute(InsertQr(1, "W1234567890123456"));
                await f.Execute("INSERT dbo.wallet_recargas_breb(id_recarga_qr,id_wallet,passport_payment_id,valor,moneda,estado,id_transaccion_ledger,id_evento_settled,fecha) VALUES(1,1,'40000000-0000-4000-8000-000000000001',119,'COP','APLICADA',1,1,SYSUTCDATETIME());");
                return f;
            }
            catch { await f.DisposeAsync(); throw; }
        }
        internal async Task Apply(string name)
        {
            var ddl = await File.ReadAllTextAsync(Path.Combine(DatabaseDirectory(), name));
            await using var connection = new SqlConnection(cs);
            await connection.OpenAsync();
            foreach (var batch in Regex.Split(Scoped(ddl), @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                if (!string.IsNullOrWhiteSpace(batch)) await new SqlCommand(batch, connection) { CommandTimeout = 30 }.ExecuteNonQueryAsync();
        }
        internal Task Execute(string sql) => ExecuteRaw(Scoped(sql));
        private async Task ExecuteRaw(string sql)
        {
            await using var connection = new SqlConnection(cs); await connection.OpenAsync();
            await new SqlCommand(sql, connection) { CommandTimeout = 30 }.ExecuteNonQueryAsync();
        }
        internal async Task<int> Scalar(string sql)
        {
            await using var connection = new SqlConnection(cs); await connection.OpenAsync();
            return Convert.ToInt32(await new SqlCommand(Scoped(sql), connection).ExecuteScalarAsync());
        }
        internal Task<string> Qrs() => Json("SELECT id_recarga_qr,id_wallet,id_usuario,referencia,estado,passport_account_id,passport_customer_id,passport_key_id,passport_qr_id,qr_code_data,fecha_creacion,fecha_intento,fecha_generacion FROM dbo.wallet_recarga_breb_qrs ORDER BY id_recarga_qr FOR JSON PATH,INCLUDE_NULL_VALUES;");
        internal Task<string> Payments() => Json("SELECT * FROM dbo.wallet_recargas_breb ORDER BY id_recarga FOR JSON PATH,INCLUDE_NULL_VALUES;");
        private async Task<string> Json(string sql)
        {
            await using var connection = new SqlConnection(cs); await connection.OpenAsync();
            var result = new System.Text.StringBuilder();
            await using var reader = await new SqlCommand(Scoped(sql), connection).ExecuteReaderAsync();
            while (await reader.ReadAsync()) result.Append(reader.GetString(0));
            return result.ToString();
        }
        public async ValueTask DisposeAsync()
        {
            // Only this randomly named synthetic schema; never dbo or shared
            // test Wallets. A missed cleanup fails visibly rather than hiding it.
            await Execute("""
IF OBJECT_ID('dbo.extra_reference','U') IS NOT NULL DROP TABLE dbo.extra_reference;
IF OBJECT_ID('dbo.wallet_recargas_breb','U') IS NOT NULL DROP TABLE dbo.wallet_recargas_breb;
IF OBJECT_ID('dbo.wallet_recargas_breb_inbox','U') IS NOT NULL DROP TABLE dbo.wallet_recargas_breb_inbox;
IF OBJECT_ID('dbo.wallet_recargas_breb_cursor','U') IS NOT NULL DROP TABLE dbo.wallet_recargas_breb_cursor;
IF OBJECT_ID('dbo.wallet_recarga_breb_qrs','U') IS NOT NULL DROP TABLE dbo.wallet_recarga_breb_qrs;
IF OBJECT_ID('dbo.ledger_cuentas','U') IS NOT NULL DROP TABLE dbo.ledger_cuentas;
IF OBJECT_ID('dbo.ledger_transacciones','U') IS NOT NULL DROP TABLE dbo.ledger_transacciones;
IF OBJECT_ID('dbo.passport_webhook_events','U') IS NOT NULL DROP TABLE dbo.passport_webhook_events;
IF OBJECT_ID('dbo.usuarios','U') IS NOT NULL DROP TABLE dbo.usuarios;
IF OBJECT_ID('dbo.wallets','U') IS NOT NULL DROP TABLE dbo.wallets;
""");
            await ExecuteRaw($"IF SCHEMA_ID('{schema}') IS NOT NULL EXEC('DROP SCHEMA [{schema}]');");
        }
    }

    internal static string DatabaseDirectory()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !Directory.Exists(Path.Combine(folder.FullName, "database"))) folder = folder.Parent;
        Assert.NotNull(folder);
        return Path.Combine(folder!.FullName, "database");
    }
}

public sealed class WalletQrVigenciaManifestTests
{
    [Fact]
    public async Task Manifest_vincula_DDL_especifico_y_declara_despliegue_sin_borrar_historia()
    {
        var root = WalletQrVigenciaSqlTests.DatabaseDirectory();
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root, "075_wallet_qr_vigencia.manifest.json")));
        var m = manifest.RootElement;
        Assert.Equal("075_wallet_qr_vigencia.sql", m.GetProperty("migration").GetString());
        var sha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(root, "075_wallet_qr_vigencia.sql")))).ToLowerInvariant();
        Assert.Equal(sha, m.GetProperty("sha256").GetString());
        Assert.Equal(new[] { "052_wallet_recarga_breb.sql", "060_wallet_recarga_breb_conciliacion.sql" }, m.GetProperty("requires").EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.False(m.GetProperty("financialDataWrites").GetBoolean());
        Assert.False(m.GetProperty("historyDeletion").GetBoolean());
        Assert.False(m.GetProperty("automaticRollback").GetBoolean());
        Assert.Equal("es_vigente", m.GetProperty("currentColumn").GetString());
        Assert.Equal("uq_wrbq_wallet", m.GetProperty("currentUniqueIndex").GetString());
        Assert.Equal("es_vigente=1", m.GetProperty("currentFilter").GetString());
    }
}
