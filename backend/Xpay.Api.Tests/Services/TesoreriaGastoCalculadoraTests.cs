using Xpay.Api.DTOs;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class TesoreriaGastoCalculadoraTests
{
    private static TesoreriaGastoCalculoRequest Gasto(params TesoreriaGastoLineaRequest[] lineas) => new() { Lineas = lineas };
    private static TesoreriaGastoLineaRequest Linea(decimal baseImporte = 100m, decimal impuestos = 19m, decimal retenciones = 4m) =>
        new() { Concepto = "  Servicio de soporte  ", Base = baseImporte, Impuestos = impuestos, Retenciones = retenciones };

    [Fact]
    public void Multiples_lineas_conservan_retenciones_y_separan_neto_de_reserva_bruta()
    {
        var resultado = TesoreriaGastoCalculadora.Calcular(Gasto(Linea(), Linea(50m, 0m, 2m)));

        Assert.Equal("COP", resultado.Moneda);
        Assert.Equal(150m, resultado.TotalBase);
        Assert.Equal(19m, resultado.TotalImpuestos);
        Assert.Equal(6m, resultado.TotalRetenciones);
        Assert.Equal(163m, resultado.NetoProveedor);
        Assert.Equal(169m, resultado.ReservaBruta);
        Assert.Equal(resultado.NetoProveedor + resultado.TotalRetenciones, resultado.ReservaBruta);
        Assert.Equal("Servicio de soporte", resultado.Lineas[0].Concepto);
        Assert.Equal(119m, resultado.Lineas[0].Bruto);
        Assert.Equal(115m, resultado.Lineas[0].Neto);
    }

    [Fact]
    public void No_infiere_tasas_y_preserva_importes_explicitos_al_centavo()
    {
        var resultado = TesoreriaGastoCalculadora.Calcular(Gasto(Linea(0.01m, 0.02m, 0.01m)));
        Assert.Equal(0.02m, resultado.NetoProveedor);
        Assert.Equal(0.03m, resultado.ReservaBruta);
        Assert.Equal(0.02m, resultado.TotalImpuestos);
    }

    [Fact]
    public void Modificar_request_despues_del_calculo_no_altera_resultado()
    {
        var linea = Linea();
        var request = Gasto(linea);
        var resultado = TesoreriaGastoCalculadora.Calcular(request);
        linea.Base = 500m;
        request.Lineas = [];
        Assert.Equal(100m, resultado.Lineas.Single().Base);
        Assert.Equal(119m, resultado.ReservaBruta);
    }

    [Fact]
    public void Admite_limite_DECIMAL_18_2_sin_convertir_a_punto_flotante()
    {
        var resultado = TesoreriaGastoCalculadora.Calcular(Gasto(Linea(TesoreriaGastoCalculadora.ImporteMaximo, 0m, 0m)));
        Assert.Equal(TesoreriaGastoCalculadora.ImporteMaximo, resultado.NetoProveedor);
        Assert.Equal(TesoreriaGastoCalculadora.ImporteMaximo, resultado.ReservaBruta);
    }

    [Theory]
    [InlineData("100.001", "0", "0")]
    [InlineData("100", "0.001", "0")]
    [InlineData("100", "0", "0.001")]
    [InlineData("-1", "0", "0")]
    [InlineData("0", "1", "0")]
    [InlineData("100", "-1", "0")]
    [InlineData("100", "0", "-1")]
    [InlineData("10000000000000000", "0", "0")]
    public void Importes_invalidos_se_rechazan_sin_redondear(string baseImporte, string impuestos, string retenciones)
    {
        decimal Parse(string value) => decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Throws<ArgumentException>(() => TesoreriaGastoCalculadora.Calcular(Gasto(Linea(Parse(baseImporte), Parse(impuestos), Parse(retenciones)))));
    }

    [Fact]
    public void Retencion_no_puede_superar_bruto_de_su_linea_aunque_total_otras_lineas_lo_cubra()
    {
        Assert.Throws<ArgumentException>(() => TesoreriaGastoCalculadora.Calcular(Gasto(Linea(10m, 0m, 11m), Linea(100m, 0m, 0m))));
    }

    [Fact]
    public void Neto_total_cero_no_prepara_pago_bancario()
    {
        Assert.Throws<ArgumentException>(() => TesoreriaGastoCalculadora.Calcular(Gasto(Linea(10m, 0m, 10m))));
    }

    [Fact]
    public void Linea_con_neto_cero_se_conserva_si_existe_neto_total_positivo()
    {
        var resultado = TesoreriaGastoCalculadora.Calcular(Gasto(Linea(10m, 0m, 10m), Linea(1m, 0m, 0m)));
        Assert.Equal(1m, resultado.NetoProveedor);
        Assert.Equal(11m, resultado.ReservaBruta);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Exceso_total_bruto_se_rechaza_aunque_neto_cumpla_limite(bool excesoEnUnaLinea)
    {
        var maximo = TesoreriaGastoCalculadora.ImporteMaximo;
        var request = excesoEnUnaLinea ? Gasto(Linea(maximo, 0.01m, 1m)) : Gasto(Linea(maximo, 0m, 1m), Linea(0.01m, 0m, 0m));
        Assert.Throws<ArgumentException>(() => TesoreriaGastoCalculadora.Calcular(request));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Servicio\nOtro concepto")]
    public void Concepto_ausente_o_con_controles_se_rechaza(string? concepto)
    {
        var linea = Linea(); linea.Concepto = concepto!;
        Assert.Throws<ArgumentException>(() => TesoreriaGastoCalculadora.Calcular(Gasto(linea)));
    }

    [Fact]
    public void Concepto_y_numero_de_lineas_tienen_limites()
    {
        var linea = Linea(); linea.Concepto = new string('x', TesoreriaGastoCalculadora.MaximoConcepto + 1);
        Assert.Throws<ArgumentException>(() => TesoreriaGastoCalculadora.Calcular(Gasto(linea)));
        Assert.Throws<ArgumentException>(() => TesoreriaGastoCalculadora.Calcular(Gasto(Enumerable.Range(0, 101).Select(_ => Linea()).ToArray())));
        Assert.Equal(100, TesoreriaGastoCalculadora.Calcular(Gasto(Enumerable.Range(0, 100).Select(_ => Linea()).ToArray())).Lineas.Count);
    }

    [Fact]
    public void Lista_ausente_vacia_o_linea_nula_se_rechaza()
    {
        Assert.Throws<ArgumentNullException>(() => TesoreriaGastoCalculadora.Calcular(null!));
        Assert.Throws<ArgumentException>(() => TesoreriaGastoCalculadora.Calcular(new()));
        Assert.Throws<ArgumentException>(() => TesoreriaGastoCalculadora.Calcular(Gasto()));
        Assert.Throws<ArgumentException>(() => TesoreriaGastoCalculadora.Calcular(Gasto(null!)));
    }
}
