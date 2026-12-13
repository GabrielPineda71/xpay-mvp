using System.Text.Json;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class BrebLlaveAutomaticaResolverTests
{
    private static readonly DateTime Now=new(2026,12,13,12,0,0,DateTimeKind.Utc);
    private static PassportResolveKeyResponse Full(string type,string value)=>new(){Id="synthetic-resolution",CustomerId="synthetic-customer",
        ExpiresAt=Now.AddMinutes(30).ToString("O"),Key=new(){KeyType=type,KeyValue=value},
        Owner=new(){FirstName="SYNTHETIC BENEFICIARY",IdentificationNumber="synthetic-id",IdentificationType="CC"},
        Participant=new(){Name="SYNTHETIC BANK"},Account=new(){AccountType="SAVINGS",AccountNumber="0000012345678"}};
    private static Xpay.Api.Models.PassportBrebDestinoOperacion Build(PassportResolveKeyResponse r,string value)=>
        BrebDestinoOperacionResolver.ConstruirAutomatico(r,value,"synthetic-customer",1,2,"USUARIO",null,123.45m,Now);

    [Theory]
    [InlineData("3001234567")] [InlineData("0012345678")] [InlineData("0000012345")]
    [InlineData("@SYNTHETIC01")] [InlineData("Persona+alias@Example.test")] [InlineData("+573001234567")]
    public void El_valor_para_consulta_solo_recorta_bordes_y_conserva_ceros_y_caracteres(string value)
        =>Assert.Equal(value,BrebDestinoOperacionResolver.NormalizarValorAutomatico(" "+value+" "));

    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData(" ")] [InlineData("300 1234567")]
    [InlineData("3001234567\nother")] [InlineData("abc\0def")] [InlineData("\u200b3001234567")]
    public void Entrada_ambigua_por_caracteres_o_vacia_no_se_consulta(string? value)
        =>Assert.Throws<InvalidOperationException>(()=>BrebDestinoOperacionResolver.NormalizarValorAutomatico(value));

    [Fact]
    public void Valor_excesivo_no_se_consulta()=>Assert.Throws<InvalidOperationException>(()=>BrebDestinoOperacionResolver.NormalizarValorAutomatico(new string('a',201)));

    [Theory]
    [InlineData("PHONE","3001234567")] [InlineData("ID","3001234567")]
    [InlineData("BCODE","0012345678")] [InlineData("ID","0012345678")]
    [InlineData("EMAIL","persona@example.test")] [InlineData("ALPHA","@SYNTHETIC01")]
    public void Usa_tipo_confirmado_por_proveedor_sin_inferir_tipo_por_cifras(string type,string value)
    {
        var d=Build(Full(type,value),value);
        Assert.Equal(type,d.KeyType);Assert.Equal(BrebKeyValue.ComputeHash(value),d.KeyValueHash);
        Assert.Equal(123.45m,d.Monto);Assert.Equal("synthetic-resolution",d.PassportResolutionId);
        Assert.Null(d.FechaConsumo);Assert.Equal(Now.AddMinutes(5),d.FechaExpiracion);
        Assert.Contains("***",d.TitularNombreMasked);
        var json=JsonSerializer.Serialize(BrebDestinoOperacionResolver.Response(d));
        Assert.DoesNotContain(value,json);Assert.DoesNotContain("synthetic-resolution",json);Assert.DoesNotContain("synthetic-id",json);
    }

    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData("0")] [InlineData("999")] [InlineData("MOBILE")] [InlineData("UNKNOWN")]
    public void Tipo_ausente_o_no_reconocido_no_crea_destino(string? type)
    {var r=Full("PHONE","3001234567");r.Key!.KeyType=type;Assert.Throws<InvalidOperationException>(()=>Build(r,"3001234567"));}

    [Theory]
    [InlineData("key")] [InlineData("otherValue")] [InlineData("zeroes")]
    [InlineData("owner")] [InlineData("name")] [InlineData("bank")] [InlineData("account")]
    [InlineData("customer")] [InlineData("missingCustomer")] [InlineData("expired")]
    public void No_confirma_respuesta_incompleta_ni_destino_que_cambia_el_valor(string bad)
    {
        var value="0012345678";var r=Full("BCODE",value);
        switch(bad){case"key":r.Key=null;break;case"otherValue":r.Key!.KeyValue="0012345679";break;
            case"zeroes":r.Key!.KeyValue="12345678";break;case"owner":r.Owner=null;break;case"name":r.Owner!.FirstName="";break;
            case"bank":r.Participant=null;break;case"account":r.Account=null;break;case"customer":r.CustomerId="other";break;case"missingCustomer":r.CustomerId=null;break;
            case"expired":r.ExpiresAt=Now.ToString("O");break;}
        Assert.Throws<InvalidOperationException>(()=>Build(r,value));
    }

    [Fact]
    public void Cliente_anterior_con_tipo_explicito_sigue_rechazando_tipo_distinto()
        =>Assert.Throws<InvalidOperationException>(()=>BrebDestinoOperacionResolver.Construir(Full("ID","3001234567"),PassportKeyType.PHONE,
            "3001234567","synthetic-customer",1,2,"USUARIO",null,100m,Now));
}
