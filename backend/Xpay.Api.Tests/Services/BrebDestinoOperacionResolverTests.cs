using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Data;
using Xpay.Api.Tests.Common;
using Xpay.Api.Common;
using Xpay.Api.Controllers;
using Xpay.Api.DTOs;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Services;
using Xunit;
namespace Xpay.Api.Tests.Services;

public sealed class BrebDestinoOperacionResolverTests
{
    private static readonly DateTime Now=new(2026,12,7,12,0,0,DateTimeKind.Utc);
    private const string Key="3001234567";
    private static PassportResolveKeyResponse Full()=>new(){Id="synthetic-resolution-123",CustomerId="synthetic-customer",
        ExpiresAt=Now.AddMinutes(30).ToString("O"),Key=new(){KeyType="PHONE",KeyValue=Key},
        Owner=new(){FirstName="Synthetic",IdentificationNumber="12345678901",IdentificationType="CC"},
        Account=new(){AccountNumber="000999999000",AccountType="SAVINGS"},Participant=new(){Name="Synthetic Bank"}};
    [Theory]
    [InlineData("0",Key)] [InlineData("999",Key)] [InlineData("PHONE","abc")] [InlineData("EMAIL","a@@b")]
    [InlineData("ALPHA","@a")] [InlineData("ALPHA","@abc!567")] [InlineData("ID","1.23")] [InlineData("BCODE","<invalid>")]
    public void No_consulta_tipos_numericos_o_valores_malformados(string type,string value)
        =>Assert.Throws<InvalidOperationException>(()=>BrebDestinoOperacionResolver.Normalizar(type,value));
    [Theory]
    [InlineData(null)] [InlineData("false")] [InlineData("TRUE")] [InlineData(" true ")]
    public async Task Flag_cerrado_rechaza_antes_de_SQL_y_Passport(string? flag)
    {
        var cfg=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{[BrebEnvioService.Flag]=flag}).Build();
        await using var db=new XpayDbContext(new DbContextOptionsBuilder<XpayDbContext>().Options);
        var client=new FakePassportPaymentClient();var keyClient=new BrebDestinoOperacionKeyFake();
        var env=AmbienteXpayTests.Ambiente("Production");var control=new ControlOperacionesFinancieras(cfg,env);
        var payments=new BrebPaymentService(db,client,cfg,NullLogger<BrebPaymentService>.Instance,control);
        var service=new BrebEnvioService(db,keyClient,payments,new ComercioScopeService(db,NullLogger<ComercioScopeService>.Instance),cfg,env,
            control,TimeProvider.System,new RequisitoContactosVerificados(cfg,[]));
        Assert.False(service.Habilitado);
        await Assert.ThrowsAsync<BrebEnviosNoDisponiblesException>(()=>service.PrepararAsync(1,null,new(){KeyType="PHONE",KeyValue=Key,Monto=5000}));
        Assert.Empty(client.PaymentIdsConsultados);
    }
    [Fact]
    public void EF_no_usa_OUTPUT_incompatible_con_trigger_de_consumo()
    {
        using var db=new XpayDbContext(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer("Server=127.0.0.1;Database=synthetic-no-connection;User Id=synthetic;Password=unused").Options);
        var destination=db.Model.FindEntityType(typeof(Xpay.Api.Models.PassportBrebDestinoOperacion))!;
        Assert.False(destination.IsSqlOutputClauseUsed());
        var withdrawal=db.Model.FindEntityType(typeof(Xpay.Api.Models.PassportBrebRetiro))!;
        Assert.True(withdrawal.FindProperty("IdBrebLlave")!.IsNullable);
        Assert.True(withdrawal.FindProperty("IdDestinoOperacion")!.IsNullable);
    }
    [Fact]
    public void Una_llave_de_tercero_es_destino_valido_no_se_exige_identidad_del_emisor()
    {
        var d=BrebDestinoOperacionResolver.Construir(Full(),PassportKeyType.PHONE,Key,"synthetic-customer",1,2,"USUARIO",null,5000m,Now);
        Assert.Equal(1,d.IdUsuarioActor);Assert.Equal(2,d.IdWallet);Assert.Equal(5000m,d.Monto);
        Assert.Equal(Now.AddMinutes(5),d.FechaExpiracion);Assert.Null(d.FechaConsumo);
        var json=JsonSerializer.Serialize(BrebDestinoOperacionResolver.Response(d));
        Assert.DoesNotContain(Key,json);Assert.DoesNotContain("12345678901",json);Assert.DoesNotContain("000999999000",json);
        Assert.DoesNotContain("synthetic-resolution",json);Assert.DoesNotContain("synthetic-customer",json);
        Assert.Contains("Synthetic ***",json);Assert.Contains("Synthetic Bank",json);
    }
    [Fact]
    public void Mascara_el_nombre_aun_si_el_proveedor_usa_saltos_de_linea()
    {
        var r=Full();r.Owner!.FirstName="Synthetic\nPrivateSurname";
        var d=BrebDestinoOperacionResolver.Construir(r,PassportKeyType.PHONE,Key,"synthetic-customer",1,2,"USUARIO",null,100m,Now);
        Assert.Equal("Synthetic ***",d.TitularNombreMasked);
    }
    [Fact]
    public void Respeta_el_vencimiento_mas_corto_del_proveedor()
    {
        var r=Full();r.ExpiresAt=Now.AddSeconds(30).ToString("O");
        Assert.Equal(Now.AddSeconds(30),BrebDestinoOperacionResolver.Construir(r,PassportKeyType.PHONE,Key,"synthetic-customer",1,2,"USUARIO",null,5000m,Now).FechaExpiracion);
    }
    [Theory]
    [InlineData("expired")] [InlineData("date")] [InlineData("owner")] [InlineData("name")] [InlineData("ownerId")]
    [InlineData("bank")] [InlineData("account")] [InlineData("accountType")] [InlineData("key")]
    [InlineData("otherKey")] [InlineData("otherType")] [InlineData("customer")]
    public void Respuesta_incompleta_o_contradictoria_no_es_confirmable(string bad)
    {
        var r=Full();switch(bad){case"expired":r.ExpiresAt=Now.ToString("O");break;case"date":r.ExpiresAt="invalid";break;
            case"owner":r.Owner=null;break;case"name":r.Owner!.FirstName="";break;case"ownerId":r.Owner!.IdentificationNumber="";break;
            case"bank":r.Participant!.Name="";break;case"account":r.Account!.AccountNumber="";break;case"accountType":r.Account!.AccountType="";break;
            case"key":r.Key=null;break;case"otherKey":r.Key!.KeyValue="3009999999";break;case"otherType":r.Key!.KeyType="ID";break;case"customer":r.CustomerId="other";break;}
        Assert.Throws<InvalidOperationException>(()=>BrebDestinoOperacionResolver.Construir(r,PassportKeyType.PHONE,Key,"synthetic-customer",1,2,"USUARIO",null,5000m,Now));
    }
    [Fact]
    public void La_intencion_firma_destino_actor_wallet_contexto_y_monto()
    {
        var id=Guid.NewGuid();var hash=BrebEnvioService.Hash(1,2,null,id,5000);
        Assert.Equal(hash,BrebEnvioService.Hash(1,2,null,id,5000.00m));
        Assert.NotEqual(hash,BrebEnvioService.Hash(1,2,null,Guid.NewGuid(),5000));
        Assert.NotEqual(hash,BrebEnvioService.Hash(2,2,null,id,5000));Assert.NotEqual(hash,BrebEnvioService.Hash(1,3,null,id,5000));
        Assert.NotEqual(hash,BrebEnvioService.Hash(1,2,9,id,5000));Assert.NotEqual(hash,BrebEnvioService.Hash(1,2,null,id,5001));
    }
    [Fact]
    public void El_confirmador_no_acepta_destino_o_Passport_arbitrarios()
    {
        Assert.Equal(new[]{"IdPreparacion","Pin"},typeof(ConfirmarEnvioBrebRequest).GetProperties().Select(x=>x.Name).Order().ToArray());
        Assert.Equal(("210101","210204"),BrebPaymentService.CodigosLedger("USUARIO"));
        Assert.Equal(("210202","210203"),BrebPaymentService.CodigosLedger("COMERCIO"));
        Assert.Throws<InvalidOperationException>(()=>BrebPaymentService.CodigosLedger("ADMIN"));
        Assert.Equal(("210101","210204"),BrebPaymentService.CodigosLedger(new Xpay.Api.Models.PassportBrebRetiro{TipoSujeto="COMERCIO"}));
        Assert.Equal(("210202","210203"),BrebPaymentService.CodigosLedger(new Xpay.Api.Models.PassportBrebRetiro{TipoSujeto="COMERCIO",IdDestinoOperacion=Guid.NewGuid()}));
    }
    [Theory]
    [InlineData(nameof(BrebEnviosController.ConfirmarUsuario),true)]
    [InlineData(nameof(BrebEnviosController.ConfirmarComercio),false)]
    public void Confirmacion_personal_y_comercio_conservan_fronteras_distintas_y_PIN(string name,bool personal)
    {
        var method=typeof(BrebEnviosController).GetMethod(name)!;
        Assert.NotNull(method.GetCustomAttribute<OperacionFinancieraAttribute>());Assert.NotNull(method.GetCustomAttribute<RequierePinTransaccionalAttribute>());
        var auth=method.GetCustomAttributes<AuthorizeAttribute>().ToArray();
        Assert.Equal(personal,auth.Any(x=>x.Policy=="KycAprobado"));
        Assert.Equal(!personal,auth.Any(x=>x.Roles=="COMERCIO"));
        Assert.Equal(personal,method.GetCustomAttribute<RequiereContactosVerificadosAttribute>() is not null);
        Assert.Null(method.GetCustomAttribute<AllowAnonymousAttribute>());
    }
    [Fact]
    public void Configuracion_y_nuevas_actions_comercio_no_abren_actions_personales()
    {
        Assert.True(AccesoNegocioScopeFilter.EsSeguridadPropia(typeof(BrebEnviosController),nameof(BrebEnviosController.Configuracion),"GET"));
        Assert.Equal("COMERCIO",AccesoNegocioScopeFilter.TipoAccion(typeof(BrebEnviosController),nameof(BrebEnviosController.PrepararComercio),"POST"));
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(BrebEnviosController),nameof(BrebEnviosController.PrepararUsuario),"POST"));
        Assert.Null(AccesoNegocioScopeFilter.TipoAccion(typeof(BrebEnviosController),nameof(BrebEnviosController.ConfirmarComercio),"GET"));
    }
}
