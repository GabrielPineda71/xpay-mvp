import { useEffect, useId, useRef, useState } from 'react';
import { ApiError, get, HttpUncertainError, post } from '../api/client.ts';
import { useAuth } from '../auth/AuthContext.tsx';
import './accesos-negocio.css';

type Tipo = 'COMERCIO' | 'EMPRESA';
type Estado = 'SIN_CUENTA' | 'PENDIENTE_CORREO' | 'ACTIVO' | 'INACTIVO' | 'REQUIERE_REVISION';
export type AccesoNegocio = {
  idAcceso: number | null; idUsuario: number | null; tipo: Tipo; estado: Estado;
  idComercioAliado: number | null; idSolicitudUsuarioComercio: number | null;
  idConvenio: number | null; idEstablecimiento: number | null; nombreEstablecimiento: string | null;
  nombreNegocio: string; usuario: string | null; correo: string | null; nombres: string | null;
  rol: string; mensaje: string; revision: string; puedeInvitar: boolean; puedeReenviar: boolean;
  puedeDesactivar: boolean; puedeReactivar: boolean; estadoEnvio: string | null;
};
type ListaEmpresa = { tipo: 'EMPRESA'; idConvenio: number; nombreNegocio: string; revision: string; puedeInvitar: boolean; accesos: AccesoNegocio[] };
type Envelope<T> = { success: boolean; data: T };
type Contexto = { tipo: Tipo; id: number; nombreNegocio: string; solicitud?: number; correo?: string; nombres?: string; idEstablecimiento?: number | null; nombreEstablecimiento?: string; idAcceso?: number };
type Accion = 'invitar' | 'reenviar' | 'desactivar' | 'reactivar';
const LABEL: Record<Estado, string> = { SIN_CUENTA: 'Sin cuenta de acceso', PENDIENTE_CORREO: 'Pendiente de confirmar el correo', ACTIVO: 'Acceso activo', INACTIVO: 'Acceso desactivado', REQUIERE_REVISION: 'Requiere revisión de XPAY' };
const ACTION: Record<Accion, string> = { invitar: 'Enviar invitación', reenviar: 'Reenviar invitación', desactivar: 'Desactivar acceso', reactivar: 'Reactivar acceso' };
const STATES: Estado[] = ['SIN_CUENTA', 'PENDIENTE_CORREO', 'ACTIVO', 'INACTIVO', 'REQUIERE_REVISION'];
const validId = (n: unknown): n is number => typeof n === 'number' && Number.isSafeInteger(n) && n > 0;
const hash = (s: unknown): s is string => typeof s === 'string' && /^[a-f0-9]{64}$/i.test(s);
const normalize = (s?: string | null) => s?.trim().toLowerCase() ?? '';
const errorMessage = (e: unknown) => e instanceof Error ? e.message : 'No pudimos completar la consulta.';
const role = (tipo: Tipo) => tipo === 'COMERCIO' ? 'ADMIN_COMERCIO' : 'ADMIN_EMPRESA';
const baseFor = (c: Contexto) => c.tipo === 'COMERCIO'
  ? '/api/admin/accesos-negocio/comercios/' + c.id + '/solicitudes/' + c.solicitud
  : '/api/admin/accesos-negocio/empresas/' + c.id;

