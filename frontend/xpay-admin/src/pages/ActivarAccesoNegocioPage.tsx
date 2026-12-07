import { type FormEvent, useEffect, useRef, useState } from 'react';
import { Link, useLocation } from 'react-router-dom';
import { ApiError, HttpUncertainError, post } from '../api/client.ts';
import { BrandMark } from '../components/BrandMark.tsx';
import { useTokenDeFragmento } from '../hooks/useTokenDeFragmento.ts';
import '../components/accesos-negocio.css';
import { LONGITUD_MAXIMA_CLAVE, MENSAJE_CONFIRMACION_DISTINTA, validarPoliticaClave } from '../utils/politicaClave.ts';
type Documento = { version: string; fecha: string; url: string };
type Consulta = { valida: boolean; estado: 'VALIDA' | 'NO_DISPONIBLE' | 'UTILIZADA'; usuario: string | null; tipo: string | null; nombreNegocio: string | null; correoEnmascarado: string | null; mensaje: string; terminos: Documento | null; politicaDatos: Documento | null };
type Envelope<T> = { success: boolean; data: T };
const INVALIDO = 'El enlace de activación no es válido o está incompleto. Solicita una nueva invitación al administrador de XPAY.';
const INCIERTO = 'No pudimos confirmar el resultado. Intenta ingresar con el usuario y la contraseña que elegiste. Si no puedes, solicita una nueva invitación a XPAY.';
function legal(doc: Documento | null, name: 'terminos' | 'politica'): doc is Documento {
  if (!doc || typeof doc.version !== 'string' || doc.version !== '1.3' || !/^\d{4}-\d{2}-\d{2}$/.test(doc.fecha) || typeof doc.url !== 'string') return false;
  try {
    const url = new URL(doc.url, window.location.origin);
    return url.origin === window.location.origin && url.pathname === '/legal/v1.3/' + name + '.pdf'
      && url.search === '' && url.hash === '' && !url.username && !url.password;
  } catch { return false; }
}
function validate(response: Envelope<Consulta>): Consulta {
  const d = response?.data;
  if (response?.success !== true || !d || !['VALIDA', 'NO_DISPONIBLE', 'UTILIZADA'].includes(d.estado)
    || typeof d.valida !== 'boolean' || typeof d.mensaje !== 'string' || d.valida !== (d.estado === 'VALIDA')
    || ['usuario', 'tipo', 'nombreNegocio', 'correoEnmascarado'].some(key => d[key as keyof Consulta] !== null && typeof d[key as keyof Consulta] !== 'string')) throw new Error(INVALIDO);
  if (d.valida && (!d.usuario || !d.nombreNegocio || !['COMERCIO', 'EMPRESA'].includes(d.tipo ?? '')
    || !legal(d.terminos, 'terminos') || !legal(d.politicaDatos, 'politica'))) throw new Error('No pudimos verificar los documentos de esta invitación. Solicita una nueva invitación a XPAY.');
  return d;
}

