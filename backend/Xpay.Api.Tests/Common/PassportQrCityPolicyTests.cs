using Xpay.Api.Common;
using Xpay.Api.Integrations.Passport;
using Xunit;

namespace Xpay.Api.Tests.Common;

public sealed class PassportQrCityPolicyTests
{
    // Incomplete, non-payable TLV fixtures: no issuer signature or checksum.
    [Theory]
    [InlineData("0002010102116012PEREIRA (RS)", "PEREIRA (RS)")]
    [InlineData("0002010102126013PEREIRA (RIS)", "PEREIRA (RIS)")]
    [InlineData("0002016012pereira (rs)", "pereira (rs)")]
    public void Reconoce_solo_el_campo_ciudad_anterior(string payload, string expectedCity)
    {
        Assert.True(PassportQrCityPolicy.TryObtenerCiudad(payload, out var city));
        Assert.Equal(expectedCity, city);
        Assert.True(PassportQrCityPolicy.RequiereRenovacion(payload));
        Assert.Throws<PassportProtocolException>(() => PassportQrCityPolicy.ExigirCiudadActualizada(payload));
    }

    [Theory]
    [InlineData("0002010102116007PEREIRA")]
    [InlineData("0002010102126007PEREIRA")]
    [InlineData("5912PEREIRA (RS)6007PEREIRA")]
    [InlineData("6010OTRA CIUD.")]
    public void Conserva_ciudad_corregida_y_no_confunde_otros_campos(string payload)
    {
        Assert.False(PassportQrCityPolicy.RequiereRenovacion(payload));
        PassportQrCityPolicy.ExigirCiudadActualizada(payload);
    }

    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData("synthetic-qr-data")]
    [InlineData("6012PEREIRA")] [InlineData("60XXPEREIRA (RS)")]
    [InlineData("0002016007PEREIRA6007PEREIRA")]
    [InlineData("0002016007PEREIRAX")]
    public void Lectura_acotada_rechaza_metadatos_ilegibles_sin_inventar_ciudad(string? payload)
    {
        Assert.False(PassportQrCityPolicy.TryObtenerCiudad(payload, out var city));
        Assert.Null(city);
        Assert.False(PassportQrCityPolicy.RequiereRenovacion(payload));
    }

    [Fact]
    public void Inspecciona_el_limite_de_contenido_admitido_por_la_pasarela()
    {
        var payload = string.Concat(Enumerable.Repeat("6299" + new string('X', 99), 40))
            + "6012PEREIRA (RS)";
        Assert.InRange(payload.Length, 4001, 8192);
        Assert.True(PassportQrCityPolicy.RequiereRenovacion(payload));
        Assert.False(PassportQrCityPolicy.TryObtenerCiudad(new string('X', 8193), out _));
    }
}
