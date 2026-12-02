using Xpay.Api.Models;

namespace Xpay.Api.Common;

// PAGADO por sí solo no libera una obligación. Se comprueba el registro
// contable que lo respalda, incluido el recaudo por lote o el formato legado.
public static class PagoNominaAplicado
{
    public sealed record Asiento(LedgerMovimiento Movimiento, string CodigoCuenta, long UnidadCuenta);
    public sealed record Lote(LibranzaLoteRecaudo Cabecera, IReadOnlyList<LibranzaLoteRecaudoDetalle> Detalles);

    public static bool EsCoherente(LibranzaAnticipo a, LedgerTransaccion? tx,
        IReadOnlyList<Asiento> asientos, IReadOnlyList<Lote> lotes)
    {
        if (a.Estado != "PAGADO" || a.IdTransaccionLedgerPago is null || tx is null
            || tx.IdTransaccionLedger != a.IdTransaccionLedgerPago || tx.IdUnidadNegocio != 1
            || tx.Estado != "REGISTRADA" || tx.ValorTotal <= 0 || a.ValorSolicitado <= 0
            || a.ValorComision < 0 || a.ValorIva < 0 || a.FechaPagoProgramada is null
            || string.IsNullOrWhiteSpace(a.ReferenciaPago)) return false;
        bool legado = tx.TipoTransaccion == "LIBRANZA_PAGO_EMPRESA";
        if (legado)
        {
            if (tx.ReferenciaTipo != "libranza_empresas_convenio" || tx.ReferenciaId != a.IdConvenio) return false;
        }
        else
        {
            if (tx.TipoTransaccion != "LIBRANZA_RECAUDO_APLICACION" || tx.ReferenciaTipo != "libranza_lotes_recaudo") return false;
            var candidatos = lotes.Where(x => x.Cabecera.IdLote == tx.ReferenciaId).ToList();
            if (candidatos.Count != 1) return false;
            var l = candidatos[0]; var c = l.Cabecera;
            if (c.Estado != LibranzaLoteEstados.Aplicado || c.IdConvenio != a.IdConvenio
                || c.FechaCorte != a.FechaPagoProgramada || c.IdTransaccionLedgerAplicacion != tx.IdTransaccionLedger
                || c.Moneda != "COP" || c.FechaAplicacion is null || string.IsNullOrWhiteSpace(c.PassportPaymentId)
                || c.ReferenciaPublica != a.ReferenciaPago || c.MontoTotal != tx.ValorTotal
                || l.Detalles.Count != c.CantidadDetalles || l.Detalles.Sum(d => d.MontoTotal) != c.MontoTotal
                || l.Detalles.Any(d => d.Estado != LibranzaLoteEstados.DetalleAplicado || d.FechaAplicacion is null)) return false;
            var propios = l.Detalles.Where(d => d.IdAnticipo == a.IdAnticipo).ToList();
            if (propios.Count != 1) return false;
            var d = propios[0];
            if (d.IdEmpleado != a.IdEmpleado || d.MontoCapital != a.ValorSolicitado
                || d.MontoComision != a.ValorComision || d.MontoIva != a.ValorIva || d.MontoTotal != a.ValorTotalACobrar) return false;
        }
        if (asientos.Count == 0 || asientos.Any(x => x.UnidadCuenta != 1 || x.Movimiento.IdTransaccionLedger != tx.IdTransaccionLedger
            || x.Movimiento.Valor <= 0 || x.Movimiento.Naturaleza is not ("D" or "C"))
            || asientos.Where(x => x.Movimiento.Naturaleza == "D").Sum(x => x.Movimiento.Valor) != tx.ValorTotal
            || asientos.Where(x => x.Movimiento.Naturaleza == "C").Sum(x => x.Movimiento.Valor) != tx.ValorTotal) return false;

        var vencido = a.MomentoCobroComision == "VENCIDO";
        if (!vencido && (!legado || a.MomentoCobroComision != "ANTICIPADO")) return false;
        if (vencido && a.ValorTotalACobrar != a.ValorSolicitado + a.ValorComision + a.ValorIva) return false;
        var concepto = legado ? "PAGO_EMPRESA_LIBRANZA" : "RECAUDO_LIBRANZA";
        var esperados = new List<(string Cuenta, string Naturaleza, decimal Valor, string Concepto)>
        {
            (legado ? "110102" : "110103", "D", a.ValorTotalACobrar, concepto),
            ("130104", "C", vencido ? a.ValorSolicitado : a.ValorTotalACobrar, concepto),
        };
        if (vencido && a.ValorComision > 0) esperados.Add(("310103", "C", a.ValorComision, legado ? "PAGO_EMPRESA_COMISION" : "RECAUDO_LIBRANZA_COMISION"));
        if (vencido && a.ValorIva > 0) esperados.Add(("230103", "C", a.ValorIva, legado ? "PAGO_EMPRESA_IVA" : "RECAUDO_LIBRANZA_IVA"));
        var propiosAsientos = asientos.Where(x => x.Movimiento.ReferenciaTipo == "libranza_anticipos" && x.Movimiento.ReferenciaId == a.IdAnticipo).ToList();
        return propiosAsientos.Count == esperados.Count && esperados.All(e => propiosAsientos.Count(x =>
            x.CodigoCuenta == e.Cuenta && x.Movimiento.Naturaleza == e.Naturaleza
            && x.Movimiento.Valor == e.Valor && x.Movimiento.Concepto == e.Concepto) == 1);
    }
}
