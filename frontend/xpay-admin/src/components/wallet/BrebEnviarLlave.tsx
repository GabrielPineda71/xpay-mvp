import { useCallback, useEffect, useRef, useState, type FormEvent } from 'react';
import { ApiError, HttpUncertainError, get, post } from '../../api/client.ts';
import { actorFinanciero, cabecerasFinancieras, finalizarIntencion, intencionPendiente, prepararIntencion, vincularIntencion, type ActorFinanciero, type IntencionFinanciera } from '../../utils/intencionFinanciera.ts';
import { esPinValido, estadoPinValido, MENSAJE_FORMATO_PIN, soloDigitosPin, type EstadoPin } from '../../utils/pinTransaccional.ts';
import { PinTransaccionalSection } from '../profile/PinTransaccionalSection.tsx';
import { fmtMoney } from '../../utils.ts';
import './BrebEnviarLlave.css';

interface Preparacion {
  idPreparacion: string; monto: number; moneda: string; keyType: string; keyValueMasked: string;
  titularNombreMasked: string; entidadFinanciera: string; cuentaMasked: string; vigenteHasta: string;
}
interface Resultado {
  idBrebRetiro: number; valor: number; moneda: string; estado: string; motivoRechazo?: string | null; idPreparacion?: string | null;
}
interface Pendiente { intencion: IntencionFinanciera; legado: boolean; }
interface Props {
  user: ActorFinanciero; base: string; saldoDisponible?: number; nombreOrigen?: string;
  permitirNuevo?: boolean;
  actualizar?: () => void | Promise<unknown>; onAbrirLegado?: () => void;
}
const GUID = /^[a-f0-9]{8}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{4}-[a-f0-9]{12}$/i;
const TIPOS = [['ID','Cédula o NIT'],['PHONE','Celular'],['EMAIL','Correo'],['ALPHA','Alias'],['BCODE','Código Bre-B']];
const LEGADO = '/api/breb/retiros/real';
const TERMINALES = ['LIQUIDADO', 'RECHAZADO', 'ERROR', 'CANCELADO'];
const ESTADOS = ['CREADO', 'PENDIENTE_ENVIO_PASSPORT', 'ENVIADO_PASSPORT', ...TERMINALES];
const montoValido = (n: number) => Number.isFinite(n) && n >= 0.01 && Number.isSafeInteger(Math.round(n * 100)) && Number(n.toFixed(2)) === n;
const vigente = (p: Preparacion) => Number.isFinite(Date.parse(p.vigenteHasta)) && Date.parse(p.vigenteHasta) > Date.now();
function preparacionValida(p: Preparacion | undefined, monto?: number): p is Preparacion {
  return !!p && GUID.test(p.idPreparacion) && p.idPreparacion !== '00000000-0000-0000-0000-000000000000'
    && montoValido(p.monto) && (monto === undefined || p.monto === monto) && p.moneda === 'COP'
    && TIPOS.some(([t]) => t === p.keyType) && typeof p.keyValueMasked === 'string' && !!p.keyValueMasked.trim()
    && typeof p.titularNombreMasked === 'string' && !!p.titularNombreMasked.trim()
    && typeof p.entidadFinanciera === 'string' && !!p.entidadFinanciera.trim()
    && typeof p.cuentaMasked === 'string' && !!p.cuentaMasked.trim() && vigente(p);
}
function resultadoValido(r: Resultado | undefined, monto: number): r is Resultado {
  return !!r && Number.isSafeInteger(r.idBrebRetiro) && r.idBrebRetiro > 0 && r.valor === monto && r.moneda === 'COP' && ESTADOS.includes(r.estado);
}

