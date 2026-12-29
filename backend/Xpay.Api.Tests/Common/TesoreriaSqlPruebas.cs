using Xpay.Api.Tests.Services;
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
    internal const string MotivoSinSql = "SQL de Tesorería no ejecutado: falta una base QA efímera en loopback. Configura ConnectionStrings__XpayConnection y XPAY_CONTINUIDAD_QA_TESTS=true; el trabajo SQL requerido usa XPAY_QA_SQL_REQUIRED=true.";
    private static bool Requerida => Environment.GetEnvironmentVariable(ClaveRequerida) == "true";
    private static bool Ci => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"))
        || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"));
    private static bool Configurada => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ConnectionStrings__XpayConnection"));
    internal static string? MotivoOmisionActual => MotivoOmision(Configurada, Requerida, Ci);
    internal static string? MotivoOmision(bool configurada, bool requerida, bool ci) =>
        !configurada && !requerida && !ci ? MotivoSinSql : null;

    internal static bool Conexion(out string connection)
    {
        Assert.False(Requerida && !Configurada,
            "XPAY_QA_SQL_REQUIRED=true exige una base SQL QA efímera; no se admite un resultado aprobado sin ejecutar SQL.");
        return BrebContinuidadFixture.Conexion(out connection);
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
