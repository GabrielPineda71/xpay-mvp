import { useState, type FormEvent } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { useAuth, type AuthUser } from '../../auth/AuthContext.tsx';
import { listarCobros, listarEstablecimientos, type FiltrosCobros } from '../../api/pasarela.ts';
import { useConsultaPasarela } from '../../hooks/useConsultaPasarela.ts';
import { fechaBogota } from '../../utils/pasarela.ts';
import { fmtDate, fmtMoney } from '../../utils.ts';
import { ActualizarCobro, EstadoCobro, PasarelaEncabezado } from '../../components/comercio/PasarelaUi.tsx';
import { PasarelaResumen } from '../../components/comercio/PasarelaResumen.tsx';
import { CobroDetalle } from '../../components/comercio/CobroDetalle.tsx';

export function CobrosPage() {
  const { user } = useAuth();
  if (!user) return null;
  return <CobrosSesion key={`${user.idUsuario}:${user.idPersona}:${user.token}`} user={user} />;
}
function CobrosSesion({ user }: { user: AuthUser }) {
  const actor = `${user.idUsuario}:${user.idPersona}`;
  const [params] = useSearchParams();
  const referenciaInicial = params.get('referenciaPedido')?.trim().slice(0,80) ?? '';
  const sedeParam = params.get('idEstablecimiento') ?? '';
  const sedeInicial = /^[1-9]\d*$/.test(sedeParam) && Number.isSafeInteger(Number(sedeParam)) ? sedeParam : '';
  const fechaInicial = referenciaInicial ? '' : fechaBogota();
  const [desde, setDesde] = useState(fechaInicial);
  const [hasta, setHasta] = useState(fechaInicial);
  const [estado, setEstado] = useState('');
  const [pedido, setPedido] = useState(referenciaInicial);
  const [canal, setCanal] = useState('');
  const [sede, setSede] = useState(sedeInicial);
  const [filtros, setFiltros] = useState<FiltrosCobros>({ pagina: 1, tamano: 12, desde, hasta, ...(referenciaInicial ? { referenciaPedido: referenciaInicial } : {}), ...(sedeInicial ? { idEstablecimiento: Number(sedeInicial) } : {}) });
  const [detalle, setDetalle] = useState<{ actor: string; id: string } | null>(null);
  const cobros = useConsultaPasarela(`${actor}:cobros:${JSON.stringify(filtros)}`, () => listarCobros(filtros), { enabled: !!user, poll: true });
  const sedes = useConsultaPasarela(`${actor}:filtro-sedes`, listarEstablecimientos, { enabled: !!cobros.data });
  function filtrar(e: FormEvent) {
    e.preventDefault();
    if (desde && hasta && desde > hasta) return;
    setFiltros({ pagina: 1, tamano: 12, desde, hasta, estado, referenciaPedido: pedido.trim(), canal,
      ...(sede ? { idEstablecimiento: Number(sede) } : {}) }); setDetalle(null);
  }
  const pagina = filtros.pagina ?? 1;
  const totalPaginas = Math.max(1, Math.ceil((cobros.data?.total ?? 0) / (filtros.tamano ?? 12)));
  return <div className="pasarela">
    <PasarelaEncabezado titulo="Mis cobros" descripcion="Ventas confirmadas y pedidos por pagar, en un solo lugar."
      acciones={<Link className="pasarela-btn pasarela-btn--secondary" to="/comercio/cobrar">Nuevo cobro</Link>} />
    <form className="pasarela-panel pasarela-filters" onSubmit={filtrar} aria-label="Filtros de cobros">
      <label className="pasarela-field">Desde<input type="date" value={desde} onChange={e => setDesde(e.target.value)} /></label>
      <label className="pasarela-field">Hasta<input type="date" min={desde} value={hasta} onChange={e => setHasta(e.target.value)} /></label>
      <label className="pasarela-field">Estado<select value={estado} onChange={e => setEstado(e.target.value)}><option value="">Todos</option>
        <option value="PENDING">Esperando pago</option><option value="PAID">Pago confirmado</option><option value="EXPIRED">Vencido</option>
        <option value="REVIEW">En revisión</option><option value="CREATING">Preparando QR</option><option value="GENERATION_UNCERTAIN">Confirmando generación</option><option value="CANCELLED">Cancelado</option></select></label>
      <label className="pasarela-field">Pedido<input value={pedido} maxLength={100} onChange={e => setPedido(e.target.value)} placeholder="Referencia" /></label>
      <label className="pasarela-field">Canal<select value={canal} onChange={e => setCanal(e.target.value)}><option value="">Todos</option><option value="POS">Mostrador</option><option value="API">Tienda web / API</option></select></label>
      <label className="pasarela-field">Sede<select value={sede} onChange={e => setSede(e.target.value)}><option value="">Todas mis sedes</option>
        {sedes.data?.map(s => <option key={s.idEstablecimiento} value={s.idEstablecimiento}>{s.nombre}</option>)}</select></label>
      <button className="pasarela-btn" disabled={!!desde && !!hasta && desde > hasta}>Filtrar</button>
    </form>
    <PasarelaResumen filtros={{ desde: filtros.desde, hasta: filtros.hasta }} />
    <section className="pasarela-panel" aria-label="Lista de cobros"><h2>Pedidos con QR bancario</h2>
      <ul className="pasarela-list">{cobros.data?.items.map(c => <li key={c.idPublico} className="pasarela-order"><div>
        <strong>{c.referenciaPedido} · {fmtMoney(c.monto)}</strong><EstadoCobro estado={c.estado} />
        <div className="pasarela-order-meta"><span>{c.canal === 'API' ? 'Tienda web / API' : c.canal === 'POS' ? 'Mostrador' : 'Banco / Bre-B'}</span>
          {c.nombreEstablecimiento && <span>{c.nombreEstablecimiento}</span>}<span>{fmtDate(c.creadoUtc)}</span></div></div>
        <button className="pasarela-btn pasarela-btn--secondary" onClick={() => setDetalle({ actor, id: c.idPublico })}>Ver detalle</button></li>)}</ul>
      {!cobros.loading && cobros.data?.items.length === 0 && <p className="pasarela-empty">No hay cobros con estos filtros.</p>}
      <ActualizarCobro loading={cobros.loading} error={cobros.error} actualizado={cobros.actualizado} onActualizar={cobros.refresh} />
      {!!cobros.data?.total && <div className="pasarela-pagination"><button type="button" className="pasarela-btn pasarela-btn--secondary" disabled={pagina <= 1 || cobros.loading} onClick={() => setFiltros(f => ({ ...f, pagina: pagina - 1 }))}>Anterior</button>
        <span>{pagina} de {totalPaginas}</span><button type="button" className="pasarela-btn pasarela-btn--secondary" disabled={pagina >= totalPaginas || cobros.loading} onClick={() => setFiltros(f => ({ ...f, pagina: pagina + 1 }))}>Siguiente</button></div>}
    </section>
    {detalle?.actor === actor && <CobroDetalle key={`${actor}:${detalle.id}`} actor={actor} id={detalle.id} />}
    <p><Link to="/mi-comercio">Ver ventas XPAY, disponibilidad y retiros</Link></p>
  </div>;
}
