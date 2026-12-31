import { useEffect, useRef, useState, type FormEvent } from 'react';
import type { AuthUser } from '../../auth/AuthContext.tsx';
import { ApiError } from '../../api/client.ts';
import { crearQrFijo, listarQrFijos, listarIngresos, recuperarQrFijo, type EstablecimientoPasarela } from '../../api/pasarela.ts';
import { actorFinanciero } from '../../utils/intencionFinanciera.ts';
import { finalizarQrFijo, prepararQrFijo, qrFijoPendiente, type IntencionQrFijo } from '../../utils/intencionQrFijo.ts';
import { mensajePasarela } from '../../utils/pasarela.ts';
import { useConsultaPasarela } from '../../hooks/useConsultaPasarela.ts';
import { fmtDate, fmtMoney } from '../../utils.ts';
import { ActualizarCobro, EstadoCobro, QrBancario } from './PasarelaUi.tsx';

export function QrFijoPanel({ user, establecimientos, puedeCrearQrFijos }: { user: AuthUser; establecimientos: EstablecimientoPasarela[]; puedeCrearQrFijos: boolean }) {
  const actor = `${user.idUsuario}:${user.idPersona}`;
  const lista = useConsultaPasarela(`${actor}:qr-fijos`, listarQrFijos);
  const ingresos = useConsultaPasarela(`${actor}:ingresos`, listarIngresos, { poll: true });
  const [seleccionado, setSeleccionado] = useState('');
  const [nombre, setNombre] = useState('');
  const [sede, setSede] = useState('');
  const [pendiente, setPendiente] = useState<IntencionQrFijo | null>(null);
  const [listo, setListo] = useState(false);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const enCurso = useRef(false);
  const qr = lista.data?.find(q => q.idPublico === seleccionado);

  useEffect(() => {
    try { setPendiente(qrFijoPendiente(user)); setListo(true); }
    catch (err) { setError(mensajePasarela(err)); }
  }, [user]);
  useEffect(() => { if (establecimientos.length === 1) setSede(String(establecimientos[0].idEstablecimiento)); }, [establecimientos]);
  useEffect(() => { if (lista.data?.length === 1) setSeleccionado(lista.data[0].idPublico); }, [lista.data]);

  async function generar(e: FormEvent) {
    e.preventDefault();
    if (enCurso.current || pendiente || !listo || !nombre.trim() || !puedeCrearQrFijos) return;
    const idEstablecimiento = Number(sede);
    if (!establecimientos.some(s => s.idEstablecimiento === idEstablecimiento)) { setError('Selecciona una sede autorizada.'); return; }
    enCurso.current = true; setBusy(true); setError('');
    let intento: IntencionQrFijo | null = null;
    try {
      const preparado = await prepararQrFijo(user, nombre.trim(), idEstablecimiento);
      intento = preparado.intencion;
      setPendiente(intento);
      actorFinanciero(user);
      const resultado = preparado.recuperado ? await recuperarQrFijo(intento.key)
        : await crearQrFijo(nombre.trim(), { Authorization: `Bearer ${user.token}`, 'Idempotency-Key': intento.key }, idEstablecimiento);
      actorFinanciero(user);
      if (!resultado.idPublico) throw new Error('La emisión está pendiente de confirmar. Consulta la misma solicitud.');
      finalizarQrFijo(user, intento); setPendiente(null); setNombre(''); setSeleccionado(resultado.idPublico); lista.refresh();
    } catch (err) {
      if (intento && err instanceof ApiError && [400, 403, 422].includes(err.status)) {
        try { finalizarQrFijo(user, intento); setPendiente(null); } catch { /* Conservar intento. */ }
      }
      setError(mensajePasarela(err));
    } finally { enCurso.current = false; setBusy(false); }
  }
  async function recuperar() {
    if (!pendiente || enCurso.current) return;
    enCurso.current = true; setBusy(true); setError('');
    try {
      actorFinanciero(user);
      const resultado = await recuperarQrFijo(pendiente.key);
      actorFinanciero(user);
      if (!resultado.idPublico) throw new Error('No se ha confirmado el QR.');
      finalizarQrFijo(user, pendiente); setPendiente(null); setSeleccionado(resultado.idPublico); lista.refresh();
    } catch { setError('El QR sigue pendiente de confirmar. Consulta de nuevo o contacta a XPAY antes de crear otro.'); }
    finally { enCurso.current = false; setBusy(false); }
  }

  return <>
    <div className="pasarela-notice pasarela-notice--warn"><strong>QR fijo: cada ingreso es independiente.</strong>
      <p>El cliente escribe el valor en su banco. Este QR no cierra pedidos automáticamente; revisa cada ingreso confirmado antes de entregar.</p></div>
    {error && <p role="alert" className="pasarela-error">{error}</p>}
    <div className={`pasarela-grid${!pendiente && !puedeCrearQrFijos ? ' pasarela-grid--single' : ''}`}><section className="pasarela-panel"><h2>QR del mostrador</h2>
      {lista.data && lista.data.length > 0 && <label className="pasarela-field">Seleccionar QR<select value={seleccionado} onChange={e => setSeleccionado(e.target.value)}>
        <option value="">Selecciona un QR</option>{lista.data.map(q => <option key={q.idPublico} value={q.idPublico}>{q.nombre}{q.qrRequiereRenovacion ? ' — QR anterior, reemplazar imagen' : ''}</option>)}</select></label>}
      {qr && <><h3>{qr.nombre}</h3>{qr.qrRequiereRenovacion ? <p className="pasarela-notice pasarela-notice--warn" role="alert">Este QR fijo requiere actualización bancaria. No compartas la imagen anterior. {puedeCrearQrFijos ? 'Usa Crear QR fijo para emitir uno nuevo con la misma sede y nombre del punto de cobro. Después selecciona el QR recién creado para compartirlo y reemplazar las copias anteriores.' : 'Solicita al administrador un QR fijo nuevo para este punto de cobro.'} El historial de ingresos del QR anterior se conserva.</p>
        : qr.qrData && qr.estado === 'ACTIVE' ? <QrBancario contenido={qr.qrData} archivo="xpay-qr-fijo.png" nombre="QR bancario fijo del comercio" />
          : <p>Este QR no está disponible para recibir pagos. Consulta su estado.</p>}</>}
      {!lista.loading && lista.data?.length === 0 && <p>No tienes un QR fijo registrado.</p>}
      <ActualizarCobro loading={lista.loading} error={lista.error} onActualizar={lista.refresh} />
    </section>{(pendiente || puedeCrearQrFijos) && <section className="pasarela-panel"><h2>{pendiente ? 'Recuperar QR pendiente' : 'Crear QR fijo'}</h2>
      {pendiente ? <><p>Hay una emisión pendiente. Consulta la misma solicitud antes de crear otro QR.</p>
        <button className="pasarela-btn" type="button" disabled={busy} onClick={() => void recuperar()}>{busy ? 'Consultando…' : 'Consultar QR pendiente'}</button></>
        : <form onSubmit={e => void generar(e)}>
          <label className="pasarela-field">Nombre del punto de cobro<input value={nombre} maxLength={100} required disabled={busy} onChange={e => setNombre(e.target.value)} placeholder="Ej. Mostrador principal" /></label>
          <label className="pasarela-field">Sede<select required disabled={busy} value={sede} onChange={e => setSede(e.target.value)}><option value="">Selecciona una sede</option>
            {establecimientos.map(s => <option key={s.idEstablecimiento} value={s.idEstablecimiento}>{s.nombre}</option>)}</select></label>
          <button className="pasarela-btn" disabled={busy || !listo || !establecimientos.length}>{busy ? 'Generando…' : 'Crear QR fijo'}</button>
        </form>}
    </section>}</div>
    <section className="pasarela-panel"><h2>Ingresos de QR fijo</h2><p><small>No se asocian a pedidos por coincidencia de valor u hora.</small></p>
      <ul className="pasarela-list">{ingresos.data?.filter(i => i.idQrFijoPublico).map(i => <li key={i.idPublico} className="pasarela-order"><div>
        <strong>{fmtMoney(i.monto)} {i.moneda}</strong><EstadoCobro estado={i.estado} /><div className="pasarela-order-meta"><span>{fmtDate(i.fecha)}</span></div>
        <p><small>El banco no informó datos del pagador.</small></p>
        {i.motivo && <p>{i.motivo}</p>}</div></li>)}</ul>
      {!ingresos.loading && !ingresos.data?.some(i => i.idQrFijoPublico) && <p className="pasarela-empty">Aún no hay ingresos registrados.</p>}
      <ActualizarCobro loading={ingresos.loading} error={ingresos.error} actualizado={ingresos.actualizado} onActualizar={ingresos.refresh} />
    </section>
  </>;
}
