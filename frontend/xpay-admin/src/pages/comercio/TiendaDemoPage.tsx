import { useEffect, useRef, useState } from 'react';
import { Link, useNavigate, useParams } from 'react-router-dom';
import { useAuth, type AuthUser } from '../../auth/AuthContext.tsx';
import { consultarConfigTiendaDemo, consultarPedidoActualTiendaDemo, consultarIntentoTiendaDemo, consultarPedidoTiendaDemo, crearPedidoTiendaDemo,
  type TiendaDemoConfig, type TiendaDemoPedido } from '../../api/tiendaDemo.ts';
import { comprobarActorTiendaDemo, claveIntentoTiendaDemo, leerIntentoTiendaDemo, prepararIntentoTiendaDemo, vincularPedidoTiendaDemo, type IntentoTiendaDemo } from '../../utils/tiendaDemoIntento.ts';
import { useConsultaPasarela } from '../../hooks/useConsultaPasarela.ts';
import { GUID_COBRO, mensajePasarela } from '../../utils/pasarela.ts';
import { fmtDate, fmtMoney } from '../../utils.ts';
import { ActualizarCobro, PasarelaEncabezado, QrBancario } from '../../components/comercio/PasarelaUi.tsx';
import './TiendaDemoPage.css';

export function TiendaDemoPage() {
  const { user } = useAuth();
  if (!user || !user.roles.includes('COMERCIO') || user.roles.includes('CONSULTA_CONTABLE_XPAY')) return <p>La tienda demo no está disponible para esta sesión.</p>;
  return <TiendaDemoSesion key={`${user.idUsuario}:${user.token}`} user={user} />;
}
function coincide(p: TiendaDemoPedido, c: TiendaDemoConfig): TiendaDemoPedido {
  if (p.idEstablecimiento !== c.idEstablecimiento || p.monto !== c.monto) throw new Error('El pedido requiere revisión de XPAY. Conservamos la misma solicitud.');
  return p;
}
function TiendaDemoSesion({ user }: { user: AuthUser }) {
  const { id } = useParams<{ id: string }>();
  const navigate = useNavigate();
  const actor = `${user.idUsuario}:${user.token}`;
  const [registro, setRegistro] = useState<IntentoTiendaDemo|null>(null);
  const [listo, setListo] = useState(false);
  const [errorLocal, setErrorLocal] = useState('');
  const [errorCreacion, setErrorCreacion] = useState('');
  const [ocupado, setOcupado] = useState(false);
  const [nuevoPedido, setNuevoPedido] = useState<TiendaDemoPedido|null>(null);
  const enCurso = useRef(false), activo = useRef(true);
  const config = useConsultaPasarela(`${actor}:demo-config`, () => consultarConfigTiendaDemo(user));
  const invalido = !!id && !GUID_COBRO.test(id);
  useEffect(() => { activo.current = true;return () => { activo.current = false; }; }, []);
  useEffect(() => {
    const leer = () => { try { setRegistro(leerIntentoTiendaDemo(user));setListo(true);setErrorLocal(''); } catch (e) { setListo(false);setErrorLocal(mensajePasarela(e)); } };
    leer();const storage = (e: StorageEvent) => { if (e.key === null || e.key === claveIntentoTiendaDemo(user.idUsuario)) leer(); };
    window.addEventListener('storage', storage);return () => window.removeEventListener('storage', storage);
  }, [user]);
  const pedidoId = registro?.pedido ?? (!registro?.intento && !invalido ? id : undefined);
  const identidad = `${actor}:demo-pedido:${pedidoId ?? registro?.intento ?? 'actual'}`;
  const consulta = useConsultaPasarela<TiendaDemoPedido|null>(identidad, async () => {
    comprobarActorTiendaDemo(user);
    const c = config.data!;
    if (registro && (registro.idEstablecimiento !== c.idEstablecimiento || registro.monto !== c.monto)) throw new Error('Tu pedido pendiente requiere revisión de XPAY. No crees otro.');
    const p = pedidoId ? await consultarPedidoTiendaDemo(user, pedidoId) : registro?.intento ? await consultarIntentoTiendaDemo(user, registro.intento) : await consultarPedidoActualTiendaDemo(user);
    comprobarActorTiendaDemo(user);
    return p ? coincide(p, c) : null;
  }, { enabled: listo && !errorLocal && !!config.data && !invalido && !ocupado, poll: true, terminado: p => p?.estado === 'PAID' && p.completado === true });
  const pedido = consulta.data ?? (nuevoPedido?.id === pedidoId ? nuevoPedido : null);
  const completo = pedido?.estado === 'PAID' && pedido.completado;
  useEffect(() => {
    if (!pedido || !config.data) return;
    try {
      comprobarActorTiendaDemo(user);coincide(pedido, config.data);
      if (registro?.pedido !== pedido.id) setRegistro(vincularPedidoTiendaDemo(user, config.data, pedido.id, registro?.intento));
      if (id !== pedido.id) navigate(`/comercio/tienda-demo/pedido/${pedido.id}`, { replace: true });
    } catch (e) { setErrorLocal(mensajePasarela(e)); }
  }, [pedido, config.data, registro, id, navigate, user]);
  async function comprar() {
    if (enCurso.current || ocupado || !listo || errorLocal || registro || pedido || !config.data?.puedeCrear || config.loading || config.error || consulta.loading || consulta.error || consulta.actualizado === null) return;
    enCurso.current = true;setOcupado(true);setErrorCreacion('');
    let enviado = false;
    try {
      comprobarActorTiendaDemo(user);
      const { registro: pendiente, nuevo } = await prepararIntentoTiendaDemo(user, config.data);
      if (!activo.current) return;
      setRegistro(pendiente);
      if (!nuevo) return;
      enviado = true;
      const resultado = coincide(await crearPedidoTiendaDemo(user, pendiente.intento!), config.data);
      comprobarActorTiendaDemo(user);if (!activo.current) return;
      setRegistro(vincularPedidoTiendaDemo(user, config.data, resultado.id, pendiente.intento));setNuevoPedido(resultado);
      navigate(`/comercio/tienda-demo/pedido/${resultado.id}`, { replace: true });
    } catch (e) {
      if (activo.current) { try { comprobarActorTiendaDemo(user);setErrorCreacion(enviado ? 'No pudimos confirmar la respuesta. Conservamos tu pedido y consultaremos su estado.' : mensajePasarela(e));setRegistro(leerIntentoTiendaDemo(user)); } catch { /* No adoptar respuestas de otra sesión. */ } }
    } finally {
      enCurso.current = false;if (activo.current) { setOcupado(false);config.refresh(); }
    }
  }
  const qrVigente = pedido?.estado === 'PENDING' && !!pedido.qrData && !!pedido.venceUtc && Date.parse(pedido.venceUtc) > Date.now() && !consulta.error && !config.error && consulta.enLinea;
  const puedeComprar = !registro && !pedido && !!config.data?.puedeCrear && listo && !errorLocal && !ocupado && !config.loading && !config.error && !consulta.loading && !consulta.error && consulta.actualizado !== null;
  return <div className="pasarela tienda-demo">
    <PasarelaEncabezado titulo="Tienda demo XPAY" descripcion="Prueba privada · pago real desde tu banco."
      acciones={<Link className="pasarela-btn pasarela-btn--secondary" to="/comercio/cobros">Ver mis cobros</Link>} />
    {invalido ? <p className="pasarela-error" role="alert">Este pedido no es válido.</p> : <>
      {!config.data && <section className="pasarela-panel"><h2>Tu tienda demo</h2><ActualizarCobro loading={config.loading} error={config.error} onActualizar={config.refresh} /></section>}
      {errorLocal && <p role="alert" className="pasarela-error">{errorLocal}</p>}
      {config.data && config.error && <ActualizarCobro loading={config.loading} error={config.error} onActualizar={config.refresh} />}
      {config.data && <>
        <p className="tienda-demo-comercio"><strong>{config.data.comercio}</strong><span>{config.data.nombreEstablecimiento}</span></p>
        {errorCreacion && !completo && <p role="status" className="pasarela-notice">{errorCreacion}</p>}
        {pedido ? <section className="pasarela-panel" aria-label="Pedido de demostración" aria-live="polite">
          <p className="tienda-demo-eyebrow">{completo ? 'COMPRA CONFIRMADA' : 'TU PEDIDO'}</p>
          <h2>{completo ? 'Tu compra está confirmada' : pedido.estado === 'PAID' ? 'Pago recibido' : pedido.estado === 'CREATING' ? 'Preparando tu pago' : pedido.estado === 'PENDING' ? 'Paga desde tu banco' : 'Revisemos tu pedido'}</h2>
          <p>{pedido.producto}</p><p className="pasarela-amount">{fmtMoney(pedido.monto)}</p>
          <p className="tienda-demo-referencia">Pedido {pedido.referencia}</p>
          {completo ? <div className="pasarela-notice">El pago fue confirmado y tu pedido quedó completado. No vuelvas a pagarlo.</div>
            : pedido.estado === 'PAID' ? <p className="pasarela-notice">Estamos finalizando tu pedido. Tu pago ya está confirmado.</p>
              : pedido.estado === 'CREATING' ? <p className="pasarela-notice">Estamos preparando el QR de tu mismo pedido.</p>
                : pedido.estado === 'REVIEW' ? <p className="pasarela-notice pasarela-notice--warn">Tu pedido requiere revisión. Si ya pagaste, conserva el comprobante y no repitas el pago.</p>
                  : pedido.estado === 'CANCELLED' ? <p className="pasarela-notice">Este pedido está cancelado. No lo pagues.</p>
                    : !pedido.venceUtc || Date.parse(pedido.venceUtc) <= Date.now() || pedido.estado === 'EXPIRED' ? <p className="pasarela-notice pasarela-notice--warn">El QR venció. No lo pagues; consulta su estado si ya enviaste el dinero.</p>
                      : <p className="pasarela-notice">Esperando la confirmación del banco. Si ya pagaste, no vuelvas a hacerlo.</p>}
          {qrVigente && <><QrBancario contenido={pedido.qrData!} nombre="QR bancario de tu pedido demo" archivo="xpay-pedido-demo.png" />
            <p className="tienda-demo-instruccion">Escanea desde tu banco o descarga el QR si pagas desde este mismo celular.</p><small>Válido hasta {fmtDate(pedido.venceUtc!)}. Verifica el valor antes de confirmar.</small></>}
          {!completo && <ActualizarCobro loading={consulta.loading} error={consulta.error} actualizado={consulta.actualizado} onActualizar={consulta.refresh} />}
          {completo && <Link className="pasarela-btn" to="/comercio/cobros">Ver el pago en mis cobros</Link>}
        </section> : registro ? <section className="pasarela-panel" aria-live="polite"><h2>Retomemos tu pedido</h2><p>Conservamos la misma solicitud. Seguiremos consultando su resultado sin crear otra compra.</p>
          <ActualizarCobro loading={consulta.loading || ocupado} error={consulta.error} actualizado={consulta.actualizado} onActualizar={consulta.refresh} /></section>
          : <section className="pasarela-panel"><p className="tienda-demo-eyebrow">COMPRA DE DEMOSTRACIÓN</p><h2>{config.data.producto}</h2><p className="pasarela-amount">{fmtMoney(config.data.monto)}</p>
            <p>El pedido se confirma automáticamente cuando XPAY registra el pago.</p>
            <button className="pasarela-btn tienda-demo-comprar" type="button" disabled={!puedeComprar} onClick={() => void comprar()}>{ocupado ? 'Preparando tu pedido…' : 'Comprar con XPAY'}</button>
            {!config.data.puedeCrear && <p className="pasarela-notice">La creación de nuevos pedidos está pausada.</p>}
            <ActualizarCobro loading={consulta.loading} error={consulta.error} onActualizar={consulta.refresh} />
          </section>}
      </>}
    </>}
  </div>;
}
