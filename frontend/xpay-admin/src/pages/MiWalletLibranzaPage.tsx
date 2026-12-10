import { useState, useEffect, useRef } from 'react';
import { get, post, ApiError } from '../api/client.ts';
import { actorSesionFinanciero, prepararIntencion, migrarAnticipoLegado, intencionPendiente, finalizarIntencion, cabecerasFinancieras,
  type ActorFinanciero, type IntentoFinanciero, type IntencionFinanciera } from '../utils/intencionFinanciera.ts';
import { SoloQa } from '../config/SoloQa.tsx';
import { esPinValido, LONGITUD_PIN, MENSAJE_FORMATO_PIN, soloDigitosPin } from '../utils/pinTransaccional.ts';

interface CorteVigente {
  diaPago: number;
  periodoInicio: number;
  periodoFin: number;
  fechaPago: string;
  valorPagoProgramado: number;
  porcentajeCupo: number;
  cupoBase: number;
  cupoUsado: number;
  cupoDisponible: number;
  cupoDisponibleBase?: number;
  fechaSimulada: string;
  esDiaPago: boolean;
}

interface AnticipoResponse {
  idAnticipo: number;
  idConvenio: number;
  idEmpleado: number;
  fechaSimulada?: string;
  diaPagoCorte: number;
  fechaPagoProgramada?: string | null;
  valorPagoProgramado: number;
  porcentajeCupo: number;
  valorCupoBase: number;
  valorSolicitado: number;
  valorComision: number;
  valorIva: number;
  valorTotalACobrar: number;
  valorNetoDesembolsado: number;
  momentoCobroComision: string;
  estado: string;
  referenciaPago?: string;
  fechaSolicitud: string;
  updatedAt?: string;
}

interface MiCupo {
  idConvenio: number;
  nombreEmpresa: string;
  idEmpleado: number;
  nombresEmpleado: string;
  numeroDocumento: string;
  periodicidadPago: string;
  corteVigente?: CorteVigente | null;
  anticiposActivos: AnticipoResponse[];
  historialAnticipos: AnticipoResponse[];
  puedeSolicitarAnticipo?: boolean;
  versionAutorizacionDescuento?: string;
  textoAutorizacionDescuento?: string;
  motivoBloqueo?: string | null;
  anticiposPendientesAnteriores?: AnticipoResponse[];
}

type ApiOk<T> = { success: boolean; data: T };

function fmt(n: number) {
  return n.toLocaleString('es-CO', { style: 'currency', currency: 'COP', maximumFractionDigits: 0 });
}

function estadoBadge(e: string) {
  const cls = e === 'DESEMBOLSADO' ? 'badge-warn'
            : e === 'PAGADO'       ? 'badge-ok'
            : e === 'ANULADO' || e === 'RECHAZADO' ? 'badge-error'
            : 'badge-info';
  return <span className={`badge ${cls}`}>{e}</span>;
}

const ANTICIPO_RUTA = '/api/libranza/cliente/anticipos';

