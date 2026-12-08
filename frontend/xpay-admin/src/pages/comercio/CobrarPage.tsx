import { useEffect, useRef, useState, type FormEvent } from 'react';
import { Link } from 'react-router-dom';
import { useAuth, type AuthUser } from '../../auth/AuthContext.tsx';
import { crearCobro, recuperarCobro, resumenCobros, listarEstablecimientos, listarQrFijos, type CobroPasarela } from '../../api/pasarela.ts';
import { ApiError } from '../../api/client.ts';
import { useConsultaPasarela } from '../../hooks/useConsultaPasarela.ts';
import { actorFinanciero, cabecerasFinancieras, finalizarIntencion, intencionPendiente, prepararIntencion,
  type IntencionFinanciera, type IntentoFinanciero } from '../../utils/intencionFinanciera.ts';
import { importeCop, mensajePasarela, fechaBogota } from '../../utils/pasarela.ts';
import { ActualizarCobro, PasarelaEncabezado } from '../../components/comercio/PasarelaUi.tsx';
import { CobroDetalle } from '../../components/comercio/CobroDetalle.tsx';
import { QrFijoPanel } from '../../components/comercio/QrFijoPanel.tsx';
import { qrFijoPendiente } from '../../utils/intencionQrFijo.ts';

const RUTA = '/api/comercio/pasarela/cobros';

export function CobrarPage() {
  const { user } = useAuth();
  if (!user) return null;
  return <CobrarSesion key={`${user.idUsuario}:${user.idPersona}:${user.token}`} user={user} />;
}

