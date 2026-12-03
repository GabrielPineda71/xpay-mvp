using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Authorization;
using Xpay.Api.Data;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
public sealed class ConsultaContableMigracionSqlTests
{
    [Fact]
    public async Task Migracion_repetible_agrega_solo_el_catalogo_sin_asignar_usuarios_ni_modificar_otros_roles()
    {
        if (!ConexionLocal(out var cs)) return;
        await using var db = Contexto(cs);
        var otrosAntes = await OtrosRoles(db);
        var asignacionesAntes = await db.UsuarioRoles.CountAsync();
        var rolAntes = await db.Roles.AsNoTracking().SingleOrDefaultAsync(r => r.Codigo == ConsultaContableScope.Rol);
        var ddl = await Ddl();
        await Ejecutar(db, ddl);
        var primera = await db.Roles.AsNoTracking().SingleAsync(r => r.Codigo == ConsultaContableScope.Rol);
        await Ejecutar(db, ddl);
        var segunda = await db.Roles.AsNoTracking().SingleAsync(r => r.Codigo == ConsultaContableScope.Rol);
        Assert.Equal("Consulta contable", segunda.Nombre);
        Assert.Equal("XPAY", segunda.TipoRol);
        Assert.Equal("ACTIVO", segunda.Estado);
        Assert.Equal(JsonSerializer.Serialize(primera), JsonSerializer.Serialize(segunda));
        if (rolAntes is not null) Assert.Equal(JsonSerializer.Serialize(rolAntes), JsonSerializer.Serialize(segunda));
        Assert.Equal(otrosAntes, await OtrosRoles(db));
        Assert.Equal(asignacionesAntes, await db.UsuarioRoles.CountAsync());
    }

    [Theory]
    [InlineData("codigo_minuscula")]
    [InlineData("codigo_espacio")]
    [InlineData("nombre")]
    [InlineData("inactivo")]
    [InlineData("tipo")]
    public async Task Catalogo_incompatible_falla_sin_reparar_ni_reactivar(string caso)
    {
        if (!ConexionLocal(out var cs)) return;
        var ddl = await Ddl();
        await using (var prepare = Contexto(cs)) await Ejecutar(prepare, ddl);
        string antes;
        await using (var read = Contexto(cs)) antes = JsonSerializer.Serialize(await read.Roles.AsNoTracking().SingleAsync(r => r.Codigo == ConsultaContableScope.Rol));
        await using (var db = Contexto(cs))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var update = caso switch
            {
                "codigo_minuscula" => "UPDATE dbo.roles SET codigo=LOWER(codigo) WHERE codigo='CONSULTA_CONTABLE_XPAY'",
                "codigo_espacio" => "UPDATE dbo.roles SET codigo=codigo+' ' WHERE codigo='CONSULTA_CONTABLE_XPAY'",
                "nombre" => "UPDATE dbo.roles SET nombre='Otro nombre' WHERE codigo='CONSULTA_CONTABLE_XPAY'",
                "inactivo" => "UPDATE dbo.roles SET estado='INACTIVO' WHERE codigo='CONSULTA_CONTABLE_XPAY'",
                "tipo" => "UPDATE dbo.roles SET tipo_rol='USUARIO_FINAL' WHERE codigo='CONSULTA_CONTABLE_XPAY'",
                _ => throw new ArgumentException("Caso desconocido."),
            };
            await db.Database.ExecuteSqlRawAsync(update);
            var error = await Assert.ThrowsAsync<SqlException>(() => Ejecutar(db, ddl));
            Assert.Equal(51063, error.Number);
            // XACT_ABORT may already have rolled back the enclosing transaction.
            try { await tx.RollbackAsync(); } catch (InvalidOperationException) { }
        }
        await using var after = Contexto(cs);
        Assert.Equal(antes, JsonSerializer.Serialize(await after.Roles.AsNoTracking().SingleAsync(r => r.Codigo == ConsultaContableScope.Rol)));
    }

    private static async Task<string> OtrosRoles(XpayDbContext db) => JsonSerializer.Serialize(
        await db.Roles.AsNoTracking().Where(r => r.Codigo != ConsultaContableScope.Rol).OrderBy(r => r.IdRol).ToListAsync());

    private static XpayDbContext Contexto(string cs) => new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs).Options);
    private static async Task Ejecutar(XpayDbContext db, string ddl)
    {
        foreach (var batch in Regex.Split(ddl, @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            if (!string.IsNullOrWhiteSpace(batch)) await db.Database.ExecuteSqlRawAsync(batch);
    }
    private static async Task<string> Ddl()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "database"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return await File.ReadAllTextAsync(Path.Combine(dir!.FullName, "database", "062_consulta_contable_xpay.sql"));
    }
    private static bool ConexionLocal(out string cs)
    {
        cs = Environment.GetEnvironmentVariable("ConnectionStrings__XpayConnection") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(cs))
        {
            Assert.False(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI")) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GITHUB_ACTIONS")),
                "ConnectionStrings__XpayConnection es obligatoria en CI para Consulta contable.");
            return false;
        }
        var b = new SqlConnectionStringBuilder(cs);
        var host = b.DataSource.Replace("tcp:", "", StringComparison.OrdinalIgnoreCase).Split(',')[0];
        Assert.Contains(host, new[] { "localhost", "127.0.0.1", "[::1]", "::1", "sqlserver" });
        return true;
    }
}
