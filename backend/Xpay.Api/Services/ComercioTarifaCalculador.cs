using Xpay.Api.DTOs;

namespace Xpay.Api.Services;

public static class ComercioTarifaCalculador
{
    public const decimal Maximo = 9999999999999999.99m;
    public static decimal Redondear(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero);
    public static void Validar(ComercioTarifaFormula f)
    {
        if (f.TipoTarifa is not ("FIJO" or "PORCENTAJE" or "MIXTO")
            || f.ModoIva is not ("SIN_IVA" or "ADICIONAL" or "INCLUIDO"))
            throw new ArgumentException("Selecciona un tipo de tarifa y tratamiento de IVA válidos.");
        if (f.ValorFijo < 0 || f.ValorFijo > Maximo || decimal.Round(f.ValorFijo, 2) != f.ValorFijo
            || f.Porcentaje < 0 || f.Porcentaje > 100 || decimal.Round(f.Porcentaje, 4) != f.Porcentaje
            || f.PorcentajeIva < 0 || f.PorcentajeIva > 100 || decimal.Round(f.PorcentajeIva, 4) != f.PorcentajeIva)
            throw new ArgumentException("Usa valores no negativos, pesos con dos decimales y porcentajes de hasta 100 con cuatro decimales.");
        if (f.TipoTarifa == "FIJO" && f.Porcentaje != 0 || f.TipoTarifa == "PORCENTAJE" && f.ValorFijo != 0)
            throw new ArgumentException("El valor fijo o porcentaje no corresponde al tipo de tarifa elegido.");
        if (f.ModoIva == "SIN_IVA" && f.PorcentajeIva != 0 || f.ModoIva != "SIN_IVA" && f.PorcentajeIva <= 0)
            throw new ArgumentException("Registra la tarifa de IVA cuando aplica; sin IVA la tarifa debe ser cero.");
    }
    public static ComercioTarifaCalculo Calcular(decimal monto, ComercioTarifaFormula formula)
    {
        Validar(formula);
        if (monto <= 0 || monto > Maximo || decimal.Round(monto, 2) != monto)
            throw new ArgumentException("El monto cobrado debe ser positivo y tener máximo dos decimales.");
        // Decimal preserves currency precision; the percentage component rounds once.
        var configurado = formula.ValorFijo + Redondear(monto * formula.Porcentaje / 100m);
        decimal comision = configurado, iva = 0;
        if (formula.ModoIva == "ADICIONAL") iva = Redondear(comision * formula.PorcentajeIva / 100m);
        if (formula.ModoIva == "INCLUIDO")
        {
            comision = Redondear(configurado / (1m + formula.PorcentajeIva / 100m));
            iva = configurado - comision;
        }
        var total = comision + iva;
        if (total >= monto) throw new ArgumentException("La comisión y el IVA deben ser menores que el valor cobrado.");
        return new(monto, comision, iva, total, monto - total);
    }
}