function validateAccess(raw: Envelope<AccesoNegocio>, c: Contexto): AccesoNegocio {
  const d = raw?.data;
  const onlyRemoval = d?.estado === 'REQUIERE_REVISION' && d.puedeDesactivar === true
    && !d.puedeInvitar && !d.puedeReenviar && !d.puedeReactivar && validId(d.idAcceso) && validId(d.idUsuario);
  const inactiveWithoutGrant = d?.estado === 'INACTIVO' && !d.puedeInvitar && !d.puedeReenviar
    && !d.puedeDesactivar && !d.puedeReactivar && validId(d.idAcceso) && validId(d.idUsuario);
  if (raw?.success !== true || !d || d.tipo !== c.tipo || !STATES.includes(d.estado) || !hash(d.revision)
    || d.rol !== role(c.tipo) || typeof d.nombreNegocio !== 'string' || typeof d.mensaje !== 'string'
    || ['usuario', 'correo', 'nombres', 'nombreEstablecimiento', 'estadoEnvio'].some(key => d[key as keyof AccesoNegocio] !== null && typeof d[key as keyof AccesoNegocio] !== 'string')
    || (d.estado === 'SIN_CUENTA' && (d.idAcceso !== null || d.idUsuario !== null || d.usuario !== null))
    || ['puedeInvitar', 'puedeReenviar', 'puedeDesactivar', 'puedeReactivar'].some(key => typeof d[key as keyof AccesoNegocio] !== 'boolean')
    || (d.idAcceso !== null && !validId(d.idAcceso)) || (d.idUsuario !== null && !validId(d.idUsuario))
    || (c.tipo === 'COMERCIO' && (d.idComercioAliado !== c.id || d.idSolicitudUsuarioComercio !== c.solicitud || d.idConvenio !== null || d.idEstablecimiento !== (c.idEstablecimiento ?? null)
      || (c.correo && normalize(d.correo) !== normalize(c.correo) && !onlyRemoval && !inactiveWithoutGrant)))
    || (c.tipo === 'EMPRESA' && (d.idConvenio !== c.id || d.idComercioAliado !== null || d.idSolicitudUsuarioComercio !== null || d.idEstablecimiento !== null))
    || (c.idAcceso && d.idAcceso !== c.idAcceso)) throw new Error('La respuesta no corresponde a este acceso. Actualiza la ficha.');
  if (d.estado !== 'SIN_CUENTA' && d.estado !== 'REQUIERE_REVISION' && (!validId(d.idAcceso) || !validId(d.idUsuario) || !d.usuario || !d.correo)) throw new Error('No pudimos confirmar la cuenta de acceso.');
  if ((d.puedeInvitar && d.estado !== 'SIN_CUENTA') || (d.puedeReenviar && d.estado !== 'PENDIENTE_CORREO')
    || (d.puedeDesactivar && (!validId(d.idAcceso) || !validId(d.idUsuario) || !['ACTIVO', 'PENDIENTE_CORREO', 'REQUIERE_REVISION'].includes(d.estado))) || (d.puedeReactivar && d.estado !== 'INACTIVO')) throw new Error('No pudimos confirmar los permisos de esta acción.');
  return d;
}
function validateCompany(raw: Envelope<ListaEmpresa>, c: Contexto): ListaEmpresa {
  const d = raw?.data;
  if (raw?.success !== true || !d || d.tipo !== 'EMPRESA' || d.idConvenio !== c.id
    || !hash(d.revision) || typeof d.puedeInvitar !== 'boolean' || typeof d.nombreNegocio !== 'string'
    || !Array.isArray(d.accesos)) throw new Error('No pudimos confirmar los accesos de esta empresa.');
  const ids = new Set<number>();
  for (const row of d.accesos) {
    validateAccess({ success: true, data: row }, c);
    if (!validId(row.idAcceso) || ids.has(row.idAcceso)) throw new Error('Los accesos de la empresa requieren revisión.');
    ids.add(row.idAcceso);
  }
  return d;
}
function newCompanyStatus(list: ListaEmpresa): AccesoNegocio {
  // The company context supplies a reviewed invitation revision, not an account.
  return { idAcceso: null, idUsuario: null, tipo: 'EMPRESA', estado: 'SIN_CUENTA',
    idComercioAliado: null, idSolicitudUsuarioComercio: null, idConvenio: list.idConvenio,
    idEstablecimiento: null, nombreEstablecimiento: null, nombreNegocio: list.nombreNegocio,
    usuario: null, correo: null, nombres: null, rol: 'ADMIN_EMPRESA', mensaje: 'Invita a la persona que administrará esta empresa.',
    revision: list.revision, puedeInvitar: list.puedeInvitar, puedeReenviar: false, puedeDesactivar: false, puedeReactivar: false, estadoEnvio: null };
}

