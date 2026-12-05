import { useEffect, useRef, useState } from 'react';
import { Link, useSearchParams } from 'react-router-dom';
import { get, getBlob, post, postForm, put, HttpUncertainError } from '../api/client.ts';
import { useAuth } from '../auth/AuthContext.tsx';
import { fmtMoney } from '../utils.ts';

interface Parametro {
  idParametro:         number;
  idComercioAliado:    number | null;
  diasFaltantes:       number;
  porcentajeDescuento: number;
  aplicaIva:           boolean;
  porcentajeIva:       number;
  estado:              string;
}

interface ComercioAliadoOption {
  idComercioAliado: number;
  nombreComercial:  string;
}

interface LiquidacionProcesada {
  idDisponibilidad:    number;
  idVentaQr:           number;
  valorBruto:          number;
  valorDescuento:      number;
  valorNeto:           number;
  idTransaccionLedger: number;
}

interface LiquidacionError {
  idDisponibilidad: number;
  idVentaQr:        number;
  mensaje:          string;
}

interface LiquidacionResult {
  cantidadProcesadas:  number;
  totalBruto:          number;
  totalNetoLiberado:   number;
  totalDescuento:      number;
  idsVentasLiquidadas: number[];
  procesadas:          LiquidacionProcesada[];
  errores:             LiquidacionError[];
  fechaCorteUsada:     string;
}

type Msg = { ok: boolean; text: string };

interface ImportResult {
  scope:            string;
  idComercioAliado: number | null;
  modo:             string;
  lineasLeidas:     number;
  lineasValidas:    number;
  lineasConError:   number;
  diasCreados:      number;
  diasActualizados: number;
  aplicado:         boolean;
  errores:          Array<{ linea: number; mensaje: string }>;
}

// Opciones de selección de scope de parámetros
const SCOPE_GLOBAL  = 'global';
const SCOPE_CA      = 'ca';

