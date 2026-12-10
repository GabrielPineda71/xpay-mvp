// Cliente HTTP y páginas reales. Backend/ledger/caja se sustituyen en memoria;
// no hay red, efectivo, crédito ni identidades reales en estas pruebas.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { MiCarteraOrdinariaPage } from './MiCarteraOrdinariaPage.tsx';
import { MiComercioPage } from './MiComercioPage.tsx';
import type { AuthUser } from '../auth/AuthContext.tsx';

const actor: AuthUser = { idUsuario: 31, idPersona: 41, usuario: 'cajero.sintetico', roles: ['COMERCIO'], estado: 'ACTIVO',
  token: 'token-sintetico-sin-validez', requiereCambioClave: false };
vi.mock('../auth/AuthContext.tsx', async () => ({ ...await vi.importActual('../auth/AuthContext.tsx'),
  useAuth: () => ({ user: actor, logout: vi.fn() }) }));
vi.mock('qrcode', () => ({ default: { toDataURL: vi.fn(async () => 'data:image/mock;text,sintetico') } }));

const AVANCE = '/api/cartera-ordinaria/confirmar-avance-wallet';
const COMPRA_QR = '/api/cartera-ordinaria/pagar-qr-con-cupo';
const EFECTIVO = '/api/comercio/wallet-recargas';
const fetchSimulado = vi.fn();
let cortar: boolean;
let consulta404: boolean;
let efectos: number;
let operaciones: { ruta: string; key: string; body: Record<string, unknown> }[];
let recibos: Map<string, unknown>;
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

