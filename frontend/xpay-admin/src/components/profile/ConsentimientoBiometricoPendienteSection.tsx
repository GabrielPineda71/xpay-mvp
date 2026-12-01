import { useEffect, useRef, useState } from 'react';
import { Link } from 'react-router-dom';
import { get, post } from '../../api/client.ts';
import { urlDocumentoAutorizacionBiometrica } from './autorizacionBiometrica.ts';
import './VerificacionIdentidadPublicaSection.css';

interface ApiOk<T> { success: boolean; data: T; }
interface Consentimiento {
  documento: { version: string; fecha: string; url: string } | null;
  textoCasilla: string;
  aceptado: boolean;
  habilitado: boolean;
}
interface Perfil { emailVerificado: boolean; identidadVerificada: boolean; estadoKycActual: string; }
const ENDPOINT = '/api/usuarios/alta-publica/consentimiento-kyc';

function consentimientoSeguro(respuesta: ApiOk<Consentimiento>): Consentimiento {
  const d = respuesta?.data;
  if (!respuesta?.success || !d || typeof d.aceptado !== 'boolean' || typeof d.habilitado !== 'boolean'
    || typeof d.textoCasilla !== 'string' || d.habilitado && (!d.textoCasilla.trim() || d.textoCasilla.length > 20000
      || !urlDocumentoAutorizacionBiometrica(d.documento?.url, d.documento?.version)))
    throw new Error('Autorización no confirmada.');
  return d;
}

// Completa únicamente la aceptación expresa pendiente de una cuenta verificada.
// Nunca inicia Veriff, crea solicitudes, consulta riesgo ni habilita productos.
export function ConsentimientoBiometricoPendienteSection({ actor, requerido = false, onActualizado }: {
  actor: string | null;
  requerido?: boolean;
  onActualizado?: () => void;
}) {
  const [datos, setDatos] = useState<Consentimiento | null>(null);
  const [autoriza, setAutoriza] = useState(false);
  const [cargando, setCargando] = useState(true);
  const [ocupado, setOcupado] = useState(false);
  const [consultaVigente, setConsultaVigente] = useState(false);
  const [guardado, setGuardado] = useState(false);
  const [error, setError] = useState('');
  const secuencia = useRef(0);
  const enviando = useRef(false);
  const actualizo = useRef(onActualizado);
  actualizo.current = onActualizado;

  async function cargar(actualizarSolicitud = false) {
    if (!actor || enviando.current) return;
    const intento = ++secuencia.current;
    setCargando(true); setAutoriza(false); setConsultaVigente(false); setError(''); setDatos(null);
    try {
      const [respuesta, perfil] = await Promise.all([
        get<ApiOk<Consentimiento>>(ENDPOINT), get<ApiOk<Perfil>>('/api/usuarios/mi-perfil'),
      ]);
      if (intento !== secuencia.current) return;
      const d = consentimientoSeguro(respuesta);
      if (!perfil?.success || typeof perfil.data?.emailVerificado !== 'boolean'
        || typeof perfil.data?.identidadVerificada !== 'boolean' || typeof perfil.data?.estadoKycActual !== 'string')
        throw new Error('Perfil no confirmado.');
      const verificado = perfil.data.emailVerificado && perfil.data.identidadVerificada && perfil.data.estadoKycActual === 'APROBADO';
      if (d.habilitado && !verificado || requerido && !d.habilitado)
        throw new Error('Autorización no disponible.');
      setDatos(d); setConsultaVigente(true);
      if (actualizarSolicitud && d.aceptado) { setGuardado(true); actualizo.current?.(); }
    } catch {
      if (intento === secuencia.current)
        setError('No pudimos consultar la autorización. Actualiza el estado antes de continuar.');
    } finally { if (intento === secuencia.current) setCargando(false); }
  }

  useEffect(() => {
    enviando.current = false;
    setDatos(null); setAutoriza(false); setCargando(true); setOcupado(false);
    setConsultaVigente(false); setGuardado(false); setError('');
    if (actor) void cargar();
    return () => { secuencia.current++; };
    // El actor delimita las respuestas pendientes; el servidor identifica al titular.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [actor]);

  const documentoUrl = urlDocumentoAutorizacionBiometrica(datos?.documento?.url, datos?.documento?.version);
  async function guardar() {
    if (!actor || !autoriza || !consultaVigente || !datos?.habilitado || datos.aceptado
      || !documentoUrl || !datos.documento || cargando || enviando.current) return;
    const intento = ++secuencia.current;
    const mostrada = datos;
    enviando.current = true; setOcupado(true); setError('');
    try {
      const d = consentimientoSeguro(await post<ApiOk<Consentimiento>>(ENDPOINT, {
        autorizaBiometria: true, versionDocumento: mostrada.documento!.version,
      }));
      if (intento !== secuencia.current) return;
      if (!d.aceptado || !d.habilitado || d.documento?.version !== mostrada.documento!.version
        || d.textoCasilla !== mostrada.textoCasilla
        || urlDocumentoAutorizacionBiometrica(d.documento?.url, d.documento?.version) !== documentoUrl)
        throw new Error('Autorización no confirmada.');
      setDatos(d); setAutoriza(false); setGuardado(true);
      actualizo.current?.();
    } catch {
      if (intento === secuencia.current) {
        setAutoriza(false); setConsultaVigente(false);
        setError('No pudimos confirmar el guardado. Actualiza el estado antes de continuar.');
      }
    } finally {
      if (intento === secuencia.current) { enviando.current = false; setOcupado(false); }
    }
  }

  if (!actor || !cargando && !error && (!datos?.habilitado || datos.aceptado && !guardado && !requerido)) return null;
  return <section className="profile-section identidad-publica" aria-label="Autorización biométrica pendiente">
    <h3 className="profile-section-title">Autorización biométrica</h3>
    {cargando ? <p role="status">Consultando tu autorización…</p> : <>
      {error && <p role="alert" className="breb-msg-err">{error}</p>}
      {consultaVigente && datos?.aceptado ? <>
        <p role="status">Autorización registrada.</p>
        {!requerido && <Link to="/mi-wallet/cartera" className="profile-btn-primary">Ir a solicitar mi cupo</Link>}
      </> : consultaVigente && datos?.habilitado && documentoUrl && <>
        <a href={documentoUrl} target="_blank" rel="noopener noreferrer">Leer autorización · {datos.documento!.version}</a>
        <label className="profile-checkbox identidad-publica-consentimiento">
          <input type="checkbox" checked={autoriza} disabled={ocupado} onChange={e => setAutoriza(e.target.checked)} />
          <span>{datos.textoCasilla}</span>
        </label>
        <button type="button" className="profile-btn-primary" disabled={!autoriza || ocupado} onClick={() => void guardar()}>
          {ocupado ? 'Guardando…' : 'Guardar autorización'}
        </button>
      </>}
      {error && <button type="button" className="profile-btn-secondary" disabled={ocupado} onClick={() => void cargar(true)}>Actualizar autorización</button>}
    </>}
  </section>;
}
