import { type LiquidacionPasarela } from '../../api/pasarela.ts';
import { fmtMoney } from '../../utils.ts';

// El servidor devuelve una captura histórica. La UI nunca vuelve a calcular
// comisiones ni usa una tarifa actual para presentar un pago anterior.
export function DesgloseCobro({ liquidacion, estado }: { liquidacion?: LiquidacionPasarela | null; estado: string }) {
  if (!liquidacion || !['PAID', 'PENDING', 'CREATING', 'GENERATION_UNCERTAIN'].includes(estado)) return null;
  const valores = [liquidacion.comision, liquidacion.iva, liquidacion.totalDescuento, liquidacion.neto];
  if (!valores.every(v => Number.isFinite(v) && v >= 0)) return <p role="status">El desglose está por confirmar.</p>;
  return <section aria-label="Desglose del cobro" className="pasarela-notice">
    <strong>{estado === 'PAID' ? 'Abono a tu Wallet' : 'Neto previsto al confirmar el pago'}</strong>
    <dl className="pasarela-data"><div><dt>Comisión XPAY</dt><dd>{fmtMoney(liquidacion.comision)}</dd></div>
      <div><dt>IVA de la comisión</dt><dd>{fmtMoney(liquidacion.iva)}</dd></div>
      <div><dt>{estado === 'PAID' ? 'Total descontado' : 'Total a descontar'}</dt><dd>{fmtMoney(liquidacion.totalDescuento)}</dd></div>
      <div><dt>Neto Wallet</dt><dd><strong>{fmtMoney(liquidacion.neto)}</strong></dd></div></dl>
  </section>;
}