async function receptor(input: RequestInfo | URL, init?: RequestInit): Promise<Response> {
  const url = new URL(String(input), 'https://qa-sintetico.invalid');
  const ruta = url.pathname; const metodo = init?.method ?? 'GET';
  if (metodo === 'GET') {
    if (ruta.startsWith('/api/cartera-ordinaria/avances/intentos/') || ruta.startsWith('/api/cartera-ordinaria/qr/intentos/') || ruta.startsWith(EFECTIVO + '/intentos/')) {
      const key = ruta.substring(ruta.lastIndexOf('/') + 1);
      return consulta404 || !recibos.has(key) ? json({ message: 'No hay resultado final sintético.' }, 404) : json({ success: true, data: recibos.get(key) });
    }
    if (ruta === '/api/cartera-ordinaria/mi-cupo') return json({ idCupo: 1, idWallet: 2, cupoAprobado: 100000,
      cupoUsado: 0, cupoDisponible: 100000, estado: 'ACTIVO' });
    if (ruta === '/api/cartera-ordinaria/mis-creditos') return json([]);
    if (ruta === '/api/qr/resolver') return json({ success: true, data: {
      codigoQr: 'QR-SINTETICO', idComercio: 3, nombreComercio: 'Comercio sintético', idTienda: 4, nombreTienda: 'Sede sintética',
    } });
    if (ruta.endsWith('/disponibilidad')) return json({ disponible: false, habilitado: false, requierePrimerApellido: false,
      estado: 'NO_DISPONIBLE', mensaje: 'No disponible en esta prueba.' });
    if (ruta.endsWith('/mi-solicitud-actual')) return json({ solicitud: null });
    if (ruta.startsWith('/api/reportes/wallet/')) return json({ success: true, data: { saldoDisponible: 100000 } });
    if (ruta === '/api/comercio/mi-scope') return json({ success: true, data: { idUsuario: actor.idUsuario, rolComercio: 'CAJERO',
      idComercioExistente: 3, idComercioAliado: 3, puedeVerTodoComercio: false, puedeEnviarBreb: false } });
    if (ruta === '/api/comercio/dashboard') return json({ success: true, data: { saldoDisponible: 0, totalVentas: 0,
      valorTotalVentas: 0, ventasContingencia: 0, ventasLiquidadas: 0 } });
    if (ruta === EFECTIVO + '/buscar-usuario') return json({ success: true, data: [{ idUsuario: 8, nombreUsuario: 'cliente.sintetico',
      nombreCompleto: 'Persona de prueba', documento: 'DOC-SINTETICO', celular: null, idWallet: 4, saldoActual: null, estadoWallet: 'ACTIVA' }] });
    if (ruta === '/api/comercio/ventas-disponibilidad/resumen') return json({ success: true, data: { totalNoDisponibleBruto: 0,
      totalDescuentoConvenio: 0, totalIvaConvenio: 0, totalNoDisponibleNetoProgramado: 0, totalDisponibleBruto: 0,
      totalLiquidado: 0, cantidadNoDisponible: 0, valorEstimadoProximaLiberacion: 0 } });
    if (ruta === '/api/breb/mi-llave/comercio') return json({ success: true, data: null });
    if (['/api/comercio/ventas', '/api/comercios/retiros', '/api/comercio/mi-qr', '/api/breb/mis-retiros/comercio',
      '/api/comercio/ventas-no-disponibles', EFECTIVO + '/mis-recargas', '/api/comercio/wallet-cierres/mis-cierres'].includes(ruta))
      return json({ success: true, data: [] });
  }
  if (metodo === 'POST' && ruta === '/api/cartera-ordinaria/simular') {
    const body = JSON.parse(String(init?.body));
    return json({ ...body, tasaEmv: 2, porcAval: 0, porcAdmin: 0, aplicaIva: false, porcIva: 0,
      totalCuotas: body.plazoMeses, valorCuota: 100, valorTotalIntereses: 0, valorTotalAval: 0,
      valorTotalAdmin: 0, valorTotalIva: 0, valorTotalPagar: body.valorCapital, cuotas: [] });
  }
  if (metodo === 'POST' && [AVANCE, COMPRA_QR, EFECTIVO].includes(ruta)) {
    const body = JSON.parse(String(init?.body)); const key = new Headers(init?.headers).get('Idempotency-Key')!;
    operaciones.push({ ruta, key, body });
    expect(key).toMatch(/^[a-f0-9-]{36}$/i); expect(body.pin).toBe('258014');
    let data = recibos.get(key);
    if (!data) {
      efectos++;
      data = ruta === AVANCE ? { idUtilizacion: efectos, tipoUtilizacion: 'AVANCE_WALLET', valorCapital: body.valorCapital,
        estado: 'DESEMBOLSADO', fechaDesembolso: '2026-12-01T18:00:00Z', nuevoSaldoWallet: 105000, nuevoCupoDisponible: 95000, cuotas: [] }
        : ruta === COMPRA_QR ? { idUtilizacion: efectos, idVentaQr: efectos, idTransaccionLedger: efectos,
          valorCompra: body.valorCompra, nuevoCupoUsado: body.valorCompra, nuevoCupoDisponible: 100000 - Number(body.valorCompra),
          estadoUtilizacion: 'DESEMBOLSADO', estadoVentaQr: 'CONTINGENCIA' }
        : { idRecarga: efectos, idTransaccionLedger: efectos, idWallet: 4, idUsuarioWallet: 8, valor: body.valor,
          saldoWalletAntes: null, saldoWalletDespues: null, idComercio: 3, idTienda: 3, idUsuarioCajero: actor.idUsuario,
          estado: 'APROBADA', fechaRecarga: '2026-12-01T18:00:00Z', comprobanteTexto: `Recarga sintética #${efectos}` };
      recibos.set(key, data);
    }
    if (cortar) { cortar = false; throw new TypeError('Respuesta perdida después del commit sintético.'); }
    return ruta === EFECTIVO ? json({ success: true, data }) : json(data);
  }
  throw new Error(`Transporte cerrado: ${metodo} ${ruta}`);
}

