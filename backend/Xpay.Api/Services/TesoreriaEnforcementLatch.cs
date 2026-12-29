using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Xpay.Api.Services;

// Singleton, monotonic within a process; DB latch reloads it on every physical
// connection open after restart. Closing the new-payment flag remains allowed.
public sealed class TesoreriaEnforcementLatch
{
    private int active;
    public bool Active => Volatile.Read(ref active) == 1;
    internal void Activar() => Interlocked.Exchange(ref active, 1);
}

public sealed class TesoreriaConexionInterceptor(IConfiguration config, TesoreriaEnforcementLatch latch) : DbConnectionInterceptor
{
    internal async Task VerificarAsync(DbConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand(); command.CommandTimeout = 10;
        // Missing migration is tolerated only while feature is closed and has
        // never been enabled. Existing active data cannot be made unprotected.
        command.CommandText = "IF OBJECT_ID('dbo.tesoreria_enforcement','U') IS NULL SELECT CAST(NULL AS bit); ELSE EXEC sys.sp_executesql N'SELECT activada FROM dbo.tesoreria_enforcement WHERE id_control=1;';";
        var value = await command.ExecuteScalarAsync(ct);
        if (value is bool active && active) { latch.Activar(); return; }
        if (value is null) throw new InvalidOperationException("Falta la fila del control persistente de Tesorería.");
        // The old Treasury schema may already contain commitments even if the
        // latch migration was removed or has not been installed after upgrade.
        // Only an entirely absent old schema is compatible with a never-enabled
        // installation; a partial schema or unknown result must fail closed.
        command.CommandText = """
            IF OBJECT_ID('dbo.tesoreria_presupuestos','U') IS NULL AND OBJECT_ID('dbo.tesoreria_reservas','U') IS NULL
             AND OBJECT_ID('dbo.tesoreria_retenciones','U') IS NULL AND OBJECT_ID('dbo.tesoreria_intentos_pago','U') IS NULL SELECT CAST(0 AS bit);
            ELSE IF OBJECT_ID('dbo.tesoreria_presupuestos','U') IS NULL OR OBJECT_ID('dbo.tesoreria_reservas','U') IS NULL
             OR OBJECT_ID('dbo.tesoreria_retenciones','U') IS NULL OR OBJECT_ID('dbo.tesoreria_intentos_pago','U') IS NULL
             THROW 51174,N'El esquema de compromisos de Tesorería está incompleto.',1;
            ELSE EXEC sys.sp_executesql N'SELECT CAST(CASE
             WHEN EXISTS(SELECT 1 FROM dbo.tesoreria_presupuestos WHERE fondos_asignados>0)
              OR EXISTS(SELECT 1 FROM dbo.tesoreria_reservas WHERE estado=''ACTIVA'')
              OR EXISTS(SELECT 1 FROM dbo.tesoreria_retenciones WHERE estado=''PENDIENTE'')
              OR EXISTS(SELECT 1 FROM dbo.tesoreria_intentos_pago WHERE estado IN(''ENVIADO_PASSPORT'',''LIQUIDADO''))
             THEN 1 ELSE 0 END AS bit)';
            """;
        var commitmentsValue = await command.ExecuteScalarAsync(ct);
        if (commitmentsValue is not bool priorCommitments)
            throw new InvalidOperationException("No se pudieron comprobar los compromisos previos de Tesorería.");
        if (config[TesoreriaCoberturaService.ClaveCobertura] != "true" && !priorCommitments)
        {
            if (latch.Active) throw new InvalidOperationException("El control persistente activo no está disponible.");
            return;
        }
        if (value is not bool) throw new InvalidOperationException("Instala el control persistente antes de activar Tesorería.");
        command.CommandText = "UPDATE dbo.tesoreria_enforcement SET activada=1,fecha_activacion=SYSUTCDATETIME() WHERE id_control=1 AND activada=0; SELECT activada FROM dbo.tesoreria_enforcement WHERE id_control=1;";
        if (await command.ExecuteScalarAsync(ct) is not true)
            throw new InvalidOperationException("No se pudo activar la cobertura persistente.");
        latch.Activar();
    }
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        => VerificarAsync(connection, default).GetAwaiter().GetResult();
    public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken ct = default)
        => VerificarAsync(connection, ct);
}
