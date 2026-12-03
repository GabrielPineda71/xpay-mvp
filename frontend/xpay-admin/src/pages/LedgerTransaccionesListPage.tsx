import { FormEvent, useEffect, useState } from 'react';
import { useNavigate } from 'react-router-dom';
import { get } from '../api/client.ts';
import { fmtDate, fmtMoney } from '../utils.ts';

interface LedgerTxItem {
  idTransaccionLedger: number;
  tipoTransaccion:     string;
  referenciaTipo:      string | null;
  referenciaId:        number | null;
  descripcion:         string | null;
  valorTotal:          number;
  fechaTransaccion:    string;
  creadoPor:           number | null;
}

interface ListaData {
  items:    LedgerTxItem[];
  total:    number;
  page:     number;
  pageSize: number;
}

interface ApiResp { success: boolean; data: ListaData; }

type Filters = { tipoTransaccion: string; desde: string; hasta: string };

const EMPTY: Filters = { tipoTransaccion: '', desde: '', hasta: '' };
const PAGE_SIZE = 20;

export function LedgerTransaccionesListPage() {
  const navigate = useNavigate();
  const [form,    setForm]    = useState<Filters>(EMPTY);
  const [applied, setApplied] = useState<Filters>(EMPTY);
  const [page,    setPage]    = useState(1);
  const [data,    setData]    = useState<ListaData | null>(null);
  const [loading, setLoading] = useState(false);
  const [error,   setError]   = useState('');

  useEffect(() => {
    let vigente = true;
    const params = new URLSearchParams();
    if (applied.tipoTransaccion) params.set('tipoTransaccion', applied.tipoTransaccion);
    if (applied.desde)           params.set('desde',           applied.desde);
    if (applied.hasta)           params.set('hasta',           applied.hasta);
    params.set('page', String(page));
    params.set('pageSize', String(PAGE_SIZE));
    const url = `/api/admin/ledger-transacciones?${params.toString()}`;

    setLoading(true);
    setError('');
    get<ApiResp>(url)
      .then(r => { if (vigente) setData(r.data); })
      .catch(err => { if (vigente) { setData(null); setError((err as Error).message); } })
      .finally(() => { if (vigente) setLoading(false); });
    return () => { vigente = false; };
  }, [applied, page]);

  function handleBuscar(e: FormEvent) {
    e.preventDefault();
    setPage(1);
    setApplied({ ...form });
  }

  function handleLimpiar() {
    setPage(1);
    setForm(EMPTY);
    setApplied(EMPTY);
  }

  const totalPaginas = data ? Math.max(1, Math.ceil(data.total / data.pageSize)) : 1;

  return (
    <div className="page">
      <h2>Transacciones ledger</h2>

      <form className="filter-form" onSubmit={handleBuscar}>
        <div className="filter-field">
          <label htmlFor="ledger-tipo">Tipo transacción</label>
          <input
            id="ledger-tipo"
            type="text"
            value={form.tipoTransaccion}
            onChange={e => setForm(f => ({ ...f, tipoTransaccion: e.target.value }))}
            placeholder="ej. PAGO_QR"
          />
        </div>
        <div className="filter-field">
          <label htmlFor="ledger-desde">Desde</label>
          <input
            id="ledger-desde"
            type="date"
            value={form.desde}
            onChange={e => setForm(f => ({ ...f, desde: e.target.value }))}
          />
        </div>
        <div className="filter-field">
          <label htmlFor="ledger-hasta">Hasta</label>
          <input
            id="ledger-hasta"
            type="date"
            value={form.hasta}
            onChange={e => setForm(f => ({ ...f, hasta: e.target.value }))}
          />
        </div>
        <button type="submit" className="btn-search">Buscar</button>
        <button type="button" className="btn-search" style={{ background: '#718096' }} onClick={handleLimpiar}>
          Limpiar
        </button>
      </form>

      {loading && <div className="loading">Cargando...</div>}
      {error   && <div className="error-msg">Error: {error}</div>}

      {data && !loading && (
        <>
          <div className="results-meta">
            {data.total === 0
              ? 'Sin resultados para los filtros aplicados.'
              : `${data.total} transacción${data.total !== 1 ? 'es' : ''} encontrada${data.total !== 1 ? 's' : ''} — página ${data.page}`}
          </div>

          {data.items.length === 0 ? (
            <div className="empty">No hay transacciones que coincidan con los filtros.</div>
          ) : (
            <div className="table-wrapper">
              <table>
                <thead>
                  <tr>
                    <th>ID</th>
                    <th>Tipo</th>
                    <th>Ref. tipo</th>
                    <th>Ref. ID</th>
                    <th>Descripción</th>
                    <th>Valor total</th>
                    <th>Fecha</th>
                    <th>Creado por</th>
                    <th>Acción</th>
                  </tr>
                </thead>
                <tbody>
                  {data.items.map(t => (
                    <tr key={t.idTransaccionLedger}>
                      <td className="mono">{t.idTransaccionLedger}</td>
                      <td>{t.tipoTransaccion}</td>
                      <td>{t.referenciaTipo ?? '—'}</td>
                      <td className="mono">{t.referenciaId ?? '—'}</td>
                      <td>{t.descripcion   ?? '—'}</td>
                      <td className="credit">{fmtMoney(t.valorTotal)}</td>
                      <td className="mono">{fmtDate(t.fechaTransaccion)}</td>
                      <td className="mono">{t.creadoPor ?? '—'}</td>
                      <td>
                        <button
                          className="btn-link"
                          onClick={() => navigate(`/ledger/${t.idTransaccionLedger}`)}
                        >
                          Ver detalle
                        </button>
                      </td>
                    </tr>
                  ))}
                </tbody>
              </table>
            </div>
          )}
          <nav className="pagination" aria-label="Paginación del ledger">
            <button type="button" className="btn-search" disabled={page <= 1}
              onClick={() => setPage(p => Math.max(1, p - 1))}>
              ← Anterior
            </button>
            <span className="pagination-info">Página {data.page} de {totalPaginas}</span>
            <button type="button" className="btn-search" disabled={page >= totalPaginas}
              onClick={() => setPage(p => Math.min(totalPaginas, p + 1))}>
              Siguiente →
            </button>
          </nav>
        </>
      )}
    </div>
  );
}
