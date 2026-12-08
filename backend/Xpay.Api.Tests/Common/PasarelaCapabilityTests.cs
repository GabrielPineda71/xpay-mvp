using Xunit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.DTOs;
using Xpay.Api.Services;

namespace Xpay.Api.Tests.Common;

public sealed class PasarelaCapabilityTests
{
    private static ComercioPasarelaCobrosService Service(string? enabled, string? merchants)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [ComercioPasarelaCobrosService.FeatureFlag] = enabled,
            ["XPAY_PASARELA_COMERCIOS_HABILITADOS"] = merchants
        }).Build();
        return new(null!, configuration, null!, null!, null!, null!, null!,
            new EphemeralDataProtectionProvider(), NullLogger<ComercioPasarelaCobrosService>.Instance);
    }

    private static ComercioScope Scope(string role = "ADMIN_COMERCIO", long? merchant = 12) =>
        new(99, role, 4, merchant, null, true, false, false, false, false, false);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("false")]
    [InlineData("invalid")]
    public void Existing_credit_merchants_are_not_enabled_by_default(string? enabled)
    {
        Assert.Throws<PasarelaNoDisponibleException>(() => Service(enabled, "12").ExigirPuedeCrearCobros(Scope()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("*")]
    [InlineData("13")]
    [InlineData("12,,13")]
    [InlineData("12,-1")]
    [InlineData("12,not-a-merchant")]
    [InlineData("12,9223372036854775808")]
    public void Global_switch_does_not_bypass_explicit_merchant_approval(string? merchants)
    {
        Assert.Throws<PasarelaNoDisponibleException>(() => Service("true", merchants).ExigirPuedeCrearCobros(Scope()));
    }

    [Theory]
    [InlineData("ADMIN_COMERCIO")]
    [InlineData("ADMIN_SEDE_COMERCIO")]
    [InlineData("CAJERO")]
    public void New_banking_capability_does_not_mutate_the_legacy_internal_QR_permission(string role)
    {
        var scope = Scope(role);
        Assert.False(scope.PuedeGenerarQr);
        Service("true", "11,12").ExigirPuedeCrearCobros(scope);
        Assert.False(scope.PuedeGenerarQr);
    }

    [Theory]
    [InlineData("USUARIO_FINAL")]
    [InlineData("CONSULTA_CONTABLE_XPAY")]
    [InlineData("ADMIN_XPAY")]
    [InlineData("UNKNOWN")]
    public void An_allowlisted_merchant_does_not_authorize_an_unrelated_actor_role(string role)
    {
        Assert.Throws<UnauthorizedAccessException>(() => Service("true", "12").ExigirPuedeCrearCobros(Scope(role)));
    }

    [Fact]
    public void A_missing_merchant_cannot_use_the_allowlist()
    {
        Assert.Throws<PasarelaNoDisponibleException>(() => Service("true", "12").ExigirPuedeCrearCobros(Scope(merchant: null)));
    }

    [Fact]
    public void The_public_checkout_contract_has_no_personal_or_internal_financial_identifiers()
    {
        var names = typeof(CobroPasarelaPublicoResponse).GetProperties().Select(x => x.Name).ToArray();
        Assert.DoesNotContain(names, name => name.Contains("Email", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Comprador", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Wallet", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Documento", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Secret", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Token", StringComparison.OrdinalIgnoreCase));
        var paymentNames = typeof(PagoPasarelaResponse).GetProperties().Select(x => x.Name).ToArray();
        Assert.DoesNotContain(paymentNames, name => name.Contains("Ledger", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Passport", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("IdPublico", names);
    }
}
