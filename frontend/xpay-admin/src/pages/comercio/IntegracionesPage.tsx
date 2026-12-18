import { useRef, useState, type FormEvent } from 'react';
import { Link } from 'react-router-dom';
import { useAuth, type AuthUser } from '../../auth/AuthContext.tsx';
import { useComercioScope } from '../../auth/useComercioScope.ts';
import { crearIntegracion, listarIntegraciones, listarEstablecimientos, revocarIntegracion, verificarCallback, type IntegracionCreada } from '../../api/pasarela.ts';
import { useConsultaPasarela } from '../../hooks/useConsultaPasarela.ts';
import { actorFinanciero } from '../../utils/intencionFinanciera.ts';
import { enlaceHttps, mensajePasarela } from '../../utils/pasarela.ts';
import { fmtDate } from '../../utils.ts';
import { ApiError, HttpUncertainError } from '../../api/client.ts';
import { ActualizarCobro, CopiarTexto, PasarelaEncabezado } from '../../components/comercio/PasarelaUi.tsx';

export function IntegracionesPage() {
  const { user } = useAuth();
  if (!user) return null;
  return <IntegracionesConAcceso key={`${user.idUsuario}:${user.idPersona}:${user.token}`} user={user} />;
}
function IntegracionesConAcceso({ user }: { user: AuthUser }) {
  const { scope, loading, error } = useComercioScope();
  if (loading) return <div className="pasarela"><p role="status">Verificando tu acceso…</p></div>;
  if (error || scope?.rolComercio !== 'ADMIN_COMERCIO')
    return <div className="pasarela"><p role="alert" className="pasarela-error">Esta opción está disponible para el administrador del comercio.</p></div>;
  return <IntegracionesSesion key={`${user.idUsuario}:${user.idPersona}:${user.token}:${scope.idComercioExistente ?? ''}`} user={user} idComercio={scope.idComercioExistente} />;
}

function Identificador({ titulo, valor }: { titulo: string; valor: string }) {
  return <div className="pasarela-field"><span>{titulo}</span><code className="pasarela-id">{valor}</code>
    <CopiarTexto texto={valor} label={`Copiar ${titulo}`} /></div>;
}

