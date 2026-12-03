using Xpay.Api.Common;
using Xpay.Api.Models;
using Xunit;

namespace Xpay.Api.Tests.Common;

public sealed class PagoNominaAplicadoTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Pago_aplicado_balanceado_por_anticipo_admite_legacy_y_lote(bool legado)
    {
        var p = Crear(legado); Assert.True(Valido(p));
    }

    [Theory]
    [InlineData("estadoAnticipo")]
    [InlineData("sinLedger")]
    [InlineData("ledgerAjeno")]
    [InlineData("estadoLedger")]
    [InlineData("tipoLedger")]
    [InlineData("sinFecha")]
    [InlineData("capitalDistinto")]
    [InlineData("desbalance")]
    [InlineData("cuentaDistinta")]
    [InlineData("referenciaDistinta")]
    [InlineData("duplicado")]
    public void PAGADO_sin_respaldo_coherente_no_libera_deuda(string fallo)
    {
        var p = Crear(true);
        switch (fallo)
        {
            case "estadoAnticipo": p.A.Estado = "DESEMBOLSADO"; break;
            case "sinLedger": p.A.IdTransaccionLedgerPago = null; break;
            case "ledgerAjeno": p.A.IdTransaccionLedgerPago++; break;
            case "estadoLedger": p.Tx.Estado = "PENDIENTE"; break;
            case "tipoLedger": p.Tx.TipoTransaccion = "OTRO"; break;
            case "sinFecha": p.A.FechaPagoProgramada = null; break;
            case "capitalDistinto": p.A.ValorSolicitado++; break;
            case "desbalance": p.Asientos[0].Movimiento.Valor++; break;
            case "cuentaDistinta": p.Asientos[1] = p.Asientos[1] with { CodigoCuenta = "210101" }; break;
            case "referenciaDistinta": p.Asientos[1].Movimiento.ReferenciaId++; break;
            case "duplicado": p.Asientos.Add(p.Asientos[1]); break;
        }
        Assert.False(Valido(p));
    }

    [Theory]
    [InlineData("PENDIENTE_PAGO")]
    [InlineData("CANCELADO")]
    [InlineData("PAGO_EN_PROCESO")]
    [InlineData("REQUIERE_REVISION")]
    public void Lote_sin_aplicacion_no_equivale_a_pago(string estado)
    {
        var p = Crear(false); p.Lotes[0].Cabecera.Estado = estado; Assert.False(Valido(p));
    }

    [Theory]
    [InlineData("detalle")]
    [InlineData("montoDetalle")]
    [InlineData("ledgerLote")]
    [InlineData("fechaCorte")]
    [InlineData("sinPayment")]
    [InlineData("sinFechaAplicacion")]
    [InlineData("otroEmpleado")]
    public void Lote_aplicado_debe_corresponder_exactamente_a_la_obligacion(string fallo)
    {
        var p = Crear(false); var l = p.Lotes[0].Cabecera; var d = p.Lotes[0].Detalles[0];
        switch (fallo)
        {
            case "detalle": d.Estado = "LIBERADO"; break;
            case "montoDetalle": d.MontoCapital++; break;
            case "ledgerLote": l.IdTransaccionLedgerAplicacion++; break;
            case "fechaCorte": l.FechaCorte = l.FechaCorte.AddDays(1); break;
            case "sinPayment": l.PassportPaymentId = null; break;
            case "sinFechaAplicacion": l.FechaAplicacion = null; break;
            case "otroEmpleado": d.IdEmpleado++; break;
        }
        Assert.False(Valido(p));
    }

    private sealed record Prueba(LibranzaAnticipo A, LedgerTransaccion Tx,
        List<PagoNominaAplicado.Asiento> Asientos, List<PagoNominaAplicado.Lote> Lotes);
    private static bool Valido(Prueba p) => PagoNominaAplicado.EsCoherente(p.A, p.Tx, p.Asientos, p.Lotes);
    private static Prueba Crear(bool legado)
    {
        var a = new LibranzaAnticipo { IdAnticipo = 11, IdEmpleado = 12, IdConvenio = 13,
            Estado = "PAGADO", FechaPagoProgramada = new(2026, 11, 30), ReferenciaPago = "SINTETICA",
            ValorSolicitado = 100_000, ValorComision = 5_000, ValorIva = 950, ValorTotalACobrar = 105_950,
            MomentoCobroComision = "VENCIDO", IdTransaccionLedgerPago = 14 };
        var tx = new LedgerTransaccion { IdTransaccionLedger = 14, IdUnidadNegocio = 1, Estado = "REGISTRADA",
            ValorTotal = 105_950, TipoTransaccion = legado ? "LIBRANZA_PAGO_EMPRESA" : "LIBRANZA_RECAUDO_APLICACION",
            ReferenciaTipo = legado ? "libranza_empresas_convenio" : "libranza_lotes_recaudo", ReferenciaId = legado ? 13 : 15 };
        var prefijo = legado ? "PAGO_EMPRESA" : "RECAUDO_LIBRANZA";
        var principal = legado ? "PAGO_EMPRESA_LIBRANZA" : "RECAUDO_LIBRANZA";
        PagoNominaAplicado.Asiento M(string cuenta, string nat, decimal valor, string concepto) => new(new LedgerMovimiento {
            IdTransaccionLedger = 14, Naturaleza = nat, Valor = valor, Concepto = concepto,
            ReferenciaTipo = "libranza_anticipos", ReferenciaId = 11 }, cuenta, 1);
        var asientos = new List<PagoNominaAplicado.Asiento> { M(legado ? "110102" : "110103", "D", 105_950, principal),
            M("130104", "C", 100_000, principal), M("310103", "C", 5_000, prefijo + "_COMISION"), M("230103", "C", 950, prefijo + "_IVA") };
        var lotes = new List<PagoNominaAplicado.Lote>();
        if (!legado) lotes.Add(new(new LibranzaLoteRecaudo { IdLote = 15, IdConvenio = 13, Estado = "APLICADO",
            ReferenciaPublica = "SINTETICA", FechaCorte = new(2026, 11, 30), IdTransaccionLedgerAplicacion = 14,
            MontoTotal = 105_950, CantidadDetalles = 1, FechaAplicacion = DateTime.UtcNow, PassportPaymentId = "payment-sintetico" },
            new[] { new LibranzaLoteRecaudoDetalle { IdLote = 15, IdAnticipo = 11, IdEmpleado = 12, Estado = "APLICADO",
                MontoCapital = 100_000, MontoComision = 5_000, MontoIva = 950, MontoTotal = 105_950, FechaAplicacion = DateTime.UtcNow } }));
        return new(a, tx, asientos, lotes);
    }
}
