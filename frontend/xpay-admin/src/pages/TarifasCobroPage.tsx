import { useEffect, useRef, useState, type FormEvent } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { ApiError, get, HttpUncertainError } from '../api/client.ts';
import { useAuth } from '../auth/AuthContext.tsx';
import { consultarTarifasCobro, guardarTarifaCobro, simularTarifaCobro,
  type DatosTarifaCobro, type GuardarTarifaCobro, type ModoIvaCobro, type SimulacionTarifaCobro,
  type TipoTarifaCobro, type VersionTarifaCobro, type VistaTarifasCobro } from '../api/tarifasCobro.ts';
import { fmtDate, fmtMoney } from '../utils.ts';
import './TarifasCobroPage.css';

interface Comercio { idComercioAliado: number; nombreComercial: string; }
interface Formulario { tipoTarifa: TipoTarifaCobro; valorFijo: string; porcentaje: string; modoIva: ModoIvaCobro; porcentajeIva: string; }
const vacio = (): Formulario => ({ tipoTarifa: 'FIJO', valorFijo: '', porcentaje: '', modoIva: 'SIN_IVA', porcentajeIva: '' });
function formulario(v: VersionTarifaCobro | null): Formulario {
  return v ? { tipoTarifa: v.tipoTarifa, valorFijo: String(v.valorFijo), porcentaje: String(v.porcentaje),
    modoIva: v.modoIva, porcentajeIva: String(v.porcentajeIva) } : vacio();
}
function decimal(text: string, escala: number, maximo: number): number {
  const normal = text.trim().replace(',', '.');
  if (!new RegExp(`^\\d+(?:\\.\\d{1,${escala}})?$`).test(normal)) throw new Error('Revisa los valores. Usa hasta 2 decimales en pesos y 4 en porcentajes.');
  const valor = Number(normal);
  if (!Number.isFinite(valor) || valor < 0 || valor > maximo) throw new Error('Revisa los valores. Los porcentajes deben estar entre 0 y 100.');
  const [entero, fraccion = ''] = normal.split('.');
  const enteroCanonico = entero.replace(/^0+(?=\d)/, '');
  const fraccionCanonica = fraccion.padEnd(escala, '0');
  const unidadesMenores = BigInt(enteroCanonico + fraccionCanonica);
  if (unidadesMenores > BigInt(Number.MAX_SAFE_INTEGER) || valor.toFixed(escala) !== `${enteroCanonico}.${fraccionCanonica}`)
    throw new Error('El valor excede el rango que puede registrar esta pantalla con sus decimales.');
  return valor;
}
function datos(f: Formulario): DatosTarifaCobro {
  return { tipoTarifa: f.tipoTarifa, valorFijo: f.tipoTarifa === 'PORCENTAJE' ? 0 : decimal(f.valorFijo, 2, 9999999999999999.99),
    porcentaje: f.tipoTarifa === 'FIJO' ? 0 : decimal(f.porcentaje, 4, 100), modoIva: f.modoIva,
    porcentajeIva: f.modoIva === 'SIN_IVA' ? 0 : decimal(f.porcentajeIva, 4, 100) };
}
const versionValida = (v: VersionTarifaCobro | null) => v === null || (Number.isSafeInteger(v.idVersion) && v.idVersion > 0
  && ['FIJO', 'PORCENTAJE', 'MIXTO'].includes(v.tipoTarifa) && ['SIN_IVA', 'ADICIONAL', 'INCLUIDO'].includes(v.modoIva));
