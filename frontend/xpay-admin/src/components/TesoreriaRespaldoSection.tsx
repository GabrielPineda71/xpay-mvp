import { useEffect, useRef, useState } from 'react';
import { consultarRespaldoTesoreria, type ActorTesoreria, type TesoreriaCorteInformativo } from '../api/tesoreria.ts';
import { fmtDate, fmtMoney } from '../utils.ts';

export function TesoreriaRespaldoSection({ actor }: { actor: ActorTesoreria }) {
  const [corte, setCorte] = useState<TesoreriaCorteInformativo | null>(null);
  const [ocupado, setOcupado] = useState(false), [error, setError] = useState('');
  const activo = useRef(false), bloqueo = useRef(false);
  useEffect(() => { activo.current = true; return () => { activo.current = false; }; }, []);
  async function consultar() {
    if (bloqueo.current) return;
    bloqueo.current = true; setOcupado(true); setCorte(null); setError('');
    try {
      const resultado = await consultarRespaldoTesoreria(actor);
      if (activo.current) setCorte(resultado);
    } catch (e) { if (activo.current) setError(e instanceof Error ? e.message : 'No pudimos consultar el respaldo.'); }
    finally { bloqueo.current = false; if (activo.current) setOcupado(false); }
  }
  const dinero = (v: number | null) => v === null ? 'Pendiente de conciliar' : `${fmtMoney(v)} COP`;
  return <section className="tesoreria-card" aria-labelledby="tesoreria-respaldo">
    <div className="tesoreria-section-heading"><div><h2 id="tesoreria-respaldo">Respaldo de Wallets y compromisos</h2>
      <p>Consulta el banco y las obligaciones registradas con un mismo corte de control.</p></div>
      <button type="button" className="tesoreria-secondary" disabled={ocupado} onClick={() => void consultar()}>
        {ocupado ? 'Consultando respaldo…' : 'Consultar respaldo'}</button></div>
    {error && <p role="alert" className="tesoreria-error">{error}</p>}
    {corte && <><dl className="tesoreria-metrics">
      <div><dt>Banco disponible</dt><dd>{dinero(corte.saldoBancario)}</dd></div>
      <div><dt>Banco pendiente</dt><dd>{dinero(corte.saldoPendiente)}</dd></div>
      <div><dt>Wallets consultadas</dt><dd>{corte.walletsCantidad}</dd></div>
      <div><dt>Wallets · Disponible</dt><dd>{dinero(corte.walletsDisponible)}</dd></div>
      <div><dt>Wallets · Retenido</dt><dd>{dinero(corte.walletsRetenido)}</dd></div>
      <div><dt>Wallets · En tránsito</dt><dd>{dinero(corte.walletsTransito)}</dd></div>
      <div><dt>Wallets · Contingencia</dt><dd>{dinero(corte.walletsContingencia)}</dd></div>
      <div><dt>Obligaciones protegidas totales</dt><dd>{dinero(corte.obligacionesProtegidas)}</dd></div>
      <div><dt>Presupuesto empresarial no consumido</dt><dd>{dinero(corte.presupuestoNoConsumido)}</dd></div>
      <div><dt>Margen fuera de compromisos · Informativo</dt><dd>{dinero(corte.margenFueraCompromisos)}</dd></div>
    </dl><p className="tesoreria-muted">Corte: {fmtDate(corte.consultadoUtc)} (Colombia). Incluye todos los saldos de Wallets y las demás obligaciones identificadas.</p>
      {(!corte.coberturaConocida || !corte.coherente || corte.motivoBloqueo) && <p role="status" className="tesoreria-pendiente">
        {corte.motivoBloqueo === 'SALDO_INSUFICIENTE' ? 'El saldo no alcanza para cubrir los compromisos registrados.'
          : !corte.coberturaConocida ? 'Hay obligaciones pendientes de conciliar. El margen aún no se puede determinar.'
            : !corte.coherente ? 'La protección compartida aún no está activada. Este corte es únicamente informativo.'
              : 'El corte requiere revisión antes de habilitar pagos.'}</p>}
    </>}
    <p>Esta consulta no asigna presupuesto, no certifica una conciliación bancaria completa ni autoriza un pago. El servidor vuelve a verificar el respaldo al asignar fondos o confirmar gastos.</p>
  </section>;
}
