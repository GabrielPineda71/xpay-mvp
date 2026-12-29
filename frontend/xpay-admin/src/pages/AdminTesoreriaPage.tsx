import { useCallback, useEffect, useRef, useState, type FormEvent } from 'react';
import { useAuth } from '../auth/AuthContext.tsx';
import { useTesoreriaDisponible } from '../hooks/useTesoreriaDisponible.ts';
import { calcularGastoTesoreria, consultarCuentaTesoreria, MAX_LINEAS_TESORERIA, prepararLineasTesoreria, tieneAccesoTesoreria,
  type ActorTesoreria, type TesoreriaCalculo, type TesoreriaCuenta, type TesoreriaLineaFormulario } from '../api/tesoreria.ts';
import { ApiError, HttpUncertainError, get } from '../api/client.ts';
import { consultarPresupuestoTesoreria, consultarOperacionPresupuestoTesoreria, planificarPresupuestoTesoreria, asignarPresupuestoTesoreria,
  importeFormularioTesoreria, ORIGENES_TESORERIA, consultarGastosTesoreria, consultarGastoTesoreria, consultarOperacionGastoTesoreria, crearGastoTesoreria,
  prepararDestinoTesoreria, validarDestinoTesoreria, confirmarGastoTesoreria, actualizarGastoTesoreria, type OrigenTesoreria, type TesoreriaPresupuesto,
  type TesoreriaGasto, type TesoreriaDestino, type TesoreriaAsignacionRequest } from '../api/tesoreria.ts';
import { leerPendienteGastoTesoreria, iniciarCreacionGastoTesoreria, iniciarConfirmacionGastoTesoreria, aceptarRecuperacionGastoTesoreria,
  leerPendientePresupuestoTesoreria, iniciarPresupuestoTesoreria, cerrarPresupuestoTesoreria,
  type PendienteGastoTesoreria, type PendientePresupuestoTesoreria } from '../api/tesoreriaContinuidad.ts';
import { esPinValido, estadoPinValido, soloDigitosPin, type EstadoPin } from '../utils/pinTransaccional.ts';
import { PinTransaccionalSection } from '../components/profile/PinTransaccionalSection.tsx';
import { fmtDate, fmtMoney } from '../utils.ts';
import './AdminTesoreriaPage.css';
import { TesoreriaAportesSection } from '../components/TesoreriaAportesSection.tsx';
import { TesoreriaRespaldoSection } from '../components/TesoreriaRespaldoSection.tsx';
import { TesoreriaAccesoPropioSection } from '../components/TesoreriaAccesoPropioSection.tsx';

const lineaVacia = (): TesoreriaLineaFormulario => ({ concepto: '', base: '', impuestos: '0', retenciones: '0' });
const dinero = (importe: number | null) => importe === null ? 'No informado' : `${fmtMoney(importe)} COP`;

export function AdminTesoreriaPage() {
  const { user } = useAuth();
  if (!tieneAccesoTesoreria(user)) return <p role="alert">No tienes acceso a esta sección.</p>;
  return <TesoreriaConAccesoPropio key={`${user.idUsuario}:${user.token}`} actor={user} />;
}

function TesoreriaConAccesoPropio({ actor }: { actor: ActorTesoreria }) {
  const [revision, setRevision] = useState(0);
  const refrescar = useCallback(() => setRevision(actual => actual + 1), []);
  // Keep the own-account forms mounted while refreshing protected queries.
  // Pending financial UUIDs continue to be recovered from their journals.
  return <><TesoreriaAccesoPropioSection onActualizado={refrescar} />
    <TesoreriaPreparacion key={revision} actor={actor} /></>;
}

function TesoreriaPreparacion({ actor }: { actor: ActorTesoreria }) {
  const { disponible, pagosHabilitados, asignacionHabilitada, cargando, error } = useTesoreriaDisponible();
  if (cargando) return <p role="status">Consultando disponibilidad de Tesorería…</p>;
  if (!disponible) return <div className="tesoreria-page"><h1>Tesorería XPAY</h1>
    <p role={error ? 'alert' : 'status'}>{error || 'La preparación de gastos aún no está habilitada.'}</p></div>;
  return <TesoreriaFormulario actor={actor} pagosHabilitados={pagosHabilitados} asignacionHabilitada={asignacionHabilitada} />;
}

