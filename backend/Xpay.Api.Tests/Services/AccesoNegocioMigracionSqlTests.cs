using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Data;
using Xunit;

namespace Xpay.Api.Tests.Services;

// DDL tests run only in the guarded, disposable loopback CI database. Malformed
// metadata is changed inside a transaction and migration failure rolls it back.
[Collection("SqlIntegration")]
public sealed class AccesoNegocioMigracionSqlTests
{
    [Fact]
    public async Task Reentry_preserves_business_data_money_users_and_role_assignments()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var db = Context(cs);
        var before = await Snapshot(db);
        var ddl = await Ddl();
        await Run(db, ddl);
        var first = await Snapshot(db);
        await Run(db, ddl);
        Assert.Equal(first, await Snapshot(db));
        Assert.Equal(before, first);
        Assert.Equal(1, await db.Roles.CountAsync(r => r.Codigo == "EMPRESA" && r.Estado == "ACTIVO"));
    }

    [Theory]
    [InlineData("unique_wrong_column")]
    [InlineData("request_wrong_filter")]
    [InlineData("hash_included_column")]
    [InlineData("fk_wrong_parent")]
    [InlineData("fk_wrong_reference")]
    [InlineData("fk_cascade")]
    [InlineData("check_weakened")]
    [InlineData("state_extra")]
    [InlineData("state_internal_literal_space")]
    [InlineData("check_untrusted")]
    [InlineData("column_nullable")]
    [InlineData("column_collation")]
    [InlineData("column_default")]
    [InlineData("extra_index")]
    [InlineData("role_lowercase")]
    [InlineData("role_padding")]
    [InlineData("role_inactive")]
    public async Task Incompatible_objects_fail_without_repair_and_rollback_the_adversarial_change(string scenario)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        var ddl = await Ddl();
        await using (var ready = Context(cs)) await Run(ready, ddl);
        string before;
        await using (var read = Context(cs)) before = await Snapshot(read);
        await using (var db = Context(cs))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var change = scenario switch
            {
                "unique_wrong_column" => "DROP INDEX uq_con_usuario ON dbo.cuentas_operativas_negocio; CREATE UNIQUE INDEX uq_con_usuario ON dbo.cuentas_operativas_negocio(id_acceso);",
                "request_wrong_filter" => "DROP INDEX uq_con_solicitud ON dbo.cuentas_operativas_negocio; CREATE UNIQUE INDEX uq_con_solicitud ON dbo.cuentas_operativas_negocio(id_solicitud_usuario_comercio) WHERE id_solicitud_usuario_comercio>0;",
                "hash_included_column" => "DROP INDEX uq_ian_hash ON dbo.invitaciones_acceso_negocio; CREATE UNIQUE INDEX uq_ian_hash ON dbo.invitaciones_acceso_negocio(token_hash) INCLUDE(email_destino);",
                "fk_wrong_parent" => "ALTER TABLE dbo.cuentas_operativas_negocio DROP CONSTRAINT fk_con_creador; ALTER TABLE dbo.cuentas_operativas_negocio ADD CONSTRAINT fk_con_creador FOREIGN KEY(updated_by_usuario) REFERENCES dbo.usuarios(id_usuario);",
                "fk_wrong_reference" => "ALTER TABLE dbo.cuentas_operativas_negocio DROP CONSTRAINT fk_con_actualizador; ALTER TABLE dbo.cuentas_operativas_negocio ADD CONSTRAINT fk_con_actualizador FOREIGN KEY(updated_by_usuario) REFERENCES dbo.personas(id_persona);",
                "fk_cascade" => "ALTER TABLE dbo.invitaciones_acceso_negocio DROP CONSTRAINT fk_ian_acceso; ALTER TABLE dbo.invitaciones_acceso_negocio ADD CONSTRAINT fk_ian_acceso FOREIGN KEY(id_acceso) REFERENCES dbo.cuentas_operativas_negocio(id_acceso) ON DELETE CASCADE;",
                "check_weakened" => "ALTER TABLE dbo.cuentas_operativas_negocio DROP CONSTRAINT ck_con_ambito; ALTER TABLE dbo.cuentas_operativas_negocio ADD CONSTRAINT ck_con_ambito CHECK(1=1);",
                "state_extra" => "ALTER TABLE dbo.cuentas_operativas_negocio DROP CONSTRAINT ck_con_estado; ALTER TABLE dbo.cuentas_operativas_negocio ADD CONSTRAINT ck_con_estado CHECK(estado IN ('PENDIENTE_CORREO','ACTIVO','INACTIVO','OTRO'));",
                "state_internal_literal_space" => "ALTER TABLE dbo.cuentas_operativas_negocio DROP CONSTRAINT ck_con_estado; ALTER TABLE dbo.cuentas_operativas_negocio ADD CONSTRAINT ck_con_estado CHECK(estado COLLATE Latin1_General_100_BIN2 IN ('PENDIENTE_CORREO','ACT IVO','INACTIVO') AND DATALENGTH(estado)=DATALENGTH(RTRIM(estado)));",
                "check_untrusted" => "ALTER TABLE dbo.cuentas_operativas_negocio NOCHECK CONSTRAINT ck_con_ambito;",
                "column_nullable" => "ALTER TABLE dbo.cuentas_operativas_negocio ALTER COLUMN created_at DATETIME2 NULL;",
                "column_collation" => "ALTER TABLE dbo.cuentas_operativas_negocio DROP CONSTRAINT ck_con_correo; ALTER TABLE dbo.cuentas_operativas_negocio ALTER COLUMN correo VARCHAR(200) COLLATE Latin1_General_100_CI_AS NOT NULL;",
                "column_default" => "ALTER TABLE dbo.cuentas_operativas_negocio ADD CONSTRAINT df_con_adversarial DEFAULT 'ACTIVO' FOR estado;",
                "extra_index" => "CREATE INDEX ix_con_adversarial ON dbo.cuentas_operativas_negocio(correo);",
                "role_lowercase" => "UPDATE dbo.roles SET codigo='empresa' WHERE codigo='EMPRESA';",
                "role_padding" => "UPDATE dbo.roles SET codigo='EMPRESA ' WHERE codigo='EMPRESA';",
                "role_inactive" => "UPDATE dbo.roles SET estado='INACTIVO' WHERE codigo='EMPRESA';",
                _ => throw new ArgumentException("Unknown synthetic scenario.")
            };
            await db.Database.ExecuteSqlRawAsync(change);
            var ex = await Assert.ThrowsAsync<SqlException>(() => Run(db, ddl));
            Assert.Equal(51066, ex.Number);
            try { await tx.RollbackAsync(); } catch (InvalidOperationException) { }
        }
        await using var after = Context(cs);
        Assert.Equal(before, await Snapshot(after));
        // Re-run after the failed nested transaction to prove original metadata
        // survived as well as the business rows.
        await Run(after, ddl);
    }

    private static async Task<string> Snapshot(XpayDbContext db) => JsonSerializer.Serialize(new
    {
        users = await db.Usuarios.CountAsync(), personas = await db.Personas.CountAsync(),
        wallets = await db.Wallets.CountAsync(), balances = await db.WalletSaldos.CountAsync(), ledger = await db.LedgerTransacciones.CountAsync(),
        access = await db.AccesosNegocio.CountAsync(), invitations = await db.InvitacionesAccesoNegocio.CountAsync(),
        roles = await db.Roles.AsNoTracking().OrderBy(r => r.IdRol).ToListAsync(),
        assignments = await db.UsuarioRoles.AsNoTracking().OrderBy(r => r.IdUsuario).ThenBy(r => r.IdRol).ToListAsync()
    });
    private static XpayDbContext Context(string cs) => new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs).Options);
    private static async Task Run(XpayDbContext db, string ddl)
    {
        foreach (var batch in Regex.Split(ddl, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            if (!string.IsNullOrWhiteSpace(batch)) await db.Database.ExecuteSqlRawAsync(batch);
    }
    private static async Task<string> Ddl()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "database"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return await File.ReadAllTextAsync(Path.Combine(dir!.FullName, "database", "066_cuentas_operativas_negocio.sql"));
    }
}
