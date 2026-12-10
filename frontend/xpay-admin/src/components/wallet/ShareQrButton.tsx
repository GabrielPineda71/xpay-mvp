import { useEffect, useId, useMemo, useRef, useState } from 'react';
import './share-qr-button.css';

interface ShareQrButtonProps {
  imageSrc: string | null;
  fileName: string;
  title?: string;
  disabled?: boolean;
  className?: string;
}

const PNG_SIGNATURE = [137, 80, 78, 71, 13, 10, 26, 10];
const MAX_PNG_BYTES = 4 * 1024 * 1024;

// The existing QR renderer produces a local PNG data URL. Never fetch a URL or
// wait for an image conversion after the click: native sharing needs that click.
export function qrPngFile(imageSrc: string, fileName: string): File {
  const prefix = 'data:image/png;base64,';
  if (!imageSrc.startsWith(prefix)) throw new Error('INVALID_QR_IMAGE');
  const encoded = imageSrc.slice(prefix.length);
  if (!encoded || encoded.length > Math.ceil(MAX_PNG_BYTES / 3) * 4
    || encoded.length % 4 !== 0 || !/^[A-Za-z0-9+/]+={0,2}$/.test(encoded)) {
    throw new Error('INVALID_QR_IMAGE');
  }
  const decoded = atob(encoded);
  if (decoded.length > MAX_PNG_BYTES || decoded.length <= PNG_SIGNATURE.length
    || !PNG_SIGNATURE.every((byte, index) => decoded.charCodeAt(index) === byte)) {
    throw new Error('INVALID_QR_IMAGE');
  }
  const bytes = Uint8Array.from(decoded, character => character.charCodeAt(0));
  const safeName = fileName.replace(/[^a-zA-Z0-9._-]/g, '-').slice(0, 120);
  return new File([bytes], safeName.endsWith('.png') ? safeName : `${safeName || 'xpay-qr'}.png`, { type: 'image/png' });
}

export function ShareQrButton({ imageSrc, fileName, title = 'Mi QR XPAY', disabled = false,
  className = 'wallet-receive-download-btn' }: ShareQrButtonProps) {
  const hintId = useId();
  const [sharing, setSharing] = useState(false);
  const [feedback, setFeedback] = useState<{ file: File; message: string } | null>(null);
  const locked = useRef(false);
  const mounted = useRef(true);
  const prepared = useMemo(() => {
    if (!imageSrc) return { file: null, invalid: false };
    try { return { file: qrPngFile(imageSrc, fileName), invalid: false }; }
    catch { return { file: null, invalid: true }; }
  }, [imageSrc, fileName]);
  const currentFile = useRef(prepared.file);
  currentFile.current = prepared.file;

  useEffect(() => {
    mounted.current = true;
    return () => { mounted.current = false; };
  }, []);

  async function share() {
    const file = prepared.file;
    if (disabled || !file || locked.current) return;
    const current = () => mounted.current && currentFile.current === file;
    setFeedback(null);
    try {
      if (typeof navigator.share !== 'function' || typeof navigator.canShare !== 'function'
        || !navigator.canShare({ files: [file] })) {
        setFeedback({ file, message: 'Este navegador no permite compartir imágenes. Guarda el QR y adjúntalo en WhatsApp.' });
        return;
      }
      locked.current = true;
      setSharing(true);
      // Called before the first await. The OS, not the website, lets the user
      // choose WhatsApp and a recipient. A resolution does not prove delivery.
      await navigator.share({ files: [file], title });
    } catch (error) {
      if (!current() || (typeof error === 'object' && error !== null
        && 'name' in error && error.name === 'AbortError')) return;
      setFeedback({ file, message: 'No pudimos abrir la opción de compartir. Guarda el QR y adjúntalo en WhatsApp.' });
    } finally {
      locked.current = false;
      if (mounted.current) setSharing(false);
    }
  }

  const activeFeedback = feedback?.file === prepared.file ? feedback : null;
  return (
    <div className="wallet-qr-share">
      <button type="button" className={className} disabled={disabled || sharing || !prepared.file}
        aria-describedby={hintId} aria-busy={sharing} onClick={() => void share()}>
        {sharing ? 'Abriendo para compartir…' : 'Enviar a WhatsApp'}
      </button>
      <p id={hintId} className="wallet-qr-share-hint">Elige WhatsApp y el contacto al compartir la imagen.</p>
      {prepared.invalid && <p role="alert" className="wallet-qr-share-message">No se pudo preparar la imagen del QR. Vuelve a mostrarlo antes de compartir.</p>}
      {activeFeedback && <div role="status" className="wallet-qr-share-message">
        <p>{activeFeedback.message}</p>
        {imageSrc && !disabled && <a className="wallet-qr-share-save" href={imageSrc} download={prepared.file?.name}>Guardar imagen del QR</a>}
      </div>}
    </div>
  );
}
