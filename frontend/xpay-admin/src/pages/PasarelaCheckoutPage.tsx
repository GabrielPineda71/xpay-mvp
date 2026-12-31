import { useParams } from 'react-router-dom';
import { consultarCheckout, pagoConfirmado } from '../api/pasarela.ts';
import { useConsultaPasarela } from '../hooks/useConsultaPasarela.ts';
import { cobroFinalizado, enlaceHttps } from '../utils/pasarela.ts';
import { fmtDate, fmtMoney } from '../utils.ts';
import { ActualizarCobro, EstadoCobro, PasarelaEncabezado, QrBancario } from '../components/comercio/PasarelaUi.tsx';
import { ambienteXpay } from '../config/ambiente.ts';

export function PasarelaCheckoutPage() {
  const { token = '' } = useParams<{ token: string }>();
  const consulta = useConsultaPasarela(`checkout:${token}`, () => consultarCheckout(token), {
    poll: true, terminado: dato => cobroFinalizado(dato.estado),
  });
  const cobro = consulta.data;
  const confirmado = cobro ? pagoConfirmado(cobro) : false;
  const retorno = confirmado ? enlaceHttps(cobro?.retornoUrl) : null;
  const vigente = cobro?.estado === 'PENDING' && new Date(cobro.venceUtc).getTime() > Date.now();
  return <main className="pasarela pasarela-public">
    {ambienteXpay() === 'QA' && <p className="pasarela-notice pasarela-notice--warn" role="note">Ambiente de pruebas. No envíes dinero real.</p>}
    <PasarelaEncabezado titulo="Paga desde tu banco" descripcion="No necesitas crear una cuenta XPAY." />
    <section className="pasarela-panel" aria-label="Pago del pedido">
      {cobro ? <>
        <h2>{cobro.comercio}</h2><p>Pedido <strong>{cobro.referenciaPedido}</strong></p>
        <EstadoCobro estado={cobro.estado} /><div className="pasarela-amount">{fmtMoney(cobro.monto)}</div>
        {confirmado ? <div className="pasarela-notice"><h3>Tu pago está confirmado</h3>
          <p>El banco confirmó el ingreso y XPAY lo registró. No vuelvas a pagar este pedido.</p>
          {cobro.pago && <p>Confirmado: {fmtDate(cobro.pago.fecha)}</p>}
          {retorno && <a className="pasarela-btn" href={retorno} rel="noreferrer">Continuar en la tienda</a>}
        </div> : <>
          {vigente && !consulta.error && !cobro.qrRequiereRenovacion && cobro.qrData && <>
            <QrBancario contenido={cobro.qrData} nombre="QR bancario para pagar este pedido" />
            <p>Abre tu app bancaria, elige pagar con QR y escanea esta imagen.</p>
            <p><small>¿Estás en el mismo celular? Descarga el QR y selecciónalo desde tu banco, si permite cargar imágenes.</small></p>
            <p><small>Válido hasta {fmtDate(cobro.venceUtc)}. Comprueba el comercio y el valor antes de pagar.</small></p>
          </>}
          {vigente && cobro.qrRequiereRenovacion ? <p className="pasarela-notice pasarela-notice--warn" role="alert">Este QR requiere actualización bancaria y no está disponible para pagar. Consulta con el comercio. Si ya pagaste, conserva tu comprobante y no vuelvas a pagar.</p>
            : cobro.estado === 'EXPIRED' || cobro.estado === 'PENDING' && !vigente ? <p className="pasarela-notice pasarela-notice--warn">El tiempo de este QR terminó. No lo pagues; consulta con el comercio.</p>
            : cobro.estado === 'CANCELLED' ? <p className="pasarela-notice">El comercio canceló este cobro.</p>
              : cobro.estado === 'REVIEW' ? <p className="pasarela-notice pasarela-notice--warn">Estamos revisando el ingreso. Si ya pagaste, no repitas el pago y conserva tu comprobante bancario.</p>
                : <p className="pasarela-notice">Esperamos la confirmación del banco. Si ya pagaste, actualiza el estado; no necesitas pagar otra vez.</p>}
        </>}
      </> : <h2>Consultando tu pedido</h2>}
      <ActualizarCobro loading={consulta.loading} error={consulta.error} actualizado={consulta.actualizado} onActualizar={consulta.refresh} />
    </section>
    <footer className="pasarela-public-footer"><p>Pago seguro con XPAY</p><small>La confirmación aparece aquí cuando el banco la reporte.</small></footer>
  </main>;
}
