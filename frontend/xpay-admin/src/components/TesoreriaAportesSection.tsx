import { useEffect, useRef, useState } from 'react';
import { ApiError, HttpUncertainError, get } from '../api/client.ts';
import { type ActorTesoreria } from '../api/tesoreria.ts';
import { aceptarReciboAporte, consultarCasoAporte, consultarOperacionAporte, exigirActorAportes, exigirMismoAportePendiente, iniciarAportePendiente, leerAportePendiente,
  listarCasosAporte, registrarAporteEmpresa, reconstruirSnapshotAportePendiente, type TesoreriaAporteCaso, type TesoreriaAporteLista, type TesoreriaAportePendiente,
  type TesoreriaAporteRecibo, type TesoreriaAporteSnapshot } from '../api/tesoreriaAportes.ts';
import { esPinValido, estadoPinValido, soloDigitosPin, type EstadoPin } from '../utils/pinTransaccional.ts';
import { PinTransaccionalSection } from './profile/PinTransaccionalSection.tsx';
import { fmtDate, fmtMoney } from '../utils.ts';

const mensaje = (e: unknown, fallback: string) => e instanceof Error ? e.message : fallback;
const corregible = (e: unknown) => e instanceof ApiError && e.status === 400 && ['PIN_INCORRECTO', 'PIN_FORMATOINVALIDO'].includes(e.codigo ?? '');
const pinDisponible = (s: EstadoPin | null) => !!s?.configurado && !s.bloqueado && !s.requiereActualizacion;
type Correccion = { pendiente: TesoreriaAportePendiente; snapshot: TesoreriaAporteSnapshot };

