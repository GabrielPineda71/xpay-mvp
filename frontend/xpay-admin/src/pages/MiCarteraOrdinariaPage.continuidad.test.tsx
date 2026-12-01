import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { MiCarteraOrdinariaPage } from './MiCarteraOrdinariaPage.tsx';
import { ApiError, HttpUncertainError } from '../api/client.ts';
const mockGet = vi.fn(); const mockPost = vi.fn();
vi.mock('../api/client.ts', async () => ({ ...await vi.importActual<typeof import('../api/client.ts')>('../api/client.ts'),
  get: (...a: unknown[]) => mockGet(...a), post: (...a: unknown[]) => mockPost(...a) }));
const actor = { idUsuario: 31, idPersona: 41, token: 'token-sintetico-cartera' };
const RUTA = '/api/cartera-ordinaria/pagar-cuota-wallet';
const RESULTADO = { idPago: 77, idTransaccionLedger: 88, valorPago: 100,
  saldoWalletAntes: 1000, saldoWalletDespues: 900, cupoUsadoAntes: 500, cupoUsadoDespues: 400,
  cupoDisponibleAntes: 500, cupoDisponibleDespues: 600, capitalPagado: 100, interesesPagados: 0,
  avalPagado: 0, adminPagado: 0, ivaPagado: 0, cuotasAfectadas: [] };
let recuperacion: 'resultado' | '404';
beforeEach(() => {
  localStorage.clear(); sessionStorage.clear();
  localStorage.setItem('xpay_user', JSON.stringify(actor)); localStorage.setItem('xpay_token', actor.token);
  mockGet.mockReset(); mockPost.mockReset(); recuperacion = 'resultado';
  mockGet.mockImplementation((url: string) => {
    if (url.endsWith('/mi-cupo')) return Promise.resolve({ idCupo: 1, idWallet: 2, cupoAprobado: 1000, cupoUsado: 500, cupoDisponible: 500, estado: 'ACTIVO' });
    if (url.endsWith('/mis-creditos')) return Promise.resolve([{ idUtilizacion: 9, nroCredito: 9, tipoUtilizacion: 'AVANCE_WALLET',
      valorCapital: 500, estado: 'ACTIVO', fechaDesembolso: null, totalCuotas: 5, cuotasPagadas: 0,
      saldoPendiente: 500, proximaCuota: 1, valorProximaCuota: 100 }]);
    if (url.startsWith('/api/reportes/wallet/')) return Promise.resolve({ success: true, data: { saldoDisponible: 1000 } });
    if (url.includes('/pagos/intentos/')) return recuperacion === 'resultado'
      ? Promise.resolve({ success: true, data: RESULTADO }) : Promise.reject(new ApiError('Aún sin resultado', 404));
    if (url.endsWith('/disponibilidad')) return Promise.resolve({ disponible: false, habilitado: false, requierePrimerApellido: false, estado: 'NO_DISPONIBLE', mensaje: 'No disponible.' });
    if (url.endsWith('/mi-solicitud-actual')) return Promise.resolve({ solicitud: null });
    return Promise.reject(new Error('GET no previsto por la prueba sintética.'));
  });
});
const mostrar = () => render(<MemoryRouter><MiCarteraOrdinariaPage /></MemoryRouter>);
async function confirmar(user: ReturnType<typeof userEvent.setup>) {
  await user.click(await screen.findByRole('button', { name: 'Pagar desde Wallet' }));
  await user.type(screen.getByLabelText(/PIN transaccional/), '258014');
  await user.click(screen.getByRole('button', { name: 'Confirmar pago' }));
}
describe('Continuidad del abono a cartera desde Wallet', () => {
  it('conserva GUID tras respuesta perdida y recupera por GET después de recargar sin otro abono', async () => {
    mockPost.mockRejectedValue(new HttpUncertainError('Respuesta perdida sintética'));
    const vista = mostrar(); await confirmar(userEvent.setup());
    await screen.findByRole('button', { name: 'Consultar pago pendiente' });
    const key = mockPost.mock.calls[0][2]['Idempotency-Key']; expect(key).toMatch(/^[a-f0-9-]{36}$/i);
    expect(mockPost.mock.calls[0][1]).toEqual({ idUtilizacion: 9, valorPago: 100, pin: '258014' });
    expect(screen.getByLabelText(/PIN transaccional/)).toHaveValue('');
    const journal = Object.keys(localStorage).filter(k => k.startsWith('xpay_operacion_pendiente:')).map(k => localStorage.getItem(k)).join('');
    expect(journal).not.toContain('258014'); expect(journal).not.toContain(actor.token);
    vista.unmount(); mostrar();
    await userEvent.setup().click(await screen.findByRole('button', { name: 'Consultar pago pendiente' }));
    expect(await screen.findByRole('status')).toHaveTextContent('Pago confirmado #77');
    expect(mockGet).toHaveBeenCalledWith(`/api/cartera-ordinaria/pagos/intentos/${key}`);
    expect(mockPost).toHaveBeenCalledTimes(1);
    expect(Object.keys(localStorage).filter(k => k.startsWith('xpay_operacion_pendiente:'))).toHaveLength(0);
  });
  it('GET404 mantiene intención y solo confirma de nuevo por clic con la misma GUID', async () => {
    recuperacion = '404';
    mockPost.mockRejectedValueOnce(new HttpUncertainError('Corte sintético')).mockResolvedValueOnce(RESULTADO);
    mostrar(); const user = userEvent.setup(); await confirmar(user);
    await user.click(await screen.findByRole('button', { name: 'Consultar pago pendiente' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Aún no hay un resultado confirmado');
    expect(mockPost).toHaveBeenCalledTimes(1);
    await user.type(screen.getByLabelText(/PIN transaccional/), '258014');
    await user.click(screen.getByRole('button', { name: 'Confirmar pago' }));
    await screen.findByText('Pago aplicado #77');
    expect(mockPost.mock.calls[1][2]['Idempotency-Key']).toBe(mockPost.mock.calls[0][2]['Idempotency-Key']);
  });
  it('un 500 semántico conserva la operación pendiente y no genera otro POST automático', async () => {
    mockPost.mockRejectedValue(new ApiError('Error interno sintético', 500));
    mostrar(); await confirmar(userEvent.setup());
    await screen.findByText('Error interno sintético');
    expect(screen.getByRole('button', { name: 'Consultar pago pendiente' })).toBeInTheDocument();
    expect(mockPost).toHaveBeenCalledTimes(1);
    expect(Object.keys(localStorage).filter(k => k.startsWith('xpay_operacion_pendiente:'))).toHaveLength(1);
  });
});
