import { useState, useEffect, useRef } from 'react';
import { Link, useLocation } from 'react-router-dom';
import { get, post, ApiError } from '../api/client.ts';
import { actorSesionFinanciero, prepararIntencion, migrarAvanceLegado, intencionPendiente, finalizarIntencion, cabecerasFinancieras,
  type IntentoFinanciero, type IntencionFinanciera, type ActorFinanciero } from '../utils/intencionFinanciera.ts';
import { esPinValido, LONGITUD_PIN, MENSAJE_FORMATO_PIN, soloDigitosPin } from '../utils/pinTransaccional.ts';
import { SolicitarCupoPanel } from '../components/cartera/SolicitarCupoPanel.tsx';
import { CompraQrCupoPanel } from '../components/cartera/CompraQrCupoPanel.tsx';
import { cupoVigente } from '../utils/cupoVigente.ts';
import '../cartera-ordinaria.css';

interface MiCupo {
  idCupo: number;
  idWallet: number;
  cupoAprobado: number;
  cupoUsado: number;
  cupoDisponible: number;
  estado: string;
  fechaAprobacion: string;
  fechaVencimiento: string | null;
}

interface MiCredito {
  idUtilizacion: number;
  nroCredito: number;
  tipoUtilizacion: string;
  valorCapital: number;
  estado: string;
  fechaDesembolso: string | null;
  totalCuotas: number;
  cuotasPagadas: number;
  saldoPendiente: number;
  proximaCuota: number | null;
  valorProximaCuota: number | null;
}

interface CuotaDetalle {
  idCuota: number;
  numeroCuota: number;
  fechaVencimiento: string;
  valorCapital: number;
  valorInteres: number;
  valorAval: number;
  valorAdmin: number;
  valorIva: number;
  valorGastosCobranza: number;
  valorTotal: number;
  pagadoCapital: number;
  pagadoInteres: number;
  pagadoAval: number;
  pagadoAdmin: number;
  pagadoIva: number;
  saldoCuota: number;
  estado: string;
}

interface CuotaAfectada {
  idCuota: number;
  numeroCuota: number;
  capitalPagado: number;
  interesPagado: number;
  avalPagado: number;
  adminPagado: number;
  ivaPagado: number;
  valorPagado: number;
  saldoCuotaDespues: number;
  estado: string;
}

interface PagoCuotaResult {
  idPago: number;
  idTransaccionLedger: number | null;
  valorPago: number;
  saldoWalletAntes: number;
  saldoWalletDespues: number;
  cupoUsadoAntes: number;
  cupoUsadoDespues: number;
  cupoDisponibleAntes: number;
  cupoDisponibleDespues: number;
  capitalPagado: number;
  interesesPagados: number;
  avalPagado: number;
  adminPagado: number;
  ivaPagado: number;
  cuotasAfectadas: CuotaAfectada[];
}

interface WalletEstadoCuenta {
  success: boolean;
  data: { saldoDisponible: number };
}

interface CuotaSimulada {
  numeroCuota: number;
  fechaVencimiento: string;
  valorCapital: number;
  valorInteres: number;
  valorAval: number;
  valorAdmin: number;
  valorIva: number;
  valorTotal: number;
  saldoCapitalAntes: number;
  saldoCapitalDespues: number;
}

interface SimulacionResult {
  tipoUtilizacion: string;
  valorCapital: number;
  tasaEmv: number;
  porcAval: number;
  porcAdmin: number;
  aplicaIva: boolean;
  porcIva: number;
  plazoMeses: number;
  frecuencia: string;
  totalCuotas: number;
  valorCuota: number;
  valorTotalIntereses: number;
  valorTotalAval: number;
  valorTotalAdmin: number;
  valorTotalIva: number;
  valorTotalPagar: number;
  cuotas: CuotaSimulada[];
}

interface ConfirmacionResult {
  idUtilizacion: number;
  tipoUtilizacion: string;
  valorCapital: number;
  estado: string;
  fechaDesembolso: string;
  nuevoSaldoWallet: number;
  nuevoCupoDisponible: number;
  cuotas: CuotaSimulada[];
}

const fmt = (v: number) =>
  new Intl.NumberFormat('es-CO', { style: 'currency', currency: 'COP', maximumFractionDigits: 0 }).format(v);
const fmtPct = (v: number) => `${v}%`;

type ModoSimulador = 'compra' | 'desembolso';

