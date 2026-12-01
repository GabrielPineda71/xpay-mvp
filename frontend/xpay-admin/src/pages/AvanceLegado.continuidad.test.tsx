// Compatibilidad con un desembolso incierto del cliente anterior. Páginas y
// journal reales, HTTP sustituido: no se desembolsa ni se consulta a proveedores.
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { MiCarteraOrdinariaPage } from './MiCarteraOrdinariaPage.tsx';
import { ApiError } from '../api/client.ts';
import { intencionPendiente, migrarAvanceLegado, prepararIntencion } from '../utils/intencionFinanciera.ts';
const mockGet = vi.fn(); const mockPost = vi.fn();
vi.mock('../api/client.ts', async () => ({ ...await vi.importActual('../api/client.ts'),
  get: (...args: unknown[]) => mockGet(...args), post: (...args: unknown[]) => mockPost(...args) }));
const actor = { idUsuario: 31, idPersona: 41, token: 'token-sintetico-legado' };
const RUTA = '/api/cartera-ordinaria/confirmar-avance-wallet';
const LEGADO = 'xpay_avance_wallet_idempotency';
const KEY = '11111111-2222-4333-8444-555555555555';
const datos = { tipoUtilizacion: 'AVANCE_WALLET', valorCapital: 5000, plazoMeses: 12, frecuencia: 'MENSUAL' };
const recibo = { idUtilizacion: 7, tipoUtilizacion: 'AVANCE_WALLET', valorCapital: 5000, estado: 'DESEMBOLSADO',
  fechaDesembolso: '2026-12-01T18:00:00Z', nuevoSaldoWallet: 5000, nuevoCupoDisponible: 95000, cuotas: [] };
