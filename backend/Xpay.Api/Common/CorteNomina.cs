namespace Xpay.Api.Common;

// Cada fecha de pago cierra el período anterior: ese día ya pertenece al
// siguiente corte. El día configurado se conserva para identificar su cupo;
// la fecha real se ajusta al último día de los meses cortos.
public static class CorteNomina
{
    public sealed record Resultado(int IndiceCorte, DateOnly FechaPago,
        DateOnly InicioPeriodo, DateOnly FinPeriodo, bool EsDiaPago);

    public static Resultado Resolver(DateOnly hoy, IReadOnlyList<int> diasPago)
    {
        if (diasPago.Count == 0 || diasPago.Any(d => d is < 1 or > 31))
            throw new InvalidOperationException("El empleado no tiene cortes de pago válidos.");
        var mes = new DateOnly(hoy.Year, hoy.Month, 1);
        var fechas = new List<(int Indice, DateOnly Fecha)>();
        foreach (var desplazamiento in new[] { -1, 0, 1 })
        {
            var baseMes = mes.AddMonths(desplazamiento);
            var delMes = diasPago.Select((dia, indice) => (Indice: indice,
                Fecha: new DateOnly(baseMes.Year, baseMes.Month,
                    Math.Min(dia, DateTime.DaysInMonth(baseMes.Year, baseMes.Month))))).ToList();
            if (delMes.Select(x => x.Fecha).Distinct().Count() != delMes.Count)
                throw new InvalidOperationException("Los cortes de pago coinciden en el calendario. XPAY debe revisar la configuración.");
            fechas.AddRange(delMes);
        }
        var siguiente = fechas.Where(x => x.Fecha > hoy).OrderBy(x => x.Fecha).First();
        var anterior = fechas.Where(x => x.Fecha < siguiente.Fecha).Max(x => x.Fecha);
        return new(siguiente.Indice, siguiente.Fecha, anterior, siguiente.Fecha.AddDays(-1),
            fechas.Any(x => x.Fecha == hoy));
    }
}