function AccesoDialog({ contexto, label, onChange }: { contexto: Contexto; label: string; onChange?: () => void }) {
  const { user } = useAuth();
  const allowed = !!user && !user.roles.includes('CONSULTA_CONTABLE_XPAY')
    && user.roles.some(r => r === 'ADMIN_XPAY' || r === 'SUPERUSUARIO') && validId(contexto.id)
    && (contexto.tipo === 'EMPRESA' || validId(contexto.solicitud));
  const key = JSON.stringify([user?.idUsuario, [...(user?.roles ?? [])].sort(), allowed, contexto]);
  const contextRef = useRef(key); contextRef.current = key;
  const mounted = useRef(true), readSequence = useRef(0), writeLock = useRef(false);
  const createdAccess = useRef<number | null>(null);
  const pending = useRef<{ action: Accion; revision: string; email: string; username: string } | null>(null);
  const [open, setOpen] = useState(false), [status, setStatus] = useState<AccesoNegocio | null>(null);
  const [checking, setChecking] = useState(false), [busy, setBusy] = useState(false);
  const [uncertain, setUncertain] = useState(false), [message, setMessage] = useState('');
  const [review, setReview] = useState<Accion | null>(null);
  const [username, setUsername] = useState(''), [email, setEmail] = useState(''), [names, setNames] = useState('');
  const titleId = useId();
  const current = () => mounted.current && contextRef.current === key;
  const base = baseFor(contexto);
  useEffect(() => {
    mounted.current = true; createdAccess.current = null; pending.current = null; setOpen(false);
    setStatus(null); setChecking(false); setBusy(false); setUncertain(false); setMessage(''); setReview(null);
    setUsername(''); setEmail(''); setNames(''); if (allowed && contexto.tipo === 'COMERCIO') void consult();
    return () => { mounted.current = false; readSequence.current++; };
  }, [key]);
  function accept(d: AccesoNegocio) {
    setStatus(d);
    if (validId(d.idAcceso)) createdAccess.current = d.idAcceso;
    const p = pending.current;
    if (!p) return false;
    const changed = d.revision !== p.revision;
    const resolved = p.action === 'invitar' ? validId(d.idAcceso) && ['PENDIENTE_CORREO', 'ACTIVO'].includes(d.estado)
      : p.action === 'reenviar' ? d.estado === 'ACTIVO' || (changed && d.estado === 'PENDIENTE_CORREO')
      : p.action === 'desactivar' ? d.estado === 'INACTIVO'
      : changed && ['ACTIVO', 'PENDIENTE_CORREO'].includes(d.estado);
    if (resolved) { pending.current = null; setUncertain(false); setReview(null); setMessage(d.mensaje); onChange?.(); }
    return resolved;
  }
  async function load(): Promise<AccesoNegocio> {
    if (contexto.tipo === 'COMERCIO') return validateAccess(await get<Envelope<AccesoNegocio>>(base), contexto);
    const access = contexto.idAcceso ?? createdAccess.current;
    if (access) return validateAccess(await get<Envelope<AccesoNegocio>>(base + '/' + access), { ...contexto, idAcceso: access });
    const list = validateCompany(await get<Envelope<ListaEmpresa>>(base), contexto);
    if (pending.current?.action === 'invitar') {
      const matches = list.accesos.filter(d => normalize(d.correo) === pending.current!.email && normalize(d.usuario) === pending.current!.username);
      if (matches.length > 1) throw new Error('El resultado requiere revisión de XPAY.');
      if (matches.length === 1) return matches[0];
    }
    return newCompanyStatus(list);
  }
  async function consult(afterWrite = false) {
    if (!allowed || !current() || (!afterWrite && writeLock.current)) return;
    const seq = ++readSequence.current; setChecking(true); if (!afterWrite) setMessage('');
    try { const d = await load(); if (current() && seq === readSequence.current) accept(d); }
    catch (e) { if (current() && seq === readSequence.current) { setStatus(null); setMessage(errorMessage(e)); } }
    finally { if (current() && seq === readSequence.current) setChecking(false); }
  }
  function startReview(action: Accion) {
    if (!status || busy || checking || uncertain) return;
    if (action === 'invitar') {
      if (!/^[a-z0-9][a-z0-9._-]{2,99}$/.test(normalize(username))) { setMessage('Escribe un usuario de 3 a 100 caracteres, sin espacios.'); return; }
      if (contexto.tipo === 'EMPRESA' && (!names.trim() || !/^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(email.trim()))) { setMessage('Completa el nombre y un correo válido.'); return; }
    }
    if (action === 'invitar') setUsername(normalize(username));
    setMessage(''); setReview(action);
  }
  function can(action: Accion, d: AccesoNegocio) {
    return action === 'invitar' ? d.puedeInvitar : action === 'reenviar' ? d.puedeReenviar : action === 'desactivar' ? d.puedeDesactivar : d.puedeReactivar;
  }
  async function execute() {
    if (!allowed || !current() || !open || !status || !review || !can(review, status) || busy || checking || uncertain || writeLock.current) return;
    const action = review, priorRevision = status.revision;
    const body = action === 'invitar' ? { nombreUsuario: normalize(username), revision: priorRevision,
      ...(contexto.tipo === 'EMPRESA' ? { correo: email.trim(), nombres: names.trim() } : {}) } : { revision: priorRevision };
    const target = contexto.tipo === 'COMERCIO' || action === 'invitar' ? base : base + '/' + status.idAcceso;
    pending.current = { action, revision: priorRevision, email: normalize(contexto.tipo === 'COMERCIO' ? status.correo : email || status.correo), username: action === 'invitar' ? normalize(username) : normalize(status.usuario) };
    writeLock.current = true; setBusy(true); setMessage('');
    try {
      const d = validateAccess(await post<Envelope<AccesoNegocio>>(target + '/' + action, body), contexto);
      if (current()) {
        if (action === 'invitar' ? d.usuario !== normalize(username) || normalize(d.correo) !== pending.current?.email
          : d.idAcceso !== status.idAcceso || d.idUsuario !== status.idUsuario) throw new Error('La respuesta no corresponde a esta cuenta. Consulta el acceso.');
        if ((action === 'invitar' || action === 'reenviar') && d.estado !== 'PENDIENTE_CORREO'
          || action === 'desactivar' && d.estado !== 'INACTIVO'
          || action === 'reactivar' && !['ACTIVO', 'PENDIENTE_CORREO'].includes(d.estado)) throw new Error('No pudimos confirmar el cambio de acceso.');
        const refreshed = accept(d); pending.current = null; setReview(null); setUncertain(false);
        setMessage(d.mensaje); if (!refreshed) onChange?.();
      }
    } catch (e) {
      if (!current()) return;
      setReview(null); setStatus(null);
      if (e instanceof HttpUncertainError || !(e instanceof ApiError) || e.status >= 500) {
        setUncertain(true); setMessage('No pudimos confirmar el resultado. Consultaremos el acceso sin repetir el envío.');
        await consult(true);
      } else { pending.current = null; setMessage(e.message); if (e.status === 409) await consult(true); }
    } finally { writeLock.current = false; if (mounted.current) setBusy(false); }
  }
  function close() { if (!busy && !checking) { setOpen(false); setReview(null); } }
  if (!allowed) return null;
  return <>
    {contexto.tipo === 'COMERCIO' && <p style={{ fontSize: '.8rem', margin: '.25rem 0' }} role="status">{status?.estado === 'PENDIENTE_CORREO' ? 'Invitación enviada: falta confirmar el correo' : status ? LABEL[status.estado] : checking ? 'Consultando acceso...' : message}</p>}
    <button type="button" className="btn-link" onClick={() => {
      if (contexto.tipo === 'EMPRESA' && !contexto.idAcceso && !uncertain && createdAccess.current) {
        createdAccess.current = null; setUsername(''); setEmail(''); setNames(''); setStatus(null);
      }
      setOpen(true); void consult();
    }}>{label}</button>
    {open && <div style={{ position: 'fixed', inset: 0, zIndex: 1000, padding: '1rem', overflowY: 'auto', background: 'rgba(0,0,0,.35)', display: 'flex', justifyContent: 'center', alignItems: 'flex-start' }}>
      <section className="acceso-negocio-admin" role="dialog" aria-modal="true" aria-labelledby={titleId} onKeyDown={e => { if (e.key === 'Escape') close(); }}
        style={{ margin: '2rem auto', maxWidth: 560, width: '100%', padding: '1.25rem', borderRadius: 10, background: '#fff', overflowWrap: 'anywhere' }}>
        <h3 id={titleId}>Acceso del administrador</h3>
        <p><strong>{status?.nombreNegocio ?? contexto.nombreNegocio}</strong></p>
        {contexto.tipo === 'COMERCIO' && <p>{status?.nombreEstablecimiento ?? contexto.nombreEstablecimiento ?? 'Administrador de todas las sedes del comercio'}</p>}
        {checking && <p role="status">Consultando acceso...</p>}
        {status && <><p><strong>{LABEL[status.estado]}</strong></p><p>{status.mensaje}</p></>}
        {message && <p role="status">{message}</p>}
        {status?.estado === 'SIN_CUENTA' && !review && <>
          {contexto.tipo === 'EMPRESA' && <>
            <label>Nombre del administrador<input value={names} maxLength={200} disabled={busy || uncertain} onChange={e => setNames(e.target.value)} /></label>
            <label>Correo del administrador<input type="email" value={email} maxLength={200} disabled={busy || uncertain} onChange={e => setEmail(e.target.value)} /></label>
          </>}
          {contexto.tipo === 'COMERCIO' && <p>{status.nombres ?? contexto.nombres} · {status.correo ?? contexto.correo}</p>}
          <label>Usuario para ingresar<input value={username} maxLength={100} autoComplete="off" autoCapitalize="none" disabled={busy || uncertain} onChange={e => setUsername(e.target.value)} /></label>
          <p>La persona recibirá un enlace para confirmar su correo y crear su contraseña.</p>
        </>}
        {status && status.estado !== 'SIN_CUENTA' && <p>Usuario: <strong>{status.usuario}</strong><br />Correo: {status.correo}</p>}
        {status?.estado === 'REQUIERE_REVISION' && status.puedeDesactivar && <p>Solo puedes retirar este acceso mientras XPAY revisa la ficha.</p>}
        {status?.estado === 'PENDIENTE_CORREO' && <p>El titular debe abrir la invitación recibida en su correo para activar el acceso.</p>}
        {review && <div role="group" aria-label="Confirmar acción">
          <p><strong>{ACTION[review]}</strong></p>
          <p>{status?.nombreNegocio} · {role(contexto.tipo) === 'ADMIN_COMERCIO' ? 'Administrador del comercio' : 'Administrador de empresa'}</p>
          <p>Usuario: {review === 'invitar' ? normalize(username) : status?.usuario}<br />Correo: {review === 'invitar' && contexto.tipo === 'EMPRESA' ? email.trim() : status?.correo}</p>
          {review === 'reenviar' && <p>Se enviará una invitación nueva y el enlace anterior dejará de servir.</p>}
          {review === 'desactivar' && <p>Se retirará el acceso a este negocio y se cerrarán sus sesiones. Sus saldos se conservan.</p>}
          {review === 'reactivar' && <p>Se restablecerá el acceso a este negocio conforme al estado de su correo.</p>}
        </div>}
        <div style={{ display: 'flex', gap: '.75rem', flexWrap: 'wrap', marginTop: '1rem' }}>
          {!review && status && (['invitar', 'reenviar', 'desactivar', 'reactivar'] as Accion[]).filter(a => can(a, status)).map(action =>
            <button key={action} type="button" disabled={busy || checking || uncertain} onClick={() => startReview(action)}>{ACTION[action]}</button>)}
          {review && <>
            <button type="button" disabled={busy || checking || uncertain} onClick={() => void execute()}>{busy ? 'Procesando...' : 'Confirmar ' + ACTION[review].toLowerCase()}</button>
            <button type="button" disabled={busy || checking} onClick={() => setReview(null)}>Cancelar</button>
          </>}
          <button type="button" disabled={busy || checking} onClick={() => void consult()}>Consultar acceso</button>
          <button type="button" disabled={busy || checking} onClick={close}>Cerrar</button>
        </div>
        {uncertain && <p role="note">El resultado sigue por confirmar. Consulta el acceso antes de repetir una acción.</p>}
      </section>
    </div>}
  </>;
}