export function ParametrosLiquidacionPage() {
  const { user } = useAuth();
  const puedeAdministrar = !!user && !user.roles.includes('CONSULTA_CONTABLE_XPAY')
    && user.roles.some(r => r === 'ADMIN_XPAY' || r === 'SUPERUSUARIO');
  const [query] = useSearchParams();
  const requestedId = Number(query.get('idComercioAliado'));
  const [comercios, setComercios] = useState<ComercioAliadoOption[]>([]);
  const [comerciosLoading, setComerciosLoading] = useState(true);
  const [comerciosError, setComerciosError] = useState('');
  const [scope,    setScope]    = useState<typeof SCOPE_GLOBAL | typeof SCOPE_CA>(SCOPE_CA);
  const [caId,     setCaId]     = useState<number | null>(null);

  const [params,   setParams]   = useState<Parametro[]>([]);
  const [loading,  setLoading]  = useState(true);
  const [err,      setErr]      = useState<string | null>(null);
  const [editing,  setEditing]  = useState<Record<number, { pct?: string; aplIva?: boolean; pctIva?: string }>>({});
  const [saving,   setSaving]   = useState<number | null>(null);
  const [saveMsg,  setSaveMsg]  = useState<Record<number, Msg>>({});
  const loadSequence = useRef(0);
  const writeLock = useRef(false);
  const [showNew, setShowNew] = useState(false);
  const [creating, setCreating] = useState(false);
  const [createMsg, setCreateMsg] = useState<Msg | null>(null);
  const [createUncertain, setCreateUncertain] = useState(false);
  const [nuevo, setNuevo] = useState({ dias: '', descuento: '', aplicaIva: false, iva: '' });

  const [liqFechaCorte,  setLiqFechaCorte]  = useState('');
  const [liqComercioId,  setLiqComercioId]  = useState('');
  const [liqDispId,      setLiqDispId]      = useState('');
  const [liqBusy,        setLiqBusy]        = useState(false);
  const [liqMsg,         setLiqMsg]         = useState<Msg | null>(null);
  const [liqResult,      setLiqResult]      = useState<LiquidacionResult | null>(null);

  // Import CSV state
  const [impScope,   setImpScope]   = useState<typeof SCOPE_GLOBAL | typeof SCOPE_CA>(SCOPE_CA);
  const [impCaId,    setImpCaId]    = useState<number | null>(null);
  const [impFile,    setImpFile]    = useState<File | null>(null);
  const [impBusy,    setImpBusy]    = useState(false);
  const [impMsg,     setImpMsg]     = useState<Msg | null>(null);
  const [impResult,  setImpResult]  = useState<ImportResult | null>(null);
  const [copyBusy,   setCopyBusy]   = useState(false);
  const [copyMsg,    setCopyMsg]    = useState<Msg | null>(null);
  const fileInputRef = useRef<HTMLInputElement>(null);

  const selectedValid = caId !== null && comercios.some(c => c.idComercioAliado === caId);
  const importValid = impScope === SCOPE_GLOBAL || (impCaId !== null && comercios.some(c => c.idComercioAliado === impCaId));
  const targetValid = scope === SCOPE_GLOBAL || selectedValid;
  const mutating = creating || saving !== null || impBusy || copyBusy || liqBusy;
  const targetKey = `${user?.idUsuario ?? ''}|${scope}|${caId ?? ''}|${requestedId}`;
  const targetRef = useRef(targetKey);
  targetRef.current = targetKey;

  useEffect(() => {
    let current = true;
    if (!puedeAdministrar) { setComerciosLoading(false); return; }
    get<{ success: boolean; data: ComercioAliadoOption[] }>('/api/comercios-aliados/admin')
      .then(r => {
        if (!current) return;
        if (!r.success || !Array.isArray(r.data) || r.data.some(c => !Number.isSafeInteger(c.idComercioAliado) || c.idComercioAliado <= 0 || !c.nombreComercial))
          throw new Error('No pudimos confirmar el listado de comercios.');
        setComercios(r.data);
        if (Number.isSafeInteger(requestedId) && requestedId > 0 && r.data.some(c => c.idComercioAliado === requestedId)) {
          setCaId(requestedId); setImpCaId(requestedId);
        }
      })
      .catch(e => { if (current) setComerciosError((e as Error).message); })
      .finally(() => { if (current) setComerciosLoading(false); });
    return () => { current = false; };
  }, [puedeAdministrar, requestedId, user?.idUsuario]);

  useEffect(() => { void loadParams(); return () => { loadSequence.current++; }; }, [targetKey, selectedValid, puedeAdministrar]);

  async function loadParams() {
    if (targetRef.current !== targetKey) return;
    const sequence = ++loadSequence.current;
    setParams([]); setEditing({}); setSaveMsg({});
    if (!puedeAdministrar || !targetValid) { setLoading(false); setErr(null); return; }
    setLoading(true); setErr(null);
    try {
      const url = scope === SCOPE_GLOBAL
        ? '/api/comercios-aliados/admin/parametros-liquidacion'
        : `/api/comercios-aliados/admin/parametros-liquidacion?idComercioAliado=${caId}`;
      const r = await get<{ success: boolean; data: Parametro[] }>(url);
      if (sequence !== loadSequence.current || targetRef.current !== targetKey) return;
      const expected = scope === SCOPE_GLOBAL ? null : caId;
      if (!r.success || !Array.isArray(r.data) || r.data.some(p => p.idComercioAliado !== expected))
        throw new Error('La respuesta no corresponde al comercio seleccionado.');
      setParams(r.data ?? []);
      setEditing({});
    } catch (e) {
      if (sequence === loadSequence.current && targetRef.current === targetKey) setErr((e as Error).message);
    } finally { if (sequence === loadSequence.current && targetRef.current === targetKey) setLoading(false); }
  }

  async function crearParametro() {
    if (writeLock.current || mutating || !puedeAdministrar || !targetValid || loading || err !== null || createUncertain) return;
    const decimal = (s: string) => /^\d+(?:[.,]\d+)?$/.test(s.trim()) ? Number(s.trim().replace(',', '.')) : NaN;
    const dias = decimal(nuevo.dias), descuento = decimal(nuevo.descuento), iva = nuevo.aplicaIva ? decimal(nuevo.iva) : 0;
    if (!Number.isInteger(dias) || dias < 0 || dias > 60 || !Number.isFinite(descuento) || descuento < 0 || descuento > 100
      || (nuevo.aplicaIva && (!Number.isFinite(iva) || iva <= 0 || iva > 100))) {
      setCreateMsg({ ok: false, text: 'Revisa los días (0–60), descuento (0–100) e IVA (mayor que 0 y hasta 100 si aplica).' }); return;
    }
    if (params.some(p => p.diasFaltantes === dias && p.estado === 'ACTIVO')) {
      setCreateMsg({ ok: false, text: 'Ya existe una regla activa para esos días. Edítala en la tabla.' }); return;
    }
    writeLock.current = true; setCreating(true); setCreateMsg(null);
    try {
      const r = await post<{ success: boolean; data: Parametro }>('/api/comercios-aliados/admin/parametros-liquidacion', {
        idComercioAliado: scope === SCOPE_GLOBAL ? null : caId, diasFaltantes: dias,
        porcentajeDescuento: descuento, aplicaIva: nuevo.aplicaIva, porcentajeIva: iva,
      });
      if (targetRef.current !== targetKey) return;
      if (!r.success || !r.data || r.data.idComercioAliado !== (scope === SCOPE_GLOBAL ? null : caId)
        || r.data.diasFaltantes !== dias || r.data.porcentajeDescuento !== descuento || r.data.aplicaIva !== nuevo.aplicaIva
        || (nuevo.aplicaIva && r.data.porcentajeIva !== iva)) throw new HttpUncertainError('Respuesta no confirmada.');
      setCreateMsg({ ok: true, text: 'Parámetro creado correctamente.' }); setShowNew(false);
      setNuevo({ dias: '', descuento: '', aplicaIva: false, iva: '' }); await loadParams();
    } catch (e) {
      if (targetRef.current !== targetKey) return;
      if (e instanceof HttpUncertainError) {
        setCreateUncertain(true); setCreateMsg({ ok: false, text: 'No pudimos confirmar si se guardó. Consulta la tabla antes de repetir el registro.' }); await loadParams();
      } else setCreateMsg({ ok: false, text: (e as Error).message });
    } finally { writeLock.current = false; setCreating(false); }
  }

  async function handleSaveParam(p: Parametro) {
    if (writeLock.current || mutating || !puedeAdministrar || !targetValid || loading || err !== null
      || p.idComercioAliado !== (scope === SCOPE_GLOBAL ? null : caId)
      || !params.some(x => x.idParametro === p.idParametro)) return;
    const edit = editing[p.idParametro];
    if (!edit) return;

    const pct    = edit.pct    !== undefined ? Number(edit.pct)    : p.porcentajeDescuento;
    const aplIva = edit.aplIva !== undefined ? edit.aplIva         : p.aplicaIva;
    const pctIva = edit.pctIva !== undefined ? Number(edit.pctIva) : p.porcentajeIva;

    if (isNaN(pct) || pct < 0 || pct > 100) {
      setSaveMsg(m => ({ ...m, [p.idParametro]: { ok: false, text: 'Descuento 0–100.' } }));
      return;
    }
    if (aplIva && (isNaN(pctIva) || pctIva <= 0 || pctIva > 100)) {
      setSaveMsg(m => ({ ...m, [p.idParametro]: { ok: false, text: 'IVA debe ser > 0 y ≤ 100.' } }));
      return;
    }

    writeLock.current = true; setSaving(p.idParametro);
    try {
      await put(`/api/comercios-aliados/admin/parametros-liquidacion/${p.idParametro}`,
        { porcentajeDescuento: pct, aplicaIva: aplIva, porcentajeIva: aplIva ? pctIva : 0 });
      if (targetRef.current !== targetKey) return;
      setParams(ps => ps.map(x =>
        x.idParametro === p.idParametro
          ? { ...x, porcentajeDescuento: pct, aplicaIva: aplIva, porcentajeIva: aplIva ? pctIva : 0 }
          : x));
      setEditing(e => { const c = { ...e }; delete c[p.idParametro]; return c; });
      setSaveMsg(m => ({ ...m, [p.idParametro]: { ok: true, text: '✓' } }));
      setTimeout(() => setSaveMsg(m => { const c = { ...m }; delete c[p.idParametro]; return c; }), 2000);
    } catch (e) {
      setSaveMsg(m => ({ ...m, [p.idParametro]: { ok: false, text: (e as Error).message } }));
    } finally { writeLock.current = false; setSaving(null); }
  }

  async function handleEjecutarLiquidacion() {
    setLiqBusy(true); setLiqMsg(null); setLiqResult(null);
    try {
      const body: Record<string, unknown> = {};
      if (liqFechaCorte) body.fechaCorte = liqFechaCorte + 'T23:59:59';
      if (liqComercioId) body.soloComercioAliadoId = Number(liqComercioId);
      if (liqDispId)     body.soloIdDisponibilidad  = Number(liqDispId);
      const r = await post<{ success: boolean; data: LiquidacionResult; message?: string }>(
        '/api/comercios-aliados/admin/liquidacion-automatica/ejecutar', body);
      if (r.success) {
        setLiqResult(r.data);
        const ok  = r.data.cantidadProcesadas;
        const err = r.data.errores.length;
        setLiqMsg({
          ok:   err === 0,
          text: `${ok} ventas procesadas${err > 0 ? ` · ${err} error(es)` : ''}`,
        });
      } else {
        setLiqMsg({ ok: false, text: r.message ?? 'Error en liquidación.' });
      }
    } catch (e) {
      setLiqMsg({ ok: false, text: (e as Error).message });
    } finally { setLiqBusy(false); }
  }

  function editVal(p: Parametro, field: 'pct' | 'aplIva' | 'pctIva') {
    const ed = editing[p.idParametro];
    if (field === 'pct')    return ed?.pct    !== undefined ? ed.pct    : String(p.porcentajeDescuento);
    if (field === 'aplIva') return ed?.aplIva !== undefined ? ed.aplIva : p.aplicaIva;
    if (field === 'pctIva') return ed?.pctIva !== undefined ? ed.pctIva : String(p.porcentajeIva);
    return '';
  }

  function setEdit(idParam: number, field: 'pct' | 'aplIva' | 'pctIva', val: string | boolean) {
    setEditing(prev => ({
      ...prev,
      [idParam]: { ...(prev[idParam] ?? {}), [field]: val },
    }));
  }

  function buildFormData(modo: 'VALIDAR' | 'APLICAR') {
    const fd = new FormData();
    if (impFile) fd.append('archivo', impFile);
    if (impScope === SCOPE_CA) fd.append('idComercioAliado', String(impCaId));
    fd.append('modo', modo);
    return fd;
  }

  async function handleImportarCsv(modo: 'VALIDAR' | 'APLICAR') {
    if (writeLock.current || mutating || !puedeAdministrar || !importValid) return;
    if (!impFile) { setImpMsg({ ok: false, text: 'Selecciona un archivo CSV primero.' }); return; }
    writeLock.current = true; setImpBusy(true); setImpMsg(null); setImpResult(null);
    try {
      const fd = buildFormData(modo);
      const r = await postForm<{ success: boolean; data: ImportResult; message?: string }>(
        '/api/comercios-aliados/admin/parametros-liquidacion/importar', fd);
      if (r.success) {
        setImpResult(r.data);
        if (r.data.errores.length > 0) {
          setImpMsg({ ok: false, text: `${r.data.errores.length} error(es) de validación — archivo NO aplicado.` });
        } else if (r.data.aplicado) {
          setImpMsg({ ok: true, text: `Aplicado: ${r.data.diasCreados} creados, ${r.data.diasActualizados} actualizados.` });
          void loadParams();
        } else {
          setImpMsg({ ok: true, text: `Validación OK: ${r.data.lineasValidas} filas válidas. Pulsa "Aplicar" para guardar.` });
        }
      } else {
        setImpMsg({ ok: false, text: r.message ?? 'Error en importación.' });
      }
    } catch (e) {
      setImpMsg({ ok: false, text: (e as Error).message });
    } finally { writeLock.current = false; setImpBusy(false); }
  }

  async function handleCopiarGlobal() {
    if (writeLock.current || mutating || !puedeAdministrar || !importValid || impCaId === null) return;
    writeLock.current = true; setCopyBusy(true); setCopyMsg(null);
    try {
      const r = await post<{ success: boolean; data: ImportResult; message?: string }>(
        `/api/comercios-aliados/admin/parametros-liquidacion/copiar-global/${impCaId}`, {});
      if (r.success) {
        setCopyMsg({ ok: true, text: `Copiados: ${r.data.diasCreados} creados, ${r.data.diasActualizados} actualizados.` });
        void loadParams();
      } else {
        setCopyMsg({ ok: false, text: r.message ?? 'Error.' });
      }
    } catch (e) {
      setCopyMsg({ ok: false, text: (e as Error).message });
    } finally { writeLock.current = false; setCopyBusy(false); }
  }

  async function handleDescargarPlantilla() {
    try {
      const blob = await getBlob('/api/comercios-aliados/admin/parametros-liquidacion/plantilla');
      const url = URL.createObjectURL(blob);
      const a = document.createElement('a'); a.href = url; a.download = 'plantilla_parametros_liquidacion.csv';
      document.body.appendChild(a); a.click(); a.remove(); setTimeout(() => URL.revokeObjectURL(url), 1000);
    } catch (e) { setImpMsg({ ok: false, text: `No se pudo descargar la plantilla: ${(e as Error).message}` }); }
  }

  function isDirty(p: Parametro) {
    const ed = editing[p.idParametro];
    if (!ed) return false;
    const pct    = ed.pct    !== undefined ? Number(ed.pct)    : p.porcentajeDescuento;
    const aplIva = ed.aplIva !== undefined ? ed.aplIva         : p.aplicaIva;
    const pctIva = ed.pctIva !== undefined ? Number(ed.pctIva) : p.porcentajeIva;
    return pct !== p.porcentajeDescuento || aplIva !== p.aplicaIva || pctIva !== p.porcentajeIva;
  }

  if (!puedeAdministrar) return <p role="alert">Sólo los administradores de XPAY pueden registrar parámetros de comercios.</p>;
  return (
    <div className="page">
      <h2>Parámetros Liquidación</h2>
      <p><Link to="/admin/comercios-aliados">Registrar y administrar comercios</Link></p>
      {comerciosLoading && <p>Cargando comercios...</p>}
      {comerciosError && <p role="alert">No pudimos cargar los comercios: {comerciosError}</p>}
      {!comerciosLoading && !comerciosError && comercios.length === 0 && <p>Primero registra un comercio aliado o selecciona Global XPAY.</p>}
      <p className="tab-hint">
        Tasas de descuento para liquidación <strong>anticipada</strong> (días 0–60 faltantes).
        Aplica solo cuando el comercio decide liquidar antes de la fecha pactada.
        El descuento anticipado y el convenio se calculan sobre el <strong>valor bruto</strong>.
        El IVA se calcula sobre el valor de cada descuento.
      </p>
      <div style={{
        background: '#fffbeb', border: '1px solid #f6e05e',
        borderRadius: '6px', padding: '0.75rem 1rem', marginBottom: '1.5rem', fontSize: '0.84rem',
      }}>
        Primero se aplica el descuento normal del convenio del comercio,
        luego el descuento anticipado, y el IVA se calcula según la parametrización de cada regla.
        Los cambios aquí <strong>no</strong> afectan ventas ya liquidadas.
      </div>

      {/* ── Selector de scope ── */}
      <div style={{
        display: 'flex', gap: '1rem', flexWrap: 'wrap', alignItems: 'center',
        marginBottom: '1.25rem', padding: '0.75rem 1rem',
        background: '#f7fafc', border: '1px solid #e2e8f0', borderRadius: '8px',
      }}>
        <span style={{ fontSize: '0.85rem', fontWeight: 600, color: '#4a5568' }}>Ver parámetros de:</span>
        <label style={{ display: 'flex', alignItems: 'center', gap: '0.35rem', fontSize: '0.84rem', cursor: 'pointer' }}>
          <input type="radio" value={SCOPE_CA} checked={scope === SCOPE_CA}
            disabled={mutating} onChange={() => { setScope(SCOPE_CA); setShowNew(false); setCreateMsg(null); }} />
          Comercio aliado
        </label>
        <label style={{ display: 'flex', alignItems: 'center', gap: '0.35rem', fontSize: '0.84rem', cursor: 'pointer' }}>
          <input type="radio" value={SCOPE_GLOBAL} checked={scope === SCOPE_GLOBAL}
            disabled={mutating} onChange={() => { setScope(SCOPE_GLOBAL); setShowNew(false); setCreateMsg(null); }} />
          Global XPAY (default)
        </label>
        {scope === SCOPE_CA && (
          <select aria-label="Comercio de los parámetros" value={caId ?? ''} disabled={mutating || comerciosLoading || !!comerciosError}
            onChange={e => { setCaId(e.target.value ? Number(e.target.value) : null); setShowNew(false); setCreateMsg(null); }}
            style={{ fontSize: '0.84rem', padding: '0.2rem 0.4rem', maxWidth: '100%' }}>
            <option value="">Selecciona un comercio</option>
            {comercios.map(ca => (
              <option key={ca.idComercioAliado} value={ca.idComercioAliado}>
                #{ca.idComercioAliado} — {ca.nombreComercial}
              </option>
            ))}
          </select>
        )}
      </div>

      {!targetValid && <p>Selecciona el comercio cuyos parámetros vas a registrar.</p>}
      <div style={{ display: 'flex', gap: '1rem', flexWrap: 'wrap', marginBottom: '1rem' }}>
        <button disabled={!targetValid || loading || err !== null || mutating || createUncertain} onClick={() => { setShowNew(true); setCreateMsg(null); }}>Agregar parámetro</button>
        <button disabled={!targetValid || mutating} onClick={() => void loadParams()}>Actualizar parámetros</button>
      </div>
      {createMsg && <p role="status" className={createMsg.ok ? 'success-msg' : 'error-msg'}>{createMsg.text}</p>}
      {showNew && <form onSubmit={e => { e.preventDefault(); void crearParametro(); }} style={{ marginBottom: '1.5rem', padding: '1rem', border: '1px solid #cbd5e0', borderRadius: 8 }}>
        <h3>Nuevo parámetro</h3>
        <p>{scope === SCOPE_GLOBAL ? 'Aplicará a Global XPAY.' : `Aplicará a ${comercios.find(c => c.idComercioAliado === caId)?.nombreComercial}.`}</p>
        <fieldset disabled={mutating || createUncertain} style={{ display: 'flex', flexWrap: 'wrap', gap: '1rem', border: 0, padding: 0 }}>
          <label>Días faltantes (0–60)<input inputMode="numeric" required value={nuevo.dias} onChange={e => setNuevo(n => ({ ...n, dias: e.target.value }))} /></label>
          <label>Descuento (%)<input inputMode="decimal" required value={nuevo.descuento} onChange={e => setNuevo(n => ({ ...n, descuento: e.target.value }))} /></label>
          <label><input type="checkbox" checked={nuevo.aplicaIva} onChange={e => setNuevo(n => ({ ...n, aplicaIva: e.target.checked }))} />Aplica IVA</label>
          {nuevo.aplicaIva && <label>IVA (%)<input inputMode="decimal" required value={nuevo.iva} onChange={e => setNuevo(n => ({ ...n, iva: e.target.value }))} /></label>}
          <button type="submit">{creating ? 'Guardando...' : 'Guardar parámetro'}</button>
          <button type="button" onClick={() => setShowNew(false)}>Cancelar</button>
        </fieldset>
      </form>}

      {/* ── Tabla de parámetros ── */}
      {loading ? (
        <div className="loading">Cargando parámetros...</div>
      ) : err ? (
        <div className="error-msg">{err}</div>
      ) : (
        <div className="table-wrapper" style={{ marginBottom: '2rem' }}>
          <div className="table-title">
            Parámetros descuento anticipado — {scope === SCOPE_CA
              ? (comercios.find(c => c.idComercioAliado === caId)?.nombreComercial ?? 'Selecciona un comercio')
              : 'Global XPAY (default)'}
            {' '}({params.length} entradas)
          </div>
          <div style={{ overflowX: 'auto' }}>
            <table>
              <thead>
                <tr>
                  <th>Días falt.</th>
                  <th>Desc. anticipado (%)</th>
                  <th>Aplica IVA</th>
                  <th>IVA (%)</th>
                  <th>Estado</th>
                  <th></th>
                </tr>
              </thead>
              <tbody>
                {params.filter(p => p.idComercioAliado === (scope === SCOPE_GLOBAL ? null : caId)).map(p => {
                  const aplIvaVal = editVal(p, 'aplIva') as boolean;
                  const msg = saveMsg[p.idParametro];
                  return (
                    <tr key={p.idParametro}>
                      <td className="mono">{p.diasFaltantes}</td>
                      <td>
                        <input
                          type="number" min={0} max={100} step={0.01}
                          value={editVal(p, 'pct') as string}
                          onChange={e => setEdit(p.idParametro, 'pct', e.target.value)}
                          style={{ width: '80px', padding: '0.18rem 0.35rem' }}
                        />
                      </td>
                      <td>
                        <input
                          type="checkbox"
                          checked={aplIvaVal}
                          onChange={e => setEdit(p.idParametro, 'aplIva', e.target.checked)}
                          style={{ cursor: 'pointer' }}
                        />
                      </td>
                      <td>
                        <input
                          type="number" min={0} max={100} step={0.01}
                          value={editVal(p, 'pctIva') as string}
                          disabled={!aplIvaVal}
                          onChange={e => setEdit(p.idParametro, 'pctIva', e.target.value)}
                          style={{ width: '72px', padding: '0.18rem 0.35rem',
                            opacity: aplIvaVal ? 1 : 0.4 }}
                        />
                      </td>
                      <td>
                        <span className={`badge ${p.estado === 'ACTIVO' ? 'badge-ok' : 'badge-warn'}`}>
                          {p.estado}
                        </span>
                      </td>
                      <td>
                        {isDirty(p) && (
                          <button
                            className="btn-confirm"
                            style={{ fontSize: '0.78rem', padding: '0.2rem 0.6rem' }}
                            disabled={mutating}
                            onClick={() => void handleSaveParam(p)}
                          >
                            {saving === p.idParametro ? '...' : 'Guardar'}
                          </button>
                        )}
                        {msg && (
                          <span
                            className={msg.ok ? 'breb-msg-ok' : 'breb-msg-err'}
                            style={{ marginLeft: '0.4rem', fontSize: '0.8rem' }}
                          >
                            {msg.text}
                          </span>
                        )}
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        </div>
      )}

      {/* ── Carga masiva de parámetros ── */}
      <div style={{
        marginBottom: '2rem', background: '#f0fdf4',
        border: '1px solid #86efac', borderRadius: '8px', padding: '1rem',
      }}>
        <h3 style={{ margin: '0 0 0.5rem', fontSize: '0.95rem', color: '#166534' }}>
          Carga masiva de parámetros (CSV)
        </h3>
        <p style={{ fontSize: '0.82rem', color: '#4a5568', margin: '0 0 0.75rem' }}>
          Los parámetros <strong>Global XPAY</strong> son valores base/default.
          Los parámetros por <strong>Comercio Aliado</strong> prevalecen sobre los globales.
          El archivo debe tener columnas: <code>dias_faltantes, porcentaje_descuento, aplica_iva, porcentaje_iva</code>.
          La carga es todo o nada: si hay errores no se aplica ningún cambio.
        </p>

        <div style={{ display: 'flex', gap: '0.75rem', flexWrap: 'wrap', alignItems: 'center', marginBottom: '0.75rem' }}>
          <span style={{ fontSize: '0.84rem', fontWeight: 600 }}>Scope:</span>
          <label style={{ display: 'flex', alignItems: 'center', gap: '0.35rem', fontSize: '0.84rem', cursor: 'pointer' }}>
            <input type="radio" value={SCOPE_CA} checked={impScope === SCOPE_CA}
              disabled={mutating} onChange={() => setImpScope(SCOPE_CA)} />
            Comercio Aliado
          </label>
          <label style={{ display: 'flex', alignItems: 'center', gap: '0.35rem', fontSize: '0.84rem', cursor: 'pointer' }}>
            <input type="radio" value={SCOPE_GLOBAL} checked={impScope === SCOPE_GLOBAL}
              disabled={mutating} onChange={() => setImpScope(SCOPE_GLOBAL)} />
            Global XPAY
          </label>
          {impScope === SCOPE_CA && (
            <select aria-label="Comercio de la carga masiva" value={impCaId ?? ''} disabled={mutating || comerciosLoading || !!comerciosError}
              onChange={e => { setImpCaId(e.target.value ? Number(e.target.value) : null); setImpMsg(null); setImpResult(null); setCopyMsg(null); }}
              style={{ fontSize: '0.84rem', padding: '0.2rem 0.4rem', maxWidth: '100%' }}>
              <option value="">Selecciona un comercio</option>
              {comercios.map(ca => (
                <option key={ca.idComercioAliado} value={ca.idComercioAliado}>
                  #{ca.idComercioAliado} — {ca.nombreComercial}
                </option>
              ))}
            </select>
          )}
          <button onClick={handleDescargarPlantilla}
            style={{ padding: '0.3rem 0.75rem', background: '#fff', border: '1px solid #86efac',
              borderRadius: '6px', cursor: 'pointer', fontSize: '0.82rem', color: '#166534', fontWeight: 600 }}>
            ↓ Descargar plantilla
          </button>
        </div>

        <div style={{ display: 'flex', gap: '0.5rem', flexWrap: 'wrap', alignItems: 'center', marginBottom: '0.6rem' }}>
          <input
            ref={fileInputRef}
            type="file"
            accept=".csv"
            onChange={e => { setImpFile(e.target.files?.[0] ?? null); setImpMsg(null); setImpResult(null); }}
            style={{ fontSize: '0.83rem' }}
          />
          <button
            onClick={() => void handleImportarCsv('VALIDAR')}
            disabled={mutating || !impFile || !importValid}
            style={{ padding: '0.3rem 0.75rem', background: '#fff', border: '1px solid #93c5fd',
              borderRadius: '6px', cursor: 'pointer', fontSize: '0.82rem', color: '#1e40af', fontWeight: 600,
              opacity: (!impFile || impBusy) ? 0.5 : 1 }}>
            {impBusy ? '...' : '✓ Validar'}
          </button>
          <button
            onClick={() => void handleImportarCsv('APLICAR')}
            disabled={mutating || !impFile || !importValid}
            style={{ padding: '0.3rem 0.75rem', background: '#1e40af', border: 'none',
              borderRadius: '6px', cursor: 'pointer', fontSize: '0.82rem', color: '#fff', fontWeight: 600,
              opacity: (!impFile || impBusy) ? 0.5 : 1 }}>
            {impBusy ? '...' : '⬆ Aplicar archivo'}
          </button>
          {impScope === SCOPE_CA && (
            <button
              onClick={() => void handleCopiarGlobal()}
              disabled={mutating || !importValid}
              style={{ padding: '0.3rem 0.75rem', background: '#d97706', border: 'none',
                borderRadius: '6px', cursor: 'pointer', fontSize: '0.82rem', color: '#fff', fontWeight: 600,
                opacity: copyBusy ? 0.5 : 1 }}>
              {copyBusy ? '...' : '↙ Copiar global a comercio'}
            </button>
          )}
        </div>

        {impMsg && (
          <div className={impMsg.ok ? 'success-msg' : 'error-msg'} style={{ marginBottom: '0.5rem' }}>
            {impMsg.text}
          </div>
        )}
        {copyMsg && (
          <div className={copyMsg.ok ? 'success-msg' : 'error-msg'} style={{ marginBottom: '0.5rem' }}>
            {copyMsg.text}
          </div>
        )}

        {impResult && (
          <div style={{ marginTop: '0.5rem', fontSize: '0.83rem' }}>
            <div style={{ background: '#edf2f7', borderRadius: '6px', padding: '0.5rem 0.75rem', marginBottom: '0.4rem' }}>
              <strong>Resumen</strong> · Scope: {impResult.scope} · Modo: {impResult.modo} ·
              Leídas: {impResult.lineasLeidas} · Válidas: {impResult.lineasValidas} · Errores: {impResult.lineasConError}
              {impResult.aplicado && <> · <span style={{ color: '#166534' }}>Creados: {impResult.diasCreados} · Actualizados: {impResult.diasActualizados}</span></>}
              {!impResult.aplicado && impResult.lineasConError === 0 && <span style={{ color: '#1e40af' }}> · Listo para aplicar</span>}
            </div>
            {impResult.errores.length > 0 && (
              <div style={{ background: '#fff5f5', border: '1px solid #fc8181', borderRadius: '6px', padding: '0.5rem 0.75rem' }}>
                <div style={{ fontWeight: 600, color: '#c53030', marginBottom: '0.3rem' }}>
                  Errores ({impResult.errores.length}) — archivo NO aplicado
                </div>
                <table style={{ fontSize: '0.79rem', width: '100%' }}>
                  <thead>
                    <tr>
                      <th style={{ textAlign: 'left', padding: '0.1rem 0.3rem', color: '#c53030' }}>Línea</th>
                      <th style={{ textAlign: 'left', padding: '0.1rem 0.3rem', color: '#c53030' }}>Error</th>
                    </tr>
                  </thead>
                  <tbody>
                    {impResult.errores.map((e, i) => (
                      <tr key={i}>
                        <td style={{ padding: '0.1rem 0.3rem' }}>{e.linea}</td>
                        <td style={{ padding: '0.1rem 0.3rem', color: '#c53030' }}>{e.mensaje}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </div>
        )}
      </div>

      {/* ── Ejecutar liquidación automática ── */}
      <div style={{
        marginBottom: '2rem', background: '#f7fafc',
        border: '1px solid #e2e8f0', borderRadius: '8px', padding: '1rem',
      }}>
        <h3 style={{ margin: '0 0 0.4rem', fontSize: '0.95rem' }}>
          Liquidación automática — ventas vencidas
        </h3>
        <p style={{ fontSize: '0.83rem', color: '#4a5568', margin: '0 0 0.75rem' }}>
          Procesa ventas con <code>estado = NO_DISPONIBLE</code> y{' '}
          <code>fecha_disponible_programada ≤ fecha_corte</code>.
          Sin descuento anticipado · tipo <code>AUTOMATICA</code>.
        </p>
        <div style={{ display: 'flex', gap: '1rem', flexWrap: 'wrap', alignItems: 'flex-end' }}>
          <label style={{ display: 'flex', flexDirection: 'column', gap: '0.2rem', fontSize: '0.84rem' }}>
            Fecha de corte (opcional — default: ahora)
            <input type="date" value={liqFechaCorte}
              onChange={e => setLiqFechaCorte(e.target.value)} style={{ maxWidth: '180px' }} />
          </label>
          <label style={{ display: 'flex', flexDirection: 'column', gap: '0.2rem', fontSize: '0.84rem' }}>
            Solo comercio aliado ID
            <input type="number" value={liqComercioId}
              onChange={e => setLiqComercioId(e.target.value)}
              placeholder="Todos" style={{ maxWidth: '130px' }} />
          </label>
          <label style={{ display: 'flex', flexDirection: 'column', gap: '0.2rem', fontSize: '0.84rem' }}>
            Solo id_disponibilidad (prueba unitaria)
            <input type="number" value={liqDispId}
              onChange={e => setLiqDispId(e.target.value)}
              placeholder="Todas" style={{ maxWidth: '150px' }} />
          </label>
          <button className="btn-confirm" onClick={() => void handleEjecutarLiquidacion()} disabled={liqBusy}>
            {liqBusy ? 'Ejecutando...' : 'Ejecutar liquidación'}
          </button>
        </div>

        {liqMsg && (
          <div className={liqMsg.ok ? 'success-msg' : 'error-msg'} style={{ marginTop: '0.5rem' }}>
            {liqMsg.text}
          </div>
        )}

        {liqResult && (
          <div style={{ marginTop: '0.75rem' }}>
            <div style={{
              fontSize: '0.83rem', background: '#edf2f7',
              borderRadius: '6px', padding: '0.6rem 0.75rem', marginBottom: '0.5rem',
            }}>
              <strong>Resumen</strong> · {liqResult.cantidadProcesadas} ventas ·
              Bruto total: <strong>{fmtMoney(liqResult.totalBruto)}</strong> ·
              Descuento: {fmtMoney(liqResult.totalDescuento)} ·
              Neto liberado: <strong>{fmtMoney(liqResult.totalNetoLiberado)}</strong> ·
              Corte: {liqResult.fechaCorteUsada}
            </div>

            {liqResult.procesadas.length > 0 && (
              <div className="table-wrapper" style={{ marginBottom: '0.5rem' }}>
                <div className="table-title" style={{ fontSize: '0.82rem' }}>
                  Ventas procesadas ({liqResult.procesadas.length})
                </div>
                <table style={{ fontSize: '0.8rem' }}>
                  <thead>
                    <tr>
                      <th>#Venta</th><th>#Disp</th><th>Bruto</th>
                      <th>Descuento</th><th>Neto</th><th>#Ledger</th>
                    </tr>
                  </thead>
                  <tbody>
                    {liqResult.procesadas.map(p => (
                      <tr key={p.idDisponibilidad}>
                        <td className="mono">{p.idVentaQr}</td>
                        <td className="mono">{p.idDisponibilidad}</td>
                        <td>{fmtMoney(p.valorBruto)}</td>
                        <td>{fmtMoney(p.valorDescuento)}</td>
                        <td className="credit">{fmtMoney(p.valorNeto)}</td>
                        <td className="mono">{p.idTransaccionLedger}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}

            {liqResult.errores.length > 0 && (
              <div style={{
                background: '#fff5f5', border: '1px solid #fc8181',
                borderRadius: '6px', padding: '0.6rem 0.75rem',
              }}>
                <div style={{ fontWeight: 600, color: '#c53030', fontSize: '0.83rem', marginBottom: '0.4rem' }}>
                  {liqResult.errores.length} error(es)
                </div>
                <table style={{ fontSize: '0.78rem', width: '100%' }}>
                  <thead>
                    <tr>
                      <th style={{ textAlign: 'left', padding: '0.15rem 0.4rem' }}>#Venta</th>
                      <th style={{ textAlign: 'left', padding: '0.15rem 0.4rem' }}>#Disp</th>
                      <th style={{ textAlign: 'left', padding: '0.15rem 0.4rem' }}>Error</th>
                    </tr>
                  </thead>
                  <tbody>
                    {liqResult.errores.map(e => (
                      <tr key={e.idDisponibilidad} style={{ verticalAlign: 'top' }}>
                        <td style={{ padding: '0.15rem 0.4rem' }} className="mono">{e.idVentaQr}</td>
                        <td style={{ padding: '0.15rem 0.4rem' }} className="mono">{e.idDisponibilidad}</td>
                        <td style={{ padding: '0.15rem 0.4rem', color: '#c53030', wordBreak: 'break-word' }}>
                          {e.mensaje}
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </div>
        )}

        <p style={{ fontSize: '0.78rem', color: '#a0aec0', margin: '0.75rem 0 0' }}>
          Programación diaria automática: Azure Logic App →
          POST /api/comercios-aliados/admin/liquidacion-automatica/ejecutar ·
          6:00 AM Colombia (11:00 UTC) · ver docs/COMERCIO_LIQUIDACION_AUTOMATICA.md
        </p>
      </div>
    </div>
  );
}