export function ActivarAccesoNegocioPage() {
  const token = useTokenDeFragmento();
  const location = useLocation();
  const cleaned = location.hash === '' && location.search === '';
  const [data, setData] = useState<Consulta | null>(null), [loading, setLoading] = useState(true);
  const [error, setError] = useState(''), [success, setSuccess] = useState(false);
  const [busy, setBusy] = useState(false), [uncertain, setUncertain] = useState(false);
  const [password, setPassword] = useState(''), [confirmation, setConfirmation] = useState('');
  const [terms, setTerms] = useState(false), [personalData, setPersonalData] = useState(false);
  const lock = useRef(false), mounted = useRef(true), sequence = useRef(0);
  const query = useRef<Promise<Envelope<Consulta>> | null>(null);
  // A fragment is removed by useTokenDeFragmento before any request. Only this
  // in-memory component retains it; it is never copied to storage, href or logs.
  useEffect(() => {
    mounted.current = true;
    return () => { mounted.current = false; sequence.current++; };
  }, []);
  useEffect(() => {
    const meta = document.createElement('meta'); meta.name = 'referrer'; meta.content = 'no-referrer';
    document.head.appendChild(meta);
    return () => meta.remove();
  }, []);
  useEffect(() => {
    if (!cleaned) return;
    if (!token) { setLoading(false); return; }
    const seq = ++sequence.current;
    // StrictMode may replay effects; share the readonly request, never the accept.
    query.current ??= post<Envelope<Consulta>>('/api/accesos-negocio/invitacion/consultar', { token });
    query.current.then(raw => {
      const d = validate(raw);
      if (mounted.current && seq === sequence.current) { setData(d); setError(''); }
    }).catch(() => {
      if (mounted.current && seq === sequence.current) setError('No pudimos consultar la invitación. Abre de nuevo el enlace recibido en tu correo.');
    }).finally(() => { if (mounted.current && seq === sequence.current) setLoading(false); });
  }, [token, cleaned]);

  async function accept(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (lock.current || !token || !cleaned || !data?.valida || success || uncertain || loading) return;
    if (password !== confirmation) { setError(MENSAJE_CONFIRMACION_DISTINTA); return; }
    const policy = validarPoliticaClave(password);
    if (policy) { setError(policy); return; }
    if (password.toLowerCase().includes(data.usuario!.toLowerCase())) { setError('La contraseña no puede contener el nombre de usuario.'); return; }
    if (!terms || !personalData) { setError('Acepta los términos y autoriza el tratamiento de datos para activar tu acceso.'); return; }
    lock.current = true; setBusy(true); setError('');
    try {
      const result = await post<Envelope<{ activado: boolean; mensaje: string }>>('/api/accesos-negocio/invitacion/aceptar', {
        token, claveNueva: password, confirmacionClaveNueva: confirmation, aceptaTerminos: true, aceptaDatos: true,
        versionTerminos: data.terminos!.version, versionDatos: data.politicaDatos!.version,
      });
      if (result?.success !== true || result.data?.activado !== true) throw new HttpUncertainError('No se pudo confirmar la activación.');
      if (mounted.current) { setSuccess(true); setPassword(''); setConfirmation(''); setTerms(false); setPersonalData(false); }
    } catch (e) {
      if (!mounted.current) return;
      setPassword(''); setConfirmation('');
      if (e instanceof HttpUncertainError || !(e instanceof ApiError) || e.status >= 500) { setUncertain(true); setError(INCIERTO); }
      else if (e.status === 400) setError(e.message);
      else if (e.status === 429) setError('Has realizado varios intentos. Intenta nuevamente más tarde.');
      else { setData(null); setError('La invitación ya no está disponible. Intenta ingresar o solicita una nueva invitación a XPAY.'); }
    } finally { lock.current = false; if (mounted.current) setBusy(false); }
  }
  return <main className="login-container acceso-negocio-public">
    <section className="login-card acceso-negocio-card" aria-labelledby="activar-negocio-title" style={{ maxWidth: 520, width: '100%', overflowWrap: 'anywhere' }}>
      <BrandMark variant="logo" theme="teal" />
      <h1 id="activar-negocio-title">Activa tu acceso</h1>
      {success ? <p role="status">Correo confirmado y acceso activado. Inicia sesión con tu usuario y contraseña.</p>
        : !token ? <p role="alert" className="error">{INVALIDO}</p>
        : loading ? <p role="status">Consultando invitación...</p>
        : <>
          {data && <><p><strong>{data.nombreNegocio}</strong></p>{data.usuario && <p>Usuario: <strong>{data.usuario}</strong></p>}{data.correoEnmascarado && <p>Correo: {data.correoEnmascarado}</p>}</>}
          {data && !data.valida && <p role="status">{data.estado === 'UTILIZADA' ? 'Este enlace ya fue utilizado. Puedes intentar iniciar sesión.' : data.mensaje}</p>}
          {data?.valida && !uncertain && <form onSubmit={e => void accept(e)} autoComplete="off" noValidate aria-busy={busy}>
            <p>Confirma tu correo y crea la contraseña para ingresar al panel de {data.tipo === 'COMERCIO' ? 'tu comercio' : 'tu empresa'}.</p>
            <label>Contraseña<input type="password" autoComplete="new-password" maxLength={LONGITUD_MAXIMA_CLAVE} value={password} disabled={busy} onChange={e => setPassword(e.target.value)} /></label>
            <label>Confirmar contraseña<input type="password" autoComplete="new-password" maxLength={LONGITUD_MAXIMA_CLAVE} value={confirmation} disabled={busy} onChange={e => setConfirmation(e.target.value)} /></label>
            <p className="results-meta">De 8 a 128 caracteres, con mayúscula, minúscula, número y carácter especial.</p>
            <p><a href={data.terminos!.url} target="_blank" rel="noopener noreferrer" referrerPolicy="no-referrer">Leer Términos y Condiciones</a> · Versión {data.terminos!.version}</p>
            <label className="acceso-negocio-consentimiento" style={{ display: 'flex', gap: '.5rem', alignItems: 'flex-start' }}><input type="checkbox" checked={terms} disabled={busy} onChange={e => setTerms(e.target.checked)} />Acepto los Términos y Condiciones.</label>
            <p><a href={data.politicaDatos!.url} target="_blank" rel="noopener noreferrer" referrerPolicy="no-referrer">Leer Política de Tratamiento de Datos</a> · Versión {data.politicaDatos!.version}</p>
            <label className="acceso-negocio-consentimiento" style={{ display: 'flex', gap: '.5rem', alignItems: 'flex-start' }}><input type="checkbox" checked={personalData} disabled={busy} onChange={e => setPersonalData(e.target.checked)} />Autorizo el tratamiento de mis datos personales.</label>
            <button type="submit" disabled={busy}>{busy ? 'Activando...' : 'Confirmar correo y activar acceso'}</button>
          </form>}
          {error && <p role="alert" className="error">{error}</p>}
        </>}
      <p className="results-meta"><Link to="/login">Ir a iniciar sesión</Link></p>
    </section>
  </main>;
}