function CobrarSesion({ user }: { user: AuthUser }) {
  const actor = `${user.idUsuario}:${user.idPersona}`;
  const [tab, setTab] = useState<'pedido' | 'fijo'>('pedido');
  const [valor, setValor] = useState('');
  const [referencia, setReferencia] = useState('');
  const [sinFactura, setSinFactura] = useState(false);
  const [descripcion, setDescripcion] = useState('');
  const [nombre, setNombre] = useState('');
  const [email, setEmail] = useState('');
  const [sede, setSede] = useState('');
  const [busy, setBusy] = useState(false);
  const enCurso = useRef(false);
  const [error, setError] = useState('');
  const [facturaExistente, setFacturaExistente] = useState<{ referencia: string; sede: number } | null>(null);
  const [cobro, setCobro] = useState<CobroPasarela | null>(null);
  const [pendiente, setPendiente] = useState<IntencionFinanciera | null>(null);
  const [journalListo, setJournalListo] = useState(false);
  const [journalError, setJournalError] = useState('');
  const [refPos, setRefPos] = useState(() => `POS-${fechaBogota()}-${crypto.randomUUID().slice(0, 8).toUpperCase()}`);
  const habilitacion = useConsultaPasarela(`${actor}:pasarela-habilitada`, () => resumenCobros());
  const puedeCrearCobros = habilitacion.data?.puedeCrearCobros === true;
  const puedeCrearQrFijos = habilitacion.data?.puedeCrearQrFijos === true;
  const qrFijosPrevios = useConsultaPasarela(`${actor}:fijos-previos`, listarQrFijos, { enabled: !!habilitacion.data && !puedeCrearQrFijos });
  const [hayQrFijoPendiente, setHayQrFijoPendiente] = useState(false);
  const mostrarQrFijo = puedeCrearQrFijos || hayQrFijoPendiente || !!qrFijosPrevios.data?.length || !!qrFijosPrevios.error || tab === 'fijo';
  const mismaFacturaExistente = facturaExistente?.referencia === (sinFactura ? refPos : referencia.trim()) && facturaExistente.sede === Number(sede);
  const establecimientos = useConsultaPasarela(`${actor}:sedes`, listarEstablecimientos, { enabled: !!habilitacion.data });

  useEffect(() => {
    try { setPendiente(intencionPendiente(user, RUTA)); setJournalListo(true); }
    catch (err) { setJournalError(mensajePasarela(err)); }
  }, [user]);
  useEffect(() => {
    const leer = () => { try { setHayQrFijoPendiente(!!qrFijoPendiente(user)); } catch { setHayQrFijoPendiente(true); } };
    leer();window.addEventListener('storage',leer);return()=>window.removeEventListener('storage',leer);
  }, [user]);
  useEffect(() => {
    if (establecimientos.data?.length === 1) setSede(String(establecimientos.data[0].idEstablecimiento));
  }, [establecimientos.data]);

  async function consultarPendiente() {
    if (!pendiente || enCurso.current) return;
    enCurso.current = true; setBusy(true); setError('');
    try {
      actorFinanciero(user);
      const resultado = await recuperarCobro(pendiente.key);
      actorFinanciero(user);
      if (resultado.monto !== pendiente.importe) throw new Error('El comprobante requiere revisión de XPAY. Conservamos la solicitud.');
      finalizarIntencion(user, pendiente); setPendiente(null); setCobro(resultado);
    } catch (err) {
      setError(err instanceof ApiError && err.status === 404
        ? 'La generación aún no tiene resultado confirmado. Consulta de nuevo o contacta a XPAY; no generes otro cobro para este pedido.'
        : mensajePasarela(err));
    } finally { enCurso.current = false; setBusy(false); }
  }

  async function generar(e: FormEvent) {
    e.preventDefault();
    if (enCurso.current || pendiente || !journalListo || !puedeCrearCobros || mismaFacturaExistente) return;
    const monto = importeCop(valor);
    if (monto === null) { setError('Ingresa un valor mayor que cero, con máximo dos decimales.'); return; }
    if (!sinFactura && !referencia.trim()) { setError('Indica el pedido o elige generar una referencia de mostrador.'); return; }
    const idEstablecimiento = Number(sede);
    const referenciaPedido = sinFactura ? refPos : referencia.trim();
    if (!establecimientos.data?.some(s => s.idEstablecimiento === idEstablecimiento)) { setError('Selecciona una sede autorizada.'); return; }
    enCurso.current = true; setBusy(true); setError('');setFacturaExistente(null);
    let intento: IntentoFinanciero | null = null;
    try {
      const datos = { monto, referenciaPedido, descripcion: descripcion.trim() || null,
        idEstablecimiento, compradorNombre: nombre.trim() || null, compradorEmail: email.trim() || null };
      intento = await prepararIntencion(user, RUTA, { ...datos, valor: monto });
      setPendiente(intento.intencion);
      // Un intento recuperado se consulta: nunca reenviar automáticamente el POST.
      const resultado = intento.recuperado ? await recuperarCobro(intento.intencion.key)
        : await crearCobro(datos, cabecerasFinancieras(user, intento.intencion));
      actorFinanciero(user);
      if (resultado.monto !== monto || resultado.referenciaPedido !== datos.referenciaPedido)
        throw new Error('No pudimos confirmar los datos del pedido. Consulta la generación pendiente.');
      finalizarIntencion(user, intento.intencion); setPendiente(null); setCobro(resultado);
    } catch (err) {
      try {
        actorFinanciero(user);
        if (intento && !intento.recuperado && err instanceof ApiError && err.status === 409 && err.codigo === 'PEDIDO_YA_EXISTE') {
          // Rechazo semántico previo a reserva/emisión del nuevo GUID. Nunca se
          // aplica a otros409 ni a respuestas perdidas del banco.
          finalizarIntencion(user, intento.intencion);setPendiente(null);setFacturaExistente({ referencia: referenciaPedido, sede: idEstablecimiento });
        } else if (intento && !intento.recuperado && err instanceof ApiError && [400, 403, 422].includes(err.status)) {
          finalizarIntencion(user, intento.intencion); setPendiente(null);
        } else setPendiente(intencionPendiente(user, RUTA));
      } catch { /* Conservar el journal y no emitir otro cobro. */ }
      setError(mensajePasarela(err));
    } finally { enCurso.current = false; setBusy(false); }
  }

  function otroPedido() {
    if (busy || pendiente) return;
    setCobro(null); setValor(''); setReferencia(''); setDescripcion(''); setNombre(''); setEmail(''); setError('');setFacturaExistente(null);
    setRefPos(`POS-${fechaBogota()}-${crypto.randomUUID().slice(0, 8).toUpperCase()}`);
  }

  return <div className="pasarela">
    <PasarelaEncabezado titulo="Cobrar con QR" descripcion="Indica el pedido, la sede y el valor. Tu cliente paga desde su banco."
      acciones={<Link className="pasarela-btn pasarela-btn--secondary" to="/comercio/cobros">Ver mis cobros</Link>} />
    <div className="pasarela-tabs" role="tablist" aria-label="Tipo de cobro">
      <button className="pasarela-btn pasarela-btn--secondary" role="tab" aria-selected={tab === 'pedido'} onClick={() => setTab('pedido')}>Por pedido</button>
      {mostrarQrFijo && <button className="pasarela-btn pasarela-btn--secondary" role="tab" aria-selected={tab === 'fijo'} onClick={() => setTab('fijo')}>{puedeCrearQrFijos ? 'QR fijo' : 'Consultar QR fijo'}</button>}
    </div>
    {!habilitacion.data && <section className="pasarela-panel"><h2>Cobros bancarios</h2>
      <ActualizarCobro loading={habilitacion.loading} error={habilitacion.error} onActualizar={habilitacion.refresh} /></section>}
    {!!habilitacion.data && tab === 'fijo' && <QrFijoPanel user={user} establecimientos={establecimientos.data ?? []} puedeCrearQrFijos={puedeCrearQrFijos} />}
    {!!habilitacion.data && tab === 'pedido' && <>
      {!puedeCrearCobros && <section className="pasarela-panel"><p className="pasarela-notice">Los nuevos cobros requieren habilitación de XPAY.</p>
        <div className="pasarela-actions"><button type="button" className="pasarela-btn" disabled>Generar QR del pedido</button>
          <button type="button" className="pasarela-btn pasarela-btn--secondary" disabled={habilitacion.loading} onClick={habilitacion.refresh}>Actualizar habilitación</button></div></section>}
      {journalError && <p className="pasarela-error" role="alert">{journalError}</p>}
      {pendiente && <section className="pasarela-panel" aria-label="Generación pendiente"><h2>Retomemos tu cobro</h2>
        <p>Hay una generación pendiente de confirmar. Conservamos la misma solicitud para evitar duplicarla.</p>
        <button type="button" className="pasarela-btn" disabled={busy} onClick={() => void consultarPendiente()}>{busy ? 'Consultando…' : 'Consultar cobro pendiente'}</button>
      </section>}
      {error && <p role="alert" className="pasarela-error">{error}</p>}
      {facturaExistente && <div className="pasarela-actions"><Link className="pasarela-btn pasarela-btn--secondary" to={`/comercio/cobros?referenciaPedido=${encodeURIComponent(facturaExistente.referencia)}&idEstablecimiento=${facturaExistente.sede}`}>Consultar factura existente</Link>
        {sinFactura && mismaFacturaExistente && <button type="button" className="pasarela-btn pasarela-btn--secondary" disabled={busy} onClick={otroPedido}>Nueva venta sin factura</button>}</div>}
      {cobro ? <><CobroDetalle key={cobro.idPublico} id={cobro.idPublico} actor={actor} inicial={cobro} />
        <button type="button" className="pasarela-btn" onClick={otroPedido}>Crear otro pedido</button></>
        : !pendiente && puedeCrearCobros && <section className="pasarela-panel"><h2>Nuevo pedido</h2>
          <form onSubmit={e => void generar(e)} aria-busy={busy}>
              <label className="pasarela-field">Pedido o factura<input value={referencia} maxLength={80} onChange={e => setReferencia(e.target.value)} required={!sinFactura} disabled={busy || sinFactura} /></label>
              <label className="pasarela-check"><input type="checkbox" checked={sinFactura} disabled={busy} onChange={e => setSinFactura(e.target.checked)} />Generar una referencia de mostrador</label>
              {sinFactura && <p><small>Referencia: {refPos}</small></p>}
              <label className="pasarela-field">Sede<select value={sede} onChange={e => setSede(e.target.value)} required disabled={busy || establecimientos.loading}>
                <option value="">Selecciona una sede</option>{establecimientos.data?.map(s => <option key={s.idEstablecimiento} value={s.idEstablecimiento}>{s.nombre}</option>)}</select></label>
              {establecimientos.error && <p className="pasarela-error">{establecimientos.error}</p>}
              <label className="pasarela-field">Valor a cobrar (COP)<input type="number" min="0.01" step="0.01" inputMode="decimal" value={valor} onChange={e => setValor(e.target.value)} required disabled={busy} /></label>
            <details className="pasarela-options"><summary>Información adicional (opcional)</summary>
              <label className="pasarela-field">Concepto (opcional)<input value={descripcion} maxLength={200} onChange={e => setDescripcion(e.target.value)} disabled={busy} /></label>
              <p><small>Los datos del comprador no verifican al titular de la cuenta bancaria.</small></p>
              <label className="pasarela-field">Nombre del comprador<input value={nombre} maxLength={160} onChange={e => setNombre(e.target.value)} disabled={busy} autoComplete="off" /></label>
              <label className="pasarela-field">Correo del comprador<input type="email" value={email} maxLength={254} onChange={e => setEmail(e.target.value)} disabled={busy} autoComplete="off" /></label>
            </details>
            <p className="pasarela-notice">El cliente no necesita una cuenta XPAY. Verifica aquí la confirmación del pago antes de entregar.</p>
            <button className="pasarela-btn" disabled={busy || !journalListo || !!journalError || !establecimientos.data?.length || mismaFacturaExistente}>{busy ? 'Generando…' : 'Generar QR del pedido'}</button>
          </form>
        </section>}
    </>}
  </div>;
}
