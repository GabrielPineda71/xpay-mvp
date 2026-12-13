using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Disposable loopback SQL only. Passport lookup and payment are in-memory fakes.
[Collection("SqlIntegration")]
[Trait("Category","ContinuidadQaSql")]
public sealed class BrebLlaveAutomaticaSqlTests
{
    [Theory]
    [InlineData(false,PassportKeyType.PHONE,"3001234567")]
    [InlineData(false,PassportKeyType.ID,"3001234567")]
    [InlineData(false,PassportKeyType.BCODE,"0012345678")]
    [InlineData(false,PassportKeyType.ID,"0012345678")]
    [InlineData(true,PassportKeyType.PHONE,"3001234567")]
    [InlineData(true,PassportKeyType.ID,"3001234567")]
    [InlineData(true,PassportKeyType.BCODE,"0012345678")]
    [InlineData(true,PassportKeyType.ID,"0012345678")]
    public async Task Llave_numerica_personal_o_comercial_usa_tipo_devuelto_y_conserva_ceros_sin_reservar_dinero(bool merchant,PassportKeyType type,string value)
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=new BrebDestinoOperacionFixture(cs,merchant);await f.Start();if(merchant)await f.MakeTypedBusiness();
        f.Keys.AutomaticType=type;var before=await f.Photo();var p=await f.PrepareAuto(100m," "+value+" ");
        Assert.Equal(before,await f.Photo());Assert.Equal(1,f.Keys.Calls);Assert.Equal(1,f.Keys.AutomaticCalls);Assert.Equal(0,f.Keys.TypedCalls);
        Assert.Equal(value,f.Keys.LastAutomaticValue);Assert.Equal(type.ToString(),p.KeyType);
        Assert.Contains("***",p.TitularNombreMasked);Assert.Equal("BANCO SINTETICO",p.EntidadFinanciera);Assert.Equal(0,f.Payments.Core.Creates);
        await using var db=f.Open();var stored=await db.PassportBrebDestinosOperacion.SingleAsync(x=>x.IdDestinoOperacion==p.IdPreparacion);
        Assert.Equal(type.ToString(),stored.KeyType);Assert.Equal(BrebKeyValue.ComputeHash(value),stored.KeyValueHash);
        Assert.Null(stored.FechaConsumo);Assert.Equal(f.Wallet,stored.IdWallet);Assert.Equal(f.Merchant,stored.IdComercio);
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Confirmacion_con_PIN_y_misma_intencion_envia_solo_una_vez_usando_resolucion_ya_confirmada(bool merchant)
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=new BrebDestinoOperacionFixture(cs,merchant);await f.Start();if(merchant)await f.MakeTypedBusiness();
        f.Keys.AutomaticType=PassportKeyType.ID;var p=await f.PrepareAuto();var key=Guid.NewGuid();string resolution;
        await using(var db=f.Open())resolution=await db.PassportBrebDestinosOperacion.Where(x=>x.IdDestinoOperacion==p.IdPreparacion).Select(x=>x.PassportResolutionId).SingleAsync();
        var first=await f.Confirm(p.IdPreparacion,key,send:true);var replay=await f.Confirm(p.IdPreparacion,key,send:true);
        Assert.False(first.Replayed);Assert.True(replay.Replayed);Assert.Equal(first.Data.IdBrebRetiro,replay.Data.IdBrebRetiro);
        Assert.Equal(1,f.Keys.Calls);Assert.Equal(1,f.Payments.Core.Creates);
        var sent=Assert.Single(f.Payments.Requests);Assert.Equal(resolution,sent.ResolutionId);Assert.Equal("100.00",sent.Amount.Value);
        Assert.Equal((900m,100m,1,1,1),await f.Photo());
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task PIN_incorrecto_no_entrega_capacidad_de_confirmacion_ni_mueve_saldo(bool merchant)
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=new BrebDestinoOperacionFixture(cs,merchant);await f.Start();if(merchant)await f.MakeTypedBusiness();
        await f.PrepareAuto();await using var db=f.Open();var proof=await PruebaPinTransaccional.AutenticarAsync(db,f.Actor,"837291");
        Assert.Equal(ResultadoPin.Incorrecto,proof.Verificacion.Resultado);Assert.Null(proof.Prueba);
        Assert.Equal((1000m,0m,0,0,0),await f.Photo());Assert.Equal(0,f.Payments.Core.Creates);
    }

    [Theory]
    [InlineData(false,"type")] [InlineData(true,"type")]
    [InlineData(false,"value")] [InlineData(true,"value")]
    [InlineData(false,"missingCustomer")] [InlineData(true,"missingCustomer")]
    public async Task Respuesta_incompleta_o_incoherente_no_guarda_destino_ni_busca_otro_tipo(bool merchant,string bad)
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=new BrebDestinoOperacionFixture(cs,merchant);await f.Start();if(merchant)await f.MakeTypedBusiness();
        f.Keys.Alter=r=>{if(bad=="type")r.Key!.KeyType=null;else if(bad=="missingCustomer")r.CustomerId=null;else r.Key!.KeyValue="3009999999";return r;};
        await Assert.ThrowsAsync<InvalidOperationException>(()=>f.PrepareAuto());
        Assert.Equal(1,f.Keys.Calls);Assert.Equal(1,f.Keys.AutomaticCalls);Assert.Equal(0,f.Keys.TypedCalls);
        Assert.Equal((1000m,0m,0,0,0),await f.Photo());Assert.Equal(0,f.Payments.Core.Creates);
        await using var db=f.Open();Assert.False(await db.PassportBrebDestinosOperacion.AnyAsync(x=>x.IdUsuarioActor==f.Actor));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Resolucion_automatica_vencida_no_se_reconsulta_ni_se_confirma(bool merchant)
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=new BrebDestinoOperacionFixture(cs,merchant);await f.Start();if(merchant)await f.MakeTypedBusiness();
        var p=await f.PrepareAuto();f.Clock.Advance(TimeSpan.FromMinutes(6));
        await Assert.ThrowsAsync<BrebPaymentRequestBuilder.ResolutionExpiradaException>(()=>f.Confirm(p.IdPreparacion,Guid.NewGuid()));
        Assert.Equal(1,f.Keys.Calls);Assert.Equal((1000m,0m,0,0,0),await f.Photo());Assert.Equal(0,f.Payments.Core.Creates);
    }
}
