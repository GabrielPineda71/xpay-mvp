using Microsoft.Data.SqlClient;
using Xunit;

namespace Xpay.Api.Tests.Common;

// xUnit 2 cannot dynamically skip via SkipException. Set Skip during discovery
// and leave required SQL jobs runnable so a missing fixture is a hard failure.
public sealed class TesoreriaSqlFactAttribute : FactAttribute
{
    public TesoreriaSqlFactAttribute() => Skip = TesoreriaSqlPruebas.MotivoOmisionActual;
}

public sealed class TesoreriaSqlTheoryAttribute : TheoryAttribute
{
    public TesoreriaSqlTheoryAttribute() => Skip = TesoreriaSqlPruebas.MotivoOmisionActual;
}

internal static class TesoreriaSqlPruebas
{
    internal const string ClaveRequerida = "XPAY_QA_SQL_REQUIRED";
    internal const string MotivoSinSql = "SQL de Tesorería no ejecutado: falta la base QA aislada en loopback. Configura ConnectionStrings__TesoreriaConnection y XPAY_CONTINUIDAD_QA_TESTS=true; CI exige XPAY_QA_SQL_REQUIRED=true.";
    private static bool Requerida => Environment.GetEnvironmentVariable(ClaveRequerida) == "true";
    private static bool Ci => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"))
        || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"));
    private static bool Configurada => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ConnectionStrings__TesoreriaConnection"));
    internal static string? MotivoOmisionActual => MotivoOmision(Configurada, Requerida, Ci);
    internal static string? MotivoOmision(bool configurada, bool requerida, bool ci) =>
        !configurada && !requerida && !ci ? MotivoSinSql : null;

    internal static bool Conexion(out string connection)
    {
        connection = Environment.GetEnvironmentVariable("ConnectionStrings__TesoreriaConnection") ?? "";
        Assert.False((Requerida || Ci) && !Configurada,
            "XPAY_QA_SQL_REQUIRED=true exige una base SQL QA efímera; no se admite un resultado aprobado sin ejecutar SQL.");
        if (!Configurada) return false;
        var b = new SqlConnectionStringBuilder(connection);
        var host = b.DataSource.Replace("tcp:", "", StringComparison.OrdinalIgnoreCase).Split(',')[0];
        Assert.True(host is "127.0.0.1" or "localhost" or "::1", "Sólo SQL loopback efímero, nunca Azure ni proveedores.");
        Assert.Equal("XPAY_CONTINUIDAD_QA_TESORERIA", b.InitialCatalog);
        Assert.True(Ci || Environment.GetEnvironmentVariable("XPAY_CONTINUIDAD_QA_TESTS") == "true", "SQL local debe habilitarse expresamente.");
        return true;
    }
}

public sealed class TesoreriaSqlDisponibilidadTests
{
    [Fact]
    public void Ausencia_local_se_marca_como_omitida_explicita()
        => Assert.Equal(TesoreriaSqlPruebas.MotivoSinSql, TesoreriaSqlPruebas.MotivoOmision(false, false, false));
    [Theory]
    [InlineData(false, true, false)] [InlineData(false, false, true)] [InlineData(true, false, false)]
    public void Job_requerido_CI_o_configurado_ejecuta_guardas_en_vez_de_ocultar_el_fallo(bool configurada, bool requerida, bool ci)
        => Assert.Null(TesoreriaSqlPruebas.MotivoOmision(configurada, requerida, ci));
}
