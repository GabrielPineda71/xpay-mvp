import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { CompraQrCupoPanel } from './CompraQrCupoPanel.tsx';
import { ApiError, HttpUncertainError } from '../../api/client.ts';
const getMock = vi.fn(); const postMock = vi.fn();
vi.mock('../../api/client.ts', async () => ({ ...await vi.importActual<typeof import('../../api/client.ts')>('../../api/client.ts'),
  get: (...a: unknown[]) => getMock(...a), post: (...a: unknown[]) => postMock(...a) }));
const ACTOR = { idUsuario: 71, idPersona: 81, token: 'sesion-sintetica-compra-cupo' };
const RUTA = '/api/cartera-ordinaria/pagar-qr-con-cupo';
const DESTINO = { codigoQr: 'QR-SINTETICO-01', idComercio: 5, nombreComercio: 'Comercio Sintético', idTienda: 6, nombreTienda: 'Sede Sintética' };
const PLAN = { tipoUtilizacion: 'COMPRA_COMERCIO', valorCapital: 50000, plazoMeses: 3, frecuencia: 'QUINCENAL' };
const RECIBO = { idUtilizacion: 99, idVentaQr: 101, idTransaccionLedger: 102, valorCompra: 50000,
  nuevoCupoUsado: 50000, nuevoCupoDisponible: 450000, estadoUtilizacion: 'DESEMBOLSADO', estadoVentaQr: 'CONTINGENCIA' };
let destinoOk: boolean; let lecturaResultado: boolean;
beforeEach(() => {
  localStorage.clear(); sessionStorage.clear(); localStorage.setItem('xpay_user', JSON.stringify(ACTOR)); localStorage.setItem('xpay_token', ACTOR.token);
  getMock.mockReset(); postMock.mockReset(); destinoOk = true; lecturaResultado = true;
  getMock.mockImplementation((url: string) => {
    if (url.startsWith('/api/qr/resolver')) return Promise.resolve({ success: true, data: destinoOk ? DESTINO : { ...DESTINO, codigoQr: 'OTRO-QR' } });
    if (url.includes('/qr/intentos/')) return lecturaResultado ? Promise.resolve({ success: true, data: RECIBO }) : Promise.reject(new ApiError('No confirmado', 404));
    throw new Error('GET fuera de alcance sintético.');
  });
  postMock.mockResolvedValue(RECIBO);
});
const renderPanel = (simulacion: typeof PLAN | null = PLAN) => render(<MemoryRouter><CompraQrCupoPanel codigoQr={DESTINO.codigoQr}
  simulacion={simulacion} cupoUtilizable cupoDisponible={500000} onActualizado={vi.fn()} /></MemoryRouter>);
async function aceptar(user = userEvent.setup()) {
  await user.click(await screen.findByRole('checkbox'));
  await user.type(screen.getByLabelText(/PIN transaccional/), '258014');
  return user;
}
const pendientes = () => Object.keys(localStorage).filter(k => k.startsWith('xpay_operacion_pendiente:')).map(k => JSON.parse(localStorage.getItem(k)!));