beforeEach(() => {
  localStorage.clear(); sessionStorage.clear();
  localStorage.setItem('xpay_user', JSON.stringify(actor)); localStorage.setItem('xpay_token', actor.token);
  cortar = true; consulta404 = false; efectos = 0; operaciones = []; recibos = new Map();
  fetchSimulado.mockReset().mockImplementation(receptor); vi.stubGlobal('fetch', fetchSimulado);
});
afterEach(() => vi.unstubAllGlobals());
const journals = () => Object.keys(localStorage).filter(k => k.startsWith('xpay_operacion_pendiente:'));
const mostrarAvance = (entrada = '/') => render(<MemoryRouter initialEntries={[entrada]}><MiCarteraOrdinariaPage /></MemoryRouter>);
async function simularAvance(valor = 5000) {
  const modo = await screen.findByRole('button', { name: 'Desembolsar a mi Wallet' });
  if (modo.getAttribute('aria-pressed') !== 'true') fireEvent.click(modo);
  fireEvent.change(screen.getByPlaceholderText('Ej: 500000'), { target: { value: String(valor) } });
  await waitFor(() => expect(screen.getByRole('button', { name: 'Simular' })).toBeEnabled());
  fireEvent.click(screen.getByRole('button', { name: 'Simular' }));
  await screen.findByRole('button', { name: 'Desembolsar a Wallet' });
}
async function confirmarAvance() {
  const casilla = screen.getByRole('checkbox') as HTMLInputElement;
  const pin = screen.getByLabelText(/PIN transaccional/);
  fireEvent.click(casilla);
  fireEvent.change(pin, { target: { value: '258014' } });
  const confirmar = screen.getByRole('button', { name: 'Desembolsar a Wallet' });
  // La presencia del botón no implica que la migración/readiness haya terminado.
  await waitFor(() => expect(confirmar).toBeEnabled());
  fireEvent.click(confirmar);
  // Una consulta negativa del spinner podía resolver antes de un clic ignorado.
  // Esperamos el cierre de la confirmación o el reset de sus controles reales.
  await waitFor(() => {
    if (document.body.contains(casilla)) expect(casilla).not.toBeChecked();
    if (document.body.contains(pin)) expect(pin).toHaveValue('');
  });
}
async function seleccionarCliente() {
  fireEvent.change(await screen.findByLabelText('Buscar usuario por documento, celular o usuario'), { target: { value: 'cliente.sintetico' } });
  fireEvent.click(screen.getByRole('button', { name: 'Buscar' }));
  fireEvent.click(await screen.findByRole('button', { name: 'Seleccionar' }));
}
async function confirmarEfectivo(valor = 5000) {
  fireEvent.change(screen.getByLabelText('Valor recibido en efectivo (COP)'), { target: { value: String(valor) } });
  fireEvent.change(screen.getByLabelText(/PIN transaccional/), { target: { value: '258014' } });
  fireEvent.change(screen.getByLabelText('Observaciones (opcional)'), { target: { value: 'NOTA SINTETICA NO PERSISTIR' } });
  fireEvent.click(screen.getByRole('button', { name: 'Confirmar recarga' }));
  await waitFor(() => expect(screen.queryByRole('button', { name: 'Procesando...' })).not.toBeInTheDocument());
}

