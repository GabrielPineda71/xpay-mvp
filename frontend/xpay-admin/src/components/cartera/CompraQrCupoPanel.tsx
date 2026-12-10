import { useEffect, useRef, useState } from 'react';
import { Link } from 'react-router-dom';
import { ApiError, get, post } from '../../api/client.ts';
import { actorFinanciero, actorSesionFinanciero, cabecerasFinancieras, finalizarIntencion,
  intencionPendiente, prepararIntencion, type ActorFinanciero, type IntencionFinanciera,
  type IntentoFinanciero } from '../../utils/intencionFinanciera.ts';
import { esPinValido, LONGITUD_PIN, soloDigitosPin } from '../../utils/pinTransaccional.ts';

const BASE = '/api/cartera-ordinaria';
const RUTA = `${BASE}/pagar-qr-con-cupo`;
interface Plan { tipoUtilizacion: string; valorCapital: number; plazoMeses: number; frecuencia: string; }
interface Destino { codigoQr: string; idComercio: number; nombreComercio: string; idTienda: number; nombreTienda: string; }
interface Compra { idUtilizacion: number; idVentaQr: number; idTransaccionLedger: number | null;
  valorCompra: number; nuevoCupoUsado: number; nuevoCupoDisponible: number; estadoUtilizacion: string; estadoVentaQr: string; }
const fmt = (v: number) => new Intl.NumberFormat('es-CO', { style: 'currency', currency: 'COP', maximumFractionDigits: 0 }).format(v);
const positivo = (v: unknown) => typeof v === 'number' && Number.isSafeInteger(v) && v > 0;

function compraConfirmada(value: Compra, importe: number): boolean {
  return !!value && positivo(value.idUtilizacion) && positivo(value.idVentaQr) && positivo(value.idTransaccionLedger)
    && value.valorCompra === importe && Number.isFinite(value.nuevoCupoUsado) && value.nuevoCupoUsado >= importe
    && Number.isFinite(value.nuevoCupoDisponible) && value.nuevoCupoDisponible >= 0
    && value.estadoUtilizacion === 'DESEMBOLSADO' && value.estadoVentaQr === 'CONTINGENCIA';
}

