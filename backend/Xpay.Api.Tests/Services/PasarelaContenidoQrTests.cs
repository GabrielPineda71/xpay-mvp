using System.Globalization;
using Xpay.Api.Common;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class PasarelaContenidoQrTests
{
    private const string Reference="C1234567890ABCDEQ";
    private const string Key="11111111-1111-4111-8111-111111111111";
    private const string Customer="22222222-2222-4222-8222-222222222222";
    private static PassportQrCodeResponse Created()=>new(){Id=Guid.NewGuid().ToString("D"),Type="DYNAMIC",Status="ACTIVE",KeyId=Key,
        CustomerId=Customer,QrCodeReference=LibranzaRecaudoReferencia.PrefijoPassportQr+Reference,QrCodeData="synthetic EMV payload",
        Amount=new(){Value="5000.00",Currency="COP"}};
    private static PassportDecodeQrCodeResponse Decoded()=>new(){Type="DYNAMIC",Status="ACTIVE",QrCodeReference=LibranzaRecaudoReferencia.PrefijoPassportQr+Reference,
        QrCodeData="synthetic EMV payload",Amount=new(){Value="5000.00",Currency="COP"},Key=new(){KeyType="BCODE",KeyValue="SYNTHETIC-COLLECTION"}};

    [Theory]
    [InlineData("referencia")]
    [InlineData("monto")]
    [InlineData("moneda")]
    [InlineData("tipo")]
    [InlineData("estado")]
    [InlineData("llave")]
    [InlineData("tipoLlave")]
    [InlineData("sinLlave")]
    [InlineData("contenido")]
    public async Task Metadata_correcta_no_oculta_contenido_QR_con_otro_destino_monto_o_referencia(string caso)
    {
        var result=Created();ComercioPasarelaCobrosService.ValidarQr(result,Reference,Key,Customer,5000);
        var decoded=Decoded();
        switch(caso)
        {
            case "referencia":decoded.QrCodeReference="C0000000000000000";break;
            case "monto":decoded.Amount!.Value="6000.00";break;
            case "moneda":decoded.Amount!.Currency="USD";break;
            case "tipo":decoded.Type="STATIC";break;
            case "estado":decoded.Status="INACTIVE";break;
            case "llave":decoded.Key!.KeyValue="SYNTHETIC-OTHER-COLLECTION";break;
            case "tipoLlave":decoded.Key!.KeyType="EMAIL";break;
            case "sinLlave":decoded.Key=null;break;
            case "contenido":decoded.QrCodeData="another QR payload";break;
        }
        await Assert.ThrowsAsync<PassportProtocolException>(()=>ComercioPasarelaCobrosService.ValidarContenidoQrAsync(new DecodeFake(decoded),
            result,Reference,Customer,5000,new(){KeyType="BCODE",KeyValue="SYNTHETIC-COLLECTION"},default));
    }

    [Fact]
    public async Task Contenido_coherente_acepta_el_mismo_QR_sin_captura_cruda()
    {
        await ComercioPasarelaCobrosService.ValidarContenidoQrAsync(new DecodeFake(Decoded()),Created(),Reference,Customer,5000,
            new(){KeyType="BCODE",KeyValue="SYNTHETIC-COLLECTION"},default);
    }

    [Fact]
    public void Dinamico_congela_monto_y_fijo_no_inventa_pedido_ni_monto_independiente_de_cultura()
    {
        var before=CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture=CultureInfo.GetCultureInfo("es-CO");
            var dynamic=ComercioPasarelaCobrosService.RequestQr(Reference,Key,Customer,5000.25m);
            Assert.Equal(PassportQrType.DYNAMIC,dynamic.Type);Assert.Equal("5000.25",dynamic.Amount!.Value);Assert.Equal("COP",dynamic.Amount.Currency);
            Assert.Equal("00",dynamic.AdditionalInfo!.TransactionPurpose);Assert.Equal(PassportQrChannel.MPOS,dynamic.Channel);
            Assert.Equal(PassportQrChannel.ECOMM,ComercioPasarelaCobrosService.RequestQr(Reference,Key,Customer,5000,true).Channel);
            var fixedQr=ComercioPasarelaCobrosService.RequestQr("F1234567890ABCDEQ",Key,Customer,null);
            Assert.Equal(PassportQrType.STATIC,fixedQr.Type);Assert.Null(fixedQr.Amount);Assert.Null(fixedQr.Tip);
        }
        finally{CultureInfo.CurrentCulture=before;}
    }

    [Fact]
    public void Moneda_declarada_distinta_no_se_reinterpreta_silenciosamente_como_COP()=>
        Assert.Throws<ArgumentException>(()=>ComercioPasarelaCobrosService.Normalizar(new(5000,"pedido",Moneda:"USD")));

    [Fact]
    public void Snapshot_preserva_nanosegundos_en_recuperacion_paginas()
    {
        var snapshot=PasarelaQrRecoveryClient.DescomponerSnapshot("2026-12-04T10:20:30.123456789Z");
        Assert.Equal(123456789,snapshot.Nanos);
        Assert.Equal(new DateTimeOffset(2026,12,4,10,20,30,TimeSpan.Zero).ToUnixTimeSeconds(),snapshot.Seconds);
    }

    [Theory]
    [InlineData("2026-12-04T10:20:30-05:00")]
    [InlineData("2026-12-04")]
    [InlineData("2026-12-04T10:20:30.1234567890Z")]
    public void Snapshot_no_UTC_o_ambiguo_no_cambia_el_recorrido(string value)=>
        Assert.Throws<PassportProtocolException>(()=>PasarelaQrRecoveryClient.DescomponerSnapshot(value));

    private sealed class DecodeFake(PassportDecodeQrCodeResponse decoded):IPassportQrClient
    {
        public Task<PassportDecodeQrCodeResponse> DecodeQrCodeAsync(PassportDecodeQrCodeRequest req,CancellationToken ct=default)
        {Assert.Equal(Customer,req.CustomerId);Assert.Equal("synthetic EMV payload",req.QrCodeData);return Task.FromResult(decoded);}
        public Task<PassportQrCodeResponse> CreateQrCodeAsync(PassportCreateQrCodeRequest req,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<(PassportDecodeQrCodeResponse? Response,string? RawResponseJson)> DecodeQrCodeWithRawCaptureAsync(PassportDecodeQrCodeRequest req,CancellationToken ct=default)=>throw new NotSupportedException();
    }
}
