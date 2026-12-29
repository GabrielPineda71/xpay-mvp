using System.Data;
using System.Data.Common;
using Xpay.Api.Integrations.Passport;

namespace Xpay.Api.Services;

internal sealed record TesoreriaExposicionCorte(decimal Exposicion, decimal AutenticadoAplicado);

internal static class TesoreriaExposicionConsulta
{
    private static readonly Lazy<string> Query = new(() => {
        using var s = typeof(TesoreriaExposicionConsulta).Assembly.GetManifestResourceStream("Xpay.Api.Services.Sql.TesoreriaExposicion.sql")
            ?? throw new InvalidOperationException("Falta el control de exposición.");
        using var r = new StreamReader(s); return r.ReadToEnd();
    });
    internal static async Task<TesoreriaExposicionCorte> LeerAsync(DbConnection c, DbTransaction tx, IConfiguration config, CancellationToken ct)
    {
        await using var command = c.CreateCommand(); command.Transaction = tx; command.CommandText = Query.Value; command.CommandTimeout = 10;
        var p = command.CreateParameter(); p.ParameterName = "@AccountId"; p.DbType = DbType.Guid;
        p.Value = Guid.TryParse(config[PassportOptions.EnvOperationalAccountId], out var account) ? account : Guid.Empty;
        command.Parameters.Add(p);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || reader.FieldCount != 5 || reader.GetInt32(0) != 1
            || reader.IsDBNull(1) || reader.IsDBNull(2) || reader.GetInt64(3) != 0 || reader.GetInt64(4) != 0)
            throw new InvalidOperationException("No se pudo comprobar la variación de las obligaciones.");
        var result = new TesoreriaExposicionCorte(reader.GetDecimal(1), reader.GetDecimal(2));
        if (result.AutenticadoAplicado < 0 || await reader.ReadAsync(ct))
            throw new InvalidOperationException("La prueba de fondos requiere revisión.");
        return result;
    }
    internal static void ExigirFondeado(TesoreriaExposicionCorte before, TesoreriaExposicionCorte after)
    {
        var increase = checked(after.Exposicion - before.Exposicion);
        var received = checked(after.AutenticadoAplicado - before.AutenticadoAplicado);
        if (received < 0 || increase > Math.Max(0, received))
            throw new InvalidOperationException("La operación crea obligaciones nuevas sin una comprobación bancaria vigente. No se aplicó.");
    }
}
