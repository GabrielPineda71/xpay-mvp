import { useCallback, useEffect, useRef, useState, type FormEvent, type KeyboardEvent } from 'react';
import { useSearchParams } from 'react-router-dom';
import { get, post, HttpUncertainError } from '../api/client.ts';
import { useAuth } from '../auth/AuthContext.tsx';
import { actorSesionFinanciero } from '../utils/intencionFinanciera.ts';
import { fmtDate, fmtMoney } from '../utils.ts';
import './AdminRecargasConciliacionPage.css';

export interface CasoRecarga {
  idCaso: number; pagoEnmascarado: string; fecha: string; valor: number | null; moneda: string | null;
  estado: string; motivo: string; fuente: string; referenciaQr: string | null; ultimaConsulta: string | null;
  huellaRevision: string; puedeAsignar: boolean; idUsuarioDestino: number | null;
  usuarioDestino: string | null; idRecarga: number | null;
}
interface Destinatario { idUsuario: number; usuario: string; nombreCompleto: string; documentoEnmascarado: string; }
interface Bandeja { items: CasoRecarga[]; total: number; pagina: number; tamanio: number; }
interface Api<T> { success: boolean; data: T; }
const BASE = '/api/admin/recargas-breb/conciliacion';
const puedeRevisar = (c: CasoRecarga) => c.puedeAsignar && c.estado !== 'APLICADA'
  && /^[a-f0-9]{64}$/i.test(c.huellaRevision) && Number.isFinite(c.valor) && Number(c.valor) > 0;
const soporteValido = (s: string) => s.trim().length >= 10 && s.trim().length <= 200 && !/[\u0000-\u001f\u007f]/.test(s);

