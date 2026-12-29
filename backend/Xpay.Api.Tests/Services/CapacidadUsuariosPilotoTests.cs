using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class CapacidadUsuariosPilotoTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("false")]
    [InlineData("True")]
    [InlineData("TRUE")]
    [InlineData(" true")]
    [InlineData("true ")]
    [InlineData("1")]
    public void AperturaAusenteOAmbiguaConservaPilotoDeCincuenta(string? flag)
    {
        var capacidad = CapacidadUsuariosPiloto.Desde("true", "500", flag);
        Assert.NotNull(capacidad);
        Assert.False(capacidad.SinLimite);
        Assert.Equal(50, capacidad.Limite);
        Assert.True(capacidad.Admite(49));
        Assert.False(capacidad.Admite(50));
        Assert.False(capacidad.Admite(199));
        Assert.True(capacidad.Admite(199, ocupaPlaza: true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("invalido")]
    [InlineData("50")]
    public void AperturaExpresaNoNecesitaMaximoArtificial(string? maximo)
    {
        var capacidad = CapacidadUsuariosPiloto.Desde("true", maximo, "true");
        Assert.NotNull(capacidad);
        Assert.True(capacidad.SinLimite);
        Assert.Null(capacidad.Limite);
        Assert.True(capacidad.Admite(50));
        Assert.True(capacidad.Admite(199));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    [InlineData("True")]
    [InlineData("true ")]
    public void AperturaNoReemplazaInterruptorDeAlta(string? alta) =>
        Assert.Null(CapacidadUsuariosPiloto.Desde(alta, "50", "true"));

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("2147483648")]
    [InlineData("invalido")]
    public void SinAperturaMaximoInvalidoCierraLasTresVias(string? maximo) =>
        Assert.Null(CapacidadUsuariosPiloto.Desde("true", maximo, "false"));
}