export function MiWalletLibranzaPage() {
  const [fecha, setFecha]             = useState('');
  const [cupo, setCupo]               = useState<MiCupo | null>(null);
  const [loading, setLoading]         = useState(false);
  const [error, setError]             = useState<string | null>(null);
  const [valor, setValor]             = useState('');
  const [solicitando, setSolicitando] = useState(false);
  const [pin, setPin]                 = useState('');
  const [autorizaDescuento, setAutorizaDescuento] = useState(false);
  const enCursoRef = useRef(false);
  const [solicErr, setSolicErr]       = useState<string | null>(null);
  const [solicOk, setSolicOk]         = useState<AnticipoResponse | null>(null);
  const [tab, setTab]                 = useState<'cupo' | 'historial'>('cupo');
  const actorRef = useRef<ActorFinanciero | null>(null);
  const [pendiente, setPendiente] = useState<IntencionFinanciera | null>(() => {
    try { actorRef.current = actorSesionFinanciero(); return intencionPendiente(actorRef.current, ANTICIPO_RUTA); }
    catch { return null; }
  });
  const [listo, setListo] = useState(false);
  const [continuidadError, setContinuidadError] = useState('');
  const [consultando, setConsultando] = useState(false);
  const [consultaError, setConsultaError] = useState('');
  const autorizacionDisponible = !!cupo?.versionAutorizacionDescuento && !!cupo?.textoAutorizacionDescuento;
  const anterioresPendientes = cupo?.anticiposPendientesAnteriores ?? [];
  const bloqueoNuevo = cupo?.puedeSolicitarAnticipo === false || anterioresPendientes.length > 0;
  const mensajeBloqueo = cupo?.motivoBloqueo || (anterioresPendientes.length > 0
    ? 'Podrás solicitar otro anticipo cuando se aplique el pago de los anteriores.'
    : (cupo?.corteVigente?.cupoDisponible ?? 0) <= 0
      ? 'No tienes cupo disponible para solicitar otro anticipo en este corte.'
      : 'No puedes solicitar un nuevo anticipo en este momento.');
  const disponibleOperable = bloqueoNuevo ? 0 : cupo?.corteVigente?.cupoDisponible ?? 0;
  const solicitudHabilitada = listo && !solicitando && !consultando && esPinValido(pin)
    && autorizacionDisponible && autorizaDescuento && !(bloqueoNuevo && !pendiente);
  const historialCompleto = cupo ? [...new Map([
    ...cupo.anticiposActivos, ...cupo.historialAnticipos, ...anterioresPendientes,
  ].map(a => [a.idAnticipo, a] as const)).values()] : [];
  const idsPendientesAnteriores = new Set(anterioresPendientes.map(a => a.idAnticipo));

  useEffect(() => {
    let vigente = true;
    void (async () => {
      try {
        const actor = actorRef.current ?? actorSesionFinanciero();
        const anterior = await migrarAnticipoLegado(actor);
        if (vigente) { setPendiente(anterior); setListo(true); }
      } catch (err) {
        if (vigente) setContinuidadError(err instanceof Error ? err.message
          : 'No pudimos recuperar el anticipo anterior. Contacta a XPAY antes de solicitar otro.');
      }
    })();
    return () => { vigente = false; };
  }, []);

  useEffect(() => { loadCupo(); }, []);
  useEffect(() => { setAutorizaDescuento(false); }, [valor, fecha, cupo?.versionAutorizacionDescuento, cupo?.corteVigente?.fechaPago]);

  async function loadCupo(f?: string) {
    setLoading(true); setError(null);
    try {
      const url = `/api/libranza/cliente/mi-cupo${f ? `?fecha=${f}` : ''}`;
      const r = await get<ApiOk<MiCupo>>(url);
      setCupo(r.data);
    } catch (e: unknown) {
      setError(e instanceof Error ? e.message : 'Error cargando cupo.');
    } finally { setLoading(false); }
  }

  async function solicitarAnticipo(e: React.FormEvent) {
    e.preventDefault();
    if (enCursoRef.current || !listo) return;
    const v = Number(valor);
    if (!Number.isFinite(v) || v <= 0) { setSolicErr('Ingresa un valor numérico.'); return; }
    if (!autorizacionDisponible) { setSolicErr('Actualiza tu cupo para consultar la autorización de descuento vigente.'); return; }
    if (!autorizaDescuento) { setSolicErr('Debes autorizar el descuento de este anticipo antes de continuar.'); return; }
    if (!esPinValido(pin)) { setSolicErr(MENSAJE_FORMATO_PIN); return; }
    const fechaNormalizada = fecha.trim() || null;
    let intento: IntentoFinanciero | null = null;
    enCursoRef.current = true; setSolicitando(true); setSolicErr(null); setSolicOk(null);
    try {
      if (!actorRef.current) throw new Error('Vuelve a ingresar antes de solicitar el anticipo.');
      // Un recibo anterior sigue siendo recuperable. Sin un journal vigente,
      // el bloqueo impide crear otra intención incluso si se envía el form por código.
      if (bloqueoNuevo && !intencionPendiente(actorRef.current, ANTICIPO_RUTA))
        throw new Error(mensajeBloqueo);
      intento = await prepararIntencion(actorRef.current, ANTICIPO_RUTA, { valorSolicitado: v, fechaSimulada: fechaNormalizada });
      setPendiente(intento.intencion);
      // En un reintento el cupo pudo bajar por la operación original. El
      // servidor reproduce su recibo y mantiene los controles del convenio.
      if (!intento.recuperado && cupo?.corteVigente && v > disponibleOperable) {
        finalizarIntencion(actorRef.current, intento.intencion); setPendiente(null);
        throw new Error(`El valor supera tu cupo disponible (${fmt(disponibleOperable)}).`);
      }
      const r = await post<ApiOk<AnticipoResponse>>(ANTICIPO_RUTA,
        { valorSolicitado: v, ...(fechaNormalizada ? { fechaSimulada: fechaNormalizada } : {}), pin,
          autorizaDescuentoNomina: true, versionAutorizacionDescuento: cupo!.versionAutorizacionDescuento },
        cabecerasFinancieras(actorRef.current, intento.intencion));
      if (!r.success || !Number.isSafeInteger(r.data?.idAnticipo) || r.data.idAnticipo <= 0 || r.data.valorSolicitado !== intento.intencion.importe)
        throw new Error('No pudimos confirmar el anticipo. Consulta la operación pendiente antes de repetirla.');
      finalizarIntencion(actorRef.current, intento.intencion); setPendiente(null); setSolicOk(r.data); setValor('');
      await loadCupo(fechaNormalizada || undefined);
    } catch (err: unknown) {
      if (actorRef.current) {
        try { setPendiente(intencionPendiente(actorRef.current, ANTICIPO_RUTA)); } catch { /* conservar */ }
      }
      // Un PIN/permiso rechazado al reintentar no demuestra que el POST
      // original falló. Sólo se libera un rechazo definitivo del intento nuevo.
      if (intento && !intento.recuperado && err instanceof ApiError && [400, 403, 404, 422, 423, 428].includes(err.status) && actorRef.current) {
        try { finalizarIntencion(actorRef.current, intento.intencion); setPendiente(null); } catch { /* conservar */ }
      }
      setSolicErr(err instanceof Error ? err.message : 'No pudimos confirmar el anticipo. Consulta su estado antes de repetirlo.');
    } finally { enCursoRef.current = false; setSolicitando(false); setPin(''); setAutorizaDescuento(false); }
  }

  async function recuperarAnticipo() {
    if (!actorRef.current || !pendiente || enCursoRef.current) return;
    enCursoRef.current = true; setConsultando(true); setConsultaError('');
    try {
      const r = await get<ApiOk<AnticipoResponse>>(`${ANTICIPO_RUTA}/intentos/${pendiente.key}`);
      if (!r.success || !Number.isSafeInteger(r.data?.idAnticipo) || r.data.idAnticipo <= 0 || r.data.valorSolicitado !== pendiente.importe)
        throw new Error('No pudimos confirmar el recibo del anticipo.');
      finalizarIntencion(actorRef.current, pendiente); setPendiente(null); setSolicOk(r.data); setPin(''); setValor('');
      await loadCupo(fecha.trim() || undefined);
    } catch (err) {
      setConsultaError(err instanceof ApiError && err.status === 404
        ? 'Aún no hay un resultado confirmado. Consulta de nuevo o reintenta el mismo valor y fecha. Si no los recuerdas, contacta a XPAY.'
        : 'No pudimos consultar el anticipo. Conservamos tu operación pendiente; no solicites uno diferente.');
    } finally { enCursoRef.current = false; setConsultando(false); }
  }

  return (
    <div className="page">
      <h2>Anticipo de Nómina</h2>
      {continuidadError && <p role="alert">{continuidadError}</p>}
      {pendiente && <section className="info-section" aria-label="Anticipo pendiente">
        <p>Hay un anticipo pendiente de confirmar. Consulta su resultado antes de solicitar otro.</p>
        <button type="button" disabled={solicitando || consultando} onClick={() => void recuperarAnticipo()}>
          {consultando ? 'Consultando...' : 'Consultar anticipo pendiente'}
        </button>
        {consultaError && <p role="alert">{consultaError}</p>}
      </section>}
      {solicErr && <div className="msg-error" role="alert">{solicErr}</div>}
      {solicOk && <section role="status" className="info-section">
        <strong>Anticipo #{solicOk.idAnticipo} confirmado</strong><br />
        Valor neto en wallet: {fmt(solicOk.valorNetoDesembolsado)}<br />
        Comisión: {fmt(solicOk.valorComision)} + IVA: {fmt(solicOk.valorIva)}<br />
        Total a cobrar el {solicOk.fechaPagoProgramada}: <strong>{fmt(solicOk.valorTotalACobrar)}</strong>
      </section>}

      {/* Simulated date selector — solo QA: el backend rechaza la fecha simulada en productivo. */}
      <SoloQa>
      <div style={{ marginBottom: '1rem', padding: '0.75rem', background: '#fefce8', border: '1px solid #fde68a', borderRadius: '0.5rem', display: 'flex', gap: '0.75rem', alignItems: 'center', flexWrap: 'wrap' }}>
        <span style={{ fontSize: '0.8rem', fontWeight: 600, color: '#92400e' }}>Fecha simulada QA:</span>
        <input type="date" disabled={solicitando || consultando} value={fecha} onChange={e => setFecha(e.target.value)}
          style={{ padding: '0.3rem 0.6rem', border: '1px solid #fcd34d', borderRadius: '0.375rem', fontSize: '0.85rem' }} />
        <button disabled={solicitando || consultando} onClick={() => loadCupo(fecha || undefined)}
          style={{ padding: '0.3rem 0.75rem', background: '#d97706', color: '#fff', border: 'none', borderRadius: '0.375rem', cursor: 'pointer', fontSize: '0.82rem', fontWeight: 600 }}>
          Cargar
        </button>
        {fecha && <span style={{ fontSize: '0.78rem', color: '#92400e' }}>Simulando: {fecha}</span>}
      </div>
      </SoloQa>

      {loading && <p>Cargando...</p>}
      {error && <div className="msg-error">{error}</div>}

      {cupo && (
        <>
          {bloqueoNuevo && <section role="alert" className="info-section" aria-label="Solicitudes de anticipo bloqueadas"
            style={{ marginBottom: '1rem', borderLeft: '3px solid #f59e0b', background: '#fffbeb' }}>
            <strong>{anterioresPendientes.length > 0 ? 'Anticipos anteriores pendientes de pago' : 'Solicitud de anticipo no disponible'}</strong>
            <p style={{ margin: '0.4rem 0' }}>{mensajeBloqueo}</p>
            <button type="button" disabled={loading || solicitando || consultando} onClick={() => void loadCupo(fecha.trim() || undefined)}>
              Actualizar mi cupo
            </button>
          </section>}
          {/* Tabs */}
          <div style={{ display: 'flex', gap: '0.5rem', borderBottom: '2px solid #e2e8f0', marginBottom: '0' }}>
            {(['cupo', 'historial'] as const).map(t => (
              <button key={t} onClick={() => setTab(t)}
                style={{
                  padding: '0.5rem 1rem', border: 'none', background: 'none',
                  borderBottom: tab === t ? '2px solid #3b82f6' : '2px solid transparent',
                  color: tab === t ? '#3b82f6' : '#718096',
                  fontWeight: tab === t ? 600 : 400,
                  cursor: 'pointer', fontSize: '0.9rem', marginBottom: '-2px'
                }}>
                {t === 'cupo' ? 'Mi cupo' : `Historial (${historialCompleto.length})`}
              </button>
            ))}
          </div>

          {tab === 'cupo' && (
            <div style={{ marginTop: '1rem' }}>
              {/* Profile */}
              <div className="info-section">
                <h3>Perfil</h3>
                <div className="info-grid">
                  <div className="info-item"><span className="label">Empresa</span><span className="value">{cupo.nombreEmpresa}</span></div>
                  <div className="info-item"><span className="label">Empleado</span><span className="value">{cupo.nombresEmpleado}</span></div>
                  <div className="info-item"><span className="label">Documento</span><span className="value">{cupo.numeroDocumento}</span></div>
                  <div className="info-item"><span className="label">Periodicidad</span><span className="value">{cupo.periodicidadPago}</span></div>
                </div>
              </div>

              {anterioresPendientes.length > 0 && <section className="info-section" aria-label="Anticipos anteriores pendientes"
                style={{ marginTop: '1rem' }}>
                <h3>Pagos de cortes anteriores</h3>
                <ul style={{ listStyle: 'none', padding: 0, margin: 0, display: 'grid', gap: '0.75rem' }}>
                  {anterioresPendientes.map(a => <li key={a.idAnticipo}
                    style={{ padding: '0.75rem', border: '1px solid #fde68a', borderRadius: '0.5rem' }}>
                    <strong>Anticipo #{a.idAnticipo}</strong>
                    <div>Fecha de pago: {a.fechaPagoProgramada ?? 'Por revisar'}</div>
                    <div>Total a cobrar: {fmt(a.valorTotalACobrar)}</div>
                    <span className="badge badge-warn">Pendiente de pago aplicado</span>
                  </li>)}
                </ul>
              </section>}

              {/* Corte vigente */}
              {cupo.corteVigente ? (
                <div className="info-section" style={{ marginTop: '1rem', borderLeft: '3px solid #3b82f6', background: '#eff6ff' }}>
                  <h3 style={{ color: '#1e40af' }}>Corte vigente — Día {cupo.corteVigente.diaPago}</h3>
                  <div className="info-grid">
                    <div className="info-item">
                      <span className="label">Período</span>
                      <span className="value">Días {cupo.corteVigente.periodoInicio}–{cupo.corteVigente.periodoFin}</span>
                    </div>
                    <div className="info-item">
                      <span className="label">Fecha de pago</span>
                      <span className="value">{cupo.corteVigente.fechaPago}</span>
                    </div>
                    <div className="info-item">
                      <span className="label">Pago programado</span>
                      <span className="value">{fmt(cupo.corteVigente.valorPagoProgramado)}</span>
                    </div>
                    <div className="info-item">
                      <span className="label">% Cupo</span>
                      <span className="value">{cupo.corteVigente.porcentajeCupo}%</span>
                    </div>
                    <div className="info-item">
                      <span className="label">Cupo base</span>
                      <span className="value" style={{ fontWeight: 600 }}>{fmt(cupo.corteVigente.cupoBase)}</span>
                    </div>
                    <div className="info-item">
                      <span className="label">Cupo usado</span>
                      <span className="value" style={{ color: '#dc2626' }}>{fmt(cupo.corteVigente.cupoUsado)}</span>
                    </div>
                    <div className="info-item">
                      <span className="label">Cupo disponible</span>
                      <span className="value" aria-label="Cupo disponible para solicitar" style={{ fontWeight: 700, fontSize: '1.05rem', color: '#166534' }}>{fmt(disponibleOperable)}</span>
                    </div>
                    {cupo.corteVigente.esDiaPago && (
                      <div className="info-item" style={{ gridColumn: 'span 2' }}>
                        <span className="badge badge-warn">Hoy es día de pago</span>
                      </div>
                    )}
                  </div>

                  {/* Solicitar anticipo */}
                  {(disponibleOperable > 0 || pendiente || bloqueoNuevo) && (
                    <div style={{ marginTop: '1rem', padding: '0.75rem', background: '#fff', borderRadius: '0.5rem', border: '1px solid #bfdbfe' }}>
                      <h4 style={{ margin: '0 0 0.75rem', color: '#1e40af' }}>Solicitar anticipo</h4>
                      <form onSubmit={solicitarAnticipo} style={{ display: 'flex', gap: '0.5rem', alignItems: 'flex-end', flexWrap: 'wrap' }}>
                        <div>
                          <label htmlFor="anticipo-valor" style={{ display: 'block', fontSize: '0.8rem', fontWeight: 500, marginBottom: '0.2rem' }}>
                            {bloqueoNuevo && pendiente ? 'Valor del anticipo pendiente' : `Valor (máx. ${fmt(disponibleOperable)})`}
                          </label>
                          <input
                            id="anticipo-valor" type="number" inputMode="numeric" min="1000" step="1000"
                            value={valor} disabled={solicitando || consultando || (bloqueoNuevo && !pendiente)}
                            onChange={e => setValor(e.target.value)}
                            placeholder="100000"
                            style={{ padding: '0.35rem 0.6rem', border: '1px solid #93c5fd', borderRadius: '0.375rem', fontSize: '0.9rem', width: '180px' }}
                          />
                        </div>
                        <div>
                          <label htmlFor="anticipo-pin" style={{ display: 'block', fontSize: '0.8rem', fontWeight: 500, marginBottom: '0.2rem' }}>
                            PIN transaccional ({LONGITUD_PIN} dígitos)
                          </label>
                          <input
                            id="anticipo-pin"
                            type="password" inputMode="numeric" autoComplete="off"
                            value={pin}
                            disabled={solicitando || consultando || (bloqueoNuevo && !pendiente)}
                            onChange={e => setPin(soloDigitosPin(e.target.value))}
                            placeholder="·····"
                            style={{ padding: '0.35rem 0.6rem', border: '1px solid #93c5fd', borderRadius: '0.375rem', fontSize: '0.9rem', width: '140px' }}
                          />
                        </div>
                        <div style={{ flexBasis: '100%', marginTop: '0.4rem' }}>
                          {autorizacionDisponible ? <label style={{ display: 'flex', alignItems: 'flex-start', gap: '0.6rem', fontSize: '0.9rem', lineHeight: 1.5 }}>
                            <input type="checkbox" checked={autorizaDescuento}
                              disabled={solicitando || consultando || (bloqueoNuevo && !pendiente)}
                              onChange={e => setAutorizaDescuento(e.target.checked)} style={{ marginTop: '0.3rem', flexShrink: 0 }} />
                            <span>{cupo.textoAutorizacionDescuento}</span>
                          </label> : <p role="status">Actualiza tu cupo para consultar la autorización de descuento vigente.</p>}
                        </div>
                        <button type="submit" disabled={!solicitudHabilitada}
                          style={{ padding: '0.4rem 1rem', background: '#1e40af', color: '#fff', border: 'none', borderRadius: '0.375rem', cursor: solicitudHabilitada ? 'pointer' : 'not-allowed', fontWeight: 600, opacity: solicitudHabilitada ? 1 : 0.5 }}>
                          {solicitando ? 'Solicitando...' : bloqueoNuevo && pendiente ? 'Reintentar anticipo pendiente' : 'Solicitar anticipo'}
                        </button>
                      </form>
                    </div>
                  )}
                </div>
              ) : (
                <div className="info-section" style={{ marginTop: '1rem', borderLeft: '3px solid #f59e0b', background: '#fffbeb' }}>
                  <p style={{ color: '#92400e', fontSize: '0.9rem' }}>
                    No hay un corte habilitado para solicitar anticipos en esta fecha.
                  </p>
                </div>
              )}

              {/* Anticipos del período */}
              <div className="info-section" style={{ marginTop: '1rem' }}>
                <h3>Anticipos del período vigente</h3>
                {cupo.anticiposActivos.length === 0 ? (
                  <p style={{ color: '#718096', fontSize: '0.9rem' }}>
                    No hay anticipos activos para este período.
                    {cupo.corteVigente && disponibleOperable > 0 &&
                      ' Puedes solicitar hasta ' + fmt(disponibleOperable) + '.'}
                  </p>
                ) : (
                  <>
                    <p style={{ fontSize: '0.82rem', color: '#4a5568', marginBottom: '0.5rem' }}>
                      Puedes solicitar varios anticipos del mismo corte dentro de tu cupo disponible.
                    </p>
                    <AnticipasTable rows={cupo.anticiposActivos} />
                  </>
                )}
                {cupo.corteVigente && disponibleOperable <= 0 && !bloqueoNuevo && (
                  <div style={{ marginTop: '0.5rem', padding: '0.5rem 0.75rem', background: '#fff5f5',
                    border: '1px solid #fc8181', borderRadius: '0.5rem', fontSize: '0.85rem', color: '#c53030', fontWeight: 500 }}>
                    Ya usaste el cupo disponible para este período.
                  </div>
                )}
              </div>
            </div>
          )}

          {tab === 'historial' && (
            <div className="info-section" style={{ marginTop: '1rem' }}>
              <h3>Historial de anticipos</h3>
              {historialCompleto.length === 0
                ? <p style={{ color: '#718096', fontSize: '0.9rem' }}>No tiene anticipos registrados.</p>
                : <AnticipasTable rows={historialCompleto} pendientesAplicacion={idsPendientesAnteriores} />}
            </div>
          )}
        </>
      )}

      <SoloQa><p className="user-wallet-footer">Ambiente QA/Demo · anticipo nómina · sin transacciones reales en producción</p></SoloQa>
    </div>
  );
}