function IntegracionesSesion({ user, idComercio }: { user: AuthUser; idComercio?: number }) {
  const actor = `${user.idUsuario}:${user.idPersona}`;
  const lista = useConsultaPasarela(`${actor}:integraciones`, listarIntegraciones);
  const sedes = useConsultaPasarela(`${actor}:integraciones-sedes`, listarEstablecimientos, { enabled: !!lista.data });
  const [nombre, setNombre] = useState('');
  const [tienda, setTienda] = useState('');
  const [callback, setCallback] = useState('');
  const [sede, setSede] = useState('');
  const [creada, setCreada] = useState<IntegracionCreada | null>(null);
  const [error, setError] = useState('');
  const [mensaje, setMensaje] = useState('');
  const [busy, setBusy] = useState(false);
  const [revocar, setRevocar] = useState<string | null>(null);
  const [creacionIncierta, setCreacionIncierta] = useState(false);
  const enCurso = useRef(false);
  async function crear(e: FormEvent) {
    e.preventDefault();
    if (enCurso.current || creada || creacionIncierta) return;
    const origen = enlaceHttps(tienda);
    if (!origen || new URL(origen).search || new URL(origen).hash || !/^\/(?!\/)/.test(callback)) {
      setError('Indica la URL HTTPS de tu tienda y una ruta de callback que empiece con /.'); return;
    }
    const idEstablecimiento = Number(sede || (sedes.data?.length === 1 ? sedes.data[0].idEstablecimiento : ''));
    if (!sedes.data?.some(s => s.idEstablecimiento === idEstablecimiento)) { setError('Selecciona una sede autorizada.'); return; }
    enCurso.current = true; setBusy(true); setError(''); setMensaje('');
    try {
      actorFinanciero(user);
      const resultado = await crearIntegracion({ nombre: nombre.trim(), tiendaOrigen: origen, callbackPath: callback.trim(), idEstablecimiento }, { Authorization: `Bearer ${user.token}` });
      actorFinanciero(user);
      if (!resultado.apiKey || !resultado.webhookSecret) throw new Error('No recibimos las credenciales. Consulta las integraciones antes de crear otra.');
      // Sólo memoria de esta pantalla. Nunca localStorage/sessionStorage ni URL.
      setCreada(resultado); setNombre(''); setTienda(''); setCallback(''); lista.refresh();
    } catch (err) {
      if (err instanceof HttpUncertainError || err instanceof ApiError && err.status >= 500) setCreacionIncierta(true);
      setError(mensajePasarela(err)); lista.refresh();
    }
    finally { enCurso.current = false; setBusy(false); }
  }
  async function verificar(id: string) {
    if (enCurso.current) return;
    enCurso.current = true; setBusy(true); setError(''); setMensaje('');
    try { actorFinanciero(user); const resultado = await verificarCallback(id, { Authorization: `Bearer ${user.token}` }); actorFinanciero(user);
      setMensaje(resultado.estado === 'ACTIVE' ? 'Callback verificado. La integración está activa.' : 'Consulta el estado de la integración antes de usarla.'); lista.refresh();
    } catch (err) { setError(mensajePasarela(err)); }
    finally { enCurso.current = false; setBusy(false); }
  }
  async function confirmarRevocacion() {
    if (!revocar || enCurso.current) return;
    enCurso.current = true; setBusy(true); setError(''); setMensaje('');
    try { actorFinanciero(user); await revocarIntegracion(revocar, user.token); actorFinanciero(user);
      if (creada?.idIntegracion === revocar) setCreada(null); setRevocar(null); setMensaje('Integración revocada.'); lista.refresh();
    } catch (err) { setError(mensajePasarela(err)); lista.refresh(); }
    finally { enCurso.current = false; setBusy(false); }
  }
  return <div className="pasarela">
    <PasarelaEncabezado titulo="Conecta tu tienda" descripcion="API para tu servidor y checkout XPAY para cualquier página web."
      acciones={<Link className="pasarela-btn pasarela-btn--secondary" to="/comercio/cobros">Ver cobros</Link>} />
    <section className="pasarela-panel" aria-label="Datos del comercio"><h2>Datos del comercio</h2>
      {typeof idComercio === 'number' && Number.isSafeInteger(idComercio) && idComercio > 0
        ? <Identificador titulo="ID del comercio" valor={String(idComercio)} />
        : <p role="alert" className="pasarela-error">No pudimos confirmar el ID del comercio. Actualiza la página.</p>}
    </section>
    <section aria-labelledby="descargas-integraciones-titulo">
      <h2 id="descargas-integraciones-titulo">Descargas para tu tienda</h2>
      <div className="pasarela-grid">
        <article className="pasarela-panel">
          <h3>React, Lovable y otras plataformas</h3>
          <p>Código y guía para que tu desarrollador conecte el checkout.</p>
          <a className="pasarela-btn" href="/descargas/integraciones/Kit_XPAY_Universal_v1.0.2.zip" download="Kit_XPAY_Universal_v1.0.2.zip">Descargar kit universal 1.0.2</a>
        </article>
        <article className="pasarela-panel">
          <h3>WooCommerce</h3>
          <p>Instala el plugin en WordPress o descarga el kit completo con la guía.</p>
          <div className="pasarela-actions">
            <a className="pasarela-btn" href="/descargas/integraciones/xpay-qr-1.0.0.zip" download="xpay-qr-1.0.0.zip">Descargar plugin WooCommerce 1.0.0</a>
            <a className="pasarela-btn pasarela-btn--secondary" href="/descargas/integraciones/Kit_XPAY_WooCommerce_v1.0.0.zip" download="Kit_XPAY_WooCommerce_v1.0.0.zip">Guía y kit completo de WooCommerce 1.0.0</a>
          </div>
        </article>
      </div>
    </section>
    <p className="pasarela-notice">Entrega estas credenciales sólo a tu desarrollador para configurarlas en el servidor de la tienda. No deben incluirse en React, JavaScript del navegador ni aplicaciones móviles.</p>
    {error && <p role="alert" className="pasarela-error">{error}</p>}{mensaje && <p role="status" className="pasarela-notice">{mensaje}</p>}
    {creacionIncierta && <section className="pasarela-panel"><h2>Confirma la integración creada</h2><p>Se perdió la respuesta. Actualiza la lista y revisa si la integración ya existe antes de crear otra. Las credenciales perdidas no pueden volver a mostrarse.</p>
      <button className="pasarela-btn pasarela-btn--secondary" type="button" onClick={lista.refresh}>Consultar integraciones</button></section>}
    {creada && <section className="pasarela-panel" aria-label="Credenciales de una sola visualización"><h2>Guarda las credenciales ahora</h2>
      <p>Se muestran una sola vez. Al salir de esta pantalla no podrás consultarlas de nuevo. Si las pierdes, revoca la integración y crea otra.</p>
      <Identificador titulo="ID de integración" valor={creada.idIntegracion} />
      <h3>API key · sólo servidor</h3><code className="pasarela-secret">{creada.apiKey}</code><CopiarTexto texto={creada.apiKey} label="Copiar API key" />
      <h3 style={{ marginTop: 20 }}>Secreto de callback · sólo servidor</h3><code className="pasarela-secret">{creada.webhookSecret}</code><CopiarTexto texto={creada.webhookSecret} label="Copiar secreto de callback" />
      <div className="pasarela-actions" style={{ marginTop: 20 }}><button type="button" className="pasarela-btn" onClick={() => setCreada(null)}>Ya las guardé, ocultar credenciales</button></div>
    </section>}
    <div className="pasarela-grid"><section className="pasarela-panel"><h2>Nueva integración</h2>
      {!!lista.data && !creada && !creacionIncierta && <form onSubmit={e => void crear(e)}>
        <label className="pasarela-field">Nombre<input required maxLength={100} value={nombre} disabled={busy} onChange={e => setNombre(e.target.value)} placeholder="Tienda web" /></label>
        <label className="pasarela-field">URL de la tienda<input type="url" required value={tienda} disabled={busy} onChange={e => setTienda(e.target.value)} placeholder="https://mitienda.com" /></label>
        <label className="pasarela-field">Ruta del callback<input required value={callback} disabled={busy} onChange={e => setCallback(e.target.value)} placeholder="/api/xpay/eventos" /><small>Tu servidor debe verificar la firma y responder al desafío de XPAY.</small></label>
        <label className="pasarela-field">Sede<select required value={sede || (sedes.data?.length === 1 ? String(sedes.data[0].idEstablecimiento) : '')} disabled={busy} onChange={e => setSede(e.target.value)}><option value="">Selecciona una sede</option>
          {sedes.data?.map(s => <option key={s.idEstablecimiento} value={s.idEstablecimiento}>{s.nombre}</option>)}</select></label>
        <button className="pasarela-btn" disabled={busy || !sedes.data?.length}>{busy ? 'Creando…' : 'Crear credenciales'}</button>
      </form>}
      {sedes.error && <p className="pasarela-error">{sedes.error}</p>}
    </section><section className="pasarela-panel"><h2>Integraciones de tu comercio</h2>
      <ul className="pasarela-list">{lista.data?.map(i => <li className="pasarela-order" key={i.idIntegracion}><div><strong>{i.nombre}</strong>
        <span className={`pasarela-badge ${i.estado === 'ACTIVE' ? 'pasarela-badge--paid' : 'pasarela-badge--pending'}`}>{i.estado === 'ACTIVE' ? 'Activa' : i.estado === 'REVOKED' ? 'Revocada' : 'Pendiente de verificación'}</span>
        <p>{i.tiendaOrigen}</p><small>{fmtDate(i.fechaCreacionUtc)}</small>
        <Identificador titulo="ID de integración" valor={i.idIntegracion} />
        {i.estado !== 'REVOKED' && <div className="pasarela-actions" style={{ marginTop: 12 }}><button type="button" className="pasarela-btn pasarela-btn--secondary" disabled={busy} onClick={() => void verificar(i.idIntegracion)}>Verificar callback</button>
          <button type="button" className="pasarela-btn pasarela-btn--danger" disabled={busy} onClick={() => setRevocar(i.idIntegracion)}>Revocar</button></div>}</div></li>)}</ul>
      {lista.data?.length === 0 && <p>No hay integraciones creadas.</p>}
      <ActualizarCobro loading={lista.loading} error={lista.error} onActualizar={lista.refresh} />
    </section></div>
    {revocar && <section className="pasarela-panel" role="alertdialog" aria-label="Confirmar revocación"><h2>¿Revocar esta integración?</h2><p>Su API key dejará de funcionar para crear nuevos cobros.</p>
      <div className="pasarela-actions"><button type="button" className="pasarela-btn pasarela-btn--danger" disabled={busy} onClick={() => void confirmarRevocacion()}>Confirmar revocación</button>
        <button type="button" className="pasarela-btn pasarela-btn--secondary" disabled={busy} onClick={() => setRevocar(null)}>Conservar integración</button></div></section>}
  </div>;
}