export function TesoreriaAportesSection({ actor }: { actor: ActorTesoreria }) {
  const [lista, setLista] = useState<TesoreriaAporteLista | null>(null), [caso, setCaso] = useState<TesoreriaAporteCaso | null>(null);
  const [pendiente, setPendiente] = useState<TesoreriaAportePendiente | null>(null), [recibo, setRecibo] = useState<TesoreriaAporteRecibo | null>(null);
  const [soporte, setSoporte] = useState(''), [confirmo, setConfirmo] = useState(false), [pin, setPin] = useState('');
  const [pinEstado, setPinEstado] = useState<EstadoPin | null>(null), [correccion, setCorreccion] = useState<Correccion | null>(null);
  const [error, setError] = useState(''), [ocupado, setOcupado] = useState(false), [journalError, setJournalError] = useState(false);
  const [sinRecibo, setSinRecibo] = useState(false), [soporteOriginal, setSoporteOriginal] = useState('');
  const [reanudacion, setReanudacion] = useState<Correccion | null>(null);
  const [errorRegistro, setErrorRegistro] = useState<{ idOperacion: string; status: number | null; codigo: string; mensaje: string } | null>(null);
  const activo = useRef(false), lock = useRef(false);

  async function cargarPin() {
    exigirActorAportes(actor);
    const r = await get<{ success: boolean; data: EstadoPin }>('/api/pin/estado');
    exigirActorAportes(actor);
    if (!r.success || !estadoPinValido(r.data)) throw new Error('No pudimos confirmar el estado de tu PIN.');
    if (activo.current) setPinEstado(r.data);
    return r.data;
  }
  async function aceptar(p: TesoreriaAportePendiente, r: TesoreriaAporteRecibo) {
    await aceptarReciboAporte(actor, p, r);
    if (!activo.current) return;
    setPendiente(null); setCorreccion(null); setRecibo(r); setCaso(null); setPinEstado(null); setSoporte('');
    setConfirmo(false); setPin(''); setLista(null);
    setSinRecibo(false); setReanudacion(null); setSoporteOriginal(''); setErrorRegistro(null);
    window.dispatchEvent(new Event('xpay:tesoreria-presupuesto'));
  }
  async function recuperar() {
    if (lock.current || journalError) return;
    lock.current = true; setOcupado(true); setError(''); setPin(''); setCorreccion(null); setConfirmo(false);
    setSinRecibo(false); setReanudacion(null); setSoporteOriginal('');
    try {
      const p = leerAportePendiente(actor);
      if (!p) return;
      if (activo.current) setPendiente(p);
      const r = await consultarOperacionAporte(actor, p.idOperacion);
      if (!r) { setSinRecibo(true); throw new Error('El registro aún no aparece confirmado. Conservamos su identificador; consulta otra vez antes de registrar otro aporte.'); }
      await aceptar(p, r);
    } catch (e) { if (activo.current) setError(mensaje(e, 'No pudimos confirmar el registro. No lo repitas.')); }
    finally { if (activo.current) { lock.current = false; setOcupado(false); } }
  }
  useEffect(() => {
    activo.current = true;
    try { const p = leerAportePendiente(actor); setPendiente(p); if (p) void recuperar(); }
    catch (e) { setJournalError(true); setError(mensaje(e, 'El registro pendiente requiere revisión.')); }
    const cambio = () => {
      setPin(''); setConfirmo(false); setCorreccion(null); setPinEstado(null); setCaso(null); setLista(null);
      setSinRecibo(false); setReanudacion(null); setSoporteOriginal('');
      try { setPendiente(leerAportePendiente(actor)); }
      catch (e) { setJournalError(true); setError(mensaje(e, 'La sesión o el registro pendiente cambió.')); }
    };
    window.addEventListener('storage', cambio);
    return () => { activo.current = false; window.removeEventListener('storage', cambio); };
  }, []);
  async function listar(pagina = 1) {
    if (lock.current || pendiente || journalError) return;
    lock.current = true; setOcupado(true); setError(''); setCaso(null); setRecibo(null); setPin(''); setConfirmo(false); setCorreccion(null);
    try { const l = await listarCasosAporte(actor, pagina); if (activo.current) setLista(l); }
    catch (e) { if (activo.current) setError(mensaje(e, 'No pudimos consultar los ingresos.')); }
    finally { if (activo.current) { lock.current = false; setOcupado(false); } }
  }
  async function revisar(idCaso: number) {
    if (lock.current || pendiente || journalError) return;
    lock.current = true; setOcupado(true); setError(''); setCaso(null); setPin(''); setConfirmo(false); setSoporte(''); setPinEstado(null);
    try {
      const c = await consultarCasoAporte(actor, idCaso);
      if (!activo.current) return;
      setCaso(c);
      if (c.puedeRegistrar && lista?.registroHabilitado) await cargarPin();
    } catch (e) { if (activo.current) setError(mensaje(e, 'No pudimos revisar el ingreso.')); }
    finally { if (activo.current) { lock.current = false; setOcupado(false); } }
  }
  async function enviar(snapshot: TesoreriaAporteSnapshot, p: TesoreriaAportePendiente) {
    try {
      const r = await registrarAporteEmpresa(actor, { ...snapshot, idOperacion: p.idOperacion, pin });
      await aceptar(p, r);
    } catch (e) {
      // Keep the original POST diagnosis in memory. Later GET404/network
      // errors must not replace its HTTP status, public code or message.
      if (activo.current) setErrorRegistro(previous => previous?.idOperacion === p.idOperacion ? previous : {
        idOperacion: p.idOperacion, status: e instanceof ApiError ? e.status : null,
        codigo: e instanceof ApiError ? e.codigo ?? '' : '', mensaje: mensaje(e, 'Resultado del registro no confirmado.'),
      });
      throw e;
    }
  }
  async function prepararMismoRegistro() {
    if (lock.current || journalError || !pendiente || !sinRecibo) return;
    lock.current = true; setOcupado(true); setError(''); setReanudacion(null); setCorreccion(null); setPin(''); setConfirmo(false); setPinEstado(null);
    try {
      const p = leerAportePendiente(actor);
      if (!p || p.idOperacion !== pendiente.idOperacion) throw new Error('El registro pendiente cambió. Consulta su resultado.');
      const reciboActual = await consultarOperacionAporte(actor, p.idOperacion);
      if (!activo.current) return;
      if (reciboActual) { await aceptar(p, reciboActual); return; }
      const actual = await consultarCasoAporte(actor, p.idCaso);
      const snapshot = await reconstruirSnapshotAportePendiente(actor, p, actual, soporteOriginal.trim());
      await cargarPin();
      if (!activo.current) return;
      exigirMismoAportePendiente(actor, p);
      setReanudacion({ pendiente: p, snapshot });
    } catch (e) { if (activo.current) setError(mensaje(e, 'No pudimos preparar el mismo registro. Conservamos su identificador.')); }
    finally { if (activo.current) { lock.current = false; setOcupado(false); } }
  }
  async function confirmarMismoRegistro() {
    if (lock.current || journalError || !reanudacion || !pinDisponible(pinEstado) || !esPinValido(pin) || !confirmo) return;
    const original = reanudacion;
    lock.current = true; setOcupado(true); setError(''); setReanudacion(null); setSinRecibo(false);
    try {
      const reciboActual = await consultarOperacionAporte(actor, original.pendiente.idOperacion);
      if (!activo.current) return;
      if (reciboActual) { await aceptar(original.pendiente, reciboActual); return; }
      const casoActual = await consultarCasoAporte(actor, original.pendiente.idCaso);
      const snapshot = await reconstruirSnapshotAportePendiente(actor, original.pendiente, casoActual, original.snapshot.referenciaSoporte);
      const estado = await cargarPin();
      if (!activo.current) return;
      if (!pinDisponible(estado)) throw new Error('Tu PIN requiere revisión antes de confirmar el mismo registro.');
      exigirMismoAportePendiente(actor, original.pendiente);
      await enviar(snapshot, original.pendiente);
    } catch (e) {
      if (activo.current) setError(e instanceof HttpUncertainError ? 'Estamos confirmando el registro del aporte. No lo repitas; consulta el resultado.'
        : mensaje(e, 'No pudimos confirmar el mismo registro. Consulta su resultado.'));
    } finally { if (activo.current) { lock.current = false; setOcupado(false); setPin(''); setConfirmo(false); } }
  }
  async function registrar() {
    if (lock.current || pendiente || journalError || !caso?.puedeRegistrar || !lista?.registroHabilitado
      || caso.valor === null || caso.moneda !== 'COP' || !confirmo || !pinDisponible(pinEstado) || !esPinValido(pin)) return;
    lock.current = true; setOcupado(true); setError(''); setCorreccion(null);
    let retry: Correccion | null = null;
    try {
      const snapshot: TesoreriaAporteSnapshot = { idCaso: caso.idCaso, huellaRevision: caso.huellaRevision,
        valorEsperado: caso.valor, origen: 'PRESTAMO_SOCIOS', referenciaSoporte: soporte.trim(), confirmoFondosEmpresa: true };
      const p = await iniciarAportePendiente(actor, snapshot);
      if (!activo.current) return;
      setPendiente(p); retry = { pendiente: p, snapshot };
      await enviar(snapshot, p);
    } catch (e) {
      if (activo.current) {
        setError(e instanceof HttpUncertainError ? 'Estamos confirmando el registro del aporte. No lo repitas; consulta el resultado.' : mensaje(e, 'No pudimos confirmar el aporte.'));
        if (retry && corregible(e)) {
          setCorreccion(retry); setPinEstado(null);
          try { await cargarPin(); } catch { if (activo.current) setError('No pudimos confirmar el estado de tu PIN. Consulta antes de continuar.'); }
        }
      }
    } finally { if (activo.current) { lock.current = false; setOcupado(false); setPin(''); setConfirmo(false); } }
  }
  async function corregirPin() {
    if (lock.current || journalError || !correccion || !pinDisponible(pinEstado) || !esPinValido(pin) || !confirmo) return;
    lock.current = true; setOcupado(true); setError(''); const retry = correccion; setCorreccion(null);
    try {
      const actual = leerAportePendiente(actor);
      if (actual?.idOperacion !== retry.pendiente.idOperacion || actual.huella !== retry.pendiente.huella)
        throw new Error('El registro pendiente cambió. Consulta su estado antes de continuar.');
      await enviar(retry.snapshot, retry.pendiente);
    } catch (e) {
      if (activo.current) {
        setError(e instanceof HttpUncertainError ? 'Estamos confirmando el registro del aporte. No lo repitas; consulta el resultado.' : mensaje(e, 'No pudimos confirmar el aporte.'));
        if (corregible(e)) {
          setCorreccion(retry); setPinEstado(null);
          try { await cargarPin(); } catch { if (activo.current) setError('No pudimos confirmar el estado de tu PIN. Consulta antes de continuar.'); }
        }
      }
    } finally { if (activo.current) { lock.current = false; setOcupado(false); setPin(''); setConfirmo(false); } }
  }
  async function refrescarPin() {
    if (lock.current) return;
    lock.current = true; setOcupado(true); setPin(''); setConfirmo(false); setPinEstado(null);
    try { await cargarPin(); } catch (e) { if (activo.current) setError(mensaje(e, 'No pudimos consultar el PIN.')); }
    finally { if (activo.current) { lock.current = false; setOcupado(false); } }
  }
  const bloqueado = ocupado || !!pendiente || journalError;
  const controlesPin = pinDisponible(pinEstado) ? <>
    <label className="tesoreria-checkbox"><input type="checkbox" checked={confirmo} disabled={ocupado} onChange={e => setConfirmo(e.target.checked)} />Declaro que este ingreso pertenece a XPAY y corresponde a un préstamo de socios</label>
    <label>PIN para registrar el aporte<input type="password" inputMode="numeric" autoComplete="off" disabled={ocupado} value={pin} onChange={e => setPin(soloDigitosPin(e.target.value))} /></label>
  </> : pinEstado ? <PinTransaccionalSection estadoInicial={pinEstado} compacto onActualizado={s => { setPinEstado(s); setPin(''); setConfirmo(false); }} /> : null;
  return <section className="tesoreria-card" aria-labelledby="tesoreria-aportes">
    <div className="tesoreria-section-heading"><div><h2 id="tesoreria-aportes">Ingresos propios de la empresa</h2>
      <p>Revisa ingresos bancarios antes de declararlos como préstamos de socios. El registro contable no abona una Wallet ni asigna presupuesto para gastos.</p></div>
      <button type="button" className="tesoreria-secondary" disabled={bloqueado} onClick={() => void listar()}>Consultar ingresos de empresa</button></div>
    {error && <p role="alert" className="tesoreria-error">{error}</p>}
    {pendiente && errorRegistro?.idOperacion === pendiente.idOperacion && <p role="note" className="tesoreria-muted">
      Resultado original al registrar: {errorRegistro.status === null ? 'sin respuesta confirmada' : `HTTP ${errorRegistro.status}`}
      {errorRegistro.codigo && ` · ${errorRegistro.codigo}`} — {errorRegistro.mensaje}</p>}
    {pendiente && <div role="status" className="tesoreria-pendiente"><p>Hay un registro de aporte pendiente de confirmar. Conservamos su identificador y consultamos su resultado sin volver a registrarlo.</p>
      <button type="button" disabled={ocupado || journalError} onClick={() => void recuperar()}>Consultar resultado del aporte</button></div>}
    {pendiente && sinRecibo && <div className="tesoreria-pendiente"><h3>Retomar el mismo registro pendiente</h3>
      <p>La consulta todavía no muestra un recibo; esto no demuestra que el registro haya fallado. Se conservarán el identificador {pendiente.idOperacion}, el caso {pendiente.idCaso} y el importe {fmtMoney(pendiente.valor)} COP.</p>
      {!reanudacion ? <><label>Referencia original del soporte del préstamo<input value={soporteOriginal} maxLength={200} autoComplete="off" disabled={ocupado}
        onChange={e => setSoporteOriginal(e.target.value)} /></label>
        <button type="button" disabled={ocupado || journalError || soporteOriginal.trim().length < 10} onClick={() => void prepararMismoRegistro()}>Preparar el mismo registro</button></>
        : <><p>El soporte coincide con el contenido original. Confirma otra vez la declaración y escribe tu PIN para enviar el mismo identificador.</p>{controlesPin}
          <button type="button" disabled={ocupado || journalError || !confirmo || !esPinValido(pin) || !pinDisponible(pinEstado)} onClick={() => void confirmarMismoRegistro()}>Confirmar el mismo registro pendiente</button></>}
    </div>}
    {lista && <><p>{lista.total} ingreso(s) para revisar.</p>{!lista.registroHabilitado && <p role="note">El registro de aportes todavía no está habilitado por XPAY.</p>}
      <div className="tesoreria-table-scroll"><table><caption>Ingresos bancarios para revisar</caption><thead><tr><th>Caso</th><th>Fecha</th><th>Importe</th><th>Estado</th><th>Revisión</th></tr></thead>
        <tbody>{lista.items.map(c => <tr key={c.idCaso}><th scope="row">{c.idCaso}</th><td>{fmtDate(c.fecha)}</td><td>{c.valor === null ? 'Por confirmar' : `${fmtMoney(c.valor)} ${c.moneda ?? ''}`}</td><td>{c.motivo}</td>
          <td><button type="button" disabled={bloqueado} onClick={() => void revisar(c.idCaso)}>Revisar ingreso {c.idCaso}</button></td></tr>)}</tbody></table></div>
      {!lista.items.length && <p>No hay ingresos pendientes para esta revisión.</p>}
      <div className="tesoreria-actions"><button type="button" disabled={bloqueado || lista.pagina <= 1} onClick={() => void listar(lista.pagina - 1)}>Ingresos anteriores</button>
        <span>Página {lista.pagina}</span><button type="button" disabled={bloqueado || lista.pagina * lista.tamanio >= lista.total} onClick={() => void listar(lista.pagina + 1)}>Ingresos siguientes</button></div></>}
    {caso && <div className="tesoreria-destino"><h3>Revisión del ingreso {caso.idCaso}</h3>
      <p>Pago {caso.pagoEnmascarado} · {fmtDate(caso.fecha)}</p><p>Importe recibido: {caso.valor === null ? 'Por confirmar' : `${fmtMoney(caso.valor)} ${caso.moneda ?? ''}`}</p><p>{caso.motivo}</p>
      <fieldset disabled={bloqueado || !caso.puedeRegistrar || !lista?.registroHabilitado}><legend>Declaración de origen del ingreso</legend>
        <p>Origen declarado: Préstamo de socios.</p><label>Referencia del soporte del préstamo<input value={soporte} maxLength={200} autoComplete="off" onChange={e => setSoporte(e.target.value)} /></label>
        {!pendiente && controlesPin}
        <button type="button" disabled={!confirmo || !esPinValido(pin) || !pinDisponible(pinEstado) || soporte.trim().length < 10} onClick={() => void registrar()}>Registrar aporte de empresa</button>
      </fieldset>
      <p>No uses esta opción para una recarga de un cliente o un pago de un comercio. El origen queda declarado por el administrador y debe conservar su soporte.</p>
    </div>}
    {correccion && <div className="tesoreria-pendiente"><p>El PIN fue rechazado antes del registro. Puedes corregirlo conservando el mismo ingreso, importe, soporte e identificador.</p>
      <button type="button" disabled={ocupado || journalError} onClick={() => void refrescarPin()}>Consultar PIN del aporte</button>{controlesPin}
      <button type="button" disabled={ocupado || journalError || !confirmo || !esPinValido(pin) || !pinDisponible(pinEstado)} onClick={() => void corregirPin()}>Confirmar el mismo aporte con otro PIN</button></div>}
    {recibo && <div className="tesoreria-resultado" role="status"><h3>Aporte de empresa registrado</h3><p>Registro #{recibo.idAporte} · Caso {recibo.idCaso} · {fmtMoney(recibo.valor)} COP</p>
      <p>Origen declarado: Préstamo de socios. Soporte: {recibo.referenciaSoporte}</p><p>{fmtDate(recibo.fechaAplicacion)}</p><p>El presupuesto de gastos permanece separado; no se abonó una Wallet.</p></div>}
  </section>;
}