function AnticipasTable({ rows, pendientesAplicacion }: { rows: AnticipoResponse[]; pendientesAplicacion?: Set<number> }) {
  if (rows.length === 0) return <p style={{ color: '#718096', fontSize: '0.9rem' }}>Sin registros.</p>;

  function fmt(n: number) {
    return n.toLocaleString('es-CO', { style: 'currency', currency: 'COP', maximumFractionDigits: 0 });
  }

  function estadoBadge(e: string) {
    const cls = e === 'DESEMBOLSADO' ? 'badge-warn'
              : e === 'PAGADO'       ? 'badge-ok'
              : e === 'ANULADO' || e === 'RECHAZADO' ? 'badge-error'
              : 'badge-info';
    return <span className={`badge ${cls}`}>{e}</span>;
  }

  return (
    <div style={{ overflowX: 'auto' }}>
      <table style={{ width: '100%', borderCollapse: 'collapse', fontSize: '0.82rem' }}>
        <thead><tr>{['#', 'Solicitud', 'Fecha sim.', 'Día corte', 'Fecha pago', 'Solicitado', 'Neto desemb.', 'Comisión', 'IVA', 'Total cobro', 'Estado'].map(h =>
          <th key={h} style={{ textAlign: 'left', padding: '0.4rem 0.5rem', color: '#718096', borderBottom: '1px solid #e2e8f0', fontWeight: 600 }}>{h}</th>
        )}</tr></thead>
        <tbody>
          {rows.map(a => (
            <tr key={a.idAnticipo}>
              <td style={{ padding: '0.4rem 0.5rem', borderBottom: '1px solid #f0f0f0' }}>#{a.idAnticipo}</td>
              <td style={{ padding: '0.4rem 0.5rem', borderBottom: '1px solid #f0f0f0' }}>{new Date(a.fechaSolicitud).toLocaleDateString('es-CO')}</td>
              <td style={{ padding: '0.4rem 0.5rem', borderBottom: '1px solid #f0f0f0' }}>{a.fechaSimulada ?? '—'}</td>
              <td style={{ padding: '0.4rem 0.5rem', borderBottom: '1px solid #f0f0f0', textAlign: 'center' }}>{a.diaPagoCorte}</td>
              <td style={{ padding: '0.4rem 0.5rem', borderBottom: '1px solid #f0f0f0' }}>{a.fechaPagoProgramada ?? '—'}</td>
              <td style={{ padding: '0.4rem 0.5rem', borderBottom: '1px solid #f0f0f0' }}>{fmt(a.valorSolicitado)}</td>
              <td style={{ padding: '0.4rem 0.5rem', borderBottom: '1px solid #f0f0f0', color: '#166534' }}>{fmt(a.valorNetoDesembolsado)}</td>
              <td style={{ padding: '0.4rem 0.5rem', borderBottom: '1px solid #f0f0f0' }}>{fmt(a.valorComision)}</td>
              <td style={{ padding: '0.4rem 0.5rem', borderBottom: '1px solid #f0f0f0' }}>{fmt(a.valorIva)}</td>
              <td style={{ padding: '0.4rem 0.5rem', borderBottom: '1px solid #f0f0f0', fontWeight: 700, color: '#1e40af' }}>{fmt(a.valorTotalACobrar)}</td>
              <td style={{ padding: '0.4rem 0.5rem', borderBottom: '1px solid #f0f0f0' }}>{pendientesAplicacion?.has(a.idAnticipo)
                ? <span className="badge badge-warn">Pendiente de pago aplicado</span> : estadoBadge(a.estado)}</td>
            </tr>
          ))}
        </tbody>
      </table>
    </div>
  );
}