// Un envío queda unido a su preparación inmutable y al GUID anterior al POST.
// Sólo se persisten esos identificadores y el importe; nunca llave, titular o PIN.
export function BrebEnviarLlave({ user, base, saldoDisponible, nombreOrigen = 'Mi Wallet', permitirNuevo = true, actualizar, onAbrirLegado }: Props) {
  const ruta = base + '/confirmar';
  const [tipo, setTipo] = useState('ID'); const [llave, setLlave] = useState(''); const [monto, setMonto] = useState('');
  const [preview, setPreview] = useState<Preparacion | null>(null); const [pin, setPin] = useState('');
  const [pinEstado, setPinEstado] = useState<EstadoPin | null>(null); const [pinError, setPinError] = useState(false);
  const [pendiente, setPendiente] = useState<Pendiente | null>(null); const [resultado, setResultado] = useState<Resultado | null>(null);
  const [error, setError] = useState<string | null>(null); const [ocupado, setOcupado] = useState(false);
  const [puedeCerrarVencida, setPuedeCerrarVencida] = useState(false);
  const [journalError, setJournalError] = useState(false);
  const [reintento, setReintento] = useState(false);
  const versionPin = useRef(0);
  const epoca = useRef(0); const bloqueado = useRef(false); const contexto = useRef({ user, base });
  contexto.current = { user, base };
  const actual = (u: ActorFinanciero, b: string, generacion: number) => {
    if (generacion !== epoca.current || contexto.current.base !== b || contexto.current.user.idUsuario !== u.idUsuario
      || contexto.current.user.idPersona !== u.idPersona || contexto.current.user.token !== u.token) return false;
    actorFinanciero(u); return true;
  };
  const leerPendiente = (u: ActorFinanciero, b: string): Pendiente | null => {
    const antiguo = b.endsWith('/usuarios') ? intencionPendiente(u, LEGADO) : null;
    if (antiguo) return { intencion: antiguo, legado: true };
    const nuevo = intencionPendiente(u, b + '/confirmar');
    return nuevo ? { intencion: nuevo, legado: false } : null;
  };
  const generacionVista = epoca.current;
  const pinActualizado = useCallback((e: EstadoPin) => {
    try { if (!actual(user, base, generacionVista)) return; } catch { return; }
    setPinEstado(e); setPinError(false); setPin('');
    // El formulario del PIN también descarta callbacks de otra sesión/sede.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [user.idUsuario, user.idPersona, user.token, base, generacionVista]);

  useEffect(() => {
    ++epoca.current; const consultaPin = ++versionPin.current;
    bloqueado.current = false; setOcupado(false); setTipo('ID'); setLlave(''); setMonto(''); setPin(''); setPreview(null);
    setResultado(null); setError(null); setReintento(false); setPuedeCerrarVencida(false); setPinEstado(null); setPinError(false);
    setJournalError(false);
    try { setPendiente(leerPendiente(user, base)); } catch (e) { setError((e as Error).message); setJournalError(true); setPendiente(null); }
    void get<{ success: boolean; data: EstadoPin }>('/api/pin/estado').then(r => {
      if (consultaPin !== versionPin.current || contexto.current.base !== base || contexto.current.user.token !== user.token) return;
      actorFinanciero(user);
      if (!r.success || !estadoPinValido(r.data)) throw new Error();
      setPinEstado(r.data);
    }).catch(() => { if (consultaPin === versionPin.current) setPinError(true); });
    return () => { ++epoca.current; ++versionPin.current; };
    // La sesión y el comercio cambian juntos toda la preparación.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [user.idUsuario, user.idPersona, user.token, base]);

  function editar(cambio: () => void) {
    if (bloqueado.current || pendiente || journalError || !permitirNuevo) return;
    ++epoca.current; cambio(); setPreview(null); setPin(''); setResultado(null); setError(null); setReintento(false);
  }
  async function validar(e: FormEvent) {
    e.preventDefault(); if (bloqueado.current || pendiente || journalError || !permitirNuevo) return;
    const importe = Number(monto); const destino = llave.trim();
    if (!destino || !montoValido(importe)) { setError('Ingresa una llave y un valor válido, con hasta 2 decimales.'); return; }
    if (saldoDisponible !== undefined && importe > saldoDisponible) { setError('El valor supera el saldo disponible.'); return; }
    const u = user, b = base, generacion = ++epoca.current;
    bloqueado.current = true; setOcupado(true); setPreview(null); setPin(''); setError(null);
    try {
      actorFinanciero(u);
      if (leerPendiente(u, b)) throw new Error('Hay un envío pendiente. Consulta su resultado antes de continuar.');
      const r = await post<{ success: boolean; data?: Preparacion }>(b + '/preparar', { keyType: tipo, keyValue: destino, monto: importe });
      if (!actual(u, b, generacion)) return;
      if (!r.success || !preparacionValida(r.data, importe) || r.data.keyType !== tipo) throw new Error('No pudimos confirmar el destino. Vuelve a validarlo.');
      setPreview(r.data); setLlave('');
    } catch (e) { if (generacion === epoca.current) setError((e as Error).message || 'No pudimos validar la llave.'); }
    finally { if (generacion === epoca.current) { bloqueado.current = false; setOcupado(false); } }
  }
  function validarResultado(r: Resultado, p: Pendiente) {
    if (!resultadoValido(r, p.intencion.importe) || p.intencion.recurso !== undefined && p.intencion.recurso !== r.idBrebRetiro
      || !p.legado && (typeof r.idPreparacion !== 'string' || r.idPreparacion !== p.intencion.preparacion))
      throw new Error('El resultado requiere revisión de XPAY. No repitas el envío.');
  }
  function aceptarResultado(r: Resultado, p: Pendiente, u: ActorFinanciero) {
    validarResultado(r, p);
    vincularIntencion(u, p.intencion, r.idBrebRetiro); setResultado(r); setReintento(false);
    if (TERMINALES.includes(r.estado)) {
      finalizarIntencion(u, p.intencion);
      const siguiente = leerPendiente(u, contexto.current.base);
      setPendiente(siguiente);
      // También puede haber un journal del otro carril. Se recupera antes de
      // ofrecer otro envío, incluso si el interruptor ya se apagó.
      if (siguiente) { setResultado(null); setPreview(null); }
    }
    else setPendiente({ ...p, intencion: { ...p.intencion, recurso: r.idBrebRetiro } });
    window.dispatchEvent(new Event('xpay:breb-intencion'));
    void Promise.resolve().then(() => { actorFinanciero(u); return actualizar?.(); }).catch(() => { /* El resultado financiero ya está confirmado; no se reenvía por un refresh fallido. */ });
  }
  async function confirmar() {
    if (bloqueado.current || !preview || pendiente && !reintento || !permitirNuevo || journalError) return;
    if (!vigente(preview)) { setError('La validación venció. Vuelve a validar el destino.'); if (!pendiente) setPreview(null); return; }
    if (!esPinValido(pin)) { setError(MENSAJE_FORMATO_PIN); return; }
    const u = user, b = base, generacion = epoca.current; let p = pendiente;
    bloqueado.current = true; setOcupado(true); setError(null); setPuedeCerrarVencida(false);
    try {
      actorFinanciero(u);
      if (p?.legado) throw new Error('Consulta el retiro anterior antes de crear un envío.');
      const intento = await prepararIntencion(u, ruta, { Monto: preview.monto, idPreparacion: preview.idPreparacion });
      if (!actual(u, b, generacion)) return;
      p = { intencion: intento.intencion, legado: false }; setPendiente(p); window.dispatchEvent(new Event('xpay:breb-intencion')); setReintento(false);
      const r = await post<{ success: boolean; data?: Resultado }>(b + '/confirmar', { idPreparacion: preview.idPreparacion, Pin: pin }, cabecerasFinancieras(u, intento.intencion), 45_000);
      if (!actual(u, b, generacion)) return;
      if (!r.success || !r.data) throw new Error('Estamos confirmando tu envío. Consulta el resultado.');
      aceptarResultado(r.data, p, u);
    } catch (e) {
      if (generacion !== epoca.current) return;
      try { actorFinanciero(u); } catch { setError('Tu sesión cambió. Vuelve a ingresar para consultar el envío.'); return; }
      try { const guardado = leerPendiente(u, b); if (guardado) setPendiente(guardado); } catch { setJournalError(true); }
      // Incluso un 4xx conserva el GUID hasta consultar: nunca se sustituye el
      // destinatario de una intención por otro ni se reenvía automáticamente.
      setError(e instanceof HttpUncertainError ? 'Estamos confirmando tu envío. No lo repitas; consulta el resultado.' : (e as Error).message);
      if (e instanceof ApiError && (e.status === 400 || e.status === 428 || e.status === 429)) void refrescarPin();
    } finally { if (generacion === epoca.current) { bloqueado.current = false; setOcupado(false); setPin(''); } }
  }
  async function consultar() {
    if (bloqueado.current) return;
    const u = user, b = base, generacion = epoca.current;
    bloqueado.current = true; setOcupado(true); setPin(''); setError(null); setReintento(false); setPuedeCerrarVencida(false);
    let p = pendiente;
    try {
      p = leerPendiente(u, b); setPendiente(p);
      if (!p) return;
      const url = p.legado ? LEGADO + '/intentos/' + p.intencion.key : b + '/intentos/' + p.intencion.key;
      const r = await get<{ success: boolean; data?: Resultado }>(url);
      if (!actual(u, b, generacion)) return;
      if (!r.success || !r.data) throw new Error('No pudimos confirmar el envío. Consulta nuevamente.');
      let result = r.data; validarResultado(result, p);
      if (!TERMINALES.includes(result.estado)) {
        if (!resultadoValido(result, p.intencion.importe)) throw new Error('El resultado requiere revisión de XPAY.');
        const estadoUrl = p.legado ? `/api/breb/mis-retiros/${result.idBrebRetiro}/actualizar-estado` : `${b}/${result.idBrebRetiro}/actualizar-estado`;
        const estado = await post<{ success: boolean; data?: Resultado }>(estadoUrl, {});
        if (!actual(u, b, generacion)) return;
        if (!estado.success || !estado.data || estado.data.idBrebRetiro !== result.idBrebRetiro) throw new Error('No pudimos actualizar el envío. Consulta nuevamente.');
        result = estado.data;
      }
      aceptarResultado(result, p, u);
    } catch (e) {
      if (generacion !== epoca.current) return;
      if (p && !p.legado && p.intencion.preparacion && e instanceof ApiError && e.status === 404) {
        try {
          // Recupera sólo el snapshot propio original; jamás resuelve otra llave
          // ni sustituye la preparación de la intención que pudo haber salido.
          const r = await get<{ success: boolean; data?: Preparacion }>(b + '/preparaciones/' + p.intencion.preparacion);
          if (!actual(u, b, generacion)) return;
          if (!r.success || !preparacionValida(r.data, p.intencion.importe) || r.data.idPreparacion !== p.intencion.preparacion) throw new Error('La preparación anterior requiere revisión. No repitas el envío.');
          setPreview(r.data); setReintento(true); setError('No se encontró un envío confirmado. Revisa este mismo destino antes de reintentar.');
        } catch (expiracion) {
          if (generacion === epoca.current) {
            if (expiracion instanceof ApiError && expiracion.status === 400 && expiracion.codigo === 'RESOLUCION_VENCIDA') {
              setPuedeCerrarVencida(true); setError('La validación venció y no se reservó dinero. Puedes cerrar este intento y validar de nuevo.');
            } else setError('No pudimos recuperar la preparación anterior. Consulta nuevamente o contacta a XPAY antes de enviar.');
          }
        }
      } else setError((e as Error).message || 'No pudimos confirmar el resultado.');
    } finally { if (generacion === epoca.current) { bloqueado.current = false; setOcupado(false); } }
  }
  function cerrarVencida() {
    if (bloqueado.current || !puedeCerrarVencida || !pendiente || pendiente.legado) return;
    try {
      actorFinanciero(user); finalizarIntencion(user, pendiente.intencion);
      setPendiente(leerPendiente(user, base)); setPuedeCerrarVencida(false); setPreview(null); setPin(''); setLlave(''); setMonto(''); setReintento(false); setError(null);
      window.dispatchEvent(new Event('xpay:breb-intencion'));
    } catch (e) { setError((e as Error).message); }
  }
  async function refrescarPin() {
    const u = user, b = base, version = ++versionPin.current; setPinEstado(null); setPinError(false); setPin('');
    try {
      actorFinanciero(u); const r = await get<{ success: boolean; data: EstadoPin }>('/api/pin/estado');
      if (version !== versionPin.current || contexto.current.base !== b || contexto.current.user.token !== u.token) return;
      actorFinanciero(u); if (!r.success || !estadoPinValido(r.data)) throw new Error(); setPinEstado(r.data);
    } catch { if (version === versionPin.current) setPinError(true); }
  }
  const consultaActual = useRef(consultar); consultaActual.current = consultar;
  useEffect(() => {
    if (!pendiente || reintento || journalError) return;
    const timer = window.setInterval(() => { void consultaActual.current(); }, 7000);
    return () => window.clearInterval(timer);
  }, [pendiente?.intencion.key, reintento, journalError]);
  useEffect(() => {
    const sincronizar = () => {
      try { actorFinanciero(user); const guardado = leerPendiente(user, base); if (guardado) { setPendiente(guardado); setPreview(null); setPin(''); setReintento(false); } }
      catch { ++epoca.current; setPreview(null); setPin(''); setJournalError(true); setError('Tu sesión u operación cambió. Actualiza antes de continuar.'); }
    };
    window.addEventListener('storage', sincronizar);
    return () => window.removeEventListener('storage', sincronizar);
  }, [user.idUsuario, user.idPersona, user.token, base]);
  const pinListo = !!pinEstado?.configurado && !pinEstado.requiereActualizacion && !pinEstado.bloqueado;
  return <section className="breb-envio" aria-label="Enviar a llave Bre-B">
    <h3>Enviar a llave Bre-B</h3>
    <p className="breb-envio-origin">Desde {nombreOrigen}{saldoDisponible !== undefined ? ` · Disponible ${fmtMoney(saldoDisponible)}` : ''}</p>
    {error && <p role="alert" className="breb-envio-error">{error}</p>}
    {journalError ? <p role="status">No pudimos recuperar tu operación. Contacta a XPAY antes de repetir un envío.</p> : pendiente && !reintento ? <div className="breb-envio-pending" role="status">
      <h4>{pendiente.legado ? 'Revisa tu retiro anterior' : 'Estamos confirmando tu envío'}</h4>
      <p>{fmtMoney(pendiente.intencion.importe)} · No hagas otro envío mientras confirmamos este resultado.</p>
      <button type="button" disabled={ocupado} onClick={() => void consultar()}>{ocupado ? 'Consultando…' : 'Consultar resultado'}</button>
      {puedeCerrarVencida && <button type="button" disabled={ocupado} onClick={cerrarVencida}>Cerrar intento sin envío y validar de nuevo</button>}
      {pendiente.legado && onAbrirLegado && <button type="button" disabled={ocupado} onClick={onAbrirLegado}>Continuar el retiro anterior</button>}
    </div> : resultado && TERMINALES.includes(resultado.estado) ? <div role="status">
      <h4>{resultado.estado === 'LIQUIDADO' ? 'Envío completado' : resultado.estado === 'CANCELADO' ? 'Envío cancelado' : 'Envío rechazado'}</h4>
      <p>{fmtMoney(resultado.valor)}{resultado.estado !== 'LIQUIDADO' ? ' · El dinero reservado volvió a estar disponible.' : ''}</p>
      {permitirNuevo && <button type="button" onClick={() => { setResultado(null); setPreview(null); setPin(''); setMonto(''); setLlave(''); setError(null); try { setPendiente(leerPendiente(user, base)); } catch (e) { setError((e as Error).message); } }}>Hacer otro envío</button>}
    </div> : <>
      {!permitirNuevo && <p>Los nuevos envíos no están disponibles en este momento. Puedes consultar tu operación pendiente.</p>}
      {!preview && !pendiente && permitirNuevo && <form onSubmit={e => void validar(e)}>
        <label>Tipo de llave<select value={tipo} disabled={ocupado} onChange={e => editar(() => setTipo(e.target.value))}>{TIPOS.map(([value,label]) => <option key={value} value={value}>{label}</option>)}</select></label>
        <label>Llave del destinatario<input value={llave} disabled={ocupado} onChange={e => editar(() => setLlave(e.target.value))} autoComplete="off" /></label>
        <label>Valor a enviar (COP)<input type="number" min="0.01" step="0.01" value={monto} disabled={ocupado} onChange={e => editar(() => setMonto(e.target.value))} /></label>
        <button type="submit" disabled={ocupado || !llave.trim() || !monto}>{ocupado ? 'Validando…' : 'Validar destinatario'}</button>
      </form>}
      {preview && <div className="breb-envio-review">
        <h4>Revisa tu envío</h4>
        <dl><dt>Titular</dt><dd>{preview.titularNombreMasked}</dd><dt>Banco</dt><dd>{preview.entidadFinanciera || '—'}</dd>
          <dt>Cuenta</dt><dd>{preview.cuentaMasked || '—'}</dd><dt>Llave</dt><dd>{preview.keyValueMasked}</dd><dt>Valor</dt><dd>{fmtMoney(preview.monto)}</dd></dl>
        {!pinListo ? pinError ? <><p>Consulta el estado de tu PIN antes de continuar.</p><button type="button" onClick={() => void refrescarPin()}>Consultar PIN</button></> : !pinEstado ? <p>Consultando tu PIN…</p> : <PinTransaccionalSection estadoInicial={pinEstado} compacto onActualizado={pinActualizado} /> : <>
          <label>PIN transaccional de 6 dígitos<input type="password" inputMode="numeric" autoComplete="off" value={pin} disabled={ocupado} onChange={e => setPin(soloDigitosPin(e.target.value))} /></label>
          <button type="button" disabled={ocupado || !esPinValido(pin) || !permitirNuevo} onClick={() => void confirmar()}>{ocupado ? 'Confirmando…' : reintento ? 'Reintentar este mismo envío' : `Confirmar envío de ${fmtMoney(preview.monto)}`}</button>
        </>}
        {!pendiente && <button type="button" disabled={ocupado} onClick={() => editar(() => { setLlave(''); })}>Cambiar destino o valor</button>}
        {reintento && <button type="button" disabled={ocupado} onClick={() => void consultar()}>Consultar de nuevo</button>}
      </div>}
    </>}
  </section>;
}