function TesoreriaFormulario({ actor, pagosHabilitados, asignacionHabilitada }: { actor: ActorTesoreria; pagosHabilitados: boolean; asignacionHabilitada: boolean; }) {
  const [cuenta, setCuenta] = useState<TesoreriaCuenta | null>(null);
  const [consultando, setConsultando] = useState(false);
  const [errorCuenta, setErrorCuenta] = useState('');
  const [lineas, setLineas] = useState<TesoreriaLineaFormulario[]>([lineaVacia()]);
  const [calculo, setCalculo] = useState<TesoreriaCalculo | null>(null);
  const [calculando, setCalculando] = useState(false);
  const [errorCalculo, setErrorCalculo] = useState('');
  const activo = useRef(false), versionCuenta = useRef(0), versionCalculo = useRef(0);

  async function consultarCuenta() {
    const version = ++versionCuenta.current;
    setConsultando(true); setCuenta(null); setErrorCuenta('');
    try {
      const respuesta = await consultarCuentaTesoreria(actor);
      if (activo.current && version === versionCuenta.current) setCuenta(respuesta);
    } catch (error) {
      if (activo.current && version === versionCuenta.current)
        setErrorCuenta(error instanceof Error ? error.message : 'No pudimos consultar la información bancaria.');
    } finally { if (activo.current && version === versionCuenta.current) setConsultando(false); }
  }
  useEffect(() => {
    activo.current = true;
    void consultarCuenta();
    return () => { activo.current = false; ++versionCuenta.current; ++versionCalculo.current; };
    // El formulario se vuelve a montar al cambiar la identidad de sesión.
  }, []);

  function cambiar(nuevas: TesoreriaLineaFormulario[]) {
    ++versionCalculo.current;
    setLineas(nuevas); setCalculo(null); setCalculando(false); setErrorCalculo('');
  }
  function cambiarCampo(indice: number, campo: keyof TesoreriaLineaFormulario, valor: string) {
    cambiar(lineas.map((linea, i) => i === indice ? { ...linea, [campo]: valor } : linea));
  }
  async function calcular(evento: FormEvent) {
    evento.preventDefault();
    if (calculando) return;
    const version = ++versionCalculo.current;
    setCalculo(null); setErrorCalculo('');
    try {
      const preparadas = prepararLineasTesoreria(lineas);
      setCalculando(true);
      const respuesta = await calcularGastoTesoreria(actor, preparadas);
      if (activo.current && version === versionCalculo.current) setCalculo(respuesta);
    } catch (error) {
      if (activo.current && version === versionCalculo.current)
        setErrorCalculo(error instanceof Error ? error.message : 'No pudimos consultar el cálculo.');
    } finally { if (activo.current && version === versionCalculo.current) setCalculando(false); }
  }

  return <div className="tesoreria-page">
    <header className="tesoreria-header"><p className="tesoreria-eyebrow">Administración XPAY</p><h1>Tesorería XPAY</h1>
      <p>Declara el presupuesto operativo y prepara gastos administrativos en pesos colombianos.</p>
      <span className="tesoreria-badge">{pagosHabilitados ? 'Pagos administrativos habilitados' : 'Preparación · Pagos deshabilitados'}</span></header>

    <section className="tesoreria-card" aria-labelledby="tesoreria-cuenta">
      <div className="tesoreria-section-heading"><div><h2 id="tesoreria-cuenta">Cuenta operativa Coopcentral</h2>
        <p>Consulta informativa del saldo bancario.</p></div>
        <button type="button" className="tesoreria-secondary" onClick={() => void consultarCuenta()} disabled={consultando}>
          {consultando ? 'Consultando…' : 'Actualizar consulta'}</button></div>
      {errorCuenta && <p role="alert" className="tesoreria-error">{errorCuenta}</p>}
      {consultando && <p role="status">Consultando saldo bancario…</p>}
      {cuenta && <><dl className="tesoreria-metrics">
        <div><dt>Saldo disponible en banco</dt><dd>{dinero(cuenta.cuenta.saldoDisponible)}</dd></div>
        <div><dt>Saldo pendiente en banco</dt><dd>{dinero(cuenta.cuenta.saldoPendiente)}</dd></div>
        <div><dt>Estado bancario</dt><dd>{cuenta.cuenta.estado}</dd></div>
      </dl><p className="tesoreria-muted">Consulta: {cuenta.cuenta.consultadoEnUtc ? `${fmtDate(cuenta.cuenta.consultadoEnUtc)} (Colombia)` : 'Fecha no informada'}</p></>}
      <div className="tesoreria-pendiente" role="note"><strong>Saldo bancario informativo</strong>
        <p>El saldo bancario es informativo: no se abona a la Wallet de un administrador ni asigna fondos de clientes al presupuesto. {pagosHabilitados ? 'El presupuesto declarado y la cobertura deben confirmarse en el servidor antes de cada pago.' : 'Los pagos aún no están habilitados.'}</p></div>
    </section>

    <TesoreriaRespaldoSection actor={actor} />
    <TesoreriaAportesSection actor={actor} />
    <PresupuestoManualTesoreria actor={actor} asignacionHabilitada={asignacionHabilitada} />

    <section className="tesoreria-card" aria-labelledby="tesoreria-preparar">
      <h2 id="tesoreria-preparar">Preparar gasto administrativo</h2>
      <p>Registra los importes de base, impuestos y retenciones de cada concepto. Los impuestos y las retenciones se ingresan como valores en COP.</p>
      <form noValidate onSubmit={evento => void calcular(evento)}>
        <div className="tesoreria-lineas">{lineas.map((linea, indice) => <fieldset key={indice} className="tesoreria-linea">
          <legend>Concepto {indice + 1}</legend><div className="tesoreria-linea-fields">
            <label className="tesoreria-concepto">Concepto {indice + 1}<input type="text" maxLength={200} value={linea.concepto}
              onChange={evento => cambiarCampo(indice, 'concepto', evento.target.value)} autoComplete="off" required /></label>
            <label>Base {indice + 1} (COP)<input type="text" inputMode="decimal" value={linea.base} maxLength={16}
              onChange={evento => cambiarCampo(indice, 'base', evento.target.value)} autoComplete="off" required /></label>
            <label>Impuestos {indice + 1} (COP)<input type="text" inputMode="decimal" value={linea.impuestos} maxLength={16}
              onChange={evento => cambiarCampo(indice, 'impuestos', evento.target.value)} autoComplete="off" required /></label>
            <label>Retenciones {indice + 1} (COP)<input type="text" inputMode="decimal" value={linea.retenciones} maxLength={16}
              onChange={evento => cambiarCampo(indice, 'retenciones', evento.target.value)} autoComplete="off" required /></label>
          </div><button type="button" className="tesoreria-secondary" disabled={lineas.length === 1}
            onClick={() => cambiar(lineas.filter((_, i) => i !== indice))}>Quitar concepto {indice + 1}</button>
        </fieldset>)}</div>
        <div className="tesoreria-actions"><button type="button" className="tesoreria-secondary" disabled={lineas.length >= MAX_LINEAS_TESORERIA}
          onClick={() => cambiar([...lineas, lineaVacia()])}>Agregar concepto</button>
          <button type="submit" className="tesoreria-primary" disabled={calculando}>{calculando ? 'Calculando…' : 'Calcular gasto'}</button></div>
        <p className="tesoreria-muted">Hasta 100 conceptos. Usa hasta dos decimales por importe. Este cálculo no guarda el gasto ni reserva fondos.</p>
        {errorCalculo && <p role="alert" className="tesoreria-error">{errorCalculo}</p>}
      </form>
    </section>

    {calculo && <section className="tesoreria-card tesoreria-resultado" aria-labelledby="tesoreria-calculo" aria-live="polite">
      <h2 id="tesoreria-calculo">Cálculo del gasto</h2>
      <div className="tesoreria-table-scroll"><table><caption>Importes calculados por concepto en COP</caption><thead><tr>
        <th scope="col">Concepto</th><th scope="col">Base</th><th scope="col">Impuestos</th><th scope="col">Retenciones</th><th scope="col">Bruto</th><th scope="col">Neto</th>
      </tr></thead><tbody>{calculo.lineas.map((linea, indice) => <tr key={indice}><th scope="row">{linea.concepto}</th>
        <td>{dinero(linea.base)}</td><td>{dinero(linea.impuestos)}</td><td>{dinero(linea.retenciones)}</td><td>{dinero(linea.bruto)}</td><td>{dinero(linea.neto)}</td>
      </tr>)}</tbody></table></div>
      <dl className="tesoreria-metrics tesoreria-totales">
        <div><dt>Total base</dt><dd>{dinero(calculo.totalBase)}</dd></div>
        <div><dt>Total impuestos</dt><dd>{dinero(calculo.totalImpuestos)}</dd></div>
        <div><dt>Total retenciones</dt><dd>{dinero(calculo.totalRetenciones)}</dd></div>
        <div className="tesoreria-total"><dt>Neto al proveedor</dt><dd>{dinero(calculo.netoProveedor)}</dd></div>
        <div className="tesoreria-total"><dt>Reserva bruta requerida</dt><dd>{dinero(calculo.reservaBruta)}</dd></div>
      </dl><p>La reserva bruta requerida incluye el neto al proveedor y las retenciones. Los fondos todavía no se han reservado.</p>
    </section>}
    <GastosManualesTesoreria actor={actor} calculo={calculo} lineas={lineas} pagosHabilitados={pagosHabilitados} />
  </div>;
}

