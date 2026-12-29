using Xpay.Api.DTOs;

namespace Xpay.Api.Services;

// Pure, fail-closed monetary policy. It cannot verify reconciliation evidence,
// protect against concurrent writes or authorize a payment by itself. Production
// sending remains blocked until those services and the shared account lock exist.
public static class TesoreriaDisponibilidadPolitica
{
    public static readonly TimeSpan VigenciaMaximaConciliacion = TimeSpan.FromMinutes(5);

    public static TesoreriaDisponibilidadResultado Evaluar(TesoreriaFondosSnapshot snapshot, DateTimeOffset ahoraUtc)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        TesoreriaDisponibilidadResultado Bloqueo(string motivo) => new(false, null, motivo, snapshot.Version);
        if (snapshot.Version < 0) return Bloqueo("VERSION_INVALIDA");
        if (!snapshot.ConciliacionVerificada) return Bloqueo("CONCILIACION_NO_VERIFICADA");
        if (!snapshot.CoberturaCompletaVerificada) return Bloqueo("COBERTURA_NO_VERIFICADA");
        if (!snapshot.FondosPropiosAutorizadosVerificados) return Bloqueo("FONDOS_PROPIOS_NO_AUTORIZADOS");
        if (!string.Equals(snapshot.Moneda, "COP", StringComparison.Ordinal)) return Bloqueo("MONEDA_NO_ADMITIDA");
        if (snapshot.ConciliadaEnUtc is not { } fecha || fecha > ahoraUtc
            || ahoraUtc - fecha > VigenciaMaximaConciliacion)
            return Bloqueo("CONCILIACION_NO_VIGENTE");
        if (snapshot.SaldoBancarioConciliado is not { } banco
            || snapshot.FondosPropiosAutorizados is not { } propios
            || snapshot.ObligacionesProtegidas is not { } obligaciones
            || snapshot.ReservasGastosBrutas is not { } reservas
            || snapshot.RetencionesProtegidas is not { } retenciones)
            return Bloqueo("IMPORTES_DESCONOCIDOS");
        if (!new[] { banco, propios, obligaciones, reservas, retenciones }.All(TesoreriaGastoCalculadora.EsImporteValido))
            return Bloqueo("IMPORTES_INVALIDOS");

        // Both caps apply. The bank residual is never evidence of ownership.
        // Client/merchant available, retained, transit and contingency balances,
        // unassigned receipts and other obligations must be covered exactly once
        // by the reconciler in ObligacionesProtegidas before setting its flag.
        var liquidezLibre = banco - obligaciones - reservas - retenciones;
        var presupuestoLibre = propios - reservas - retenciones;
        if (liquidezLibre < 0m) return Bloqueo("COBERTURA_INSUFICIENTE");
        if (presupuestoLibre < 0m) return Bloqueo("COMPROMISOS_SUPERAN_FONDOS_AUTORIZADOS");
        return new(true, Math.Min(liquidezLibre, presupuestoLibre), null, snapshot.Version);
    }

    public static TesoreriaReservaPlan PrepararReserva(
        TesoreriaFondosSnapshot snapshot, long versionEsperada, decimal reservaBruta, DateTimeOffset ahoraUtc)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (versionEsperada != snapshot.Version)
            throw new InvalidOperationException("La versión de tesorería cambió. Debe releerse bajo el bloqueo compartido de la cuenta.");
        TesoreriaGastoCalculadora.ExigirImporte(reservaBruta, "La reserva bruta", positivo: true);
        var resultado = Evaluar(snapshot, ahoraUtc);
        if (!resultado.Evaluada)
            throw new InvalidOperationException($"No se puede preparar la reserva: {resultado.MotivoBloqueo}.");
        if (reservaBruta > resultado.FondosDisponibles!.Value)
            throw new InvalidOperationException("Los fondos propios disponibles no cubren la reserva bruta del gasto.");
        if (snapshot.Version == long.MaxValue)
            throw new InvalidOperationException("La versión de tesorería requiere revisión.");
        var reservasResultantes = snapshot.ReservasGastosBrutas!.Value + reservaBruta;
        TesoreriaGastoCalculadora.ExigirImporte(reservasResultantes, "El total de reservas");
        return new(snapshot.Version, snapshot.Version + 1, reservaBruta, reservasResultantes,
            resultado.FondosDisponibles.Value - reservaBruta);
    }
}