export function AdminRecargasConciliacionPage() {
  const { user } = useAuth();
  const autorizado = user?.roles.some(r => r === 'ADMIN_XPAY' || r === 'SUPERUSUARIO') === true;
  const [params, setParams] = useSearchParams();
  const casoParam = params.get('caso');
  const idCaso = casoParam !== null && /^[1-9]\d*$/.test(casoParam) && Number.isSafeInteger(Number(casoParam))
    ? Number(casoParam) : null;
  const [pagina, setPagina] = useState(1);
  const [bandeja, setBandeja] = useState<Bandeja | null>(null);
  const [detalle, setDetalle] = useState<CasoRecarga | null>(null);
  const [revision, setRevision] = useState(false);
  const [texto, setTexto] = useState('');
  const [personas, setPersonas] = useState<Destinatario[]>([]);
  const [persona, setPersona] = useState<Destinatario | null>(null);
  const [soporte, setSoporte] = useState('');
  const [confirma, setConfirma] = useState(false);
  const [cargando, setCargando] = useState(false);
  const [buscando, setBuscando] = useState(false);
  const [guardando, setGuardando] = useState(false);
  const [incierto, setIncierto] = useState(false);
  const [mensaje, setMensaje] = useState('');
  const [error, setError] = useState('');
  const activo = useRef(false);
  const version = useRef(0);
  const busqueda = useRef(0);
  const envio = useRef(false);
  const dialogo = useRef<HTMLDivElement>(null);
  const titulo = useRef<HTMLHeadingElement>(null);
  const contexto = `${user?.idUsuario ?? ''}:${user?.token ?? ''}:${autorizado}`;
  const actual = useRef(contexto); actual.current = contexto;
  const casoActual = useRef(idCaso); casoActual.current = idCaso;

  useEffect(() => { activo.current = true; return () => { activo.current = false; version.current++; busqueda.current++; }; }, []);
  const cargar = useCallback(async () => {
    if (!autorizado) return;
    const n = ++version.current;
    setCargando(true); setError('');
    try {
      const r = await get<Api<Bandeja>>(`${BASE}?pagina=${pagina}&tamanio=20`);
      if (!activo.current || n !== version.current || actual.current !== contexto) return;
      if (!r.success || !Array.isArray(r.data?.items)) throw new Error('No pudimos consultar las recargas.');
      setBandeja(r.data);
    } catch (e) {
      if (activo.current && n === version.current && actual.current === contexto)
        setError(e instanceof Error ? e.message : 'No pudimos consultar las recargas.');
    } finally {
      if (activo.current && n === version.current && actual.current === contexto) setCargando(false);
    }
  }, [autorizado, pagina, contexto]);

  useEffect(() => {
    setDetalle(null); setRevision(false); setPersonas([]); setPersona(null); setConfirma(false);
    setSoporte(''); setIncierto(false); setMensaje('');
    void cargar();
    return () => { version.current++; busqueda.current++; };
  }, [cargar]);

  const consultarCaso = useCallback(async (id: number): Promise<CasoRecarga | null> => {
    const contextoEnvio = contexto;
    const r = await get<Api<CasoRecarga>>(`${BASE}/${id}`);
    if (!activo.current || actual.current !== contextoEnvio || casoActual.current !== id) return null;
    if (!r.success || r.data?.idCaso !== id) throw new Error('No pudimos confirmar este caso.');
    setDetalle(r.data);
    return r.data;
  }, [contexto]);

  useEffect(() => {
    if (!autorizado || idCaso === null) return;
    let vigente = true;
    void consultarCaso(idCaso).catch(e => {
      if (vigente && actual.current === contexto) setError((e as Error).message);
    });
    return () => { vigente = false; };
  }, [autorizado, idCaso, consultarCaso, contexto]);

  useEffect(() => { if (revision) titulo.current?.focus(); }, [revision]);

  function abrir(caso: CasoRecarga) {
    if (guardando || envio.current) return;
    casoActual.current = caso.idCaso; busqueda.current++;
    setDetalle(caso); setRevision(false); setIncierto(false); setMensaje(''); setError('');
    setPersona(null); setPersonas([]); setTexto(''); setSoporte(''); setConfirma(false);
    setParams({ caso: String(caso.idCaso) });
  }
  function cerrar() {
    if (guardando || envio.current) return;
    busqueda.current++;
    setRevision(false); setPersona(null); setPersonas([]); setConfirma(false); setSoporte('');
  }
  function teclado(e: KeyboardEvent<HTMLDivElement>) {
    if (e.key === 'Escape') { e.preventDefault(); cerrar(); }
    if (e.key !== 'Tab') return;
    const controles = [...(dialogo.current?.querySelectorAll<HTMLElement>('button:not(:disabled),input:not(:disabled),[tabindex="0"]') ?? [])];
    if (!controles.length) { e.preventDefault(); return; }
    const i = controles.indexOf(document.activeElement as HTMLElement);
    if (i < 0 || (!e.shiftKey && i === controles.length - 1) || (e.shiftKey && i === 0)) {
      e.preventDefault(); controles[e.shiftKey ? controles.length - 1 : 0].focus();
    }
  }
  async function buscar(e: FormEvent) {
    e.preventDefault();
    const q = texto.trim();
    if (q.length < 2 || guardando) return;
    const n = ++busqueda.current; const antes = contexto; const casoBuscado = casoActual.current;
    setBuscando(true); setPersonas([]); setPersona(null); setConfirma(false); setError('');
    try {
      const r = await get<Api<Destinatario[]>>(`${BASE}/destinatarios?texto=${encodeURIComponent(q)}`);
      if (!activo.current || actual.current !== antes || n !== busqueda.current || casoActual.current !== casoBuscado) return;
      if (!r.success || !Array.isArray(r.data)) throw new Error('No pudimos buscar a la persona.');
      setPersonas(r.data.map(p => ({ idUsuario: p.idUsuario, usuario: p.usuario,
        nombreCompleto: p.nombreCompleto, documentoEnmascarado: p.documentoEnmascarado })));
    } catch (err) {
      if (activo.current && actual.current === antes && n === busqueda.current) setError((err as Error).message);
    } finally { if (activo.current && actual.current === antes && n === busqueda.current) setBuscando(false); }
  }

  async function actualizarBanco() {
    if (!detalle || envio.current) return;
    const antes = contexto; const id = detalle.idCaso;
    envio.current = true; setGuardando(true); setError(''); setMensaje('');
    try {
      const actor = actorSesionFinanciero();
      if (actor.idUsuario !== user?.idUsuario || actor.token !== user.token) throw new Error('Tu sesión cambió. Vuelve a ingresar.');
      const r = await post<Api<CasoRecarga>>(`${BASE}/${id}/consultar`, {}, { Authorization: `Bearer ${actor.token}` }, 60_000);
      if (!activo.current || actual.current !== antes || casoActual.current !== id) return;
      if (!r.success || r.data.idCaso !== id) throw new Error('No pudimos confirmar este caso.');
      setDetalle(r.data); setMensaje(r.data.estado === 'APLICADA' ? 'Abono confirmado.' : 'Confirmación bancaria actualizada.');
      await cargar();
    } catch (e) {
      if (activo.current && actual.current === antes && casoActual.current === id) {
        try { await consultarCaso(id); } catch { /* El mismo caso permanece en la URL. */ }
        setError(e instanceof HttpUncertainError ? 'La consulta sigue pendiente. Revisa el estado de este mismo caso.' : (e as Error).message);
      }
    } finally { envio.current = false; if (activo.current && actual.current === antes) setGuardando(false); }
  }

  async function asignar() {
    if (!detalle || !persona || !puedeRevisar(detalle) || !confirma || !soporteValido(soporte) || envio.current || incierto) return;
    const caso = detalle; const destino = persona; const antes = contexto;
    envio.current = true; setGuardando(true); setError(''); setMensaje('');
    try {
      const actor = actorSesionFinanciero();
      if (actor.idUsuario !== user?.idUsuario || actor.token !== user.token) throw new Error('Tu sesión cambió. Vuelve a ingresar.');
      const r = await post<Api<CasoRecarga>>(`${BASE}/${caso.idCaso}/asignar`, {
        idUsuarioDestino: destino.idUsuario, referenciaSoporte: soporte.trim(),
        huellaRevision: caso.huellaRevision, confirmaTitularidad: true,
      }, { Authorization: `Bearer ${actor.token}` }, 60_000);
      if (!activo.current || actual.current !== antes || casoActual.current !== caso.idCaso) return;
      if (!r.success || r.data.idCaso !== caso.idCaso || r.data.estado !== 'APLICADA') throw new HttpUncertainError('No se confirmó el abono.');
      setDetalle(r.data); setRevision(false); setMensaje('Abono confirmado. El comprobante quedó registrado.');
      await cargar();
    } catch (e) {
      if (activo.current && actual.current === antes && casoActual.current === caso.idCaso) {
        setIncierto(true);
        try {
          const recuperado = await consultarCaso(caso.idCaso);
          if (recuperado?.estado === 'APLICADA') {
            setRevision(false); setMensaje('El abono ya estaba confirmado. Se recuperó el resultado sin repetirlo.');
            await cargar(); return;
          }
        } catch { /* No se repite el POST si tampoco llegó el GET. */ }
        setError(e instanceof HttpUncertainError
          ? 'El resultado sigue pendiente. Consulta el estado de este mismo abono antes de continuar.'
          : (e as Error).message);
      }
    } finally { envio.current = false; if (activo.current && actual.current === antes) setGuardando(false); }
  }

  async function recuperar() {
    if (!detalle || envio.current) return;
    setError('');
    try {
      const r = await consultarCaso(detalle.idCaso);
      if (r?.estado === 'APLICADA') {
        setRevision(false); setMensaje('Abono confirmado.'); await cargar();
      } else if (r) setMensaje('El caso sigue pendiente. Conserva esta referencia para revisar su resolución.');
    } catch (e) { setError((e as Error).message); }
  }

  if (!autorizado) return <div className="page"><h2>Recargas por conciliar</h2><p>No tienes acceso a esta sección.</p></div>;
  return <div className="page recargas-conciliacion">
    <h2>Recargas por conciliar</h2>
    <p>Revisa los pagos recibidos que todavía no se han abonado a una Wallet.</p>
    <button type="button" disabled={cargando || guardando} onClick={() => void cargar()}>Actualizar bandeja</button>
    {mensaje && <p role="status" className="recargas-ok">{mensaje}</p>}
    {error && !revision && <p role="alert" className="error-msg">{error}</p>}
    {cargando && <p role="status">Consultando recargas…</p>}
    {bandeja && !cargando && <>
      <p>{bandeja.total} recarga(s) pendiente(s).</p>
      <div className="recargas-casos">{bandeja.items.map(c => <article key={c.idCaso}>
        <h3>Recarga #{c.idCaso}</h3><strong>{c.valor === null ? 'Monto por confirmar' : fmtMoney(c.valor)}</strong>
        <p>{c.motivo}</p><p>Registrada: {fmtDate(c.fecha)}</p>
        <button type="button" disabled={guardando} onClick={() => abrir(c)}>Revisar recarga #{c.idCaso}</button>
      </article>)}</div>
      <div className="recargas-paginacion">
        <button type="button" disabled={pagina <= 1 || guardando} onClick={() => setPagina(p => p - 1)}>Anterior</button>
        <span>Página {pagina}</span>
        <button type="button" disabled={pagina * bandeja.tamanio >= bandeja.total || guardando} onClick={() => setPagina(p => p + 1)}>Siguiente</button>
      </div>
    </>}
    {detalle && !revision && <section className="recargas-detalle" aria-label="Detalle de recarga">
      <h3>Recarga #{detalle.idCaso}</h3>
      <p><strong>{detalle.valor === null ? 'Monto por confirmar' : fmtMoney(detalle.valor)}</strong> · Pago {detalle.pagoEnmascarado}</p>
      <p>{detalle.motivo}</p>
      {detalle.estado === 'APLICADA' ? <p role="status">Abono registrado{detalle.usuarioDestino ? ` en la cuenta ${detalle.usuarioDestino}` : ''}.</p> : <>
        <button type="button" disabled={guardando} onClick={() => void actualizarBanco()}>Consultar banco</button>
        <button type="button" disabled={guardando} onClick={() => void recuperar()}>Consultar estado de este abono</button>
        {puedeRevisar(detalle) && !incierto && <button type="button" disabled={guardando} onClick={() => { setRevision(true); setError(''); }}>Revisar asignación</button>}
      </>}
    </section>}
    {revision && detalle && <div className="recargas-dialogo-fondo"><div role="dialog" aria-modal="true"
      aria-labelledby="recarga-revision-titulo" className="recargas-dialogo" ref={dialogo} onKeyDown={teclado}>
      <h3 id="recarga-revision-titulo" tabIndex={-1} ref={titulo}>Asignar recarga de {detalle.valor === null ? 'monto por confirmar' : fmtMoney(detalle.valor)}</h3>
      <form onSubmit={e => void buscar(e)}><label htmlFor="recarga-buscar">Buscar usuario, nombre o documento</label>
        <input id="recarga-buscar" value={texto} onChange={e => setTexto(e.target.value)} maxLength={80} disabled={guardando || incierto} />
        <button type="submit" disabled={texto.trim().length < 2 || buscando || guardando || incierto}>Buscar persona</button>
      </form>
      <fieldset disabled={guardando || incierto}><legend>Persona destinataria</legend>
        {personas.length === 0 && <p>Busca una persona con Wallet activa.</p>}
        {personas.map(p => <label className="recargas-persona" key={p.idUsuario}>
          <input type="radio" name="recarga-persona" checked={persona?.idUsuario === p.idUsuario}
            onChange={() => { setPersona(p); setConfirma(false); }} />
          <span>{p.nombreCompleto || p.usuario} ({p.usuario}) · {p.documentoEnmascarado}</span>
        </label>)}
      </fieldset>
      <label htmlFor="recarga-soporte">Referencia del soporte bancario o de la revisión</label>
      <input id="recarga-soporte" value={soporte} onChange={e => setSoporte(e.target.value)} maxLength={200} disabled={guardando || incierto} />
      <label className="recargas-persona"><input type="checkbox" checked={confirma} disabled={!persona || guardando || incierto}
        onChange={e => setConfirma(e.target.checked)} />Confirmé con el soporte que este pago pertenece a la persona seleccionada.</label>
      {error && <p role="alert" className="error-msg">{error}</p>}
      {incierto && <button type="button" disabled={guardando} onClick={() => void recuperar()}>Consultar estado de este abono</button>}
      <div className="recargas-acciones"><button type="button" disabled={guardando} onClick={cerrar}>Cerrar revisión</button>
        <button type="button" onClick={() => void asignar()} disabled={!persona || !confirma || !soporteValido(soporte) || guardando || incierto || !puedeRevisar(detalle)}>
          {guardando ? 'Confirmando…' : 'Confirmar abono a Wallet'}
        </button></div>
    </div></div>}
  </div>;
}
