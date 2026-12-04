import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { CobrarPage } from './CobrarPage.tsx';
import { ApiError, HttpUncertainError } from '../../api/client.ts';
import { intencionPendiente } from '../../utils/intencionFinanciera.ts';

const mocked = vi.hoisted(() => ({ crear: vi.fn(), recuperar: vi.fn(), resumen: vi.fn(), sedes: vi.fn(), consultar: vi.fn(), fijos: vi.fn(), ingresos: vi.fn(), crearFijo: vi.fn(),
  user: { idUsuario: 101, idPersona: 201, usuario: 'comercio-sintetico', estado: 'ACTIVO', roles: ['COMERCIO'], token: 'TOKEN-SINTETICO', requiereCambioClave: false } }));
vi.mock('../../auth/AuthContext.tsx', () => ({ useAuth: () => ({ user: mocked.user }) }));
vi.mock('../../api/pasarela.ts', async () => ({ ...await vi.importActual('../../api/pasarela.ts'), crearCobro: mocked.crear, recuperarCobro: mocked.recuperar,
  resumenCobros: mocked.resumen, listarEstablecimientos: mocked.sedes, consultarCobro: mocked.consultar,
  listarQrFijos: mocked.fijos, listarIngresos: mocked.ingresos, crearQrFijo: mocked.crearFijo }));
vi.mock('qrcode', () => ({ default: { toDataURL: vi.fn().mockResolvedValue('data:image/png;base64,cXI=') } }));
const id = '47869ea7-e6c1-4da8-9887-96644ea54016';
const cobro = { idPublico: id, referenciaPedido: 'PEDIDO-1', monto: 5000, moneda: 'COP', estado: 'PENDING', checkoutUrl: 'https://app.example/pagar/seguro', qrData: 'qr-sintetico', venceUtc: '2099-01-01T10:00:00Z', creadoUtc: '2026-12-04T10:00:00Z' };
function sesion() { localStorage.setItem('xpay_user', JSON.stringify(mocked.user)); localStorage.setItem('xpay_token', mocked.user.token); }
function abrir() { return render(<MemoryRouter><CobrarPage /></MemoryRouter>); }
async function completar() {
  await screen.findByRole('button', { name: 'Generar QR del pedido' });
  await waitFor(() => expect(screen.getByRole('combobox', { name: 'Sede' })).toHaveValue('7'));
  await userEvent.type(screen.getByRole('spinbutton', { name: /Valor a cobrar/ }), '5000');
  await userEvent.type(screen.getByRole('textbox', { name: 'Pedido o factura' }), 'PEDIDO-1');
}
beforeEach(() => {
  localStorage.clear(); sesion();
  mocked.crear.mockReset().mockResolvedValue(cobro); mocked.recuperar.mockReset().mockResolvedValue(cobro);
  mocked.consultar.mockReset().mockResolvedValue(cobro); mocked.resumen.mockReset().mockResolvedValue({ totalCobros: 0, puedeCrearCobros: true });
  mocked.sedes.mockReset().mockResolvedValue([{ idEstablecimiento: 7, nombre: 'Sede autorizada' }]);
  mocked.fijos.mockReset().mockResolvedValue([]); mocked.ingresos.mockReset().mockResolvedValue([]); mocked.crearFijo.mockReset();
});
describe('POS: emisión y recuperación de cobros', () => {
  it('respuesta perdida conserva GUID y se recupera por GET incluso después de remontar', async () => {
    mocked.crear.mockRejectedValue(new HttpUncertainError('Se perdió la respuesta'));
    const vista = abrir(); await completar(); await userEvent.click(screen.getByRole('button', { name: 'Generar QR del pedido' }));
    await screen.findByText('Retomemos tu cobro');
    const pendiente = intencionPendiente(mocked.user, '/api/comercio/pasarela/cobros')!;
    expect(pendiente.importe).toBe(5000);
    expect(mocked.crear.mock.calls[0][1]['Idempotency-Key']).toBe(pendiente.key);
    vista.unmount(); abrir(); await screen.findByText('Retomemos tu cobro');
    await userEvent.click(screen.getByRole('button', { name: 'Consultar cobro pendiente' }));
    await screen.findByText('Detalle del cobro');
    expect(mocked.recuperar).toHaveBeenCalledWith(pendiente.key); expect(mocked.crear).toHaveBeenCalledTimes(1);
    expect(intencionPendiente(mocked.user, '/api/comercio/pasarela/cobros')).toBeNull();
  });
  it('503 no ofrece generación ni QR ficticio', async () => {
    mocked.resumen.mockRejectedValue(new ApiError('off', 503)); abrir();
    await screen.findByText('Cobros bancarios no habilitados.');
    expect(screen.queryByRole('button', { name: 'Generar QR del pedido' })).not.toBeInTheDocument(); expect(mocked.crear).not.toHaveBeenCalled();
  });
  it('un rechazo de permisos no se presenta como un cobro creado', async () => {
    mocked.resumen.mockRejectedValue(new ApiError('sin permiso', 403)); abrir();
    await screen.findByText('Tu perfil no tiene permiso para esta opción.'); expect(mocked.crear).not.toHaveBeenCalled();
  });
  it('sin persistencia durable no emite un pedido', async () => {
    abrir(); await completar();
    const guardar = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new DOMException('lleno', 'QuotaExceededError'); });
    try { await userEvent.click(screen.getByRole('button', { name: 'Generar QR del pedido' })); await screen.findByText('No pudimos guardar la solicitud en este dispositivo. No se ha enviado el cobro.'); expect(mocked.crear).not.toHaveBeenCalled(); }
    finally { guardar.mockRestore(); }
  });
  it.each([false, undefined])('sin habilitación explícita (%s) conserva el historial y bloquea crear sin journal nuevo', async habilitada => {
    mocked.resumen.mockResolvedValue({ totalCobros: 5000, puedeCrearCobros: habilitada });
    mocked.ingresos.mockResolvedValue([{ idPublico: id, idQrFijoPublico: id, estado: 'PAID', monto: 5000, moneda: 'COP', fecha: '2026-12-04T10:00:00Z' }]);
    abrir(); await screen.findByText('Los nuevos cobros requieren habilitación de XPAY.');
    expect(screen.getByRole('button', { name: 'Generar QR del pedido' })).toBeDisabled();
    expect(screen.queryByRole('spinbutton', { name: /Valor a cobrar/ })).not.toBeInTheDocument();
    await userEvent.click(screen.getByRole('tab', { name: 'QR fijo' }));
    expect(await screen.findByText('$ 5.000 COP')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Crear QR fijo' })).toBeDisabled();
    expect(mocked.crear).not.toHaveBeenCalled(); expect(mocked.crearFijo).not.toHaveBeenCalled();
    expect(intencionPendiente(mocked.user, '/api/comercio/pasarela/cobros')).toBeNull();
  });
});