const mensaje = (error: unknown, alterno: string) => error instanceof Error ? error.message : alterno;
const origenTexto: Record<OrigenTesoreria, string> = { PRESTAMO_SOCIOS: 'Préstamo de socios', APORTE_CAPITAL: 'Aporte de capital', INGRESOS_OPERACION: 'Ingresos de operación', OTRO_DOCUMENTADO: 'Otro origen documentado' };
// A typed rejection received from this POST is the only authority to let the
// same mounted screen correct a PIN. No permission is persisted or inferred
// from GET 404, a network failure, or an unrelated HTTP error.
const pinCorregible = (e: unknown) => e instanceof ApiError && e.status === 400
  && ['PIN_INCORRECTO', 'PIN_FORMATOINVALIDO'].includes(e.codigo ?? '');
const rechazoPin = (e: unknown) => e instanceof ApiError && e.status === 400
  && ['PIN_INCORRECTO', 'PIN_FORMATOINVALIDO', 'PIN_BLOQUEADO', 'PIN_NOCONFIGURADO',
    'PIN_ACTUALIZACIONREQUERIDA', 'PIN_CAMBIADOCONCURRENTEMENTE'].includes(e.codigo ?? '');
async function consultarPinTesoreria(): Promise<EstadoPin> {
  const r = await get<{ success: boolean; data: EstadoPin }>('/api/pin/estado');
  if (!r.success || !estadoPinValido(r.data)) throw new Error('No pudimos confirmar el estado de tu PIN.');
  return r.data;
}
const pinDisponible = (p: EstadoPin | null) => !!p?.configurado && !p.requiereActualizacion && !p.bloqueado;