const sembrar = (intencion = 'AVANCE_WALLET|5000.00|12|MENSUAL', key = KEY) => sessionStorage.setItem(LEGADO, JSON.stringify({ key, intencion }));
beforeEach(() => {
  localStorage.clear(); sessionStorage.clear();
  localStorage.setItem('xpay_user', JSON.stringify(actor)); localStorage.setItem('xpay_token', actor.token);
  mockGet.mockReset().mockImplementation((url: string) => {
    if (url.endsWith('/mi-cupo')) return Promise.resolve({ idCupo: 1, idWallet: 2, cupoAprobado: 100000, cupoUsado: 0, cupoDisponible: 100000, estado: 'ACTIVO' });
    if (url.endsWith('/mis-creditos')) return Promise.resolve([]);
    if (url.startsWith('/api/reportes/wallet/')) return Promise.resolve({ success: true, data: { saldoDisponible: 5000 } });
    if (url.endsWith('/disponibilidad')) return Promise.resolve({ disponible: false, habilitado: false,
      requierePrimerApellido: false, estado: 'NO_DISPONIBLE', mensaje: 'No disponible en esta prueba.' });
    if (url.endsWith('/mi-solicitud-actual')) return Promise.resolve({ solicitud: null });
    if (url === `/api/cartera-ordinaria/avances/intentos/${KEY}`) return Promise.resolve({ success: true, data: recibo });
    return Promise.reject(new Error('GET no previsto por esta prueba sintética.'));
  });
  mockPost.mockReset().mockImplementation((url: string, body: Record<string, unknown>) => {
    if (url.endsWith('/simular')) return Promise.resolve({ ...body, tasaEmv: 0, porcAval: 0, porcAdmin: 0,
      aplicaIva: false, porcIva: 0, totalCuotas: 12, valorCuota: 500, valorTotalIntereses: 0, valorTotalAval: 0,
      valorTotalAdmin: 0, valorTotalIva: 0, valorTotalPagar: body.valorCapital, cuotas: [] });
    if (url === RUTA) return Promise.resolve(recibo);
    return Promise.reject(new Error('POST no previsto por esta prueba sintética.'));
  });
});
const mostrar = () => render(<MemoryRouter><MiCarteraOrdinariaPage /></MemoryRouter>);
const pagos = () => mockPost.mock.calls.filter(([url]) => url === RUTA);
async function simular() {
  fireEvent.click(await screen.findByRole('button', { name: 'Desembolsar a mi Wallet' }));
  fireEvent.change(screen.getByPlaceholderText('Ej: 500000'), { target: { value: '5000' } });
  await waitFor(() => expect(screen.getByRole('button', { name: 'Simular' })).toBeEnabled());
  fireEvent.click(screen.getByRole('button', { name: 'Simular' }));
  await screen.findByLabelText(/PIN transaccional/);
  fireEvent.click(screen.getByRole('checkbox'));
  fireEvent.change(screen.getByLabelText(/PIN transaccional/), { target: { value: '258014' } });
}
describe('Migración segura del intento legado de avance Wallet', () => {
  it('conserva exactamente GUID y huella y sólo elimina el legado después de confirmar persistencia', async () => {
    sembrar();
    const eliminarReal = Storage.prototype.removeItem;
    const eliminar = vi.spyOn(Storage.prototype, 'removeItem').mockImplementation(function (this: Storage, key: string) {
      if (this === sessionStorage && key === LEGADO) expect(intencionPendiente(actor, RUTA)?.key).toBe(KEY);
      return eliminarReal.call(this, key);
    });
    try { expect((await migrarAvanceLegado(actor))?.key).toBe(KEY); } finally { eliminar.mockRestore(); }
    expect((await prepararIntencion(actor, RUTA, datos)).intencion.key).toBe(KEY);
    expect(sessionStorage.getItem(LEGADO)).toBeNull();
    const journal = Object.keys(localStorage).filter(k => k.startsWith('xpay_operacion_pendiente:')).map(k => localStorage.getItem(k)).join('');
    expect(journal).not.toMatch(/token-sintetico|258014|plazoMeses|AVANCE_WALLET\|/);
    expect(pagos()).toHaveLength(0);
  });
  it('actualizar la UI tras una respuesta perdida antigua recupera GET propio sin crear ni reenviar un avance', async () => {
    sembrar(); mostrar();
    fireEvent.click(await screen.findByRole('button', { name: 'Consultar desembolso pendiente' }));
    expect(await screen.findByRole('status')).toHaveTextContent('Desembolso confirmado #7');
    expect(mockGet).toHaveBeenCalledWith(`/api/cartera-ordinaria/avances/intentos/${KEY}`);
    expect(pagos()).toHaveLength(0); expect(intencionPendiente(actor, RUTA)).toBeNull();
  });
  it('un plazo legado de 60 meses conserva GUID y recupera el recibo; las condiciones corresponden al servidor', async () => {
    sembrar('AVANCE_WALLET|5000.00|60|MENSUAL'); mostrar();
    await screen.findByRole('button', { name: 'Consultar desembolso pendiente' });
    expect(intencionPendiente(actor, RUTA)?.key).toBe(KEY);
    expect((await prepararIntencion(actor, RUTA, { ...datos, plazoMeses: 60 })).intencion.key).toBe(KEY);
    fireEvent.click(screen.getByRole('button', { name: 'Consultar desembolso pendiente' }));
    expect(await screen.findByRole('status')).toHaveTextContent('Desembolso confirmado #7');
    expect(mockGet).toHaveBeenCalledWith(`/api/cartera-ordinaria/avances/intentos/${KEY}`);
    expect(pagos()).toHaveLength(0);
  });
  it('GET404 conserva la GUID antigua y sólo el clic con el mismo payload y PIN permite reintentar', async () => {
    sembrar(); const getOriginal = mockGet.getMockImplementation()!;
    mockGet.mockImplementation((url: string) => url.includes('/avances/intentos/')
      ? Promise.reject(new ApiError('Aún sin resultado sintético', 404)) : getOriginal(url));
    mostrar(); fireEvent.click(await screen.findByRole('button', { name: 'Consultar desembolso pendiente' }));
    await screen.findByText(/Aún no hay un resultado confirmado/);
    expect(intencionPendiente(actor, RUTA)?.key).toBe(KEY); expect(pagos()).toHaveLength(0);
    await simular(); fireEvent.click(screen.getByRole('button', { name: 'Desembolsar a Wallet' }));
    await screen.findByText(/Desembolso confirmado #7/);
    expect(pagos()).toHaveLength(1); expect(pagos()[0][2]['Idempotency-Key']).toBe(KEY);
  });
  it('fallo al guardar la migración conserva el legado y bloquea el POST financiero', async () => {
    sembrar();
    const guardar = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new Error('Sin persistencia sintética'); });
    try {
      mostrar(); await screen.findByText('Sin persistencia sintética'); await simular();
      expect(screen.getByRole('button', { name: 'Desembolsar a Wallet' })).toBeDisabled();
      fireEvent.click(screen.getByRole('button', { name: 'Desembolsar a Wallet' }));
      expect(pagos()).toHaveLength(0); expect(sessionStorage.getItem(LEGADO)).not.toBeNull(); expect(intencionPendiente(actor, RUTA)).toBeNull();
    } finally { guardar.mockRestore(); }
  });
  it.each(['{corrupto', JSON.stringify({ key: KEY, intencion: 'AVANCE_WALLET|NaN|12|MENSUAL' }),
    JSON.stringify({ key: KEY, intencion: 'AVANCE_WALLET|5000.00|0|MENSUAL' }),
    JSON.stringify({ key: 'no-guid', intencion: 'AVANCE_WALLET|5000.00|12|MENSUAL' })])('legado corrupto o inválido nunca equivale a ausencia (%s)', async raw => {
    sessionStorage.setItem(LEGADO, raw); mostrar(); await screen.findByText(/Contacta a XPAY antes de solicitar otro/); await simular();
    expect(screen.getByRole('button', { name: 'Desembolsar a Wallet' })).toBeDisabled();
    expect(pagos()).toHaveLength(0); expect(sessionStorage.getItem(LEGADO)).toBe(raw); expect(intencionPendiente(actor, RUTA)).toBeNull();
  });
  it('un journal existente distinto bloquea la migración sin sobrescribir ninguno de los dos', async () => {
    const nuevo = await prepararIntencion(actor, RUTA, datos); sembrar();
    await expect(migrarAvanceLegado(actor)).rejects.toThrow('dos registros');
    expect(intencionPendiente(actor, RUTA)?.key).toBe(nuevo.intencion.key); expect(sessionStorage.getItem(LEGADO)).not.toBeNull(); expect(pagos()).toHaveLength(0);
  });
  it('un journal nuevo corrupto conserva el legado y bloquea la migración', async () => {
    sembrar(); await prepararIntencion(actor, RUTA, datos);
    const key = Object.keys(localStorage).find(k => k.startsWith('xpay_operacion_pendiente:'))!;
    localStorage.setItem(key, '{corrupto');
    await expect(migrarAvanceLegado(actor)).rejects.toThrow('Contacta a XPAY');
    expect(sessionStorage.getItem(LEGADO)).not.toBeNull(); expect(localStorage.getItem(key)).toBe('{corrupto'); expect(pagos()).toHaveLength(0);
  });
  it('cambio de actor mientras se calcula la migración bloquea persistencia y envío', async () => {
    sembrar(); const valor = await crypto.subtle.digest('SHA-256', new TextEncoder().encode('sintético'));
    let resolver!: (buffer: ArrayBuffer) => void;
    const digest = vi.spyOn(crypto.subtle, 'digest').mockImplementationOnce(() => new Promise(resolve => { resolver = resolve; }));
    try {
      const pendiente = migrarAvanceLegado(actor);
      localStorage.setItem('xpay_user', JSON.stringify({ ...actor, idUsuario: 32, token: 'otra-sesion' })); localStorage.setItem('xpay_token', 'otra-sesion');
      resolver(valor); await expect(pendiente).rejects.toThrow('sesión cambió');
      expect(sessionStorage.getItem(LEGADO)).not.toBeNull(); expect(Object.keys(localStorage).filter(k => k.startsWith('xpay_operacion_pendiente:'))).toHaveLength(0);
      expect(pagos()).toHaveLength(0);
    } finally { digest.mockRestore(); }
  });
  it('mientras la migración espera el hash, la confirmación financiera permanece deshabilitada', async () => {
    sembrar(); const digestReal = await crypto.subtle.digest('SHA-256', new TextEncoder().encode('sintético'));
    let resolver!: (buffer: ArrayBuffer) => void;
    const digest = vi.spyOn(crypto.subtle, 'digest').mockImplementationOnce(() => new Promise(resolve => { resolver = resolve; }));
    try {
      mostrar(); await simular(); expect(screen.getByRole('button', { name: 'Desembolsar a Wallet' })).toBeDisabled(); expect(pagos()).toHaveLength(0);
      resolver(digestReal); await screen.findByRole('button', { name: 'Consultar desembolso pendiente' }); expect(pagos()).toHaveLength(0);
    } finally { digest.mockRestore(); }
  });
});