export function MiCarteraOrdinariaPage() {
  const pagoActor = useRef<ActorFinanciero | null>(null);
  const pagoEnCurso = useRef(false);
  const [pagoPendiente, setPagoPendiente] = useState<IntencionFinanciera | null>(() => {
    try {
      pagoActor.current = actorSesionFinanciero();
      return intencionPendiente(pagoActor.current, '/api/cartera-ordinaria/pagar-cuota-wallet');
    } catch { return null; }
  });
  const [pagoRecuperado, setPagoRecuperado] = useState<PagoCuotaResult | null>(null);
  const [recuperacionPagoError, setRecuperacionPagoError] = useState('');
  const location = useLocation();
  const qp = new URLSearchParams(location.search);
  const origenQR   = qp.get('origen') === 'QR';
  const qpValor    = qp.get('valor') ?? '';
  const qpQrCode   = qp.get('qrCode') ?? '';

  const [cupo, setCupo]           = useState<MiCupo | null>(null);
  const [cupoError, setCupoError] = useState('');
  const [cupoConsultado, setCupoConsultado] = useState(false);

  // Simulador estado
  const [modo, setModo]               = useState<ModoSimulador>(origenQR ? 'compra' : 'compra');
  const [tipo, setTipo]               = useState(origenQR ? 'COMPRA_COMERCIO' : 'COMPRA_COMERCIO');
  const [monto, setMonto]             = useState(qpValor);
  const [plazo, setPlazo]             = useState('12');
  const [frecuencia, setFrecuencia]   = useState('MENSUAL');
  const [sim, setSim]                 = useState<SimulacionResult | null>(null);
  const [simBusy, setSimBusy]         = useState(false);
  const [simError, setSimError]       = useState('');
  const [showCuotas, setShowCuotas]   = useState(false);
  const [mostrarSimulador, setMostrarSimulador] = useState(origenQR);

  // Confirmación real (AVANCE_WALLET)
  const [confirmBusy, setConfirmBusy]   = useState(false);
  const [confirmError, setConfirmError] = useState('');
  const [confirmResult, setConfirmResult] = useState<ConfirmacionResult | null>(null);
  const [confirmAcepta, setConfirmAcepta] = useState(false);
  const [confirmPin, setConfirmPin] = useState('');
  const avanceEnCurso = useRef(false);
  const [avancePendiente, setAvancePendiente] = useState<IntencionFinanciera | null>(() => {
    try { return intencionPendiente(actorSesionFinanciero(), '/api/cartera-ordinaria/confirmar-avance-wallet'); }
    catch { return null; }
  });
  const [avanceRecuperado, setAvanceRecuperado] = useState<ConfirmacionResult | null>(null);
  const [avanceRecuperacionError, setAvanceRecuperacionError] = useState('');
  const [avanceListo, setAvanceListo] = useState(false);
  const [avanceMigracionError, setAvanceMigracionError] = useState('');

  useEffect(() => {
    let vigente = true;
    void (async () => {
      try {
        const actor = pagoActor.current ?? actorSesionFinanciero();
        const pendiente = await migrarAvanceLegado(actor);
        if (vigente) { setAvancePendiente(pendiente); setAvanceListo(true); }
      } catch (err) {
        if (vigente) setAvanceMigracionError(err instanceof Error ? err.message
          : 'No pudimos recuperar un desembolso anterior. Contacta a XPAY antes de solicitar otro.');
      }
    })();
    return () => { vigente = false; };
  }, []);

  // Mis créditos / pago manual de cuotas
  const [creditos, setCreditos]           = useState<MiCredito[]>([]);
  const [creditosError, setCreditosError] = useState('');
  const [cuotasPorCredito, setCuotasPorCredito] = useState<Record<number, CuotaDetalle[]>>({});
  const [cuotasVisibles, setCuotasVisibles]     = useState<Record<number, boolean>>({});
  const [cuotasBusy, setCuotasBusy]             = useState<Record<number, boolean>>({});
  const [walletSaldo, setWalletSaldo]     = useState<number | null>(null);
  const [pagoAbierto, setPagoAbierto]     = useState<number | null>(null); // idUtilizacion
  const [pagoValor, setPagoValor]         = useState('');
  const [pagoPin, setPagoPin]             = useState('');
  const [pagoBusy, setPagoBusy]           = useState(false);
  const [pagoError, setPagoError]         = useState('');
  const [pagoResult, setPagoResult]       = useState<PagoCuotaResult | null>(null);
  const pagoDeshabilitado = pagoBusy || !pagoValor || Number(pagoValor) <= 0
    || (!pagoPendiente && walletSaldo !== null && Number(pagoValor) > walletSaldo) || !esPinValido(pagoPin);

  const cargarWalletSaldo = (idWallet: number) => {
    get<WalletEstadoCuenta>(`/api/reportes/wallet/${idWallet}/estado-cuenta`)
      .then(res => setWalletSaldo(res.data.saldoDisponible))
      .catch(() => { /* no bloquea la pantalla si falla */ });
  };

  const cargarCupo = () => {
    setCupoConsultado(false);
    get<MiCupo>('/api/cartera-ordinaria/mi-cupo')
      .then(data => {
        if (!data || !Number.isSafeInteger(data.idCupo) || data.idCupo <= 0
          || !Number.isSafeInteger(data.idWallet) || data.idWallet <= 0 || typeof data.estado !== 'string'
          || ![data.cupoAprobado, data.cupoUsado, data.cupoDisponible].every(Number.isFinite))
          throw new Error('Cupo no confirmado.');
        setCupoError(''); setCupo(data); setCupoConsultado(true); cargarWalletSaldo(data.idWallet);
      })
      .catch(err => {
        if (err instanceof ApiError && err.status === 404) {
          setCupo(null); setCupoError('No tienes un cupo ordinario registrado.'); setCupoConsultado(true);
        } else setCupoError('No pudimos confirmar tu cupo. Actualiza el estado antes de continuar.');
      });
  };

  const cargarCreditos = () => {
    get<MiCredito[]>('/api/cartera-ordinaria/mis-creditos')
      .then(data => setCreditos(data))
      .catch(() => setCreditosError('No se pudieron cargar tus créditos de Cartera Ordinaria.'));
  };

  useEffect(cargarCupo, []);
  useEffect(cargarCreditos, []);

  const toggleCuotas = async (idUtilizacion: number) => {
    const yaVisible = !!cuotasVisibles[idUtilizacion];
    setCuotasVisibles(prev => ({ ...prev, [idUtilizacion]: !yaVisible }));
    if (!yaVisible && !cuotasPorCredito[idUtilizacion]) {
      setCuotasBusy(prev => ({ ...prev, [idUtilizacion]: true }));
      try {
        const data = await get<CuotaDetalle[]>(`/api/cartera-ordinaria/mis-creditos/${idUtilizacion}/cuotas`);
        setCuotasPorCredito(prev => ({ ...prev, [idUtilizacion]: data }));
      } catch {
        // silencioso: la sección simplemente queda vacía si falla
      } finally {
        setCuotasBusy(prev => ({ ...prev, [idUtilizacion]: false }));
      }
    }
  };

  const recargarCuotasSiVisibles = async (idUtilizacion: number) => {
    if (!cuotasVisibles[idUtilizacion]) return;
    const data = await get<CuotaDetalle[]>(`/api/cartera-ordinaria/mis-creditos/${idUtilizacion}/cuotas`);
    setCuotasPorCredito(prev => ({ ...prev, [idUtilizacion]: data }));
  };

  const abrirPago = (credito: MiCredito) => {
    setPagoAbierto(credito.idUtilizacion);
    setPagoValor(pagoPendiente?.referencia === credito.idUtilizacion ? String(pagoPendiente.importe)
      : credito.valorProximaCuota ? String(credito.valorProximaCuota) : '');
    setPagoPin('');
    setPagoError('');
    setPagoResult(null);
  };

  const cerrarPago = () => {
    setPagoAbierto(null);
    setPagoValor('');
    setPagoPin('');
    setPagoError('');
    setPagoResult(null);
  };

  const pagarCuota = async () => {
    if (pagoAbierto === null || pagoEnCurso.current) return;
    const valorNum = Number(pagoValor) || 0;
    if (valorNum <= 0) { setPagoError('Ingresa un valor válido'); return; }
    if (!esPinValido(pagoPin)) { setPagoError(MENSAJE_FORMATO_PIN); return; }

    let intento: IntentoFinanciero | null = null;
    pagoEnCurso.current = true; setPagoBusy(true); setPagoError(''); setPagoResult(null);
    try {
      if (!pagoActor.current) throw new Error('Vuelve a ingresar antes de confirmar el pago.');
      intento = await prepararIntencion(pagoActor.current, '/api/cartera-ordinaria/pagar-cuota-wallet', { idUtilizacion: pagoAbierto, valorPago: valorNum });
      setPagoPendiente(intento.intencion);
      if (!intento.recuperado && walletSaldo !== null && valorNum > walletSaldo) {
        finalizarIntencion(pagoActor.current, intento.intencion); setPagoPendiente(null);
        throw new Error(`El valor supera tu saldo de Wallet (${fmt(walletSaldo)})`);
      }
      const result = await post<PagoCuotaResult>('/api/cartera-ordinaria/pagar-cuota-wallet', {
        idUtilizacion: pagoAbierto,
        valorPago:     valorNum,
        pin:           pagoPin,
      }, cabecerasFinancieras(pagoActor.current, intento.intencion));
      if (!Number.isSafeInteger(result.idPago) || result.idPago <= 0 || result.valorPago !== valorNum)
        throw new Error('No pudimos confirmar el resultado del pago. Consulta el pago pendiente antes de repetirlo.');
      finalizarIntencion(pagoActor.current, intento.intencion); setPagoPendiente(null);
      setPagoResult(result);
      setCupo(prev => prev ? {
        ...prev,
        cupoUsado:      result.cupoUsadoDespues,
        cupoDisponible: result.cupoDisponibleDespues,
      } : prev);
      setWalletSaldo(result.saldoWalletDespues);
      cargarCreditos();
      cargarCupo();
      await recargarCuotasSiVisibles(pagoAbierto);
    } catch (e: unknown) {
      if (intento && !intento.recuperado && e instanceof ApiError && [400, 403, 404, 422, 423, 428].includes(e.status) && pagoActor.current) {
        finalizarIntencion(pagoActor.current, intento.intencion); setPagoPendiente(null);
      }
      setPagoError(e instanceof Error ? e.message : 'Error al procesar el pago');
    } finally { pagoEnCurso.current = false; setPagoBusy(false); setPagoPin(''); }
  };

  const recuperarPago = async () => {
    if (!pagoActor.current || !pagoPendiente || pagoEnCurso.current) return;
    pagoEnCurso.current = true; setPagoBusy(true); setRecuperacionPagoError('');
    try {
      const r = await get<{ success: boolean; data: PagoCuotaResult }>(`/api/cartera-ordinaria/pagos/intentos/${pagoPendiente.key}`);
      if (!r.success || !Number.isSafeInteger(r.data?.idPago) || r.data.idPago <= 0 || r.data.valorPago !== pagoPendiente.importe)
        throw new Error('No pudimos confirmar el pago pendiente.');
      finalizarIntencion(pagoActor.current, pagoPendiente); setPagoPendiente(null); setPagoRecuperado(r.data);
      cargarCupo(); cargarCreditos();
    } catch (err) {
      setRecuperacionPagoError(err instanceof ApiError && err.status === 404
        ? 'Aún no hay un resultado confirmado. Puedes consultar de nuevo o confirmar el mismo crédito y monto con la misma operación pendiente.'
        : 'No pudimos consultar el pago. Conservamos tu operación pendiente; no confirmes un pago diferente.');
    } finally { pagoEnCurso.current = false; setPagoBusy(false); }
  };

  const confirmarAvanceWallet = async () => {
    if (!sim || avanceEnCurso.current || !avanceListo) return;
    if (!confirmAcepta) { setConfirmError('Marca la casilla de confirmación para continuar con el desembolso.'); return; }
    if (!esPinValido(confirmPin)) { setConfirmError(MENSAJE_FORMATO_PIN); return; }
    let intento: IntentoFinanciero | null = null;
    avanceEnCurso.current = true;
    setConfirmBusy(true); setConfirmError(''); setConfirmResult(null);
    try {
      if (!pagoActor.current) throw new Error('Vuelve a ingresar antes de confirmar el desembolso.');
      // Confirma los valores congelados que el usuario vio, sin persistir el PIN.
      const datos = { tipoUtilizacion: sim.tipoUtilizacion, valorCapital: sim.valorCapital,
        plazoMeses: sim.plazoMeses, frecuencia: sim.frecuencia };
      intento = await prepararIntencion(pagoActor.current, '/api/cartera-ordinaria/confirmar-avance-wallet', datos);
      setAvancePendiente(intento.intencion);
      const result = await post<ConfirmacionResult>('/api/cartera-ordinaria/confirmar-avance-wallet',
        { ...datos, pin: confirmPin }, cabecerasFinancieras(pagoActor.current, intento.intencion));
      if (!Number.isSafeInteger(result.idUtilizacion) || result.idUtilizacion <= 0 || result.valorCapital !== intento.intencion.importe)
        throw new Error('No pudimos confirmar el desembolso. Consulta la operación pendiente antes de repetirla.');
      finalizarIntencion(pagoActor.current, intento.intencion); setAvancePendiente(null);
      setConfirmResult(result); cargarCupo(); cargarCreditos();
    } catch (e: unknown) {
      if (pagoActor.current) {
        try { setAvancePendiente(intencionPendiente(pagoActor.current, '/api/cartera-ordinaria/confirmar-avance-wallet')); }
        catch { /* La preparación ya impide enviar con sesión o journal inválidos. */ }
      }
      if (intento && !intento.recuperado && e instanceof ApiError && [400, 403, 404, 422, 423, 428].includes(e.status) && pagoActor.current) {
        try { finalizarIntencion(pagoActor.current, intento.intencion); setAvancePendiente(null); } catch { /* conservar */ }
      }
      setConfirmError(e instanceof Error ? e.message : 'Error al confirmar el desembolso');
    } finally { avanceEnCurso.current = false; setConfirmBusy(false); setConfirmAcepta(false); setConfirmPin(''); }
  };

  const recuperarAvance = async () => {
    if (!pagoActor.current || !avancePendiente || avanceEnCurso.current) return;
    avanceEnCurso.current = true; setConfirmBusy(true); setAvanceRecuperacionError('');
    try {
      const r = await get<{ success: boolean; data: ConfirmacionResult }>(`/api/cartera-ordinaria/avances/intentos/${avancePendiente.key}`);
      if (!r.success || !Number.isSafeInteger(r.data?.idUtilizacion) || r.data.idUtilizacion <= 0 || r.data.valorCapital !== avancePendiente.importe)
        throw new Error('No pudimos confirmar el desembolso pendiente.');
      finalizarIntencion(pagoActor.current, avancePendiente); setAvancePendiente(null); setAvanceRecuperado(r.data);
      setSim(null); setConfirmPin(''); setConfirmAcepta(false); cargarCupo(); cargarCreditos();
    } catch (err) {
      setAvanceRecuperacionError(err instanceof ApiError && err.status === 404
        ? 'Aún no hay un resultado confirmado. Consulta de nuevo o confirma el mismo monto, plazo y frecuencia. Si no los recuerdas, contacta a XPAY.'
        : 'No pudimos consultar el desembolso. Conservamos la operación pendiente; no confirmes uno diferente.');
    } finally { avanceEnCurso.current = false; setConfirmBusy(false); }
  };

  // Derivar tipo de utilización según modo
  const tipoUtilizacion = modo === 'desembolso' ? 'AVANCE_WALLET' : 'COMPRA_COMERCIO';

  const cupoDisponible = cupo ? cupo.cupoDisponible : 0;
  const cupoUtilizable = cupoConsultado && cupoVigente(cupo?.estado, cupo?.fechaVencimiento);
  const montoNum       = Number(monto) || 0;
  const superaCupo     = cupo && montoNum > cupoDisponible;

  const simular = async () => {
    if (avanceEnCurso.current) return;
    if (!monto || montoNum <= 0) { setSimError('Ingresa un monto válido'); return; }
    if (!cupoUtilizable)         { setSimError('Tu cupo no está disponible para nuevas operaciones.'); return; }
    if (superaCupo)              { setSimError(`El valor supera tu cupo disponible (${fmt(cupoDisponible)})`); return; }
    setSimBusy(true); setSimError(''); setSim(null); setShowCuotas(false);
    setConfirmResult(null); setConfirmError(''); setConfirmAcepta(false); setConfirmPin(''); setAvanceRecuperado(null);
    try {
      const result = await post<SimulacionResult>('/api/cartera-ordinaria/simular', {
        tipoUtilizacion,
        valorCapital: montoNum,
        plazoMeses:   Number(plazo),
        frecuencia,
      });
      setSim(result);
    } catch (e: unknown) {
      setSimError(e instanceof Error ? e.message : 'Error en simulación');
    } finally { setSimBusy(false); }
  };

  const cambiarModo = (nuevoModo: ModoSimulador) => {
    if (avanceEnCurso.current) return;
    setModo(nuevoModo);
    setTipo(nuevoModo === 'desembolso' ? 'AVANCE_WALLET' : 'COMPRA_COMERCIO');
    setSim(null);
    setSimError('');
    setShowCuotas(false);
    setConfirmResult(null);
    setConfirmError('');
    setConfirmAcepta(false); setConfirmPin(''); setAvanceRecuperado(null);
    if (nuevoModo === 'compra') setMonto(qpValor);
    else setMonto('');
  };

  const abrirDesembolso = () => {
    cambiarModo('desembolso');
    setMostrarSimulador(true);
  };

  return (
    <div className="cartera-page">
      {/* Acceso al anticipo de nómina desde "Productos": la franja principal
          de la wallet no tiene entrada a /mi-wallet/libranza. */}
      <Link to="/mi-wallet/libranza" className="btn-breb" style={{ display: 'inline-block', marginBottom: '1rem' }}>
        Ver Anticipo de Nómina
      </Link>

      <h2 className="cartera-page-title">Mi Cartera Ordinaria</h2>
      {avanceMigracionError && <p role="alert">{avanceMigracionError}</p>}
      {avancePendiente && <section className="cartera-solicitud" aria-label="Desembolso pendiente">
        <p>Hay un desembolso pendiente de confirmar. Consulta su resultado antes de solicitar otro.</p>
        <button type="button" disabled={confirmBusy} onClick={() => void recuperarAvance()}>Consultar desembolso pendiente</button>
        {avanceRecuperacionError && <p role="alert">{avanceRecuperacionError}</p>}
      </section>}
      {avanceRecuperado && <p role="status">Desembolso confirmado #{avanceRecuperado.idUtilizacion} · {fmt(avanceRecuperado.valorCapital)}</p>}
      {pagoPendiente && <section className="cartera-solicitud" aria-label="Pago pendiente">
        <p>Hay un pago pendiente de confirmar. Consulta su resultado antes de hacer otro pago.</p>
        <button type="button" disabled={pagoBusy} onClick={() => void recuperarPago()}>Consultar pago pendiente</button>
        {recuperacionPagoError && <p role="alert">{recuperacionPagoError}</p>}
      </section>}
      {pagoRecuperado && <p role="status">Pago confirmado #{pagoRecuperado.idPago} · {fmt(pagoRecuperado.valorPago)}</p>}

      {/* Contexto QR */}
      {origenQR && qpQrCode && (
        <div style={{ padding: '0.75rem 1rem', background: '#e8f5e9', border: '1px solid #c8e6c9', borderRadius: 6, marginBottom: '1rem', fontSize: 13 }}>
          <strong>Pago desde QR:</strong> comercio <code>{qpQrCode}</code>
          {qpValor && <> · Valor: <strong>{fmt(Number(qpValor))}</strong></>}
          <span style={{ marginLeft: 8, color: '#555' }}>— Revisa tus cuotas antes de confirmar.</span>
        </div>
      )}

      {/* Panel cupo */}
      {cupoError ? (
        <div style={{ padding: '1rem', background: '#fff3e0', borderRadius: 6, marginBottom: '1.5rem', color: '#e65100' }}>
          {cupoError}
        </div>
      ) : cupo ? (
        <section aria-label="Resumen del cupo">
        <p className="cartera-cupo-estado">Estado: <strong>{cupo.estado.replace(/_/g, ' ')}</strong></p>
        {cupo.fechaVencimiento && !cupoUtilizable && cupo.estado === 'ACTIVO' && <p>La vigencia de este cupo finalizó. Contacta a XPAY.</p>}
        <div className="cartera-grid" style={{ marginBottom: '2rem' }}>
          {[
            { label: 'Cupo aprobado',   value: fmt(cupo.cupoAprobado),   color: '#1565c0' },
            { label: 'Cupo utilizado',  value: fmt(cupo.cupoUsado),      color: '#c62828' },
            { label: 'Cupo disponible', value: fmt(cupo.cupoDisponible), color: '#2e7d32' },
          ].map(c => (
            <div key={c.label} style={{
              padding: '1rem', border: '1px solid #e0e0e0', borderRadius: 8,
              background: '#fff', boxShadow: '0 1px 3px rgba(0,0,0,.08)',
            }}>
              <div style={{ fontSize: 12, color: '#666', marginBottom: 4 }}>{c.label}</div>
              <div className="cartera-amount" style={{ fontSize: 22, fontWeight: 700, color: c.color }}>{c.value}</div>
            </div>
          ))}
        </div>
        </section>
      ) : (
        <p style={{ color: '#888' }}>Cargando cupo…</p>
      )}

      {cupoConsultado && <SolicitarCupoPanel cupoActivo={cupo?.estado === 'ACTIVO'} cupoExistente={!!cupo} onCupoActualizado={cargarCupo} />}
      {!cupoConsultado && cupoError && <button type="button" className="wallet-send-link-btn" onClick={cargarCupo}>Actualizar estado del cupo</button>}

      {cupoUtilizable && <section className="cartera-utilizar" aria-label="Cómo utilizar tu cupo">
        <h3>¿Cómo quieres usar tu cupo?</h3>
        <div className="cartera-mode-selector">
          <button type="button" className="cartera-mode-button" onClick={abrirDesembolso}>Desembolsar a mi Wallet</button>
          <Link className="cartera-mode-button" to="/mi-wallet?tab=pagar">Comprar con QR</Link>
        </div>
      </section>}

      {cupoUtilizable && <button type="button" className="wallet-send-link-btn cartera-simulador-toggle"
        aria-expanded={mostrarSimulador} aria-controls="cartera-simulador-opcional"
        onClick={() => setMostrarSimulador(v => !v)}>
        {mostrarSimulador ? 'Cerrar simulador de crédito' : 'Simular un crédito'}
      </button>}

      {/* La simulación se abre sólo por una elección del titular. */}
      {mostrarSimulador && cupoUtilizable && <section id="cartera-simulador-opcional" aria-label="Simulador de crédito">
      <div className="cartera-mode-selector" role="group" aria-label="Tipo de crédito">
        <button
          type="button"
          className="cartera-mode-button"
          aria-pressed={modo === 'compra'}
          onClick={() => cambiarModo('compra')}
        >
          Compra en comercio
        </button>
        <button
          type="button"
          className="cartera-mode-button"
          aria-pressed={modo === 'desembolso'}
          onClick={() => cambiarModo('desembolso')}
        >
          Desembolso a Wallet
        </button>
      </div>

      {/* Simulador */}
      <div className="cartera-simulador">
        <div className="cartera-simulador-heading">
          <h3>{modo === 'compra' ? 'Simular compra' : 'Simular desembolso'}</h3>
          <p>Simular no usa saldo ni cupo.</p>
        </div>

        <div className="cartera-grid" style={{ marginBottom: '0.75rem' }}>
          <label className="cartera-field">
            Monto (COP)
            <input type="number" value={monto} placeholder="Ej: 500000"
              onChange={e => setMonto(e.target.value)}
              style={{
                marginTop: 4, padding: '6px 8px',
                border: `1px solid ${superaCupo ? '#e53935' : '#ccc'}`,
                borderRadius: 4,
              }} />
            {superaCupo && (
              <span style={{ fontSize: 14, color: '#c62828', marginTop: 2 }}>
                El valor supera tu cupo disponible ({fmt(cupoDisponible)})
              </span>
            )}
          </label>

          <label className="cartera-field">
            Plazo (meses)
            <input type="number" value={plazo} min={1} max={36}
              onChange={e => setPlazo(e.target.value)}
              style={{ marginTop: 4, padding: '6px 8px', border: '1px solid #ccc', borderRadius: 4 }} />
          </label>

          <label className="cartera-field">
            Frecuencia de pago
            <select value={frecuencia} onChange={e => setFrecuencia(e.target.value)}
              style={{ marginTop: 4, padding: '6px 8px', border: '1px solid #ccc', borderRadius: 4 }}>
              <option value="MENSUAL">Mensual</option>
              <option value="QUINCENAL">Quincenal</option>
            </select>
          </label>
        </div>

        <div style={{ display: 'flex', gap: '0.5rem', alignItems: 'center' }}>
          <button className="cartera-simular-button" onClick={simular} disabled={simBusy || !!superaCupo || !cupo}
            style={{
              padding: '8px 24px',
              background: simBusy || !!superaCupo || !cupo ? '#ccc' : (modo === 'desembolso' ? '#388e3c' : '#1976d2'),
              color: '#fff', border: 'none', borderRadius: 4,
              cursor: simBusy || !!superaCupo || !cupo ? 'not-allowed' : 'pointer',
            }}>
            {simBusy ? 'Calculando…' : 'Simular'}
          </button>
        </div>

        {simError && <p style={{ color: '#c62828', marginTop: '0.5rem', fontSize: 13 }}>{simError}</p>}
      </div>

      {/* Resultado simulación */}
      {sim && (
        <div style={{
          padding: '1.25rem',
          border: `1px solid ${modo === 'desembolso' ? '#c8e6c9' : '#bbdefb'}`,
          borderRadius: 8,
          background: modo === 'desembolso' ? '#f1f8e9' : '#e3f2fd',
          maxWidth: 700,
        }}>
          <div className="cartera-result-heading">
            <h3 style={{ margin: 0, fontSize: 16, color: modo === 'desembolso' ? '#1b5e20' : '#0d47a1' }}>
              {confirmResult ? 'Desembolso confirmado' : 'Tus cuotas'}
            </h3>
            <span style={{
              fontSize: 11, padding: '2px 8px', borderRadius: 10,
              background: confirmResult ? '#e8f5e9' : '#fff3e0',
              color: confirmResult ? '#2e7d32' : '#e65100',
              border: `1px solid ${confirmResult ? '#a5d6a7' : '#ffe0b2'}`,
            }}>
              {confirmResult ? 'Confirmado' : 'Solo simulación'}
            </span>
          </div>

          <div className="cartera-grid" style={{ marginBottom: '1rem' }}>
            {[
              { label: modo === 'desembolso' ? 'Monto a recibir' : 'Valor compra', value: fmt(sim.valorCapital) },
              { label: `Cuota ${sim.frecuencia.toLowerCase()}`, value: fmt(sim.valorCuota) },
              { label: 'Total cuotas',       value: String(sim.totalCuotas) },
              { label: 'Tasa EMV',           value: fmtPct(sim.tasaEmv) },
              { label: 'Total intereses',    value: fmt(sim.valorTotalIntereses) },
              { label: 'Total aval',         value: fmt(sim.valorTotalAval) },
              { label: 'Total admin',        value: fmt(sim.valorTotalAdmin) },
              { label: 'Total IVA',          value: sim.aplicaIva ? fmt(sim.valorTotalIva) : 'No aplica' },
              { label: 'TOTAL A PAGAR',      value: fmt(sim.valorTotalPagar) },
            ].map(item => (
              <div key={item.label} style={{ background: '#fff', borderRadius: 6, padding: '0.6rem 0.8rem' }}>
                <div style={{ fontSize: 11, color: '#555', marginBottom: 2 }}>{item.label}</div>
                <div className="cartera-amount" style={{ fontSize: 15, fontWeight: 600, color: modo === 'desembolso' ? '#1b5e20' : '#0d47a1' }}>{item.value}</div>
              </div>
            ))}
          </div>

          {/* Confirmación real — solo AVANCE_WALLET (desembolso) en esta fase */}
          {modo === 'desembolso' ? (
            confirmResult ? (
              <div style={{ marginBottom: '0.75rem', padding: '0.75rem', background: '#e8f5e9', borderRadius: 6, border: '1px solid #a5d6a7', fontSize: 13 }}>
                <strong>Desembolso confirmado #{confirmResult.idUtilizacion}</strong> — {fmt(confirmResult.valorCapital)} acreditado a tu Wallet.
                <br />Nuevo saldo de Wallet: <strong>{fmt(confirmResult.nuevoSaldoWallet)}</strong> · Nuevo cupo disponible: <strong>{fmt(confirmResult.nuevoCupoDisponible)}</strong>
              </div>
            ) : (
              <>
                <div style={{ marginBottom: '0.75rem', padding: '0.75rem', background: '#fff8e1', borderRadius: 6, border: '1px solid #ffe082', fontSize: 13 }}>
                  Al confirmar, {fmt(sim.valorCapital)} se acreditará de inmediato a tu Wallet y se generará el plan de cuotas para el cobro.
                </div>
                <div data-testid="resumen-desembolso" style={{ marginBottom: '0.75rem', fontSize: 13 }}>
                  <div>Desembolso a tu Wallet: <strong>{fmt(sim.valorCapital)}</strong></div>
                  <div>Plazo: <strong>{sim.plazoMeses} mes(es)</strong></div>
                  <div>Frecuencia: <strong>{sim.frecuencia}</strong></div>
                  <div>Tu saldo de Wallet aumentará en {fmt(sim.valorCapital)}.</div>
                  <div>
                    Tu cupo disponible bajará de {fmt(cupoDisponible)} a{' '}
                    {fmt(Math.max(cupoDisponible - sim.valorCapital, 0))}.
                  </div>
                </div>
                <label style={{ display: 'flex', gap: 8, fontSize: 13, marginBottom: '0.5rem' }}>
                  <input
                    type="checkbox"
                    checked={confirmAcepta}
                    onChange={e => setConfirmAcepta(e.target.checked)}
                  />
                  <span>Confirmo que quiero desembolsar {fmt(sim.valorCapital)} a mi Wallet.</span>
                </label>
                <label className="cartera-field" style={{ marginBottom: '0.75rem' }}>
                  PIN transaccional ({LONGITUD_PIN} dígitos)
                  <input type="password" inputMode="numeric" autoComplete="off" value={confirmPin}
                    disabled={confirmBusy} onChange={e => setConfirmPin(soloDigitosPin(e.target.value))} />
                </label>
                <button onClick={confirmarAvanceWallet} disabled={!avanceListo || confirmBusy || !confirmAcepta || !esPinValido(confirmPin)}
                  style={{
                    padding: '8px 24px',
                    background: !avanceListo || confirmBusy || !confirmAcepta || !esPinValido(confirmPin) ? '#ccc' : '#388e3c',
                    color: '#fff', border: 'none', borderRadius: 4,
                    cursor: !avanceListo || confirmBusy || !confirmAcepta || !esPinValido(confirmPin) ? 'not-allowed' : 'pointer', marginBottom: '0.75rem', fontSize: 14,
                  }}>
                  {confirmBusy ? 'Desembolsando…' : 'Desembolsar a Wallet'}
                </button>
                {confirmError && <p style={{ color: '#c62828', margin: '0 0 0.75rem', fontSize: 13 }}>{confirmError}</p>}
              </>
            )
          ) : !origenQR ? <p>Para pagar una compra, escanea el QR del comercio y elige Cupo Ordinario.</p> : null}

          <br />
          <button onClick={() => setShowCuotas(v => !v)}
            style={{ background: 'none', border: `1px solid ${modo === 'desembolso' ? '#388e3c' : '#1976d2'}`, color: modo === 'desembolso' ? '#388e3c' : '#1976d2', borderRadius: 4, padding: '4px 14px', cursor: 'pointer', fontSize: 13 }}>
            {showCuotas ? 'Ocultar tabla de cuotas' : 'Ver tabla de amortización'}
          </button>

          {showCuotas && (
            <div style={{ marginTop: '1rem', overflowX: 'auto' }}>
              <table style={{ width: '100%', borderCollapse: 'collapse', fontSize: 12 }}>
                <thead>
                  <tr style={{ background: modo === 'desembolso' ? '#388e3c' : '#1976d2', color: '#fff' }}>
                    {['#','Vencimiento','Saldo antes','Capital','Interés','Aval','Admin','IVA','Cuota total','Saldo después'].map(h =>
                      <th key={h} style={{ padding: '6px 8px', textAlign: 'right', fontWeight: 600 }}>{h}</th>)}
                  </tr>
                </thead>
                <tbody>
                  {sim.cuotas.map(c => (
                    <tr key={c.numeroCuota} style={{ background: c.numeroCuota % 2 === 0 ? '#f9f9f9' : '#fff' }}>
                      <td style={{ padding: '5px 8px', textAlign: 'right' }}>{c.numeroCuota}</td>
                      <td style={{ padding: '5px 8px', textAlign: 'right' }}>{c.fechaVencimiento}</td>
                      <td style={{ padding: '5px 8px', textAlign: 'right' }}>{fmt(c.saldoCapitalAntes)}</td>
                      <td style={{ padding: '5px 8px', textAlign: 'right' }}>{fmt(c.valorCapital)}</td>
                      <td style={{ padding: '5px 8px', textAlign: 'right' }}>{fmt(c.valorInteres)}</td>
                      <td style={{ padding: '5px 8px', textAlign: 'right' }}>{fmt(c.valorAval)}</td>
                      <td style={{ padding: '5px 8px', textAlign: 'right' }}>{fmt(c.valorAdmin)}</td>
                      <td style={{ padding: '5px 8px', textAlign: 'right' }}>{fmt(c.valorIva)}</td>
                      <td style={{ padding: '5px 8px', textAlign: 'right', fontWeight: 600 }}>{fmt(c.valorTotal)}</td>
                      <td style={{ padding: '5px 8px', textAlign: 'right' }}>{fmt(c.saldoCapitalDespues)}</td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
        </div>
      )}
      </section>}

      <CompraQrCupoPanel codigoQr={origenQR ? qpQrCode : ''}
        simulacion={mostrarSimulador && modo === 'compra' ? sim : null}
        cupoUtilizable={cupoUtilizable} cupoDisponible={cupoDisponible}
        onActualizado={() => { cargarCupo(); cargarCreditos(); }} />

      {/* Mis créditos de Cartera Ordinaria — pago manual de cuotas desde Wallet */}
      <div style={{ marginTop: '2.5rem', paddingTop: '1.5rem', borderTop: '2px solid #e0e0e0' }}>
        <h2 style={{ marginBottom: '0.5rem', fontSize: 18 }}>Mis créditos</h2>
        <p style={{ fontSize: 13, color: '#666', margin: '0 0 1rem' }}>
          Paga desde tu Wallet. El abono a capital libera cupo.
        </p>

        {creditosError && <p style={{ color: '#c62828', fontSize: 13 }}>{creditosError}</p>}

        {creditos.length === 0 && !creditosError ? (
          <p style={{ color: '#888', fontSize: 13 }}>No tienes créditos de Cartera Ordinaria todavía.</p>
        ) : (
          <div style={{ display: 'flex', flexDirection: 'column', gap: '1rem' }}>
            {creditos.map(c => (
              <div key={c.idUtilizacion} style={{ border: '1px solid #ddd', borderRadius: 8, padding: '1rem', background: '#fff', maxWidth: 780, boxSizing: 'border-box' }}>
                <div className="cartera-grid" style={{ marginBottom: '0.75rem' }}>
                  <div><div style={{ fontSize: 11, color: '#666' }}>Crédito #</div><div style={{ fontWeight: 600 }}>{c.nroCredito}</div></div>
                  <div><div style={{ fontSize: 11, color: '#666' }}>Tipo</div><div className="cartera-amount">{c.tipoUtilizacion}</div></div>
                  <div><div style={{ fontSize: 11, color: '#666' }}>Valor desembolsado</div><div className="cartera-amount">{fmt(c.valorCapital)}</div></div>
                  <div>
                    <div style={{ fontSize: 11, color: '#666' }}>Estado</div>
                    <span style={{
                      fontSize: 11, padding: '2px 8px', borderRadius: 10,
                      background: c.estado === 'PAGADA' ? '#e8f5e9' : '#fff3e0',
                      color: c.estado === 'PAGADA' ? '#2e7d32' : '#e65100',
                    }}>{c.estado}</span>
                  </div>
                  <div><div style={{ fontSize: 11, color: '#666' }}>Saldo pendiente</div><div className="cartera-amount" style={{ fontWeight: 600 }}>{fmt(c.saldoPendiente)}</div></div>
                  <div>
                    <div style={{ fontSize: 11, color: '#666' }}>Próxima cuota</div>
                    <div className="cartera-amount">{c.proximaCuota ? `#${c.proximaCuota} — ${fmt(c.valorProximaCuota ?? 0)}` : '—'}</div>
                  </div>
                </div>

                <div style={{ display: 'flex', gap: '0.5rem', flexWrap: 'wrap' }}>
                  <button onClick={() => toggleCuotas(c.idUtilizacion)}
                    style={{ background: 'none', border: '1px solid #1976d2', color: '#1976d2', borderRadius: 4, padding: '4px 12px', cursor: 'pointer', fontSize: 13 }}>
                    {cuotasVisibles[c.idUtilizacion] ? 'Ocultar cuotas' : 'Ver cuotas'}
                  </button>
                  {c.saldoPendiente > 0 && (
                    <button onClick={() => abrirPago(c)}
                      style={{ background: '#388e3c', border: 'none', color: '#fff', borderRadius: 4, padding: '4px 12px', cursor: 'pointer', fontSize: 13 }}>
                      Pagar desde Wallet
                    </button>
                  )}
                </div>

                {cuotasVisibles[c.idUtilizacion] && (
                  <div style={{ marginTop: '0.75rem', overflowX: 'auto' }}>
                    {cuotasBusy[c.idUtilizacion] ? (
                      <p style={{ fontSize: 12, color: '#888' }}>Cargando cuotas…</p>
                    ) : (
                      <table style={{ width: '100%', borderCollapse: 'collapse', fontSize: 12 }}>
                        <thead>
                          <tr style={{ background: '#f5f5f5' }}>
                            {['#', 'Vencimiento', 'Capital', 'Interés', 'Aval', 'Admin', 'IVA', 'Total', 'Saldo', 'Estado'].map(h =>
                              <th key={h} style={{ padding: '5px 8px', textAlign: 'right', borderBottom: '1px solid #ddd' }}>{h}</th>)}
                          </tr>
                        </thead>
                        <tbody>
                          {(cuotasPorCredito[c.idUtilizacion] ?? []).map(q => (
                            <tr key={q.idCuota}>
                              <td style={{ padding: '5px 8px', textAlign: 'right' }}>{q.numeroCuota}</td>
                              <td style={{ padding: '5px 8px', textAlign: 'right' }}>{q.fechaVencimiento}</td>
                              <td style={{ padding: '5px 8px', textAlign: 'right' }}>{fmt(q.valorCapital)}</td>
                              <td style={{ padding: '5px 8px', textAlign: 'right' }}>{fmt(q.valorInteres)}</td>
                              <td style={{ padding: '5px 8px', textAlign: 'right' }}>{fmt(q.valorAval)}</td>
                              <td style={{ padding: '5px 8px', textAlign: 'right' }}>{fmt(q.valorAdmin)}</td>
                              <td style={{ padding: '5px 8px', textAlign: 'right' }}>{fmt(q.valorIva)}</td>
                              <td style={{ padding: '5px 8px', textAlign: 'right', fontWeight: 600 }}>{fmt(q.valorTotal)}</td>
                              <td style={{ padding: '5px 8px', textAlign: 'right' }}>{fmt(q.saldoCuota)}</td>
                              <td style={{ padding: '5px 8px', textAlign: 'right' }}>{q.estado}</td>
                            </tr>
                          ))}
                        </tbody>
                      </table>
                    )}
                  </div>
                )}

                {pagoAbierto === c.idUtilizacion && (
                  <div style={{ marginTop: '1rem', padding: '1rem', border: '1px solid #a5d6a7', borderRadius: 6, background: '#f1f8e9', maxWidth: 420 }}>
                    {pagoResult ? (
                      <div style={{ fontSize: 13 }}>
                        <strong>Pago aplicado #{pagoResult.idPago}</strong>
                        <table style={{ width: '100%', marginTop: '0.5rem', fontSize: 12 }}>
                          <tbody>
                            <tr><td>Valor pagado</td><td style={{ textAlign: 'right' }}>{fmt(pagoResult.valorPago)}</td></tr>
                            <tr><td>Capital aplicado</td><td style={{ textAlign: 'right' }}>{fmt(pagoResult.capitalPagado)}</td></tr>
                            <tr><td>Intereses</td><td style={{ textAlign: 'right' }}>{fmt(pagoResult.interesesPagados)}</td></tr>
                            <tr><td>Aval</td><td style={{ textAlign: 'right' }}>{fmt(pagoResult.avalPagado)}</td></tr>
                            <tr><td>Administración</td><td style={{ textAlign: 'right' }}>{fmt(pagoResult.adminPagado)}</td></tr>
                            <tr><td>IVA</td><td style={{ textAlign: 'right' }}>{fmt(pagoResult.ivaPagado)}</td></tr>
                            <tr><td>Nuevo cupo disponible</td><td style={{ textAlign: 'right', fontWeight: 600 }}>{fmt(pagoResult.cupoDisponibleDespues)}</td></tr>
                            <tr><td>Nuevo saldo Wallet</td><td style={{ textAlign: 'right', fontWeight: 600 }}>{fmt(pagoResult.saldoWalletDespues)}</td></tr>
                            <tr><td>idPago</td><td style={{ textAlign: 'right' }}>{pagoResult.idPago}</td></tr>
                            <tr><td>idTransaccionLedger</td><td style={{ textAlign: 'right' }}>{pagoResult.idTransaccionLedger ?? '—'}</td></tr>
                          </tbody>
                        </table>
                        <button onClick={cerrarPago}
                          style={{ marginTop: '0.75rem', padding: '6px 16px', background: '#eee', border: 'none', borderRadius: 4, cursor: 'pointer', fontSize: 13 }}>
                          Cerrar
                        </button>
                      </div>
                    ) : (
                      <>
                        <label style={{ display: 'flex', flexDirection: 'column', fontSize: 13, marginBottom: '0.6rem' }}>
                          Valor a pagar (COP)
                          <input type="number" disabled={pagoBusy} value={pagoValor} onChange={e => setPagoValor(e.target.value)}
                            style={{ marginTop: 4, padding: '6px 8px', border: '1px solid #ccc', borderRadius: 4 }} />
                        </label>
                        <p style={{ fontSize: 12, color: '#555', margin: '0 0 0.6rem' }}>
                          Saldo Wallet actual: <strong>{walletSaldo !== null ? fmt(walletSaldo) : '—'}</strong>
                        </p>
                        <label style={{ display: 'flex', flexDirection: 'column', fontSize: 13, maxWidth: 200, marginBottom: '0.6rem' }}>
                          PIN transaccional ({LONGITUD_PIN} dígitos)
                          <input
                            type="password"
                            inputMode="numeric"
                            value={pagoPin}
                            onChange={e => setPagoPin(soloDigitosPin(e.target.value))}
                            placeholder="·····"
                            autoComplete="off"
                            style={{ marginTop: 4, padding: '6px 8px', border: '1px solid #ccc', borderRadius: 4 }}
                          />
                        </label>
                        <div style={{ padding: '0.6rem 0.8rem', background: '#fff8e1', borderRadius: 4, marginBottom: '0.6rem', fontSize: 12 }}>
                          El pago se descontará de tu Wallet. El cupo solo se libera por la parte aplicada a capital.
                        </div>
                        <div style={{ display: 'flex', gap: '0.5rem' }}>
                          <button onClick={pagarCuota}
                            disabled={pagoDeshabilitado}
                            style={{
                              padding: '8px 20px',
                              background: pagoDeshabilitado ? '#ccc' : '#388e3c',
                              color: '#fff', border: 'none', borderRadius: 4,
                              cursor: pagoDeshabilitado ? 'not-allowed' : 'pointer', fontSize: 14,
                            }}>
                            {pagoBusy ? 'Pagando…' : 'Confirmar pago'}
                          </button>
                          <button disabled={pagoBusy} onClick={cerrarPago}
                            style={{ padding: '8px 16px', background: '#eee', border: 'none', borderRadius: 4, cursor: 'pointer', fontSize: 14 }}>
                            Cancelar
                          </button>
                        </div>
                        {pagoError && <p style={{ color: '#c62828', marginTop: '0.5rem', fontSize: 13 }}>{pagoError}</p>}
                      </>
                    )}
                  </div>
                )}
              </div>
            ))}
          </div>
        )}
      </div>
    </div>
  );
}
