import { consultarCobro, pagoConfirmado, type CobroPasarela } from '../../api/pasarela.ts';
import { useConsultaPasarela } from '../../hooks/useConsultaPasarela.ts';
import { cobroFinalizado, enlaceHttps } from '../../utils/pasarela.ts';
import { fmtDate, fmtMoney } from '../../utils.ts';
import { ActualizarCobro, CopiarTexto, EstadoCobro, QrBancario } from './PasarelaUi.tsx';
import { DesgloseCobro } from './DesgloseCobro.tsx';

export function CobroDetalle({ id, actor, inicial }: { id: string; actor: string; inicial?: CobroPasarela | null }) {
  const consulta = useConsultaPasarela(`${actor}:cobro:${id}`, () => consultarCobro(id), {
    enabled: !!id, poll: true, terminado: dato => cobroFinalizado(dato.estado),
  });
  const cobro = consulta.data ?? (inicial?.idPublico === id ? inicial : null);
  const checkout = enlaceHttps(cobro?.checkoutUrl);
  const vigente = cobro?.estado === 'PENDING' && new Date(cobro.venceUtc).getTime() > Date.now();
  return <section className="pasarela-panel" aria-label="Detalle del cobro">
    <h2>Detalle del cobro</h2>
    {cobro && <>
      <EstadoCobro estado={cobro.estado} />
      <div className="pasarela-amount">{fmtMoney(cobro.monto)}</div>
      <dl className="pasarela-data"><div><dt>Pedido</dt><dd>{cobro.referenciaPedido}</dd></div>
        {cobro.nombreEstablecimiento && <div><dt>Sede</dt><dd>{cobro.nombreEstablecimiento}</dd></div>}
        {cobro.descripcion && <div><dt>Concepto</dt><dd>{cobro.descripcion}</dd></div>}
        <div><dt>Creado</dt><dd>{fmtDate(cobro.creadoUtc)}</dd></div>
        <div><dt>Vence</dt><dd>{fmtDate(cobro.venceUtc)}</dd></div></dl>
      <DesgloseCobro liquidacion={cobro.liquidacion} estado={cobro.estado} />
      {pagoConfirmado(cobro) ? <div className="pasarela-notice"><strong>Pago confirmado por el banco.</strong><p>Este cobro ya fue registrado. No es necesario volver a pagarlo.</p></div>
        : cobro.estado === 'REVIEW' ? <p className="pasarela-notice pasarela-notice--warn">El ingreso requiere revisión. Conserva la referencia y espera la confirmación de XPAY antes de entregar.</p>
          : ['CREATING', 'GENERATION_UNCERTAIN'].includes(cobro.estado) ? <p className="pasarela-notice">Estamos preparando el QR de este pedido. Actualiza su estado sin crear otro cobro.</p>
            : cobro.estado === 'EXPIRED' ? <p className="pasarela-notice">Este QR venció. Consulta su estado antes de volver a cobrar.</p>
              : cobro.estado === 'CANCELLED' ? <p className="pasarela-notice">Este cobro fue cancelado.</p>
          : vigente && cobro.qrRequiereRenovacion ? <p className="pasarela-notice pasarela-notice--warn" role="alert">Este QR requiere actualización bancaria. Conserva la referencia y consulta con XPAY antes de volver a cobrar este pedido. Si el cliente ya pagó, consulta el resultado sin repetir el cobro.</p>
            : <p className="pasarela-notice">Entrega el pedido cuando esta pantalla indique «Pago confirmado».</p>}
      {vigente && !consulta.error && !cobro.qrRequiereRenovacion && cobro.qrData && <QrBancario contenido={cobro.qrData} />}
      {cobro.estado === 'PENDING' && !vigente && <p>El tiempo de este QR terminó. Actualiza para confirmar su estado.</p>}
      {checkout && !cobroFinalizado(cobro.estado) && <div className="pasarela-actions"><CopiarTexto texto={checkout} label="Copiar enlace de pago" />
        <a className="pasarela-btn pasarela-btn--secondary" href={checkout} target="_blank" rel="noopener noreferrer">Abrir página de pago</a></div>}
      {(cobro.compradorNombre || cobro.compradorEmail) && <div className="pasarela-notice"><strong>Comprador informado por la tienda</strong>
        {cobro.compradorNombre && <p>{cobro.compradorNombre}</p>}{cobro.compradorEmail && <p>{cobro.compradorEmail}</p>}
        <small>Estos datos no acreditan la identidad del pagador bancario.</small></div>}
    </>}
    <ActualizarCobro loading={consulta.loading} error={consulta.error} actualizado={consulta.actualizado} onActualizar={consulta.refresh} />
  </section>;
}
