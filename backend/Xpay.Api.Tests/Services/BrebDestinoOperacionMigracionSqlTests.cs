using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Data;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Real DDL, exclusively on the guarded disposable loopback database. Every
// adversarial metadata change is enclosed by a transaction and must roll back.
[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class BrebDestinoOperacionMigracionSqlTests
{
    [Fact]
    public async Task Reentrada_conserva_retiro_historico_llave_fk_saldos_y_ledger_sin_crear_destinos()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        var payment = new BrebContinuidadPaymentFake();
        await using var db = f.Abrir();
        var retiro = (await f.Servicio(db, payment).SolicitarRetiroRealAsync(f.Persona, f.Usuario, 100m, Guid.NewGuid())).Data;
        Assert.Equal(f.Llave, retiro.IdBrebLlave); Assert.Null(retiro.IdDestinoOperacion);
        var before = await Snapshot(db, f.Wallet, retiro.IdBrebRetiro);
        var ddl = await Ddl(); await Run(db, ddl); await Run(db, ddl);
        Assert.Equal(before, await Snapshot(db, f.Wallet, retiro.IdBrebRetiro));
        Assert.Equal(0, payment.Creates);
        Assert.Equal(900m, (await f.FotoAsync(retiro.IdBrebRetiro)).Disponible);
        Assert.Equal(100m, (await f.FotoAsync(retiro.IdBrebRetiro)).Retenido);
    }

    [Theory]
    [InlineData("destination_subject_check_weakened")]
    [InlineData("destination_subject_regrouped_same_tokens")]
    [InlineData("destination_amount_check_weakened")]
    [InlineData("destination_expiry_check_weakened")]
    [InlineData("destination_resolution_not_unique")]
    [InlineData("destination_actor_wrong_fk")]
    [InlineData("withdrawal_origin_check_weakened")]
    [InlineData("withdrawal_destination_index_not_unique")]
    [InlineData("withdrawal_destination_fk_missing_wallet_scope")]
    [InlineData("withdrawal_destination_fk_untrusted")]
    [InlineData("legacy_key_fk_missing")]
    [InlineData("legacy_key_fk_untrusted")]
    public async Task Esquema_incompatible_no_se_repara_silenciosamente_ni_toca_datos(string scenario)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        var ddl = await Ddl();
        await using var f = new BrebContinuidadFixture(cs); await f.SembrarAsync();
        await using (var ready = f.Abrir()) await Run(ready, ddl);
        string before;
        await using (var read = f.Abrir()) before = await Snapshot(read, f.Wallet, null);
        await using (var db = f.Abrir())
        {
            var legacyFk = await LegacyKeyFkName(db);
            await using var tx = await db.Database.BeginTransactionAsync();
            var mutation = scenario switch
            {
                "destination_subject_check_weakened" => "ALTER TABLE dbo.passport_breb_destinos_operacion DROP CONSTRAINT CK_breb_destino_sujeto; ALTER TABLE dbo.passport_breb_destinos_operacion ADD CONSTRAINT CK_breb_destino_sujeto CHECK(1=1);",
                "destination_subject_regrouped_same_tokens" => "ALTER TABLE dbo.passport_breb_destinos_operacion DROP CONSTRAINT CK_breb_destino_sujeto; ALTER TABLE dbo.passport_breb_destinos_operacion ADD CONSTRAINT CK_breb_destino_sujeto CHECK(tipo_sujeto='USUARIO' AND (id_comercio IS NULL OR tipo_sujeto='COMERCIO') AND id_comercio IS NOT NULL);",
                "destination_amount_check_weakened" => "ALTER TABLE dbo.passport_breb_destinos_operacion DROP CONSTRAINT CK_breb_destino_monto; ALTER TABLE dbo.passport_breb_destinos_operacion ADD CONSTRAINT CK_breb_destino_monto CHECK(1=1);",
                "destination_expiry_check_weakened" => "ALTER TABLE dbo.passport_breb_destinos_operacion DROP CONSTRAINT CK_breb_destino_vigencia; ALTER TABLE dbo.passport_breb_destinos_operacion ADD CONSTRAINT CK_breb_destino_vigencia CHECK(1=1);",
                "destination_resolution_not_unique" => "ALTER TABLE dbo.passport_breb_destinos_operacion DROP CONSTRAINT UQ_breb_destino_resolution; CREATE INDEX UQ_breb_destino_resolution ON dbo.passport_breb_destinos_operacion(passport_resolution_id);",
                "destination_actor_wrong_fk" => "ALTER TABLE dbo.passport_breb_destinos_operacion DROP CONSTRAINT FK_breb_destino_usuario; ALTER TABLE dbo.passport_breb_destinos_operacion ADD CONSTRAINT FK_breb_destino_usuario FOREIGN KEY(id_usuario_actor) REFERENCES dbo.personas(id_persona);",
                "withdrawal_origin_check_weakened" => "ALTER TABLE dbo.passport_breb_retiros DROP CONSTRAINT CK_breb_retiro_destino_unico; ALTER TABLE dbo.passport_breb_retiros ADD CONSTRAINT CK_breb_retiro_destino_unico CHECK(1=1);",
                "withdrawal_destination_index_not_unique" => "DROP INDEX UX_breb_retiro_destino ON dbo.passport_breb_retiros; CREATE INDEX UX_breb_retiro_destino ON dbo.passport_breb_retiros(id_destino_operacion) WHERE id_destino_operacion IS NOT NULL;",
                "withdrawal_destination_fk_missing_wallet_scope" => "ALTER TABLE dbo.passport_breb_retiros DROP CONSTRAINT FK_breb_retiro_destino_scope; ALTER TABLE dbo.passport_breb_retiros ADD CONSTRAINT FK_breb_retiro_destino_scope FOREIGN KEY(id_destino_operacion) REFERENCES dbo.passport_breb_destinos_operacion(id_destino_operacion);",
                "withdrawal_destination_fk_untrusted" => "ALTER TABLE dbo.passport_breb_retiros NOCHECK CONSTRAINT FK_breb_retiro_destino_scope;",
                "legacy_key_fk_missing" => "ALTER TABLE dbo.passport_breb_retiros DROP CONSTRAINT " + Quote(legacyFk) + ";",
                "legacy_key_fk_untrusted" => "ALTER TABLE dbo.passport_breb_retiros NOCHECK CONSTRAINT " + Quote(legacyFk) + ";",
                _ => throw new ArgumentException("Unknown synthetic schema scenario.")
            };
            await db.Database.ExecuteSqlRawAsync(mutation);
            var error = await Assert.ThrowsAsync<SqlException>(() => Run(db, ddl));
            Assert.Contains(error.Number, new[] { 59670, 59671 });
            try { await tx.RollbackAsync(); } catch (InvalidOperationException) { }
        }
        await using var after = f.Abrir();
        Assert.Equal(before, await Snapshot(after, f.Wallet, null));
        await Run(after, ddl); // original compatible metadata survived rollback
    }

    private static string Quote(string value) => "[" + value.Replace("]", "]]") + "]";
    private static Task<string> LegacyKeyFkName(XpayDbContext db) => db.Database.SqlQueryRaw<string>("""
        SELECT f.name AS Value FROM sys.foreign_keys f
        WHERE f.parent_object_id=OBJECT_ID('dbo.passport_breb_retiros')
          AND f.referenced_object_id=OBJECT_ID('dbo.passport_breb_llaves')
        """).SingleAsync();
    private static async Task<string> Snapshot(XpayDbContext db, long wallet, long? retiro)
    {
        var fk = await db.Database.SqlQueryRaw<string>("""
            SELECT CAST((SELECT f.name,f.is_disabled,f.is_not_trusted,f.delete_referential_action,f.update_referential_action,
             p.name AS parent_column,r.name AS referenced_column,k.constraint_column_id
             FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id
             JOIN sys.columns p ON p.object_id=k.parent_object_id AND p.column_id=k.parent_column_id
             JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id
             WHERE f.parent_object_id=OBJECT_ID('dbo.passport_breb_retiros') AND f.referenced_object_id=OBJECT_ID('dbo.passport_breb_llaves')
             ORDER BY f.name,k.constraint_column_id FOR JSON PATH) AS NVARCHAR(MAX)) AS Value
            """).SingleAsync();
        return JsonSerializer.Serialize(new
        {
            users = await db.Usuarios.CountAsync(), wallets = await db.Wallets.CountAsync(),
            destinations = await db.PassportBrebDestinosOperacion.CountAsync(), withdrawals = await db.PassportBrebRetiros.CountAsync(),
            ledger = await db.LedgerTransacciones.CountAsync(), entries = await db.LedgerMovimientos.CountAsync(),
            walletMoves = await db.WalletMovimientos.CountAsync(), idem = await db.WalletIdempotencias.CountAsync(),
            balance = await db.WalletSaldos.AsNoTracking().SingleAsync(s => s.IdWallet == wallet),
            historical = retiro.HasValue ? await db.PassportBrebRetiros.AsNoTracking().SingleAsync(r => r.IdBrebRetiro == retiro) : null,
            historicalKeyForeignKey = fk
        });
    }
    private static async Task<string> Ddl()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "database"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return await File.ReadAllTextAsync(Path.Combine(dir!.FullName, "database", "067_breb_destinos_operacion.sql"));
    }
    private static async Task Run(XpayDbContext db, string ddl)
    {
        foreach (var batch in Regex.Split(ddl, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            if (!string.IsNullOrWhiteSpace(batch)) await db.Database.ExecuteSqlRawAsync(batch);
    }
}