function PresupuestoManualTesoreria({ actor, asignacionHabilitada }: { actor: ActorTesoreria; asignacionHabilitada: boolean; }) {
  const [presupuesto, setPresupuesto] = useState<TesoreriaPresupuesto | null>(null);
  const [tope, setTope] = useState('0'), [fondos, setFondos] = useState('0');
  const [origen, setOrigen] = useState<OrigenTesoreria>('PRESTAMO_SOCIOS'), [observacion, setObservacion] = useState('');
  const [pin, setPin] = useState(''), [error, setError] = useState(''), [ocupado, setOcupado] = useState(false);
  const [pendiente, setPendiente] = useState<PendientePresupuestoTesoreria | null>(null), [journalError, setJournalError] = useState(false);
  const [correccionPin, setCorreccionPin] = useState<{ pendiente: PendientePresupuestoTesoreria; request: Omit<TesoreriaAsignacionRequest, 'pin'> } | null>(null);
  const [pinEstado, setPinEstado] = useState<EstadoPin | null>(null);
  const [acuse, setAcuse] = useState<{ tipo: 'PLANIFICACION' | 'ASIGNACION'; modo: 'DIRECTO' | 'PIN_CORREGIDO' | 'RECUPERADO' } | null>(null);
  const activo = useRef(false), bloqueo = useRef(false);
  const asignacionPermitida = asignacionHabilitada && presupuesto?.asignacionHabilitada === true;
  function mostrar(p: TesoreriaPresupuesto) { setPresupuesto(p); setTope(String(p.topeSolicitado)); setFondos(String(p.fondosAsignados)); }
  async function consultar() {
    if (bloqueo.current) return;
    bloqueo.current = true; setOcupado(true); setError(''); setPin(''); setAcuse(null);
    try {
      const p = leerPendientePresupuestoTesoreria(actor);
      if (activo.current) setPendiente(p);
      if (p) {
        const revision = await consultarOperacionPresupuestoTesoreria(actor, p.idOperacion);
        if (!activo.current) return;
        if (!revision) throw new Error('La declaración aún no aparece registrada. Conservamos su identificador; consulta de nuevo antes de guardar otra.');
        if (revision.tipo !== (p.tipo === 'PLANIFICAR' ? 'PLANIFICACION' : 'ASIGNACION') || revision.versionResultado <= p.versionEsperada)
          throw new Error('La declaración recibida requiere revisión. No vuelvas a guardarla.');
        cerrarPresupuestoTesoreria(actor, p); setPendiente(null); setCorreccionPin(null); mostrar(revision.presupuesto);
        setAcuse({ tipo: revision.tipo, modo: 'RECUPERADO' });
      } else {
        const respuesta = await consultarPresupuestoTesoreria(actor);
        if (activo.current) mostrar(respuesta);
      }
    } catch (e) { if (activo.current) setError(mensaje(e, 'No pudimos consultar el presupuesto.')); }
    finally { if (activo.current) { setOcupado(false); bloqueo.current = false; } }
  }
  useEffect(() => {
    activo.current = true;
    try { setPendiente(leerPendientePresupuestoTesoreria(actor)); void consultar(); }
    catch (e) { setError(mensaje(e, 'No pudimos recuperar la declaración.')); setJournalError(true); }
    const refrescar = () => { void consultar(); };
    const sincronizar = () => { setPin(''); setCorreccionPin(null); setPinEstado(null); setAcuse(null); try { setPendiente(leerPendientePresupuestoTesoreria(actor)); } catch (e) { setJournalError(true); setError(mensaje(e, 'La declaración requiere revisión.')); } };
    window.addEventListener('xpay:tesoreria-presupuesto', refrescar); window.addEventListener('storage', sincronizar);
    return () => { activo.current = false; window.removeEventListener('xpay:tesoreria-presupuesto', refrescar); window.removeEventListener('storage', sincronizar); };
  }, []);
  async function guardar(tipo: 'PLANIFICAR' | 'ASIGNAR') {
    if (bloqueo.current || !presupuesto || pendiente || journalError || tipo === 'ASIGNAR' && !asignacionPermitida) return;
    setError(''); setCorreccionPin(null); setAcuse(null);
    let snapshot: { pendiente: PendientePresupuestoTesoreria; request: Omit<TesoreriaAsignacionRequest, 'pin'> } | null = null;
    try {
      if (!observacion.trim() || observacion.length > 1000 || /[\u0000-\u001f\u007f]/.test(observacion)) throw new Error('Agrega una nota de la declaración sin saltos de línea, de hasta 1000 caracteres.');
      const topeSolicitado = importeFormularioTesoreria(tope);
      const fondosAsignados = tipo === 'ASIGNAR' ? importeFormularioTesoreria(fondos) : presupuesto.fondosAsignados;
      if (tipo === 'ASIGNAR' && !esPinValido(pin)) throw new Error('El PIN transaccional debe tener 6 dígitos.');
      bloqueo.current = true; setOcupado(true);
      const p = iniciarPresupuestoTesoreria(actor, tipo, presupuesto.version);
      setPendiente(p);
      const request = { idOperacion: p.idOperacion, versionEsperada: p.versionEsperada, topeSolicitado, origen, observacion: observacion.trim(), fondosAsignados };
      if (tipo === 'ASIGNAR') snapshot = { pendiente: p, request: { ...request } };
      const respuesta = tipo === 'PLANIFICAR' ? await planificarPresupuestoTesoreria(actor, request)
        : await asignarPresupuestoTesoreria(actor, { ...request, pin });
      if (!activo.current) return;
      if (respuesta.version <= p.versionEsperada) throw new Error('El servidor no confirmó la nueva versión del presupuesto. Consulta la declaración.');
      cerrarPresupuestoTesoreria(actor, p); setPendiente(null); mostrar(respuesta); setObservacion('');
      setAcuse({ tipo: tipo === 'ASIGNAR' ? 'ASIGNACION' : 'PLANIFICACION', modo: 'DIRECTO' });
    } catch (e) {
      if (activo.current) {
        setError(e instanceof HttpUncertainError ? 'Estamos confirmando tu declaración. No vuelvas a guardarla; consulta su resultado.' : mensaje(e, 'No pudimos confirmar la declaración.'));
        if (snapshot && rechazoPin(e)) {
          setCorreccionPin(pinCorregible(e) ? snapshot : null); setPinEstado(null);
          try { const estado = await consultarPinTesoreria(); if (activo.current) setPinEstado(estado); }
          catch { if (activo.current) setError('No pudimos confirmar el estado de tu PIN. Consulta antes de continuar.'); }
        }
      }
    }
    finally { if (activo.current) { bloqueo.current = false; setOcupado(false); setPin(''); } }
  }
  async function corregirAsignacion() {
    if (bloqueo.current || journalError || !asignacionPermitida || !correccionPin || !pinDisponible(pinEstado) || !esPinValido(pin)) return;
    const snapshot = correccionPin;
    bloqueo.current = true; setOcupado(true); setError(''); setCorreccionPin(null); setAcuse(null);
    try {
      const actual = leerPendientePresupuestoTesoreria(actor);
      if (actual?.idOperacion !== snapshot.pendiente.idOperacion || actual.tipo !== 'ASIGNAR')
        throw new Error('La declaración pendiente cambió. Consulta su estado antes de continuar.');
      const r = await asignarPresupuestoTesoreria(actor, { ...snapshot.request, pin });
      if (!activo.current) return;
      if (r.version <= snapshot.pendiente.versionEsperada) throw new Error('Consulta el resultado de la declaración antes de continuar.');
      cerrarPresupuestoTesoreria(actor, snapshot.pendiente); setPendiente(null); mostrar(r); setObservacion('');
      setAcuse({ tipo: 'ASIGNACION', modo: 'PIN_CORREGIDO' });
    } catch (e) {
      if (activo.current) {
        setError(e instanceof HttpUncertainError ? 'Estamos confirmando tu declaración. No vuelvas a guardarla; consulta su resultado.' : mensaje(e, 'No pudimos confirmar la declaración.'));
        if (rechazoPin(e)) {
          setCorreccionPin(pinCorregible(e) ? snapshot : null); setPinEstado(null);
          try { const estado = await consultarPinTesoreria(); if (activo.current) setPinEstado(estado); }
          catch { if (activo.current) setError('No pudimos confirmar el estado de tu PIN. Consulta antes de continuar.'); }
        }
      }
    } finally { if (activo.current) { bloqueo.current = false; setOcupado(false); setPin(''); } }
  }
  async function refrescarPin() {
    if (bloqueo.current) return;
    bloqueo.current = true; setOcupado(true); setPin(''); setPinEstado(null);
    try { const estado = await consultarPinTesoreria(); if (activo.current) setPinEstado(estado); }
    catch { if (activo.current) setError('No pudimos confirmar el estado de tu PIN. Consulta antes de continuar.'); }
    finally { if (activo.current) { bloqueo.current = false; setOcupado(false); } }
  }
  return <section className="tesoreria-card" aria-labelledby="tesoreria-presupuesto">
    <div className="tesoreria-section-heading"><div><h2 id="tesoreria-presupuesto">Presupuesto de operación declarado</h2>
      <p>El tope planificado y los fondos asignados se registran por separado. Una declaración no verifica la conciliación bancaria.</p></div>
      <button type="button" className="tesoreria-secondary" disabled={ocupado || journalError} onClick={() => void consultar()}>{ocupado ? 'Consultando…' : pendiente ? 'Consultar declaración pendiente' : 'Actualizar presupuesto'}</button></div>
    {presupuesto && <><p className="tesoreria-muted">Modo: Declaración del administrador · Versión {presupuesto.version}</p>
      <dl className="tesoreria-metrics"><div><dt>Tope planificado</dt><dd>{dinero(presupuesto.topeSolicitado)}</dd></div>
        <div><dt>Fondos asignados</dt><dd>{dinero(presupuesto.fondosAsignados)}</dd></div><div className="tesoreria-total"><dt>Disponible del presupuesto</dt><dd>{dinero(presupuesto.disponiblePresupuesto)}</dd></div>
        <div><dt>Reservas brutas activas</dt><dd>{dinero(presupuesto.reservasBrutasActivas)}</dd></div><div><dt>Neto liquidado</dt><dd>{dinero(presupuesto.netoLiquidado)}</dd></div><div><dt>Retenciones pendientes</dt><dd>{dinero(presupuesto.retencionesPendientes)}</dd></div></dl></>}
    <p className="tesoreria-muted">Disponible = fondos asignados − neto liquidado − reservas brutas activas − retenciones pendientes.</p>
    {pendiente && <p role="status" className="tesoreria-pendiente">Hay una declaración pendiente de confirmar. La consulta recupera el registro; no repite su envío.</p>}
    {error && <p role="alert" className="tesoreria-error">{error}</p>}
    {acuse && presupuesto && <div role="status" className="tesoreria-destino">
      <strong>{acuse.tipo === 'PLANIFICACION'
        ? acuse.modo === 'RECUPERADO' ? 'Tope planificado recuperado y confirmado.' : 'Tope planificado guardado.'
        : acuse.modo === 'RECUPERADO' ? 'Asignación recuperada y confirmada.'
          : acuse.modo === 'PIN_CORREGIDO' ? 'Fondos asignados confirmados tras corregir el PIN.' : 'Fondos asignados confirmados.'}</strong>
      <p>Tope actual: {dinero(presupuesto.topeSolicitado)}. Fondos asignados actuales: {dinero(presupuesto.fondosAsignados)}. Disponible actual: {dinero(presupuesto.disponiblePresupuesto)}.</p>
      {acuse.tipo === 'PLANIFICACION' && <p>Guardar el tope planificado no asigna fondos.</p>}
    </div>}
    {pendiente?.tipo === 'ASIGNAR' && (correccionPin || pinEstado) && <button type="button" disabled={ocupado || journalError} onClick={() => void refrescarPin()}>Consultar PIN de la asignación</button>}
    {pendiente?.tipo === 'ASIGNAR' && pinEstado && <div className="tesoreria-destino">
      {!pinDisponible(pinEstado) ? <PinTransaccionalSection estadoInicial={pinEstado} compacto onActualizado={e => { setPinEstado(e); setPin(''); }} /> : correccionPin && <>
        <p>El PIN fue rechazado antes de registrar la asignación. Puedes corregirlo con el mismo identificador y los mismos importes.</p>
        <label>PIN para corregir la asignación<input type="password" inputMode="numeric" autoComplete="off" disabled={ocupado} value={pin} onChange={e => setPin(soloDigitosPin(e.target.value))} /></label>
        <button type="button" disabled={ocupado || journalError || !asignacionPermitida || !esPinValido(pin)} onClick={() => void corregirAsignacion()}>Confirmar la misma asignación con otro PIN</button></>}
    </div>}
    <form noValidate onSubmit={e => { e.preventDefault(); }}>
      <fieldset className="tesoreria-linea" disabled={ocupado || !presupuesto || !!pendiente || journalError}><legend>Declaración manual</legend>
        <div className="tesoreria-declaracion-fields"><label>Tope solicitado (COP)<input value={tope} inputMode="decimal" maxLength={16} autoComplete="off" onChange={e => setTope(e.target.value)} /></label>
          <label>Fondos efectivamente asignados (COP)<input value={fondos} inputMode="decimal" maxLength={16} autoComplete="off" onChange={e => setFondos(e.target.value)} /></label>
          <label>Origen declarado<select value={origen} onChange={e => setOrigen(e.target.value as OrigenTesoreria)}>{ORIGENES_TESORERIA.map(o => <option value={o} key={o}>{origenTexto[o]}</option>)}</select></label>
          <label className="tesoreria-nota">Nota y soporte de la declaración<input value={observacion} maxLength={1000} autoComplete="off" onChange={e => setObservacion(e.target.value)} /></label></div>
        {asignacionPermitida && <label>PIN para asignar fondos<input type="password" inputMode="numeric" autoComplete="off" value={pin} onChange={e => setPin(soloDigitosPin(e.target.value))} /></label>}
        {asignacionPermitida && <p>Introduce el PIN y pulsa Asignar fondos declarados para confirmar.</p>}
        <div className="tesoreria-actions"><button type="button" className="tesoreria-secondary" onClick={() => void guardar('PLANIFICAR')}>Guardar tope planificado</button>
          <button type="button" className="tesoreria-primary" disabled={!asignacionPermitida || !esPinValido(pin)} onClick={() => void guardar('ASIGNAR')}>Asignar fondos declarados</button></div>
      </fieldset>
      <p className="tesoreria-muted">Guardar el tope no asigna fondos. El origen es una declaración administrativa, no una entrada bancaria verificada. La asignación requiere cobertura y autorización del servidor.</p>
    </form>
  </section>;
}

