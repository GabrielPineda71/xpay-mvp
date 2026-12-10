import { Link } from 'react-router-dom';
import { useAuth } from '../../auth/AuthContext.tsx';
import { get } from '../../api/client.ts';
import { resumenCobros, type FiltrosCobros } from '../../api/pasarela.ts';
import { useConsultaPasarela } from '../../hooks/useConsultaPasarela.ts';
import { fmtMoney } from '../../utils.ts';
import { ActualizarCobro } from './PasarelaUi.tsx';
import { usePasarelaCompleta } from '../../hooks/usePasarelaCompleta.ts';

interface ResumenXpay { saldoDisponible: number; totalVentas: number; valorTotalVentas: number; }
export function PasarelaResumen({ filtros = {}, compacto = false }: { filtros?: FiltrosCobros; compacto?: boolean }) {
  const available = usePasarelaCompleta();
  return available ? <PasarelaResumenHabilitado filtros={filtros} compacto={compacto} /> : null;
}
function PasarelaResumenHabilitado({ filtros = {}, compacto = false }: { filtros?: FiltrosCobros; compacto?: boolean }) {
  const { user } = useAuth();
  const actor = `${user?.idUsuario}:${user?.idPersona}`;
  const banco = useConsultaPasarela(`${actor}:resumen:${JSON.stringify(filtros)}`, () => resumenCobros(filtros), { enabled: !!user, poll: true });
  const xpay = useConsultaPasarela(`${actor}:resumen-xpay`, async () => {
    const r = await get<{ success: boolean; data: ResumenXpay }>('/api/comercio/dashboard');
    if (!r.success || !r.data) throw new Error('No pudimos consultar el saldo del comercio.');
    return r.data;
  }, { enabled: !!user && !compacto, poll: true });
  return <section className="pasarela" aria-label="Resumen de cobros bancarios">
    {compacto && <div className="pasarela-panel"><h2>Cobros desde bancos</h2><p>Genera un QR con el pedido, la sede y el valor. Tu cliente paga desde su app bancaria.</p>
      <div className="pasarela-actions"><Link className="pasarela-btn" to="/comercio/cobrar">Cobrar con QR</Link><Link className="pasarela-btn pasarela-btn--secondary" to="/comercio/cobros">Ver cobros</Link></div>
      {banco.error && <p className="pasarela-notice" role="status">{banco.error}</p>}
      {banco.data && <p style={{ marginTop: 14 }}>Cobros bancarios confirmados: <strong>{fmtMoney(banco.data.totalCobros + banco.data.totalQrFijo)}</strong></p>}
    </div>}
    {!compacto && <>
      <div className="pasarela-metrics">
        <div className="pasarela-metric"><span>Cobros bancarios</span><strong>{banco.data ? fmtMoney(banco.data.totalCobros + banco.data.totalQrFijo) : '—'}</strong><small>Pagos confirmados del periodo</small></div>
        <div className="pasarela-metric"><span>Ventas XPAY</span><strong>{fmtMoney(xpay.data?.valorTotalVentas)}</strong><small>Ventas registradas en XPAY; no incluye simulaciones</small></div>
        <div className="pasarela-metric"><span>Saldo disponible</span><strong>{fmtMoney(xpay.data?.saldoDisponible)}</strong><small>Saldo actual de la Wallet del comercio</small></div>
        <div className="pasarela-metric"><span>Pedidos pendientes</span><strong>{banco.data?.cobrosPendientes ?? '—'}</strong><small>{banco.data?.totalPendiente !== undefined ? fmtMoney(banco.data.totalPendiente) : 'Por confirmar'}</small></div>
      </div>
      {banco.data?.totalNeto !== undefined && <div className="pasarela-metrics" aria-label="Tarifas de los cobros confirmados">
        <div className="pasarela-metric"><span>Comisiones XPAY</span><strong>{fmtMoney(banco.data.totalComisiones)}</strong></div>
        <div className="pasarela-metric"><span>IVA comisiones</span><strong>{fmtMoney(banco.data.totalIva)}</strong></div>
        <div className="pasarela-metric"><span>Neto abonado</span><strong>{fmtMoney(banco.data.totalNeto)}</strong><small>Cobros bancarios confirmados del periodo</small></div>
      </div>}
      {!!banco.data?.pagosEnRevision && <p className="pasarela-notice pasarela-notice--warn">Ingresos por revisar: {banco.data.pagosEnRevision} · {fmtMoney(banco.data.fondosEnRevision)}. Se muestran separados del saldo disponible.</p>}
      <ActualizarCobro loading={banco.loading || xpay.loading} error={banco.error || xpay.error} actualizado={banco.actualizado}
        onActualizar={() => { banco.refresh(); xpay.refresh(); }} />
    </>}
  </section>;
}