function comprobarVista(v: VistaTarifasCobro, id: number | null): VistaTarifasCobro {
  if (!v || !versionValida(v.general) || !versionValida(v.propia) || !versionValida(v.efectiva)
    || (v.versionScope !== null && (!Number.isSafeInteger(v.versionScope) || v.versionScope <= 0))
    || (v.general !== null && v.general.idComercioAliado !== null)
    || (v.propia !== null && v.propia.idComercioAliado !== id)
    || (v.efectiva !== null && v.efectiva.idComercioAliado !== null && v.efectiva.idComercioAliado !== id))
    throw new Error('La respuesta no corresponde a la tarifa seleccionada. Consulta de nuevo antes de guardar.');
  return v;
}
function DescripcionTarifa({ tarifa }: { tarifa: VersionTarifaCobro | null }) {
  if (!tarifa) return <span>Sin configurar</span>;
  return <span>{tarifa.tipoTarifa !== 'PORCENTAJE' && fmtMoney(tarifa.valorFijo)}
    {tarifa.tipoTarifa === 'MIXTO' && ' + '}{tarifa.tipoTarifa !== 'FIJO' && `${tarifa.porcentaje}%`}
    {tarifa.modoIva === 'SIN_IVA' ? ' · Sin IVA' : ` · IVA ${tarifa.porcentajeIva}% ${tarifa.modoIva === 'INCLUIDO' ? 'incluido' : 'adicional'}`}</span>;
}
export function TarifasCobroPage() {
  const { user } = useAuth();
  const permitido = !!user && !user.roles.includes('CONSULTA_CONTABLE_XPAY') && user.roles.some(r => r === 'ADMIN_XPAY' || r === 'SUPERUSUARIO');
  if (!permitido) return <p role="alert">Sólo los administradores de XPAY pueden configurar las tarifas de cobro.</p>;
  return <TarifasPermitidas key={`${user.idUsuario}:${user.idPersona}:${user.token}`} />;
}
function TarifasPermitidas() {
  const [params, setParams] = useSearchParams();
  const solicitado = params.get('idComercioAliado') ?? '';
  const [comercios, setComercios] = useState<Comercio[]>([]);
  const [cargando, setCargando] = useState(true);
  const [error, setError] = useState('');
  const [escribiendo, setEscribiendo] = useState(false);
  useEffect(() => {
    let actual = true;
    get<{ success: boolean; data: Comercio[] }>('/api/comercios-aliados/admin').then(r => {
      if (!r.success || !Array.isArray(r.data)) throw new Error('No pudimos consultar los comercios.');
      if (actual) setComercios(r.data);
    }).catch(() => { if (actual) setError('No pudimos consultar los comercios. Puedes revisar la tarifa general.'); })
      .finally(() => { if (actual) setCargando(false); });
    return () => { actual = false; };
  }, []);
  const conocido = solicitado === '' || (/^[1-9]\d*$/.test(solicitado) && Number.isSafeInteger(Number(solicitado)) && comercios.some(c => c.idComercioAliado === Number(solicitado)));
  const listo = solicitado === '' || (!cargando && conocido);
  const id = solicitado === '' ? null : Number(solicitado);
  return <div className="tarifas-cobro">
    <header><h1>Tarifas de cobro</h1><p>Comisión por pago QR bancario: mostrador, WooCommerce y otras integraciones.</p></header>
    <section className="tarifas-card"><label className="tarifas-field">Configurar tarifa
      <select value={conocido ? solicitado : ''} disabled={escribiendo || cargando} onChange={e => {
        setEscribiendo(false); setParams(e.target.value ? { idComercioAliado: e.target.value } : {});
      }}><option value="">General XPAY</option>{comercios.map(c => <option key={c.idComercioAliado} value={c.idComercioAliado}>#{c.idComercioAliado} — {c.nombreComercial}</option>)}</select>
    </label>{error && <p role="status">{error}</p>}{!cargando && !conocido && <p role="alert">Selecciona un comercio válido para consultar su tarifa.</p>}</section>
    {listo && <TarifaEditor key={solicitado || 'general'} id={id} onEscribiendo={setEscribiendo} />}
    {solicitado && <p><Link to="/admin/comercios-aliados">Volver a comercios aliados</Link></p>}
  </div>;
}
function TarifaEditor({ id, onEscribiendo }: { id: number | null; onEscribiendo: (v: boolean) => void }) {
  const [vista, setVista] = useState<VistaTarifasCobro | null>(null);
  const [form, setForm] = useState<Formulario>(vacio);
  const [heredar, setHeredar] = useState(id !== null);
  const [cargando, setCargando] = useState(true);
  const [ocupado, setOcupado] = useState(false);
  const [incierto, setIncierto] = useState(false);
  const [mensaje, setMensaje] = useState('');
  const [error, setError] = useState('');
  const [monto, setMonto] = useState('');
  const [preview, setPreview] = useState<SimulacionTarifaCobro | null>(null);
  const [simulando, setSimulando] = useState(false);
  const actual = useRef(true), secuencia = useRef(0), secuenciaPreview = useRef(0), guardando = useRef(false);
  function aplicar(v: VistaTarifasCobro) {
    comprobarVista(v, id); setVista(v);
    const propia = id === null ? v.general : v.propia;
    setHeredar(id !== null && (!propia || propia.heredarGeneral));
    setForm(formulario(propia?.heredarGeneral ? v.general : propia));
  }
  async function cargar() {
    const seq = ++secuencia.current; ++secuenciaPreview.current; setCargando(true); setPreview(null); setError('');
    try { const v = await consultarTarifasCobro(id); if (actual.current && seq === secuencia.current) { aplicar(v); setIncierto(false); } }
    catch (e) { if (actual.current && seq === secuencia.current) { setVista(null); setError(e instanceof Error ? e.message : 'No pudimos consultar la tarifa.'); } }
    finally { if (actual.current && seq === secuencia.current) setCargando(false); }
  }
  useEffect(() => {
    actual.current = true; void cargar();
    return () => { actual.current = false; ++secuencia.current; ++secuenciaPreview.current; onEscribiendo(false); };
    // Cada editor pertenece a un scope y sesión inmutables.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
  function cambiar(cambios: Partial<Formulario>) { ++secuenciaPreview.current; setSimulando(false); setForm(f => ({ ...f, ...cambios })); setPreview(null); setError(''); setMensaje(''); }
  function request(): GuardarTarifaCobro {
    if (!vista) throw new Error('Consulta la tarifa antes de guardar.');
    if (heredar && id !== null) {
      if (!vista.general) throw new Error('Configura primero la tarifa general de XPAY.');
      return { versionEsperada: vista.versionScope, heredarGeneral: true, tipoTarifa: 'FIJO', valorFijo: 0, porcentaje: 0, modoIva: 'SIN_IVA', porcentajeIva: 0 };
    }
    const value = datos(form);
    if (value.modoIva !== 'SIN_IVA' && value.porcentajeIva <= 0) throw new Error('Indica una tarifa de IVA mayor que cero o elige Sin IVA.');
    return { ...value, versionEsperada: vista.versionScope, heredarGeneral: false };
  }
  async function guardar(e: FormEvent) {
    e.preventDefault();
    if (guardando.current || incierto || !vista || cargando) return;
    let body: GuardarTarifaCobro;
    try { body = request(); } catch (err) { setError(err instanceof Error ? err.message : 'Revisa los valores.'); return; }
    guardando.current = true; setOcupado(true); onEscribiendo(true); ++secuenciaPreview.current; setPreview(null); setSimulando(false); setError(''); setMensaje('');
    const seq = secuencia.current;
    try {
      const resultado = await guardarTarifaCobro(id, body);
      if (actual.current && seq === secuencia.current) {
        try { aplicar(resultado); setMensaje('Tarifa guardada. Se aplicará a nuevos cobros.'); }
        catch { setIncierto(true); setError('No pudimos confirmar la tarifa guardada. Consúltala antes de volver a editar.'); }
      }
    } catch (err) {
      if (actual.current && seq === secuencia.current) {
        const consultar = err instanceof HttpUncertainError || (err instanceof ApiError && (err.status === 409 || err.status === 408 || err.status >= 500));
        setIncierto(consultar); setError(consultar ? 'No pudimos confirmar la tarifa guardada. Consúltala antes de volver a editar.' : err instanceof Error ? err.message : 'No pudimos guardar la tarifa.');
      }
    } finally { guardando.current = false; if (actual.current && seq === secuencia.current) { setOcupado(false); onEscribiendo(false); } }
  }
  async function simular() {
    if (ocupado || incierto || !vista || cargando) return;
    let body: GuardarTarifaCobro, valor: number;
    try { body = request(); valor = decimal(monto, 2, 9999999999999999.99); if (valor <= 0) throw new Error('Ingresa un valor de venta mayor que cero.'); }
    catch (err) { setError(err instanceof Error ? err.message : 'Revisa los valores.'); return; }
    const seq = ++secuenciaPreview.current; setSimulando(true); setPreview(null); setError('');
    try { const r = await simularTarifaCobro(id, body, valor);
      if (actual.current && seq === secuenciaPreview.current) {
        const valores = [r.montoBruto, r.comision, r.valorIva, r.totalDescuento, r.neto];
        const centavos = valores.map(n => Math.round(n * 100));
        if (!valores.every((n, i) => Number.isFinite(n) && n >= 0 && Number.isSafeInteger(centavos[i]) && Math.abs(n * 100 - centavos[i]) < 0.000001)
          || r.montoBruto !== valor || r.neto <= 0 || centavos[1] + centavos[2] !== centavos[3] || centavos[0] - centavos[3] !== centavos[4])
          throw new Error('No pudimos confirmar la simulación.');
        setPreview(r);
      }
    } catch (err) { if (actual.current && seq === secuenciaPreview.current) setError(err instanceof Error ? err.message : 'No pudimos simular.'); }
    finally { if (actual.current && seq === secuenciaPreview.current) setSimulando(false); }
  }
  const bloqueado = ocupado || incierto || cargando || !vista;
  return <section className="tarifas-card" aria-label="Tarifa del alcance seleccionado">
    <div className="tarifas-title"><h2>{id === null ? 'Tarifa general' : 'Tarifa del comercio'}</h2>
      <button type="button" disabled={ocupado || cargando} onClick={() => { setMensaje(''); void cargar(); }}>{cargando ? 'Consultando…' : incierto ? 'Consultar tarifa guardada' : 'Actualizar tarifa'}</button></div>
    {vista && <div className="tarifas-vigente"><strong>Tarifa vigente: </strong><DescripcionTarifa tarifa={vista.efectiva} />
      {vista.efectiva && <small>Desde {fmtDate(vista.efectiva.vigenteDesdeUtc)} · {vista.efectiva.idComercioAliado === null ? 'General XPAY' : 'Propia del comercio'}</small>}
      {!vista.efectiva && <small>Configura una tarifa antes de generar nuevos cobros.</small>}</div>}
    {error && <p role="alert" className="tarifas-error">{error}</p>}{mensaje && <p role="status" className="tarifas-success">{mensaje}</p>}
    <form onSubmit={guardar} noValidate>
      <fieldset disabled={bloqueado}>
        {id !== null && <label className="tarifas-check"><input type="checkbox" checked={heredar} onChange={e => {
          ++secuenciaPreview.current; setSimulando(false); setHeredar(e.target.checked); setPreview(null); setError(''); setMensaje('');
        }} />Usar la tarifa general de XPAY</label>}
        {heredar && id !== null ? <p>Se aplicará la tarifa general vigente a los nuevos cobros de este comercio.</p> : <div className="tarifas-grid">
          <label className="tarifas-field">Tipo de cobro<select value={form.tipoTarifa} onChange={e => cambiar({ tipoTarifa: e.target.value as TipoTarifaCobro })}>
            <option value="FIJO">Valor fijo por transacción</option><option value="PORCENTAJE">Porcentaje del valor cobrado</option><option value="MIXTO">Porcentaje + valor fijo</option></select></label>
          {form.tipoTarifa !== 'PORCENTAJE' && <label className="tarifas-field">Valor fijo (COP)<input inputMode="decimal" value={form.valorFijo} onChange={e => cambiar({ valorFijo: e.target.value })} placeholder="Ej. 500" /></label>}
          {form.tipoTarifa !== 'FIJO' && <label className="tarifas-field">Porcentaje de comisión (%)<input inputMode="decimal" value={form.porcentaje} onChange={e => cambiar({ porcentaje: e.target.value })} placeholder="Ej. 1,5" /></label>}
          <label className="tarifas-field">IVA de la comisión<select value={form.modoIva} onChange={e => cambiar({ modoIva: e.target.value as ModoIvaCobro })}>
            <option value="SIN_IVA">Sin IVA</option><option value="ADICIONAL">Sumar IVA a la comisión</option><option value="INCLUIDO">La comisión ya incluye IVA</option></select></label>
          {form.modoIva !== 'SIN_IVA' && <label className="tarifas-field">Tarifa de IVA (%)<input inputMode="decimal" value={form.porcentajeIva} onChange={e => cambiar({ porcentajeIva: e.target.value })} placeholder="Indica la tarifa" /></label>}
        </div>}
        <p className="tarifas-help">El IVA se calcula sobre la comisión de XPAY. Al confirmarse el pago, la Wallet recibe el valor de la venta menos comisión e IVA.</p>
        <button type="submit">{ocupado ? 'Guardando…' : 'Guardar tarifa'}</button>
      </fieldset>
    </form>
    <section className="tarifas-preview" aria-label="Simulación de tarifa"><h3>Probar el cálculo</h3>
      <div className="tarifas-preview-controls"><label className="tarifas-field">Valor de venta (COP)<input disabled={bloqueado} inputMode="decimal" value={monto} onChange={e => {
        ++secuenciaPreview.current; setSimulando(false); setMonto(e.target.value); setPreview(null);
      }} /></label><button type="button" disabled={bloqueado || simulando} onClick={() => void simular()}>{simulando ? 'Calculando…' : 'Calcular neto'}</button></div>
      {preview && <dl className="tarifas-totales"><div><dt>Valor cobrado al cliente</dt><dd>{fmtMoney(preview.montoBruto)}</dd></div>
        <div><dt>Comisión XPAY</dt><dd>{fmtMoney(preview.comision)}</dd></div><div><dt>IVA de la comisión</dt><dd>{fmtMoney(preview.valorIva)}</dd></div>
        <div><dt>Total a descontar</dt><dd>{fmtMoney(preview.totalDescuento)}</dd></div><div className="tarifas-neto"><dt>Neto para la Wallet</dt><dd>{fmtMoney(preview.neto)}</dd></div></dl>}
      <small>La simulación no guarda la tarifa ni realiza cobros.</small>
    </section>
  </section>;
}