describe('Continuidad ampliada QA sin proveedores', () => {
  it('avance: corte tras commit y recarga recuperan por GET sin otro crédito ni PIN; después permite uno nuevo', async () => {
    const vista = mostrarAvance(); await simularAvance(); await confirmarAvance();
    expect(operaciones).toHaveLength(1); expect(efectos).toBe(1); const key = operaciones[0].key;
    expect(screen.getByLabelText(/PIN transaccional/)).toHaveValue('');
    expect(localStorage.getItem(journals()[0])).not.toMatch(/258014|token-sintetico|plazoMeses/);
    vista.unmount(); mostrarAvance();
    fireEvent.click(await screen.findByRole('button', { name: 'Consultar desembolso pendiente' }));
    expect(await screen.findByRole('status')).toHaveTextContent('Desembolso confirmado #1');
    expect(operaciones).toHaveLength(1); expect(efectos).toBe(1); expect(journals()).toHaveLength(0);
    expect(fetchSimulado.mock.calls.some(([u]) => String(u).endsWith(`/avances/intentos/${key}`))).toBe(true);
    await simularAvance(); await confirmarAvance();
    expect(operaciones).toHaveLength(2); expect(operaciones[1].key).not.toBe(key); expect(efectos).toBe(2);
  });
  it('avance: GET404 conserva identidad, bloquea otro monto y sólo reintenta el original por clic', async () => {
    mostrarAvance(); await simularAvance(); await confirmarAvance(); const key = operaciones[0].key;
    consulta404 = true; fireEvent.click(screen.getByRole('button', { name: 'Consultar desembolso pendiente' }));
    expect(await screen.findByText(/Aún no hay un resultado confirmado/)).toBeInTheDocument();
    expect(operaciones).toHaveLength(1);
    await simularAvance(6000); await confirmarAvance();
    expect(operaciones).toHaveLength(1); expect(efectos).toBe(1);
    await simularAvance(); await confirmarAvance();
    expect(operaciones).toHaveLength(2); expect(operaciones[1].key).toBe(key); expect(efectos).toBe(1);
  });
  it('avance: sin persistencia no se envía el desembolso', async () => {
    mostrarAvance(); await simularAvance();
    const guardar = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new DOMException('Sin espacio sintético', 'QuotaExceededError'); });
    try { await confirmarAvance(); expect(await screen.findByText(/Sin espacio sintético|Error al confirmar el desembolso/)).toBeInTheDocument();
      expect(operaciones).toHaveLength(0); expect(efectos).toBe(0); }
    finally { guardar.mockRestore(); }
  });
  it('entrar desde QR y simular no compra; la confirmación exige consentimiento y PIN de seis dígitos', async () => {
    mostrarAvance('/?origen=QR&qrCode=QR-SINTETICO&valor=5000');
    await waitFor(() => expect(screen.getByRole('button', { name: 'Simular' })).toBeEnabled());
    await screen.findByText('Comercio sintético');
    expect(operaciones).toHaveLength(0);
    expect(fetchSimulado.mock.calls.some(([u, init]) => String(u).endsWith(COMPRA_QR) && init?.method === 'POST')).toBe(false);
    fireEvent.click(screen.getByRole('button', { name: 'Simular' }));
    const confirmar = await screen.findByRole('button', { name: 'Confirmar compra con cupo' });
    expect(confirmar).toBeDisabled();
    fireEvent.click(screen.getByRole('checkbox'));
    expect(confirmar).toBeDisabled();
    fireEvent.change(screen.getByLabelText(/PIN transaccional/), { target: { value: '25801' } });
    expect(confirmar).toBeDisabled();
    fireEvent.change(screen.getByLabelText(/PIN transaccional/), { target: { value: '258014' } });
    expect(confirmar).toBeEnabled();
    expect(operaciones).toHaveLength(0); expect(efectos).toBe(0); expect(journals()).toHaveLength(0);
    expect(fetchSimulado.mock.calls.some(([u, init]) => String(u).endsWith(COMPRA_QR) && init?.method === 'POST')).toBe(false);
  });
  it('compra QR: corte y GET404 conservan la misma intención; sólo el reintento explícito reproduce el recibo', async () => {
    mostrarAvance('/?origen=QR&qrCode=QR-SINTETICO&valor=5000');
    await waitFor(() => expect(screen.getByRole('button', { name: 'Simular' })).toBeEnabled());
    fireEvent.click(screen.getByRole('button', { name: 'Simular' }));
    await screen.findByRole('button', { name: 'Confirmar compra con cupo' });
    const confirmar = async () => {
      fireEvent.click(screen.getByRole('checkbox'));
      fireEvent.change(screen.getByLabelText(/PIN transaccional/), { target: { value: '258014' } });
      fireEvent.click(screen.getByRole('button', { name: 'Confirmar compra con cupo' }));
    };
    await confirmar();
    await screen.findByRole('button', { name: 'Consultar compra pendiente' });
    await waitFor(() => expect(screen.getByLabelText(/PIN transaccional/)).toHaveValue(''));
    expect(operaciones).toHaveLength(1); expect(efectos).toBe(1); const key = operaciones[0].key;
    expect(operaciones[0].ruta).toBe(COMPRA_QR);
    expect(operaciones[0].body).toEqual({ qrCode: 'QR-SINTETICO', valorCompra: 5000, plazoMeses: 12, frecuencia: 'MENSUAL', pin: '258014' });
    expect(localStorage.getItem(journals()[0])).not.toMatch(/258014|token-sintetico/);
    consulta404 = true;
    fireEvent.click(screen.getByRole('button', { name: 'Consultar compra pendiente' }));
    await screen.findByText(/Aún no hay una compra confirmada/);
    expect(operaciones).toHaveLength(1); expect(efectos).toBe(1); expect(journals()).toHaveLength(1);
    expect(fetchSimulado.mock.calls.some(([u]) => String(u).endsWith(`/qr/intentos/${key}`))).toBe(true);
    await confirmar();
    await screen.findByText(/Compra confirmada #1/);
    expect(operaciones).toHaveLength(2); expect(operaciones[1].key).toBe(key); expect(efectos).toBe(1);
    expect(journals()).toHaveLength(0);
  });
  it('efectivo: recupera recibo tras corte y recarga sin reconstruir observaciones; permite nueva recarga legítima', async () => {
    const vista = render(<MemoryRouter><MiComercioPage /></MemoryRouter>); await seleccionarCliente(); await confirmarEfectivo();
    expect(operaciones).toHaveLength(1); expect(efectos).toBe(1); const key = operaciones[0].key;
    expect(screen.getByLabelText(/PIN transaccional/)).toHaveValue('');
    expect(localStorage.getItem(journals()[0])).not.toMatch(/258014|token-sintetico|NOTA SINTETICA/);
    vista.unmount(); render(<MemoryRouter><MiComercioPage /></MemoryRouter>);
    fireEvent.click(await screen.findByRole('button', { name: 'Consultar recarga pendiente' }));
    expect(await screen.findByText('Recarga confirmada #1')).toBeInTheDocument();
    expect(operaciones).toHaveLength(1); expect(efectos).toBe(1); expect(journals()).toHaveLength(0);
    expect(fetchSimulado.mock.calls.some(([u]) => String(u).endsWith(`/wallet-recargas/intentos/${key}`))).toBe(true);
    fireEvent.click(screen.getByRole('button', { name: 'Nueva recarga' })); await seleccionarCliente(); await confirmarEfectivo();
    expect(operaciones).toHaveLength(2); expect(operaciones[1].key).not.toBe(key); expect(efectos).toBe(2);
  });
  it('efectivo: GET404 y cambio de monto conservan identidad; repetir los mismos datos no acredita dos veces', async () => {
    render(<MemoryRouter><MiComercioPage /></MemoryRouter>); await seleccionarCliente(); await confirmarEfectivo(); const key = operaciones[0].key;
    consulta404 = true; fireEvent.click(screen.getByRole('button', { name: 'Consultar recarga pendiente' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Aún no hay un resultado confirmado');
    await confirmarEfectivo(6000); expect(operaciones).toHaveLength(1);
    await confirmarEfectivo(); expect(operaciones).toHaveLength(2); expect(operaciones[1].key).toBe(key); expect(efectos).toBe(1);
  });
  it('efectivo: cambiar de sesión antes del clic bloquea el cajero anterior', async () => {
    render(<MemoryRouter><MiComercioPage /></MemoryRouter>); await seleccionarCliente();
    localStorage.setItem('xpay_token', 'token-otro-actor'); await confirmarEfectivo();
    expect(operaciones).toHaveLength(0); expect(efectos).toBe(0);
    expect(await screen.findByText(/Tu sesión cambió/)).toBeInTheDocument();
  });
  it.each(['avance', 'efectivo'] as const)('%s: PIN incorrecto en un reintento no borra un resultado original incierto', async tipo => {
    const ruta = tipo === 'avance' ? AVANCE : EFECTIVO;
    if (tipo === 'avance') { mostrarAvance(); await simularAvance(); await confirmarAvance(); }
    else { render(<MemoryRouter><MiComercioPage /></MemoryRouter>); await seleccionarCliente(); await confirmarEfectivo(); }
    const key = operaciones[0].key;
    fetchSimulado.mockImplementation((input: RequestInfo | URL, init?: RequestInit) =>
      String(input).endsWith(ruta) && init?.method === 'POST'
        ? Promise.resolve(json({ codigo: 'PIN_INCORRECTO', message: 'PIN sintético incorrecto.' }, 400)) : receptor(input, init));
    if (tipo === 'avance') await confirmarAvance(); else await confirmarEfectivo();
    expect(await screen.findByText('PIN sintético incorrecto.')).toBeInTheDocument();
    expect(JSON.parse(localStorage.getItem(journals()[0])!).key).toBe(key);
    expect(efectos).toBe(1);
    fireEvent.click(screen.getByRole('button', { name: tipo === 'avance' ? 'Consultar desembolso pendiente' : 'Consultar recarga pendiente' }));
    if (tipo === 'avance') expect(await screen.findByRole('status')).toHaveTextContent('Desembolso confirmado #1');
    else expect(await screen.findByText('Recarga confirmada #1')).toBeInTheDocument();
    expect(journals()).toHaveLength(0); expect(efectos).toBe(1);
    expect(fetchSimulado.mock.calls.filter(([u, init]) => String(u).endsWith(ruta) && init?.method === 'POST')).toHaveLength(2);
  });
  it('efectivo: sin persistencia no se registra una recarga', async () => {
    render(<MemoryRouter><MiComercioPage /></MemoryRouter>); await seleccionarCliente();
    const guardar = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new DOMException('Sin espacio sintético', 'QuotaExceededError'); });
    try { await confirmarEfectivo(); expect(await screen.findByText('Sin espacio sintético')).toBeInTheDocument();
      expect(operaciones).toHaveLength(0); expect(efectos).toBe(0); }
    finally { guardar.mockRestore(); }
  });
});
