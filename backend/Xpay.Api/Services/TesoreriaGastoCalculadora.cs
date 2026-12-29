using Xpay.Api.DTOs;

namespace Xpay.Api.Services;

public static class TesoreriaGastoCalculadora
{
    public const decimal ImporteMaximo = 9_999_999_999_999_999.99m;
    public const int MaximoLineas = 100;
    public const int MaximoConcepto = 200;

    public static TesoreriaGastoCalculoResponse Calcular(TesoreriaGastoCalculoRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Lineas is null || request.Lineas.Count is < 1 or > MaximoLineas)
            throw new ArgumentException($"El gasto debe contener entre 1 y {MaximoLineas} líneas.");

        var calculadas = new List<TesoreriaGastoLineaCalculada>(request.Lineas.Count);
        decimal totalBase = 0m, impuestos = 0m, retenciones = 0m, bruto = 0m, neto = 0m;
        foreach (var linea in request.Lineas)
        {
            if (linea is null)
                throw new ArgumentException("Cada línea debe contener sus importes y concepto.");
            var concepto = linea.Concepto?.Trim();
            if (string.IsNullOrEmpty(concepto) || concepto.Length > MaximoConcepto || concepto.Any(char.IsControl))
                throw new ArgumentException($"Cada concepto debe contener entre 1 y {MaximoConcepto} caracteres sin controles.");
            ExigirImporte(linea.Base, "La base", positivo: true);
            ExigirImporte(linea.Impuestos, "Los impuestos");
            ExigirImporte(linea.Retenciones, "Las retenciones");
            var brutoLinea = Sumar(linea.Base, linea.Impuestos);
            if (linea.Retenciones > brutoLinea)
                throw new ArgumentException("Las retenciones de una línea no pueden superar su base más impuestos.");
            var netoLinea = brutoLinea - linea.Retenciones;
            calculadas.Add(new(concepto, linea.Base, linea.Impuestos, linea.Retenciones, brutoLinea, netoLinea));
            totalBase = Sumar(totalBase, linea.Base);
            impuestos = Sumar(impuestos, linea.Impuestos);
            retenciones = Sumar(retenciones, linea.Retenciones);
            bruto = Sumar(bruto, brutoLinea);
            neto = Sumar(neto, netoLinea);
        }
        if (neto <= 0m)
            throw new ArgumentException("El neto a pagar al proveedor debe ser mayor a cero.");

        // Keep the withholding obligation protected after paying the supplier.
        // No rounding or automatic tax percentage is applied to supplied amounts.
        return new("COP", calculadas.AsReadOnly(), totalBase, impuestos, retenciones, neto, bruto);
    }

    internal static bool EsImporteValido(decimal importe) =>
        importe >= 0m && importe <= ImporteMaximo && decimal.Round(importe, 2) == importe;

    internal static void ExigirImporte(decimal importe, string nombre, bool positivo = false)
    {
        if (!EsImporteValido(importe) || positivo && importe == 0m)
            throw new ArgumentException($"{nombre} debe ser {(positivo ? "mayor a cero" : "no negativo")}, tener máximo dos decimales y no superar el importe máximo admitido.");
    }

    private static decimal Sumar(decimal acumulado, decimal importe)
    {
        var suma = checked(acumulado + importe);
        if (suma > ImporteMaximo)
            throw new ArgumentException("El total del gasto supera el importe máximo admitido.");
        return suma;
    }
}
