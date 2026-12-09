using System.Text.Json;
using Xpay.Api.DTOs;
using Xpay.Api.Data;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class ComercioTarifaCalculadorTests
{
    [Theory]
    [InlineData("FIJO",100,0,"SIN_IVA",0,100,0,100,4900)]
    [InlineData("PORCENTAJE",0,2,"SIN_IVA",0,100,0,100,4900)]
    [InlineData("MIXTO",100,2,"SIN_IVA",0,200,0,200,4800)]
    [InlineData("FIJO",100,0,"ADICIONAL",19,100,19,119,4881)]
    [InlineData("PORCENTAJE",0,2,"ADICIONAL",19,100,19,119,4881)]
    [InlineData("MIXTO",100,2,"ADICIONAL",19,200,38,238,4762)]
    [InlineData("FIJO",119,0,"INCLUIDO",19,100,19,119,4881)]
    [InlineData("MIXTO",138,2,"INCLUIDO",19,200,38,238,4762)]
    [InlineData("FIJO",0,0,"SIN_IVA",0,0,0,0,5000)]
    public void Formulas_separan_comision_IVA_y_neto(string tipo,decimal fijo,decimal pct,string modo,decimal iva,
        decimal comision,decimal impuesto,decimal descuento,decimal neto)
    {
        var r=ComercioTarifaCalculador.Calcular(5000,new(tipo,fijo,pct,modo,iva));
        Assert.Equal(new ComercioTarifaCalculo(5000,comision,impuesto,descuento,neto),r);
        Assert.Equal(r.MontoBruto,r.Neto+r.Comision+r.ValorIva);
    }
    [Fact]
    public void Mitad_de_centavo_redondea_alejando_de_cero_y_no_redondea_dos_veces()
    {
        var r=ComercioTarifaCalculador.Calcular(5000,new("MIXTO",0.01m,0.0001m,"SIN_IVA",0));
        Assert.Equal(0.02m,r.Comision);Assert.Equal(4999.98m,r.Neto);
        var impuesto=ComercioTarifaCalculador.Calcular(5000,new("FIJO",0.05m,0,"ADICIONAL",10));
        Assert.Equal(0.01m,impuesto.ValorIva);
    }
    [Fact]
    public void IVA_incluido_preserva_total_configurado_al_separar_base()
    {
        var r=ComercioTarifaCalculador.Calcular(5000,new("FIJO",100m,0,"INCLUIDO",19));
        Assert.Equal(84.03m,r.Comision);Assert.Equal(15.97m,r.ValorIva);Assert.Equal(100m,r.TotalDescuento);
    }
    [Fact]
    public void IVA_incluido_no_redondea_previamente_el_cociente_a_seis_decimales()
    {
        var r=ComercioTarifaCalculador.Calcular(5000,new("FIJO",0.02m,0,"INCLUIDO",33.3334m));
        Assert.Equal(0.01m,r.Comision);Assert.Equal(0.01m,r.ValorIva);Assert.Equal(0.02m,r.TotalDescuento);
    }
    public static IEnumerable<object[]> Invalidas()
    {
        yield return [new ComercioTarifaFormula("OTRO",0,0,"SIN_IVA",0)];
        yield return [new ComercioTarifaFormula("FIJO",1,1,"SIN_IVA",0)];
        yield return [new ComercioTarifaFormula("PORCENTAJE",1,1,"SIN_IVA",0)];
        yield return [new ComercioTarifaFormula("FIJO",-1,0,"SIN_IVA",0)];
        yield return [new ComercioTarifaFormula("FIJO",0.001m,0,"SIN_IVA",0)];
        yield return [new ComercioTarifaFormula("MIXTO",1,0.00001m,"SIN_IVA",0)];
        yield return [new ComercioTarifaFormula("MIXTO",0,-1,"SIN_IVA",0)];
        yield return [new ComercioTarifaFormula("MIXTO",0,100.0001m,"SIN_IVA",0)];
        yield return [new ComercioTarifaFormula("FIJO",1,0,"ADICIONAL",0)];
        yield return [new ComercioTarifaFormula("FIJO",1,0,"SIN_IVA",19)];
        yield return [new ComercioTarifaFormula("FIJO",1,0,"INCLUIDO",100.0001m)];
        yield return [new ComercioTarifaFormula("FIJO",1,0,"ADICIONAL",0.00001m)];
        yield return [new ComercioTarifaFormula("FIJO",1,0,"OTRO",19)];
        yield return [new ComercioTarifaFormula("FIJO",ComercioTarifaCalculador.Maximo+0.01m,0,"SIN_IVA",0)];
        yield return [new ComercioTarifaFormula("FIJO ",1,0,"SIN_IVA",0)];
    }
    [Theory,MemberData(nameof(Invalidas))]
    public void Configuracion_invalida_no_se_convierte_silenciosamente(ComercioTarifaFormula f)
        => Assert.Throws<ArgumentException>(()=>ComercioTarifaCalculador.Calcular(5000,f));
    [Theory]
    [InlineData(0)] [InlineData(-1)] [InlineData(0.001)]
    public void Monto_invalido_se_rechaza(decimal monto)
        => Assert.Throws<ArgumentException>(()=>ComercioTarifaCalculador.Calcular(monto,new("FIJO",0,0,"SIN_IVA",0)));
    [Theory]
    [InlineData(5000,0,"SIN_IVA")] [InlineData(5001,0,"SIN_IVA")]
    [InlineData(3000,100,"ADICIONAL")]
    public void Nunca_admite_descuento_que_agote_o_supere_el_cobro(decimal fijo,decimal iva,string modo)
        => Assert.Throws<ArgumentException>(()=>ComercioTarifaCalculador.Calcular(5000,new("FIJO",fijo,0,modo,iva)));
    [Fact]
    public void Snapshot_es_independiente_de_configuracion_posterior_y_no_cobra_a_legado()
    {
        var r=ComercioTarifaService.CrearAplicacion(new(12,"GENERAL",new("FIJO",100,0,"ADICIONAL",19)),5000,1);
        Assert.Equal(12,r.IdVersion);Assert.Equal(100m,r.Comision);Assert.Equal(4881m,r.Neto);
        Assert.Throws<ArgumentException>(()=>ComercioTarifaService.CrearAplicacion(new(null,"LEGADO",new("FIJO",100,0,"SIN_IVA",0)),5000,1));
        var previo=ComercioTarifaService.CrearAplicacion(new(null,"LEGADO",new("FIJO",0,0,"SIN_IVA",0)),5000,idPago:3);
        Assert.Equal(5000m,previo.Neto);Assert.Equal(0,previo.TotalDescuento);
    }
    [Fact]
    public void JSON_no_inventa_tarifa_cero_por_campos_omitidos()
        => Assert.Throws<JsonException>(()=>JsonSerializer.Deserialize<GuardarComercioTarifaRequest>("{}"));
    [Fact]
    public void EF_rechaza_reescribir_formula_historica_y_snapshot_guardado()
    {
        using var db=new XpayDbContext(new DbContextOptionsBuilder<XpayDbContext>()
            .UseSqlServer("Server=127.0.0.1;Database=synthetic_metadata_only;Integrated Security=true;TrustServerCertificate=true").Options);
        var version=db.Model.FindEntityType(typeof(ComercioTarifaVersion))!;
        var snapshot=db.Model.FindEntityType(typeof(PasarelaTarifaAplicada))!;
        foreach(var property in version.GetProperties().Where(p=>p.Name!=nameof(ComercioTarifaVersion.VigenteHastaUtc)))
            Assert.Equal(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Throw,property.GetAfterSaveBehavior());
        foreach(var property in snapshot.GetProperties().Where(p=>p.Name!=nameof(PasarelaTarifaAplicada.IdPago)))
            Assert.Equal(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Throw,property.GetAfterSaveBehavior());
    }
}
