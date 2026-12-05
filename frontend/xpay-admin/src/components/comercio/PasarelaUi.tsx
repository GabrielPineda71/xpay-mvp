import { useEffect, useState, type ReactNode } from 'react';
import QRCode from 'qrcode';
import { BrandMark } from '../BrandMark.tsx';
import { estadoCobro } from '../../utils/pasarela.ts';
import { fmtDate } from '../../utils.ts';
import './pasarela.css';

export function PasarelaEncabezado({ titulo, descripcion, acciones }: { titulo: string; descripcion?: string; acciones?: ReactNode }) {
  return <header className="pasarela-hero"><div><BrandMark variant="logo" theme="white" className="pasarela-logo" />
    <h1>{titulo}</h1>{descripcion && <p>{descripcion}</p>}</div>{acciones && <div className="pasarela-hero-actions">{acciones}</div>}</header>;
}

export function EstadoCobro({ estado }: { estado: string }) {
  const badge = estadoCobro(estado);
  return <span className={`pasarela-badge pasarela-badge--${badge.clase}`}>{badge.texto}</span>;
}

export function ActualizarCobro({ loading, error, actualizado, onActualizar }: {
  loading: boolean; error: string; actualizado?: string | null; onActualizar: () => void;
}) {
  return <div className="pasarela-update" aria-live="polite">
    {navigator.onLine === false && <p className="pasarela-notice">Sin conexión. Conservamos la consulta y revisaremos el estado al reconectar.</p>}
    {error && <p role="alert" className="pasarela-error">{error}</p>}
    <button type="button" className="pasarela-btn pasarela-btn--secondary" disabled={loading} onClick={onActualizar}>
      {loading ? 'Consultando…' : 'Actualizar estado'}
    </button>{actualizado && <small>Última consulta: {fmtDate(actualizado)}</small>}
  </div>;
}

export function QrBancario({ contenido, nombre = 'QR bancario para pagar', archivo = 'xpay-cobro.png' }: {
  contenido: string; nombre?: string; archivo?: string;
}) {
  const [imagen, setImagen] = useState<{ contenido: string; src: string } | null>(null);
  const [error, setError] = useState('');
  const [intento, setIntento] = useState(0);
  useEffect(() => {
    let vigente = true;
    setImagen(null); setError('');
    void QRCode.toDataURL(contenido, { width: 384, margin: 4, errorCorrectionLevel: 'M' })
      .then(src => { if (vigente) setImagen({ contenido, src }); })
      .catch(() => { if (vigente) setError('No pudimos mostrar el QR.'); });
    return () => { vigente = false; };
  }, [contenido, intento]);
  const src = imagen?.contenido === contenido ? imagen.src : null;
  return <div className="pasarela-qr">
    {src ? <><img src={src} alt={nombre} width={384} height={384} />
      <a className="pasarela-btn pasarela-btn--secondary" href={src} download={archivo}>Descargar QR PNG</a></>
      : error ? <><p role="alert">{error}</p><button className="pasarela-btn pasarela-btn--secondary" type="button" onClick={() => setIntento(i => i + 1)}>Volver a mostrar QR</button></>
        : <p role="status">Preparando imagen del QR…</p>}
  </div>;
}

export function CopiarTexto({ texto, label }: { texto: string; label: string }) {
  const [mensaje, setMensaje] = useState('');
  useEffect(() => setMensaje(''), [texto]);
  async function copiar() {
    try { await navigator.clipboard.writeText(texto); setMensaje('Copiado.'); }
    catch { setMensaje('No se pudo copiar. Selecciona el texto y cópialo.'); }
  }
  return <div className="pasarela-copy"><button type="button" className="pasarela-btn pasarela-btn--secondary" onClick={() => void copiar()}>{label}</button>
    {mensaje && <small role="status">{mensaje}</small>}</div>;
}
