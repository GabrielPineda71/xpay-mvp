import { useEffect, useRef, useState } from 'react';
import { get, post, HttpUncertainError } from '../../api/client.ts';
import { useAuth } from '../../auth/AuthContext.tsx';

type Comercio = { idComercioAliado: number; nombreComercial: string; nit: string; estado: string; fechaInicioConvenio?: string; fechaFinConvenio?: string };
type Habilitacion = { habilitado: boolean; idComercioAliado: number; idComercio?: number | null; idWallet?: number | null; estado?: string; creado?: boolean };
type Envelope = { success: boolean; data: Habilitacion };
const validId = (id: unknown): id is number => typeof id === 'number' && Number.isSafeInteger(id) && id > 0;

export function HabilitarComercioOperativoSection({ comercio, onHabilitado }: { comercio: Comercio; onHabilitado: (id: number) => void }) {
  const { user } = useAuth();
  const allowed = !!user && !user.roles.includes('CONSULTA_CONTABLE_XPAY') && user.roles.some(r => r === 'ADMIN_XPAY' || r === 'SUPERUSUARIO');
  const [status, setStatus] = useState<Habilitacion | null>(null);
  const [busy, setBusy] = useState(false);
  const [checking, setChecking] = useState(true);
  const [review, setReview] = useState(false);
  const [uncertain, setUncertain] = useState(false);
  const [message, setMessage] = useState('');
  const start = comercio.fechaInicioConvenio?.slice(0, 10), end = comercio.fechaFinConvenio?.slice(0, 10);
  const fechasCompletas = !!start && !!end && /^\d{4}-\d{2}-\d{2}$/.test(start) && /^\d{4}-\d{2}-\d{2}$/.test(end) && start <= end;
  const context = `${user?.idUsuario ?? ''}|${comercio.idComercioAliado}|${allowed}|${comercio.estado}|${start}|${end}`;
  const contextRef = useRef(context); contextRef.current = context;
  const sequence = useRef(0), writeLock = useRef(false), mounted = useRef(true);
  const base = `/api/comercios-aliados/admin/${comercio.idComercioAliado}`;
  const current = () => mounted.current && contextRef.current === context;
  function validate(response: Envelope, wasPost = false) {
    const value = response?.data;
    if (!response?.success || !value || value.idComercioAliado !== comercio.idComercioAliado) throw new Error('La respuesta no corresponde a este comercio.');
    if (wasPost && value.habilitado !== true) throw new Error('No pudimos confirmar la habilitación completa.');
    if ((wasPost || value.habilitado === true) && (!validId(value.idComercio) || !validId(value.idWallet) || value.estado !== 'ACTIVO')) throw new Error('No pudimos confirmar la habilitación completa.');
    if (!wasPost && typeof value.habilitado !== 'boolean') throw new Error('No pudimos confirmar el estado del comercio.');
    if (!value.habilitado && (value.idComercio != null || value.idWallet != null)) throw new Error('El estado del comercio requiere revisión.');
    return { ...value, habilitado: wasPost || value.habilitado };
  }
  async function consult() {
    const seq = ++sequence.current; setChecking(true);
    try {
      const next = validate(await get<Envelope>(base + '/habilitacion-operativa'));
      if (!current() || seq !== sequence.current) return;
      setStatus(next);
      if (next.habilitado) { setUncertain(false); setReview(false); setMessage('Comercio habilitado. Su Wallet está vinculada.'); onHabilitado(next.idComercio!); }
    } catch (e) { if (current() && seq === sequence.current) { setStatus(null); setMessage((e as Error).message); } }
    finally { if (current() && seq === sequence.current) setChecking(false); }
  }
  useEffect(() => {
    mounted.current = true; setStatus(null); setReview(false); setUncertain(false); setMessage('');
    if (allowed) void consult(); else setChecking(false);
    return () => { mounted.current = false; sequence.current++; };
  }, [context, allowed]);
  async function enable() {
    if (!allowed || !review || !current() || busy || writeLock.current || checking || !status || status.habilitado || uncertain || !fechasCompletas || comercio.estado !== 'ACTIVO') return;
    writeLock.current = true; setBusy(true); setMessage('');
    try {
      const next = validate(await post<Envelope>(base + '/habilitar-operativo', {}), true);
      if (!current()) return;
      setStatus(next); setReview(false); setUncertain(false); setMessage(next.creado ? 'Comercio habilitado. La nueva Wallet inicia con saldo $0.' : 'Este comercio ya estaba habilitado. Se conserva la misma Wallet.');
      onHabilitado(next.idComercio!);
    } catch (e) {
      if (!current()) return;
      if (e instanceof HttpUncertainError || !(e instanceof Error) || !('status' in e)) {
        setUncertain(true); setReview(false); setMessage('No pudimos confirmar el resultado. Consulta el estado; no vuelvas a habilitarlo.');
        await consult();
      } else setMessage(e.message);
    } finally { writeLock.current = false; if (mounted.current) setBusy(false); }
  }
  if (!allowed) return null;
  return <section aria-label="Habilitación del comercio" style={{ marginBottom: '1.5rem', padding: '1rem', border: '1px solid #cbd5e0', borderRadius: 8 }}>
    <h3>Wallet del comercio</h3>
    {checking && <p role="status">Consultando habilitación...</p>}
    {message && <p role="status">{message}</p>}
    {status?.habilitado ? <p>Wallet #{status.idWallet} · Activa</p> : <>
      <p>Después de revisar el convenio, habilita el comercio para crear su Wallet con saldo $0.</p>
      {!fechasCompletas && <p>Completa las fechas de inicio y fin del convenio en la ficha del comercio.</p>}
      {comercio.estado !== 'ACTIVO' && <p>El comercio debe estar activo para habilitar su Wallet.</p>}
      <button type="button" disabled={checking || busy || uncertain || !status || !fechasCompletas || comercio.estado !== 'ACTIVO'} onClick={() => setReview(true)}>Habilitar comercio</button>
    </>}
    <button type="button" disabled={busy || checking} onClick={() => void consult()} style={{ marginLeft: '1rem' }}>Consultar habilitación</button>
    {review && <div role="dialog" aria-modal="true" aria-label="Revisar habilitación" style={{ marginTop: '1rem' }}>
      <h4>Revisar habilitación</h4><p>{comercio.nombreComercial} · NIT {comercio.nit}</p>
      <p>Se creará y vinculará una Wallet del comercio con saldo $0. Los usuarios y las condiciones del convenio se administran por separado.</p>
      <button type="button" disabled={busy || checking} onClick={() => void enable()}>{busy ? 'Habilitando...' : 'Confirmar habilitación'}</button>
      <button type="button" disabled={busy} onClick={() => setReview(false)} style={{ marginLeft: '1rem' }}>Cancelar</button>
    </div>}
  </section>;
}
