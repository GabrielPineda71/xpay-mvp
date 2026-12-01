// Anticipo y cliente HTTP reales. Receptor/ledger en memoria y transporte
// cerrado: cero proveedores, usuarios reales o desembolsos de dinero.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MiWalletLibranzaPage } from './MiWalletLibranzaPage.tsx';
import { intencionPendiente, migrarAnticipoLegado, prepararIntencion } from '../utils/intencionFinanciera.ts';
const actor = { idUsuario: 31, idPersona: 41, token: 'token-sintetico-nomina' };
const RUTA = '/api/libranza/cliente/anticipos';
const LEGADO = 'xpay_libranza_anticipo_idempotency';
const KEY = '11111111-2222-4333-8444-555555555555';
const fetchSimulado = vi.fn();
let cortar: boolean; let consulta404: boolean; let pinIncorrecto: boolean;
let efectos: number; let usado: number;
let operaciones: { key: string; body: { valorSolicitado: number; pin: string; fechaSimulada?: string } }[];
let recibos: Map<string, ReturnType<typeof anticipo>>;
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
function anticipo(id = 1, importe = 50000) {
  return { idAnticipo: id, idConvenio: 5, idEmpleado: 8, fechaSimulada: '2026-12-01', diaPagoCorte: 15,
    fechaPagoProgramada: '2026-12-15', valorPagoProgramado: 1000000, porcentajeCupo: 10, valorCupoBase: 100000,
    valorSolicitado: importe, valorComision: 0, valorIva: 0, valorTotalACobrar: importe, valorNetoDesembolsado: importe,
    momentoCobroComision: 'AL_PAGO', estado: 'DESEMBOLSADO', fechaSolicitud: '2026-12-01T15:00:00Z' };
}
async function receptor(input: RequestInfo | URL, init?: RequestInit): Promise<Response> {
  const url = new URL(String(input), 'https://qa-sintetico.invalid');
  if (!init?.method || init.method === 'GET') {
    if (url.pathname === '/api/libranza/cliente/mi-cupo') return json({ success: true, data: {
      idConvenio: 5, nombreEmpresa: 'Empresa sintética', idEmpleado: 8, nombresEmpleado: 'Persona sintética', numeroDocumento: 'DOC-SINTETICO',
      periodicidadPago: 'QUINCENAL', anticiposActivos: [], historialAnticipos: [], corteVigente: {
        diaPago: 15, periodoInicio: 1, periodoFin: 15, fechaPago: '2026-12-15', valorPagoProgramado: 1000000,
        porcentajeCupo: 10, cupoBase: 100000, cupoUsado: usado, cupoDisponible: 100000 - usado, fechaSimulada: '2026-12-01', esDiaPago: false,
      } } });
    if (url.pathname.startsWith(RUTA + '/intentos/')) {
      const key = url.pathname.substring(url.pathname.lastIndexOf('/') + 1); const data = recibos.get(key);
      return consulta404 || !data ? json({ message: 'Sin resultado confirmado sintético' }, 404) : json({ success: true, data });
    }
  }
  if (init?.method === 'POST' && url.pathname === RUTA) {
    const key = new Headers(init.headers).get('Idempotency-Key')!; const body = JSON.parse(String(init.body));
    operaciones.push({ key, body }); expect(key).toMatch(/^[0-9a-f-]{36}$/i); expect(body.pin).toBe('258014');
    if (pinIncorrecto) { pinIncorrecto = false; return json({ codigo: 'PIN_INCORRECTO', message: 'PIN sintético incorrecto.' }, 400); }
    let data = recibos.get(key);
    if (!data) { data = anticipo(++efectos, body.valorSolicitado); usado += body.valorSolicitado; recibos.set(key, data); }
    if (cortar) { cortar = false; throw new TypeError('Respuesta perdida tras commit sintético'); }
    return json({ success: true, data });
  }
  throw new Error(`Transporte cerrado: ${init?.method ?? 'GET'} ${url.pathname}`);
}
beforeEach(() => {
  localStorage.clear(); sessionStorage.clear();
  localStorage.setItem('xpay_user', JSON.stringify(actor)); localStorage.setItem('xpay_token', actor.token);
  cortar = true; consulta404 = false; pinIncorrecto = false; efectos = 0; usado = 0; operaciones = []; recibos = new Map();
  fetchSimulado.mockReset().mockImplementation(receptor); vi.stubGlobal('fetch', fetchSimulado);
});
afterEach(() => vi.unstubAllGlobals());
const mostrar = () => render(<MiWalletLibranzaPage />);
const journals = () => Object.keys(localStorage).filter(k => k.startsWith('xpay_operacion_pendiente:'));
async function enviar(importe = 50000) {
  fireEvent.change(await screen.findByPlaceholderText('100000'), { target: { value: String(importe) } });
  fireEvent.change(screen.getByLabelText(/PIN transaccional/), { target: { value: '258014' } });
  fireEvent.click(screen.getByRole('button', { name: 'Solicitar anticipo' }));
  await waitFor(() => expect(screen.queryByRole('button', { name: 'Solicitando...' })).not.toBeInTheDocument());
}
describe('Continuidad QA de Anticipo de Nómina', () => {
  it('corte tras commit y recarga recuperan el recibo por GET sin otro desembolso ni PIN', async () => {
    const vista = mostrar(); await enviar(100000); expect(efectos).toBe(1); const key = operaciones[0].key;
    expect(screen.getByLabelText(/PIN transaccional/)).toHaveValue('');
    expect(localStorage.getItem(journals()[0])).not.toMatch(/258014|token-sintetico|fechaSimulada/);
    vista.unmount(); mostrar(); fireEvent.click(await screen.findByRole('button', { name: 'Consultar anticipo pendiente' }));
    expect(await screen.findByRole('status')).toHaveTextContent('Anticipo #1 confirmado');
    expect(operaciones).toHaveLength(1); expect(efectos).toBe(1); expect(journals()).toHaveLength(0);
    expect(fetchSimulado.mock.calls.some(([u]) => String(u).endsWith(`/intentos/${key}`))).toBe(true);
    expect(screen.queryByRole('button', { name: 'Solicitar anticipo' })).not.toBeInTheDocument();
  });
  it('un PIN incorrecto después de un corte conserva GUID y GET recupera el resultado original', async () => {
    mostrar(); await enviar(100000); const key = operaciones[0].key; pinIncorrecto = true;
    await enviar(100000);
    expect(await screen.findByText('PIN sintético incorrecto.')).toBeInTheDocument();
    expect(operaciones[1].key).toBe(key); expect(intencionPendiente(actor, RUTA)?.key).toBe(key); expect(efectos).toBe(1);
    fireEvent.click(screen.getByRole('button', { name: 'Consultar anticipo pendiente' }));
    expect(await screen.findByRole('status')).toHaveTextContent('Anticipo #1 confirmado');
    expect(operaciones).toHaveLength(2); expect(efectos).toBe(1);
  });
  it('GET404 conserva GUID, bloquea otro monto y sólo reintenta el original por clic', async () => {
    mostrar(); await enviar(); const key = operaciones[0].key; consulta404 = true;
    fireEvent.click(screen.getByRole('button', { name: 'Consultar anticipo pendiente' }));
    await screen.findByText(/Aún no hay un resultado confirmado/); expect(operaciones).toHaveLength(1);
    await enviar(60000); expect(operaciones).toHaveLength(1); expect(intencionPendiente(actor, RUTA)?.key).toBe(key);
    await enviar(); expect(operaciones).toHaveLength(2); expect(operaciones[1].key).toBe(key); expect(efectos).toBe(1);
  });
  it('la fecha forma parte de la intención sin reemplazar GUID al cambiarla', async () => {
    const vista = mostrar(); await enviar(); const key = operaciones[0].key;
    fireEvent.change(vista.container.querySelector('input[type="date"]')!, { target: { value: '2026-12-02' } });
    await enviar(); expect(operaciones).toHaveLength(1); expect(intencionPendiente(actor, RUTA)?.key).toBe(key);
    expect(await screen.findByText(/Hay una operación pendiente/)).toBeInTheDocument();
  });
  it('un anticipo confirmado permite una nueva intención legítima dentro del cupo disponible', async () => {
    cortar = false; mostrar(); await enviar(); const key = operaciones[0].key;
    expect(await screen.findByRole('status')).toHaveTextContent('Anticipo #1 confirmado');
    await enviar(); expect(operaciones).toHaveLength(2); expect(operaciones[1].key).not.toBe(key); expect(efectos).toBe(2);
  });
  it('cambiar de actor después de abrir el formulario impide enviar', async () => {
    mostrar(); await screen.findByPlaceholderText('100000');
    localStorage.setItem('xpay_token', 'otra-sesion'); await enviar();
    expect(operaciones).toHaveLength(0); expect(efectos).toBe(0); expect(await screen.findByText(/Tu sesión cambió/)).toBeInTheDocument();
  });
  it('fallo al guardar la intención impide cualquier POST financiero', async () => {
    mostrar(); await screen.findByPlaceholderText('100000');
    const guardar = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new Error('Sin persistencia sintética'); });
    try { await enviar(); expect(await screen.findByText('Sin persistencia sintética')).toBeInTheDocument(); expect(operaciones).toHaveLength(0); }
    finally { guardar.mockRestore(); }
  });
  it.each(['', '2026-12-01'])('migra el legado sin actor y fecha "%s" conservando GUID, luego recupera GET propio sin POST', async fecha => {
    sessionStorage.setItem(LEGADO, JSON.stringify({ key: KEY, intencion: `50000.00|${fecha}` })); recibos.set(KEY, anticipo()); efectos = 1; usado = 50000;
    mostrar(); await screen.findByRole('button', { name: 'Consultar anticipo pendiente' });
    expect(intencionPendiente(actor, RUTA)?.key).toBe(KEY); expect(sessionStorage.getItem(LEGADO)).toBeNull();
    expect((await prepararIntencion(actor, RUTA, { valorSolicitado: 50000, fechaSimulada: fecha || null })).intencion.key).toBe(KEY);
    fireEvent.click(screen.getByRole('button', { name: 'Consultar anticipo pendiente' }));
    expect(await screen.findByRole('status')).toHaveTextContent('Anticipo #1 confirmado'); expect(operaciones).toHaveLength(0); expect(efectos).toBe(1);
  });
  it('un legado corrupto bloquea la confirmación sin borrarlo ni generar otra GUID', async () => {
    sessionStorage.setItem(LEGADO, '{corrupto'); mostrar(); await screen.findByText(/Contacta a XPAY antes de solicitar otro/);
    await enviar(); expect(screen.getByRole('button', { name: 'Solicitar anticipo' })).toBeDisabled();
    expect(operaciones).toHaveLength(0); expect(journals()).toHaveLength(0); expect(sessionStorage.getItem(LEGADO)).toBe('{corrupto');
  });
  it('fallo de persistencia al migrar conserva el legado y bloquea el POST', async () => {
    sessionStorage.setItem(LEGADO, JSON.stringify({ key: KEY, intencion: '50000.00|' }));
    const guardar = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new Error('Sin persistencia sintética'); });
    try { mostrar(); await screen.findByText('Sin persistencia sintética'); await enviar();
      expect(screen.getByRole('button', { name: 'Solicitar anticipo' })).toBeDisabled(); expect(operaciones).toHaveLength(0); expect(sessionStorage.getItem(LEGADO)).not.toBeNull(); }
    finally { guardar.mockRestore(); }
  });
  it('un journal actual conflictivo no se sobrescribe al migrar el legado', async () => {
    const nuevo = await prepararIntencion(actor, RUTA, { valorSolicitado: 50000, fechaSimulada: null });
    sessionStorage.setItem(LEGADO, JSON.stringify({ key: KEY, intencion: '50000.00|' }));
    await expect(migrarAnticipoLegado(actor)).rejects.toThrow('dos registros');
    expect(intencionPendiente(actor, RUTA)?.key).toBe(nuevo.intencion.key); expect(sessionStorage.getItem(LEGADO)).not.toBeNull(); expect(operaciones).toHaveLength(0);
  });
});