// Reutiliza el endpoint publicado de compra con cupo y su recibo durable.
// La navegación y la simulación sólo leen: nunca confirman una compra.
export function CompraQrCupoPanel({ codigoQr, simulacion, cupoUtilizable, cupoDisponible, onActualizado }: {
  codigoQr: string; simulacion: Plan | null; cupoUtilizable: boolean; cupoDisponible: number; onActualizado: () => void;
}) {
  const actor = useRef<ActorFinanciero | null>(null);
  const enCurso = useRef(false);
  const [inicioError, setInicioError] = useState('');
  const [pendiente, setPendiente] = useState<IntencionFinanciera | null>(null);
  const [destino, setDestino] = useState<Destino | null>(null);
  const [destinoError, setDestinoError] = useState('');
  const [cargandoDestino, setCargandoDestino] = useState(false);
  const [acepta, setAcepta] = useState(false);
  const [pin, setPin] = useState('');
  const [ocupado, setOcupado] = useState(false);
  const [error, setError] = useState('');
  const [resultado, setResultado] = useState<Compra | null>(null);
  const anterior = useRef(simulacion);
  const refrescar = useRef(onActualizado); refrescar.current = onActualizado;

  useEffect(() => {
    try {
      actor.current = actorSesionFinanciero();
      setPendiente(intencionPendiente(actor.current, RUTA));
    } catch { setInicioError('No pudimos confirmar tu sesión o una compra pendiente. Vuelve a ingresar antes de continuar.'); }
  }, []);

  useEffect(() => {
    if (anterior.current !== simulacion) { setAcepta(false); setPin(''); anterior.current = simulacion; }
  }, [simulacion]);

  useEffect(() => {
    let vigente = true;
    setDestino(null); setDestinoError(''); setAcepta(false); setPin('');
    if (!codigoQr) { setCargandoDestino(false); return; }
    setCargandoDestino(true);
    get<{ success: boolean; data: Destino }>(`/api/qr/resolver?codigoQr=${encodeURIComponent(codigoQr)}`)
      .then(r => {
        if (!r.success || r.data?.codigoQr !== codigoQr || !positivo(r.data?.idComercio) || !positivo(r.data?.idTienda)
          || typeof r.data.nombreComercio !== 'string' || !r.data.nombreComercio.trim()
          || typeof r.data.nombreTienda !== 'string' || !r.data.nombreTienda.trim()) throw new Error('Destino no confirmado.');
        if (vigente) setDestino(r.data);
      })
      .catch(() => { if (vigente) setDestinoError('No pudimos validar el comercio de este QR. Escanéalo de nuevo antes de pagar.'); })
      .finally(() => { if (vigente) setCargandoDestino(false); });
    return () => { vigente = false; };
  }, [codigoQr]);

  async function confirmar() {
    if (enCurso.current || inicioError || !actor.current || !cupoUtilizable || !destino
      || destino.codigoQr !== codigoQr || !simulacion || simulacion.tipoUtilizacion !== 'COMPRA_COMERCIO'
      || !acepta || !esPinValido(pin) || simulacion.valorCapital <= 0 || simulacion.valorCapital > cupoDisponible) return;
    let intento: IntentoFinanciero | null = null;
    enCurso.current = true; setOcupado(true); setError('');
    try {
      const datos = { qrCode: destino.codigoQr, valorCompra: simulacion.valorCapital,
        plazoMeses: simulacion.plazoMeses, frecuencia: simulacion.frecuencia };
      intento = await prepararIntencion(actor.current, RUTA, datos);
      setPendiente(intento.intencion);
      const r = await post<Compra>(RUTA, { ...datos, pin }, cabecerasFinancieras(actor.current, intento.intencion));
      if (!compraConfirmada(r, intento.intencion.importe)) throw new Error('No pudimos confirmar la compra. Consulta el resultado antes de repetirla.');
      finalizarIntencion(actor.current, intento.intencion); setPendiente(null); setResultado(r); refrescar.current();
    } catch (err) {
      if (intento && !intento.recuperado && err instanceof ApiError && [400, 403, 404, 422, 423, 428].includes(err.status) && actor.current) {
        finalizarIntencion(actor.current, intento.intencion); setPendiente(null);
      }
      setError(err instanceof Error ? err.message : 'No pudimos confirmar la compra. Conservamos la operación pendiente.');
    } finally { enCurso.current = false; setOcupado(false); setPin(''); setAcepta(false); }
  }

  async function recuperar() {
    if (enCurso.current || !actor.current || !pendiente) return;
    enCurso.current = true; setOcupado(true); setError('');
    try {
      actorFinanciero(actor.current);
      const r = await get<{ success: boolean; data: Compra }>(`${BASE}/qr/intentos/${pendiente.key}`);
      if (!r.success || !compraConfirmada(r.data, pendiente.importe)) throw new Error('El resultado de esta compra necesita revisión.');
      finalizarIntencion(actor.current, pendiente); setPendiente(null); setResultado(r.data); refrescar.current();
    } catch (err) {
      setError(err instanceof ApiError && err.status === 404
        ? 'Aún no hay una compra confirmada. Consulta de nuevo o confirma el mismo QR, monto, plazo y frecuencia; se conservará la misma operación.'
        : 'No pudimos recuperar la compra. Conservamos la operación pendiente; no hagas una compra diferente.');
    } finally { enCurso.current = false; setOcupado(false); setPin(''); setAcepta(false); }
  }

  if (!codigoQr && !pendiente && !resultado) return null;
  return <section className="cartera-compra-qr cartera-solicitud" aria-label="Compra con QR y cupo ordinario" aria-busy={ocupado || cargandoDestino}>
    <h3>Compra con QR</h3>
    {inicioError && <p role="alert">{inicioError}</p>}
    {pendiente && <div>
      <p>Hay una compra pendiente de confirmar. Consulta su resultado antes de pagar otra vez.</p>
      <button type="button" disabled={ocupado} onClick={() => void recuperar()}>Consultar compra pendiente</button>
    </div>}
    {resultado ? <div role="status">
      <strong>Compra confirmada #{resultado.idVentaQr} · {fmt(resultado.valorCompra)}</strong>
      <p>Pagaste con tu cupo ordinario. Tu nuevo cupo disponible es {fmt(resultado.nuevoCupoDisponible)}.</p>
      <Link to="/mi-wallet">Volver a Mi Wallet</Link>
    </div> : <>
      {cargandoDestino && <p role="status">Validando comercio…</p>}
      {destinoError && <p role="alert">{destinoError}</p>}
      {destino && <p>Comercio: <strong>{destino.nombreComercio}</strong> · Sede: <strong>{destino.nombreTienda}</strong></p>}
      {destino && (!simulacion || simulacion.tipoUtilizacion !== 'COMPRA_COMERCIO') && <p>Revisa las cuotas en el simulador antes de confirmar tu compra.</p>}
      {destino && simulacion?.tipoUtilizacion === 'COMPRA_COMERCIO' && cupoUtilizable && <>
        <p>Pagarás {fmt(simulacion.valorCapital)} con tu cupo, sin descontar saldo de tu Wallet.</p>
        <label className="cartera-compra-acepta"><input type="checkbox" checked={acepta} disabled={ocupado || !!inicioError}
          onChange={e => setAcepta(e.target.checked)} />
          Confirmo la compra de {fmt(simulacion.valorCapital)} en {destino.nombreComercio} con las cuotas y costos mostrados.
        </label>
        <label className="cartera-field">PIN transaccional ({LONGITUD_PIN} dígitos)
          <input type="password" inputMode="numeric" autoComplete="off" value={pin} disabled={ocupado || !!inicioError}
            onChange={e => setPin(soloDigitosPin(e.target.value))} />
        </label>
        <button type="button" className="btn-breb" disabled={ocupado || !!inicioError || !acepta || !esPinValido(pin)
          || simulacion.valorCapital <= 0 || simulacion.valorCapital > cupoDisponible} onClick={() => void confirmar()}>
          {ocupado ? 'Confirmando compra…' : 'Confirmar compra con cupo'}
        </button>
      </>}
      <p><Link to="/mi-wallet?tab=pagar">Escanear otro QR</Link></p>
    </>}
    {error && <p role="alert">{error}</p>}
  </section>;
}
