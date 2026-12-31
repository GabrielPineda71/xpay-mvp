using Xpay.Api.Common;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class PasarelaCiudadQrTests
{
    // Synthetic TLV fragments for field inspection only. They are not signed,
    // are not payable bank QRs and are never submitted to a provider.
    internal const string Anterior = "0002016012PEREIRA (RS)63040000";
    internal const string Actual = "0002016007PEREIRA63040000";
    private const string Reference = "C1234567890ABCDEQ";
    private const string Key = "11111111-1111-4111-8111-111111111111";
    private const string Customer = "22222222-2222-4222-8222-222222222222";

    [Theory]
    [InlineData(Anterior)]
    [InlineData("0002016013PEREIRA (RIS)63040000")]
    public void Respuesta_heredada_no_se_adopta_como_QR_nuevo_o_recuperado(string payload)
    {
        var response = Respuesta(payload);
        Assert.Throws<PassportProtocolException>(() => ComercioPasarelaCobrosService.ValidarQr(response, Reference, Key, Customer, 5000));
        Assert.Equal(payload, response.QrCodeData);
    }

    [Fact]
    public void Respuesta_actual_se_conserva_sin_reescribir_contenido_ni_identificadores()
    {
        var response = Respuesta(Actual);
        ComercioPasarelaCobrosService.ValidarQr(response, Reference, Key, Customer, 5000);
        Assert.Equal(Actual, response.QrCodeData);
        Assert.Equal(Reference, response.QrCodeReference);
    }

    [Theory]
    [InlineData("CREATING")]
    [InlineData("GENERATION_UNCERTAIN")]
    [InlineData("PAID")]
    [InlineData("REVIEW")]
    [InlineData("CANCELLED")]
    [InlineData("EXPIRED")]
    public void Actualizacion_no_reabre_estados_inciertos_finales_o_pagados(string state)
    {
        var row = new PasarelaCobro { Estado = state, QrData = Anterior, VenceUtc = DateTime.UtcNow.AddMinutes(15) };
        Assert.False(ComercioPasarelaCobrosService.QrRequiereRenovacion(row));
        Assert.Equal(state, row.Estado);
    }

    [Fact]
    public void QR_fijo_heredado_deja_de_compartirse_sin_borrar_su_registro_o_referencia()
    {
        var row = new PasarelaQrFijo { IdPublico = Guid.NewGuid(), Nombre = "Mostrador sintético", Estado = "ACTIVE",
            IdEstablecimiento = 1, ReferenciaQr = Reference, QrData = Anterior };
        var result = ComercioPasarelaCobrosService.FijoResponse(row);
        Assert.Equal(row.IdPublico, result.IdPublico); Assert.Equal("ACTIVE", result.Estado);
        Assert.True(result.QrRequiereRenovacion); Assert.Null(result.QrData);
        Assert.Equal(Anterior, row.QrData); Assert.Equal(Reference, row.ReferenciaQr);
    }

    private static PassportQrCodeResponse Respuesta(string data) => new()
    {
        Id = "33333333-3333-4333-8333-333333333333", KeyId = Key, CustomerId = Customer,
        Type = "DYNAMIC", Status = "ACTIVE", Channel = "MPOS", QrCodeReference = Reference,
        QrCodeData = data, Amount = new() { Value = "5000.00", Currency = "COP" }
    };
}
