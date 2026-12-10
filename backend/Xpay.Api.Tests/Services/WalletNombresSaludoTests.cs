using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class WalletNombresSaludoTests
{
    [Theory]
    [InlineData("Gabriel", "Eduardo", null, "Gabriel Eduardo")]
    [InlineData("María del Mar", null, null, "María del Mar")]
    [InlineData(" Ana  ", "\tMaría\n", null, "Ana María")]
    [InlineData(null, "Juan José", null, "Juan José")]
    [InlineData("Ana", "Carolina", "VALENTINA ISABEL", "VALENTINA ISABEL")]
    [InlineData(null, null, "\tDANIEL   ALEJANDRO\n", "DANIEL ALEJANDRO")]
    [InlineData("Luis", null, "   ", "Luis")]
    [InlineData(null, null, null, null)]
    [InlineData("", "  ", "\t", null)]
    public void Usa_nombres_canonicos_o_verificados_y_preserva_nombres_compuestos(
        string? primer, string? segundo, string? verificados, string? expected)
        => Assert.Equal(expected, WalletService.NombresParaSaludo(primer, segundo, verificados));
}