describe('Compra QR con el cupo y confirmación explícita', () => {
  it('lee el destinatario real pero no compra al entrar; exige casilla y PIN6', async () => {
    renderPanel(); await screen.findByText('Comercio Sintético');
    expect(postMock).not.toHaveBeenCalled();
    const boton = screen.getByRole('button', { name: 'Confirmar compra con cupo' }); expect(boton).toBeDisabled();
    const user = userEvent.setup(); await user.click(screen.getByRole('checkbox'));
    await user.type(screen.getByLabelText(/PIN transaccional/), '25801'); expect(boton).toBeDisabled();
    await user.type(screen.getByLabelText(/PIN transaccional/), '4'); expect(boton).toBeEnabled();
  });
  it('sin simulación y receptor verificable no ofrece confirmar', async () => {
    renderPanel(null); await screen.findByText('Comercio Sintético');
    expect(screen.queryByRole('button', { name: 'Confirmar compra con cupo' })).not.toBeInTheDocument();
    expect(postMock).not.toHaveBeenCalled();
  });
  it('no usa un preview cuyo QR difiere del pedido', async () => {
    destinoOk = false; renderPanel(); await screen.findByRole('alert');
    expect(screen.queryByRole('checkbox')).not.toBeInTheDocument(); expect(postMock).not.toHaveBeenCalled();
  });
  it('envía datos de la simulación y una sola key; el doble clic no duplica', async () => {
    let resolver: (x: unknown) => void = () => {}; postMock.mockImplementation(() => new Promise(r => { resolver = r; }));
    renderPanel(); const user = await aceptar(); await user.dblClick(screen.getByRole('button', { name: 'Confirmar compra con cupo' }));
    await waitFor(() => expect(postMock).toHaveBeenCalledTimes(1));
    expect(postMock.mock.calls[0][0]).toBe(RUTA);
    expect(postMock.mock.calls[0][1]).toEqual({ qrCode: DESTINO.codigoQr, valorCompra: 50000, plazoMeses: 3, frecuencia: 'QUINCENAL', pin: '258014' });
    expect(postMock.mock.calls[0][2]['Idempotency-Key']).toMatch(/^[a-f0-9-]{36}$/i);
    expect(JSON.stringify(pendientes())).not.toContain('258014'); expect(JSON.stringify(pendientes())).not.toContain(ACTOR.token);
    resolver(RECIBO); await screen.findByText(/Compra confirmada #101/); expect(pendientes()).toHaveLength(0);
  });
  it('respuesta perdida conserva la intención y se recupera por GET tras recargar sin otro POST', async () => {
    postMock.mockRejectedValue(new HttpUncertainError('Respuesta perdida sintética'));
    const vista = renderPanel(); const user = await aceptar(); await user.click(screen.getByRole('button', { name: 'Confirmar compra con cupo' }));
    await screen.findByRole('button', { name: 'Consultar compra pendiente' }); const key = pendientes()[0].key;
    expect(screen.getByLabelText(/PIN transaccional/)).toHaveValue('');
    vista.unmount(); renderPanel();
    await user.click(await screen.findByRole('button', { name: 'Consultar compra pendiente' }));
    await screen.findByText(/Compra confirmada #101/);
    expect(getMock).toHaveBeenCalledWith(`/api/cartera-ordinaria/qr/intentos/${key}`);
    expect(postMock).toHaveBeenCalledTimes(1); expect(pendientes()).toHaveLength(0);
  });
  it('GET404 no elimina la intención ni crea una compra automática', async () => {
    lecturaResultado = false; postMock.mockRejectedValue(new HttpUncertainError('Timeout sintético'));
    renderPanel(); const user = await aceptar(); await user.click(screen.getByRole('button', { name: 'Confirmar compra con cupo' }));
    await user.click(await screen.findByRole('button', { name: 'Consultar compra pendiente' }));
    await screen.findByText(/Aún no hay una compra confirmada/); expect(pendientes()).toHaveLength(1); expect(postMock).toHaveBeenCalledTimes(1);
  });
  it('si cambia la sesión antes de confirmar, no envía la compra', async () => {
    renderPanel(); const user = await aceptar(); localStorage.setItem('xpay_token', 'otra-sesion-sintetica');
    await user.click(screen.getByRole('button', { name: 'Confirmar compra con cupo' }));
    await screen.findByRole('alert'); expect(postMock).not.toHaveBeenCalled();
  });
  it('un recibo con monto distinto queda incierto y conserva la intención', async () => {
    postMock.mockResolvedValue({ ...RECIBO, valorCompra: 99999 }); renderPanel();
    const user = await aceptar(); await user.click(screen.getByRole('button', { name: 'Confirmar compra con cupo' }));
    await screen.findByRole('button', { name: 'Consultar compra pendiente' }); expect(pendientes()).toHaveLength(1);
    expect(screen.queryByText(/Compra confirmada #/)).not.toBeInTheDocument();
  });
});