export function InvitarAdministradorComercio({ comercio, solicitud, nombreEstablecimiento, onChange }: {
  comercio: { idComercioAliado: number; nombreComercial: string };
  solicitud: { idUsuarioSolicitado: number; correo?: string; nombres: string; rolSolicitado: string; idEstablecimiento?: number | null };
  nombreEstablecimiento?: string; onChange?: () => void;
}) {
  if (solicitud.rolSolicitado !== 'ADMIN_COMERCIO') return null;
  return <AccesoDialog contexto={{ tipo: 'COMERCIO', id: comercio.idComercioAliado, nombreNegocio: comercio.nombreComercial,
    solicitud: solicitud.idUsuarioSolicitado, correo: solicitud.correo, nombres: solicitud.nombres,
    idEstablecimiento: solicitud.idEstablecimiento, nombreEstablecimiento }} label="Invitar administrador" onChange={onChange} />;
}

export function AccesosEmpresaSection({ convenio }: { convenio: { idConvenio: number; nombreEmpresa: string } }) {
  const { user } = useAuth();
  const allowed = !!user && !user.roles.includes('CONSULTA_CONTABLE_XPAY') && user.roles.some(r => r === 'ADMIN_XPAY' || r === 'SUPERUSUARIO');
  const context: Contexto = { tipo: 'EMPRESA', id: convenio.idConvenio, nombreNegocio: convenio.nombreEmpresa };
  const scope = JSON.stringify([user?.idUsuario, [...(user?.roles ?? [])].sort(), allowed, convenio.idConvenio]);
  const current = useRef(scope); current.current = scope;
  const mounted = useRef(true), sequence = useRef(0);
  const [list, setList] = useState<ListaEmpresa | null>(null), [message, setMessage] = useState('');
  const [checking, setChecking] = useState(false);
  async function refresh() {
    if (!allowed) return;
    const seq = ++sequence.current; setChecking(true); setMessage('');
    try { const data = validateCompany(await get<Envelope<ListaEmpresa>>(baseFor(context)), context);
      if (mounted.current && current.current === scope && seq === sequence.current) setList(data);
    } catch (e) { if (mounted.current && current.current === scope && seq === sequence.current) { setList(null); setMessage(errorMessage(e)); } }
    finally { if (mounted.current && current.current === scope && seq === sequence.current) setChecking(false); }
  }
  useEffect(() => {
    mounted.current = true; setList(null); setMessage(''); if (allowed) void refresh();
    return () => { mounted.current = false; sequence.current++; };
  }, [scope]);
  if (!allowed) return null;
  return <section aria-label="Accesos de empresa por correo" style={{ marginBottom: '1.25rem', padding: '1rem', border: '1px solid #cbd5e0', borderRadius: 8 }}>
    <h4>Invitaciones de acceso</h4>
    <p>El administrador confirma su correo y elige su contraseña para ingresar al panel de la empresa.</p>
    <AccesoDialog contexto={context} label="Invitar administrador de empresa" onChange={() => void refresh()} />
    <button type="button" disabled={checking} onClick={() => void refresh()} style={{ marginLeft: '.75rem' }}>Actualizar accesos</button>
    {checking && <p role="status">Consultando accesos...</p>}
    {message && <p role="status">{message}</p>}
    {list?.accesos.map(item => <div key={item.idAcceso} style={{ paddingTop: '.75rem' }}>
      <p>{item.usuario} · {item.correo} · {LABEL[item.estado]}</p>
      <AccesoDialog contexto={{ ...context, idAcceso: item.idAcceso! }} label={'Revisar acceso de ' + item.usuario} onChange={() => void refresh()} />
    </div>)}
  </section>;
}
