using Microsoft.Extensions.Configuration;
using Xpay.Api.Common;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Integrations.Pasarela;

public sealed class PasarelaNotificacionDeliveryPolicyTests
{
    private const string Selected = "da1d4341-62da-42f2-94b0-74e8fe76b923";
    private static IConfiguration Config(string? value) => new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string,string?> { [PasarelaNotificacionDeliveryPolicy.AllowedIntegrations] = value }).Build();

    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData(" ")] [InlineData("*")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData(Selected + ",")] [InlineData(Selected + "," + Selected)]
    [InlineData(Selected + ",invalid")]
    public void Missing_or_malformed_selection_never_enables_production_delivery(string? value)
        => Assert.Empty(PasarelaNotificacionDeliveryPolicy.AllowedIds(Config(value), new Environment(false))!);

    [Fact]
    public void Only_explicit_selected_integration_is_returned()
    {
        var result = PasarelaNotificacionDeliveryPolicy.AllowedIds(Config(Selected),new Environment(false));
        Assert.Equal(new[]{Guid.Parse(Selected)},result);
        Assert.DoesNotContain(Guid.NewGuid(),result!);
    }

    [Fact]
    public void Oversized_selection_fails_closed()
        => Assert.Empty(PasarelaNotificacionDeliveryPolicy.AllowedIds(Config(string.Join(',', Enumerable.Range(0,21).Select(_=>Guid.NewGuid()))),new Environment(false))!);

    [Fact]
    public void Non_production_default_is_compatible_but_explicit_bad_selection_is_not_ignored()
    {
        Assert.Null(PasarelaNotificacionDeliveryPolicy.AllowedIds(Config(null),new Environment(true)));
        Assert.Empty(PasarelaNotificacionDeliveryPolicy.AllowedIds(Config("*"),new Environment(true))!);
    }

    private sealed class Environment(bool nonProduction):IAmbienteXpay
    {
        public string Nombre=>nonProduction?"Test":"Production";
        public bool PermiteMecanismosNoProductivos=>nonProduction;
        public bool EsProductivo=>!nonProduction;
    }
}