function GastosManualesTesoreria({ actor, calculo, lineas, pagosHabilitados }: { actor: ActorTesoreria; calculo: TesoreriaCalculo | null; lineas: TesoreriaLineaFormulario[]; pagosHabilitados: boolean; }) {
  const [gasto, setGasto] = useState<TesoreriaGasto | null>(null), [gastos, setGastos] = useState<TesoreriaGasto[]>([]);
  const [pendiente, setPendiente] = useState<PendienteGastoTesoreria | null>(null), [journalError, setJournalError] = useState(false);
  const [llave, setLlave] = useState(''), [destino, setDestino] = useState<TesoreriaDestino | null>(null);
  const [pin, setPin] = useState(''), [titularConfirmado, setTitularConfirmado] = useState(false), [pinEstado, setPinEstado] = useState<EstadoPin | null>(null);
  const [error, setError] = useState(''), [ocupado, setOcupado] = useState(false);
  const [correccionPin, setCorreccionPin] = useState<{ pendiente: PendienteGastoTesoreria; gasto: TesoreriaGasto; destino: TesoreriaDestino } | null>(null);
  const activo = useRef(false), bloqueo = useRef(false);
  function aceptar(g: TesoreriaGasto, p: PendienteGastoTesoreria | null) {
    if (p && aceptarRecuperacionGastoTesoreria(actor, p, g)) setPendiente(null);
    setGasto(g); setDestino(null); setLlave(''); setPin(''); setTitularConfirmado(false); setCorreccionPin(null);
    if (g.intento) window.dispatchEvent(new Event('xpay:tesoreria-presupuesto'));
  }
  async function recuperar() {
    if (bloqueo.current || journalError) return;
    bloqueo.current = true; setOcupado(true); setError(''); setPin('');
    try {
      const p = leerPendienteGastoTesoreria(actor);
      if (!p) return;
      if (activo.current) setPendiente(p);
      const g = p.tipo === 'CONFIRMAR' ? await consultarOperacionGastoTesoreria(actor, p.intencion.key, p.idGasto) : await consultarGastoTesoreria(actor, p.idGasto);
      if (!activo.current) return;
      if (!g) throw new Error('El gasto aún no aparece registrado. Conservamos su identificador. Consulta de nuevo; no vuelvas a registrarlo ni a pagar.');
      aceptar(g, p);
    } catch (e) { if (activo.current) setError(mensaje(e, 'No pudimos recuperar el gasto. No repitas la operación.')); }
    finally { if (activo.current) { bloqueo.current = false; setOcupado(false); } }
  }
  useEffect(() => {
    activo.current = true;
    try { const p = leerPendienteGastoTesoreria(actor); setPendiente(p); if (p) void recuperar(); }
    catch (e) { setJournalError(true); setError(mensaje(e, 'No pudimos recuperar el gasto pendiente.')); }
    const cambio = () => { setDestino(null); setPin(''); setTitularConfirmado(false); setCorreccionPin(null); setPinEstado(null); try { const p = leerPendienteGastoTesoreria(actor); setPendiente(p); } catch (e) { setJournalError(true); setError(mensaje(e, 'La sesión u operación cambió. Actualiza la página.')); } };
    window.addEventListener('storage', cambio);
    return () => { activo.current = false; window.removeEventListener('storage', cambio); };
  }, []);
  async function guardar() {
    if (bloqueo.current || !calculo || pendiente || journalError || gasto) return;
    bloqueo.current = true; setOcupado(true); setError('');
    try {
      const preparadas = prepararLineasTesoreria(lineas), p = await iniciarCreacionGastoTesoreria(actor, preparadas, calculo);
      if (!activo.current) return;
      setPendiente(p);
      const g = await crearGastoTesoreria(actor, p.idGasto, preparadas);
      if (activo.current) aceptar(g, p);
    } catch (e) { if (activo.current) setError(e instanceof HttpUncertainError ? 'Estamos confirmando el registro del gasto. No lo repitas; consulta el resultado.' : mensaje(e, 'No pudimos confirmar el gasto.')); }
    finally { if (activo.current) { bloqueo.current = false; setOcupado(false); } }
  }
  async function validarDestino(e: FormEvent) {
    e.preventDefault(); if (bloqueo.current || !gasto || pendiente || !pagosHabilitados || journalError) return;
    bloqueo.current = true; setOcupado(true); setError(''); setDestino(null); setPin(''); setTitularConfirmado(false);
    try {
      const d = await prepararDestinoTesoreria(actor, gasto, llave);
      if (!activo.current) return;
      setDestino(d); setLlave('');
      const r = await get<{ success: boolean; data: EstadoPin }>('/api/pin/estado');
      if (!activo.current) return;
      if (!r.success || !estadoPinValido(r.data)) throw new Error('No pudimos confirmar el estado de tu PIN.');
      setPinEstado(r.data);
    } catch (e) { if (activo.current) setError(mensaje(e, 'No pudimos validar el destinatario.')); }
    finally { if (activo.current) { bloqueo.current = false; setOcupado(false); } }
  }
  async function confirmar() {
    if (bloqueo.current || !gasto || !destino || !pagosHabilitados || pendiente || journalError || !titularConfirmado || !esPinValido(pin)
      || !pinEstado?.configurado || pinEstado.requiereActualizacion || pinEstado.bloqueado) return;
    bloqueo.current = true; setOcupado(true); setError('');
    let snapshot: { pendiente: PendienteGastoTesoreria; gasto: TesoreriaGasto; destino: TesoreriaDestino } | null = null;
    try {
      validarDestinoTesoreria(destino, gasto.netoProveedor);
      const p = await iniciarConfirmacionGastoTesoreria(actor, gasto, destino.idPreparacion);
      if (!activo.current) return;
      setPendiente(p);
      snapshot = { pendiente: p, gasto: { ...gasto, lineas: gasto.lineas.map(l => ({ ...l })) }, destino: { ...destino } };
      const g = await confirmarGastoTesoreria(actor, gasto, destino, p.intencion.key, pin, titularConfirmado);
      if (activo.current) aceptar(g, p);
    } catch (e) {
      if (activo.current) {
        setError(e instanceof HttpUncertainError ? 'Estamos confirmando el pago. No lo repitas; consulta el resultado.' : mensaje(e, 'No pudimos confirmar el pago.'));
        if (snapshot && rechazoPin(e)) {
          setCorreccionPin(pinCorregible(e) ? snapshot : null); setPinEstado(null); setTitularConfirmado(false);
          try { const estado = await consultarPinTesoreria(); if (activo.current) setPinEstado(estado); }
          catch { if (activo.current) setError('No pudimos confirmar el estado de tu PIN. Consulta antes de continuar.'); }
        }
      }
    }
    finally { if (activo.current) { bloqueo.current = false; setOcupado(false); setPin(''); } }
  }
  async function corregirPago() {
    if (bloqueo.current || journalError || !correccionPin || !pagosHabilitados || !pinDisponible(pinEstado)
      || !titularConfirmado || !esPinValido(pin)) return;
    const snapshot = correccionPin;
    bloqueo.current = true; setOcupado(true); setError(''); setCorreccionPin(null);
    try {
      const actual = leerPendienteGastoTesoreria(actor);
      if (actual?.tipo !== 'CONFIRMAR' || actual.idGasto !== snapshot.pendiente.idGasto
        || actual.intencion.key !== snapshot.pendiente.intencion.key
        || actual.intencion.preparacion !== snapshot.destino.idPreparacion)
        throw new Error('La operación pendiente cambió. Consulta su estado antes de continuar.');
      const g = await confirmarGastoTesoreria(actor, snapshot.gasto, snapshot.destino,
        snapshot.pendiente.intencion.key, pin, titularConfirmado);
      if (activo.current) aceptar(g, snapshot.pendiente);
    } catch (e) {
      if (activo.current) {
        setError(e instanceof HttpUncertainError ? 'Estamos confirmando el pago. No lo repitas; consulta el resultado.' : mensaje(e, 'No pudimos confirmar el pago.'));
        if (rechazoPin(e)) {
          setCorreccionPin(pinCorregible(e) ? snapshot : null); setPinEstado(null); setTitularConfirmado(false);
          try { const estado = await consultarPinTesoreria(); if (activo.current) setPinEstado(estado); }
          catch { if (activo.current) setError('No pudimos confirmar el estado de tu PIN. Consulta antes de continuar.'); }
        }
      }
    } finally { if (activo.current) { bloqueo.current = false; setOcupado(false); setPin(''); } }
  }
  async function refrescarPin() {
    if (bloqueo.current) return;
    bloqueo.current = true; setOcupado(true); setPin(''); setPinEstado(null);
    try { const estado = await consultarPinTesoreria(); if (activo.current) setPinEstado(estado); }
    catch { if (activo.current) setError('No pudimos confirmar el estado de tu PIN. Consulta antes de continuar.'); }
    finally { if (activo.current) { bloqueo.current = false; setOcupado(false); } }
  }
  async function consultarHistorial() {
    if (bloqueo.current) return;
    bloqueo.current = true; setOcupado(true); setError('');
    try { const lista = await consultarGastosTesoreria(actor); if (activo.current) setGastos(lista); }
    catch (e) { if (activo.current) setError(mensaje(e, 'No pudimos consultar los gastos.')); }
    finally { if (activo.current) { bloqueo.current = false; setOcupado(false); } }
  }
  async function verGasto(idGasto: string, actualizar = false) {
    if (bloqueo.current || journalError) return;
    bloqueo.current = true; setOcupado(true); setError(''); setPin('');
    try {
      const g = actualizar ? await actualizarGastoTesoreria(actor, idGasto) : await consultarGastoTesoreria(actor, idGasto);
      if (!activo.current) return;
      if (!g) throw new Error('No encontramos el gasto solicitado.');
      aceptar(g, pendiente?.idGasto === idGasto ? pendiente : null);
    } catch (e) { if (activo.current) setError(mensaje(e, 'No pudimos consultar el gasto.')); }
    finally { if (activo.current) { bloqueo.current = false; setOcupado(false); } }
  }
  const pinListo = pinDisponible(pinEstado);
  return <section className="tesoreria-card" aria-labelledby="tesoreria-registrar"><div className="tesoreria-section-heading">
    <div><h2 id="tesoreria-registrar">Registro y pago administrativo</h2><p>El gasto conserva los conceptos y los importes calculados por el servidor. Sus líneas no se modifican después del registro.</p></div>
    <button type="button" className="tesoreria-secondary" disabled={ocupado} onClick={() => void consultarHistorial()}>Consultar gastos registrados</button></div>
    {error && <p role="alert" className="tesoreria-error">{error}</p>}
    {pendiente && <div role="status" className="tesoreria-pendiente"><strong>Operación pendiente de confirmar</strong><p>Conservamos el identificador del gasto. La recuperación consulta su estado sin repetir el registro ni el pago.</p>
      <button type="button" disabled={ocupado || journalError} onClick={() => void recuperar()}>{ocupado ? 'Consultando…' : 'Consultar resultado del gasto'}</button></div>}
    {!gasto && <><button type="button" className="tesoreria-primary" disabled={!calculo || ocupado || !!pendiente || journalError} onClick={() => void guardar()}>Guardar gasto inmutable</button>
      <p className="tesoreria-muted">Calcula los conceptos antes de guardarlos. Registrar el gasto no reserva ni transfiere dinero.</p></>}
    {gasto && <div className="tesoreria-gasto"><h3>Gasto registrado</h3><p className="tesoreria-muted">Identificador: {gasto.idGasto} · Versión {gasto.version} · {fmtDate(gasto.fechaCreacion)}</p>
      <dl className="tesoreria-metrics"><div><dt>Estado del gasto</dt><dd>{gasto.estado}</dd></div><div><dt>Neto del gasto registrado</dt><dd>{dinero(gasto.netoProveedor)}</dd></div><div><dt>Reserva bruta del gasto</dt><dd>{dinero(gasto.reservaBruta)}</dd></div></dl>
      <ul className="tesoreria-detalle">{gasto.lineas.map((l, i) => <li key={i}>{l.concepto}: base {dinero(l.base)}, impuestos {dinero(l.impuestos)}, retenciones {dinero(l.retenciones)}</li>)}</ul>
      <div className="tesoreria-actions"><button type="button" disabled={ocupado} onClick={() => void verGasto(gasto.idGasto)}>Consultar estado del gasto</button>
        {!!gasto.intento?.paymentIdFingerprint && <button type="button" disabled={ocupado} onClick={() => void verGasto(gasto.idGasto, true)}>Actualizar estado bancario</button>}
        {!pendiente && <button type="button" className="tesoreria-secondary" disabled={ocupado} onClick={() => { setGasto(null); setDestino(null); setPin(''); setLlave(''); setError(''); }}>Preparar otro gasto</button>}</div>
      {['BORRADOR', 'PREPARADO'].includes(gasto.estado) && !gasto.intento && !pendiente && <form className="tesoreria-destino" onSubmit={e => void validarDestino(e)}><h3>Destinatario por llave Bre-B</h3>
        <label>Llave del proveedor<input value={llave} disabled={ocupado || !pagosHabilitados} autoComplete="off" placeholder="Celular, documento, correo, @alias o código" onChange={e => { setLlave(e.target.value); setDestino(null); setPin(''); setTitularConfirmado(false); }} /></label>
        <p className="tesoreria-muted">El servidor identifica el tipo de llave y prepara el destino para el neto de este gasto.</p>
        <button type="submit" disabled={ocupado || !pagosHabilitados || !llave.trim()}>Validar destinatario</button></form>}
      {destino && <div className="tesoreria-destino"><h3>Revisa el destinatario</h3><dl className="tesoreria-metrics"><div><dt>Titular</dt><dd>{destino.titularNombreMasked}</dd></div><div><dt>Banco</dt><dd>{destino.entidadFinanciera}</dd></div><div><dt>Cuenta</dt><dd>{destino.cuentaMasked}</dd></div><div><dt>Llave</dt><dd>{destino.keyValueMasked}</dd></div></dl><p>Vigencia: {fmtDate(destino.vigenteHasta)}. Neto a pagar: {dinero(destino.netoProveedor)}.</p>
        {!pinListo ? pinEstado ? <PinTransaccionalSection estadoInicial={pinEstado} compacto onActualizado={e => { setPinEstado(e); setPin(''); }} /> : <p role="status">Consulta el estado de tu PIN antes de confirmar.</p> : <>
          <label className="tesoreria-checkbox"><input type="checkbox" checked={titularConfirmado} disabled={ocupado} onChange={e => setTitularConfirmado(e.target.checked)} />Confirmo que este es el titular al que debo pagar</label>
          <label>PIN transaccional de 6 dígitos<input type="password" inputMode="numeric" autoComplete="off" value={pin} disabled={ocupado} onChange={e => setPin(soloDigitosPin(e.target.value))} /></label></>}
      </div>}
      {['BORRADOR', 'PREPARADO'].includes(gasto.estado) && !gasto.intento && <button type="button" className="tesoreria-primary" disabled={ocupado || !pagosHabilitados || !destino || !pinListo || !titularConfirmado || !esPinValido(pin) || !!pendiente || journalError} onClick={() => void confirmar()}>Confirmar pago administrativo</button>}
      {correccionPin && !gasto.intento && <div className="tesoreria-pendiente"><p>El PIN fue rechazado antes de registrar el pago. Corrígelo y vuelve a confirmar el titular; se conservará el mismo identificador, destino e importe.</p>
        <button type="button" disabled={ocupado || journalError} onClick={() => void refrescarPin()}>Consultar PIN del pago</button>
        <button type="button" disabled={ocupado || !pagosHabilitados || !pinListo || !titularConfirmado || !esPinValido(pin) || journalError}
          onClick={() => void corregirPago()}>Confirmar el mismo pago con otro PIN</button></div>}
    </div>}
    {!pagosHabilitados && <p role="note" className="tesoreria-pendiente"><strong>Preparación: pagos deshabilitados.</strong> Puedes preparar y consultar registros. El pago requiere habilitación del servidor y cobertura comprobada.</p>}
    {gastos.length > 0 && <div className="tesoreria-table-scroll"><table><caption>Gastos administrativos registrados</caption><thead><tr><th>Fecha</th><th>Estado</th><th>Neto</th><th>Consulta</th></tr></thead><tbody>{gastos.map(g => <tr key={g.idGasto}><th scope="row">{fmtDate(g.fechaCreacion)}</th><td>{g.estado}</td><td>{dinero(g.netoProveedor)}</td><td><button type="button" disabled={ocupado || !!pendiente && pendiente.idGasto !== g.idGasto || journalError} onClick={() => void verGasto(g.idGasto)}>Ver gasto</button></td></tr>)}</tbody></table></div>}
  </section>;
}
