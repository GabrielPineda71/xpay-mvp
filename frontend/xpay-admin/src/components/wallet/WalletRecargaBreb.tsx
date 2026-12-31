import { useEffect, useRef, useState } from 'react';
import QRCode from 'qrcode';
import { get, post, HttpUncertainError } from '../../api/client.ts';
import { fmtDate, fmtMoney } from '../../utils.ts';
import { ShareQrButton } from './ShareQrButton.tsx';
import './wallet-recarga-breb.css';

interface RecargaBreb {
  idRecarga: number;
  valor: number;
  fecha: string;
  estado: string;
}

interface RecargaQr {
  idRecargaQr: number;
  referencia: string;
  qrCodeData: string | null;
  estado: string;
  recargas: RecargaBreb[];
}

interface RespuestaRecargaQr {
  success: boolean;
  data: RecargaQr | null;
  message?: string;
}

interface WalletRecargaBrebProps {
  onActualizarSaldo: () => Promise<void>;
}

const ENDPOINT = '/api/wallets/mi-wallet/recarga-breb';

export function WalletRecargaBreb({ onActualizarSaldo }: WalletRecargaBrebProps) {
  const [recarga, setRecarga] = useState<RecargaQr | null>(null);
  const [cargando, setCargando] = useState(true);
  const [generando, setGenerando] = useState(false);
  const [consultaPendiente, setConsultaPendiente] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [qrSrc, setQrSrc] = useState<string | null>(null);
  const [qrError, setQrError] = useState(false);
  const [intentoMostrar, setIntentoMostrar] = useState(0);
  const solicitud = useRef(0);
  const intentoSinConfirmar = useRef(false);

  useEffect(() => {
    const actual = ++solicitud.current;
    void get<RespuestaRecargaQr>(ENDPOINT)
      .then(respuesta => {
        if (solicitud.current !== actual) return;
        if (!respuesta.success) throw new Error(respuesta.message ?? 'No se pudo consultar tu QR de recarga.');
        setRecarga(respuesta.data);
        intentoSinConfirmar.current = respuesta.data?.estado === 'GENERANDO';
        setConsultaPendiente(respuesta.data?.estado === 'GENERANDO');
      })
      .catch(err => {
        if (solicitud.current === actual) setError((err as Error).message);
      })
      .finally(() => {
        if (solicitud.current === actual) setCargando(false);
      });
    return () => { solicitud.current++; };
  }, []);

  useEffect(() => {
    let cancelado = false;
    setQrSrc(null);
    setQrError(false);
    if (recarga?.estado === 'ACTIVO' && recarga.qrCodeData) {
      void QRCode.toDataURL(recarga.qrCodeData, { width: 384, margin: 4, errorCorrectionLevel: 'M' })
        .then(src => { if (!cancelado) setQrSrc(src); })
        .catch(() => { if (!cancelado) setQrError(true); });
    }
    return () => { cancelado = true; };
  }, [recarga?.qrCodeData, recarga?.estado, intentoMostrar]);

  async function consultar(crear: boolean) {
    if (cargando || generando) return;
    const actual = ++solicitud.current;
    setError(null);
    setCargando(true);
    setGenerando(crear);
    if (crear) { intentoSinConfirmar.current = true; setConsultaPendiente(true); }
    try {
      const respuesta = crear
        ? await post<RespuestaRecargaQr>(ENDPOINT, {}, undefined, 45_000)
        : await get<RespuestaRecargaQr>(ENDPOINT);
      if (solicitud.current !== actual) return;
      if (!respuesta.success) throw new Error(respuesta.message ?? 'No se pudo obtener tu QR de recarga.');
      setRecarga(respuesta.data);
      if (respuesta.data?.estado === 'GENERANDO') { intentoSinConfirmar.current = true; setConsultaPendiente(true); }
      else if (respuesta.data?.estado === 'PENDIENTE'
        || respuesta.data?.estado === 'ACTIVO' && respuesta.data.qrCodeData) {
        intentoSinConfirmar.current = false; setConsultaPendiente(false);
      } else if (!intentoSinConfirmar.current) setConsultaPendiente(false);
      if (!crear) await onActualizarSaldo();
    } catch (err) {
      if (solicitud.current !== actual) return;
      setError(err instanceof HttpUncertainError
        ? 'La generación sigue pendiente de confirmar. Pulsa Consultar generación; no solicites otro QR.'
        : (err as Error).message);
    } finally {
      if (solicitud.current === actual) {
        setCargando(false);
        setGenerando(false);
      }
    }
  }

  return (
    <section className="wallet-recharge" aria-label="Recargar desde mi banco" aria-busy={cargando}>
      <h3 className="wallet-receive-title">Recargar desde mi banco</h3>
      <p>Escanea este QR desde la app de tu banco e indica el valor que deseas recargar.</p>
      <p>El pago se recibe en XPAY y se abona a tu Wallet cuando el banco lo confirme.</p>

      {recarga?.estado === 'RENOVACION_REQUERIDA' && (
        <p role="status">Tu QR de recarga necesita reemplazarse. Genera un QR nuevo y utiliza esa imagen para tus próximas recargas. Tu Wallet y sus recargas anteriores se conservan.</p>
      )}

      {recarga?.estado === 'ACTIVO' && qrSrc && (
        <div className="wallet-recharge-qr">
          <img src={qrSrc} alt="QR Bre-B para recargar mi Wallet desde mi banco" width={384} height={384} />
          <ShareQrButton imageSrc={qrSrc} fileName="xpay-recarga-breb.png"
            title="Mi QR XPAY para recargar desde mi banco" disabled={cargando || generando} />
        </div>
      )}
      {recarga?.estado === 'ACTIVO' && recarga.qrCodeData && !qrSrc && !qrError && <p role="status">Preparando el QR…</p>}
      {qrError && (
        <div role="alert">
          <p>No se pudo mostrar el QR.</p>
          <button type="button" className="wallet-send-secondary-btn" onClick={() => setIntentoMostrar(intento => intento + 1)}>
            Reintentar mostrar QR
          </button>
        </div>
      )}
      {cargando && <p role="status">{generando ? 'Generando tu QR…' : 'Consultando recargas…'}</p>}
      {error && <p role="alert" className="wallet-receive-error">{error}</p>}
      {!(recarga?.estado === 'ACTIVO' && recarga.qrCodeData) && !consultaPendiente && !cargando && (
        <button type="button" className="wallet-receive-generate-btn" onClick={() => void consultar(true)}>
          Generar un QR nuevo
        </button>
      )}
      <button type="button" className="wallet-send-secondary-btn" disabled={cargando}
        onClick={() => void consultar(false)}>
        {consultaPendiente ? 'Consultar generación' : 'Actualizar estado'}
      </button>

      {!!recarga?.recargas.length && (
        <div className="wallet-recharge-history">
          <h4>Últimas recargas</h4>
          <ul>
            {recarga.recargas.map(pago => (
              <li key={pago.idRecarga}>
                <strong>{fmtMoney(pago.valor)}</strong>
                <span>{fmtDate(pago.fecha)}</span>
              </li>
            ))}
          </ul>
        </div>
      )}
    </section>
  );
}
