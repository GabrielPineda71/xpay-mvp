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
const VERSION = 'ANTICIPO_DESCUENTO_NOMINA_20261210_V1';
const TEXTO = 'Autorizo de forma expresa e irrevocable el descuento del valor total de este anticipo del próximo pago de mi nómina o de mi liquidación si termina mi contrato antes del descuento, dentro de los límites legales aplicables.';
const fetchSimulado = vi.fn();
let cortar: boolean; let consulta404: boolean; let pinIncorrecto: boolean;
let efectos: number; let usado: number;
let anteriores: ReturnType<typeof anticipo>[]; let historial: ReturnType<typeof anticipo>[];
let cupoBloqueadoIncoherente: boolean; let sinCorte: boolean; let diaPagoBloqueado: boolean;
let operaciones: { key: string; body: { valorSolicitado: number; pin: string; fechaSimulada?: string; autorizaDescuentoNomina: boolean; versionAutorizacionDescuento: string } }[];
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
      periodicidadPago: 'QUINCENAL', anticiposActivos: [...recibos.values()], historialAnticipos: historial,
      versionAutorizacionDescuento: VERSION, textoAutorizacionDescuento: TEXTO,
      puedeSolicitarAnticipo: anteriores.length === 0 && !diaPagoBloqueado && usado < 100000,
      motivoBloqueo: anteriores.length ? 'Espera a que se aplique el pago de los anticipos anteriores.'
        : diaPagoBloqueado ? 'El convenio no permite solicitar anticipos el día de pago.' : null,
      anticiposPendientesAnteriores: anteriores, corteVigente: sinCorte ? null : {
        diaPago: 15, periodoInicio: 1, periodoFin: 14, fechaPago: '2026-12-15', valorPagoProgramado: 1000000,
        porcentajeCupo: 10, cupoBase: 100000, cupoUsado: usado, cupoDisponibleBase: 100000 - usado,
        cupoDisponible: anteriores.length && !cupoBloqueadoIncoherente ? 0 : 100000 - usado, fechaSimulada: '2026-12-01', esDiaPago: diaPagoBloqueado,
      } } });
    if (url.pathname.startsWith(RUTA + '/intentos/')) {
      const key = url.pathname.substring(url.pathname.lastIndexOf('/') + 1); const data = recibos.get(key);
      return consulta404 || !data ? json({ message: 'Sin resultado confirmado sintético' }, 404) : json({ success: true, data });
    }
  }
  if (init?.method === 'POST' && url.pathname === RUTA) {
    const key = new Headers(init.headers).get('Idempotency-Key')!; const body = JSON.parse(String(init.body));
    operaciones.push({ key, body }); expect(key).toMatch(/^[0-9a-f-]{36}$/i); expect(body.pin).toBe('258014');
    expect(body.autorizaDescuentoNomina).toBe(true); expect(body.versionAutorizacionDescuento).toBe(VERSION);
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
  anteriores = []; historial = []; cupoBloqueadoIncoherente = false; sinCorte = false; diaPagoBloqueado = false;
  fetchSimulado.mockReset().mockImplementation(receptor); vi.stubGlobal('fetch', fetchSimulado);
});
afterEach(() => vi.unstubAllGlobals());
const mostrar = () => render(<MiWalletLibranzaPage />);
const journals = () => Object.keys(localStorage).filter(k => k.startsWith('xpay_operacion_pendiente:'));
async function enviar(importe = 50000) {
  fireEvent.change(await screen.findByPlaceholderText('100000'), { target: { value: String(importe) } });
  fireEvent.change(screen.getByLabelText(/PIN transaccional/), { target: { value: '258014' } });
  const autorizacion = screen.getByRole('checkbox', { name: TEXTO }) as HTMLInputElement;
  if (!autorizacion.checked) fireEvent.click(autorizacion);
  fireEvent.click(screen.getByRole('button', { name: /^(Solicitar anticipo|Reintentar anticipo pendiente)$/ }));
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
    expect(screen.getByRole('button', { name: 'Solicitar anticipo' })).toBeDisabled();
    expect(screen.getByRole('alert', { name: 'Solicitudes de anticipo bloqueadas' })).toHaveTextContent('No tienes cupo disponible para solicitar otro anticipo en este corte.');
    expect(screen.queryByRole('region', { name: 'Anticipos anteriores pendientes' })).not.toBeInTheDocument();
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
  it('al aparecer deuda anterior bloquea un formulario ya lleno sin crear intención ni desembolso', async () => {
    mostrar();
    const campo = await screen.findByPlaceholderText('100000');
    fireEvent.change(campo, { target: { value: '50000' } });
    fireEvent.change(screen.getByLabelText(/PIN transaccional/), { target: { value: '258014' } });
    fireEvent.click(screen.getByRole('checkbox', { name: TEXTO }));
    await waitFor(() => expect(screen.getByRole('button', { name: 'Solicitar anticipo' })).toBeEnabled());
    anteriores = [{ ...anticipo(90, 40000), fechaPagoProgramada: '2026-11-30' }];
    cupoBloqueadoIncoherente = true;
    fireEvent.click(screen.getByRole('button', { name: 'Cargar' }));
    await screen.findByRole('alert', { name: 'Solicitudes de anticipo bloqueadas' });
    expect(screen.getByLabelText('Cupo disponible para solicitar')).toHaveTextContent('$ 0');
    expect(screen.getByRole('button', { name: 'Solicitar anticipo' })).toBeDisabled();
    expect(screen.getByRole('region', { name: 'Anticipos anteriores pendientes' })).toHaveTextContent('2026-11-30');
    expect(screen.queryByText('Ya usaste el cupo disponible para este período.')).not.toBeInTheDocument();
    // Un submit programático tampoco puede saltarse el bloqueo de la interfaz.
    fireEvent.submit(campo.closest('form')!);
    await waitFor(() => expect(screen.getAllByRole('alert')).toHaveLength(2));
    expect(operaciones).toHaveLength(0); expect(efectos).toBe(0); expect(journals()).toHaveLength(0);
  });
  it('mantiene visibles y sin duplicar los anteriores marcados PAGADO cuyo pago aún requiere revisión', async () => {
    const previo = { ...anticipo(90, 40000), estado: 'PAGADO', fechaPagoProgramada: '2026-11-30' };
    anteriores = [previo]; historial = [previo];
    mostrar(); await screen.findByRole('alert', { name: 'Solicitudes de anticipo bloqueadas' });
    expect(screen.getByRole('region', { name: 'Anticipos anteriores pendientes' })).toHaveTextContent('Anticipo #90');
    fireEvent.click(screen.getByRole('button', { name: 'Historial (1)' }));
    expect(screen.getByRole('table')).toHaveTextContent('#90');
    expect(screen.getByRole('table')).toHaveTextContent('Pendiente de pago aplicado');
    expect(screen.queryByText('PAGADO')).not.toBeInTheDocument();
    expect(operaciones).toHaveLength(0);
  });
  it('respeta el bloqueo del convenio en día de pago sin inventar una deuda anterior', async () => {
    diaPagoBloqueado = true; mostrar();
    const aviso = await screen.findByRole('alert', { name: 'Solicitudes de anticipo bloqueadas' });
    expect(aviso).toHaveTextContent('El convenio no permite solicitar anticipos el día de pago.');
    expect(screen.getByLabelText('Cupo disponible para solicitar')).toHaveTextContent('$ 0');
    expect(screen.getByRole('button', { name: 'Solicitar anticipo' })).toBeDisabled();
    expect(screen.queryByRole('region', { name: 'Anticipos anteriores pendientes' })).not.toBeInTheDocument();
    expect(operaciones).toHaveLength(0); expect(journals()).toHaveLength(0);
  });
  it.each([false, true])('deuda anterior no impide recuperar GET del journal confirmado (sin corte: %s)', async noHayCorte => {
    const intento = await prepararIntencion(actor, RUTA, { valorSolicitado: 50000, fechaSimulada: null });
    recibos.set(intento.intencion.key, anticipo()); efectos = 1; usado = 50000;
    anteriores = [{ ...anticipo(90, 40000), fechaPagoProgramada: '2026-11-30' }]; sinCorte = noHayCorte;
    mostrar(); fireEvent.click(await screen.findByRole('button', { name: 'Consultar anticipo pendiente' }));
    expect(await screen.findByRole('status')).toHaveTextContent('Anticipo #1 confirmado');
    expect(efectos).toBe(1); expect(operaciones).toHaveLength(0); expect(journals()).toHaveLength(0);
    expect(screen.getByRole('alert', { name: 'Solicitudes de anticipo bloqueadas' })).toBeInTheDocument();
  });
  it('GET404 y deuda anterior permiten reintentar solo el journal original, sin otro desembolso', async () => {
    const intento = await prepararIntencion(actor, RUTA, { valorSolicitado: 50000, fechaSimulada: null });
    recibos.set(intento.intencion.key, anticipo()); efectos = 1; usado = 50000; cortar = false;
    anteriores = [{ ...anticipo(90, 40000), fechaPagoProgramada: '2026-11-30' }]; consulta404 = true;
    mostrar(); fireEvent.click(await screen.findByRole('button', { name: 'Consultar anticipo pendiente' }));
    await screen.findByText(/Aún no hay un resultado confirmado/);
    await enviar(60000); expect(operaciones).toHaveLength(0); expect(intencionPendiente(actor, RUTA)?.key).toBe(intento.intencion.key);
    await enviar(50000);
    expect(await screen.findByRole('status')).toHaveTextContent('Anticipo #1 confirmado');
    expect(operaciones).toHaveLength(1); expect(operaciones[0].key).toBe(intento.intencion.key);
    expect(efectos).toBe(1); expect(journals()).toHaveLength(0);
    expect(screen.getByRole('button', { name: 'Solicitar anticipo' })).toBeDisabled();
  });
  it('actualizar tras la aplicación del pago habilita una nueva solicitud dentro del mismo corte', async () => {
    anteriores = [{ ...anticipo(90, 40000), fechaPagoProgramada: '2026-11-30' }]; cortar = false;
    mostrar(); await screen.findByRole('alert', { name: 'Solicitudes de anticipo bloqueadas' });
    anteriores = [];
    fireEvent.click(screen.getByRole('button', { name: 'Actualizar mi cupo' }));
    await waitFor(() => expect(screen.queryByRole('alert', { name: 'Solicitudes de anticipo bloqueadas' })).not.toBeInTheDocument());
    await enviar(50000); expect(await screen.findByRole('status')).toHaveTextContent('Anticipo #1 confirmado');
    expect(operaciones).toHaveLength(1); expect(efectos).toBe(1);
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
