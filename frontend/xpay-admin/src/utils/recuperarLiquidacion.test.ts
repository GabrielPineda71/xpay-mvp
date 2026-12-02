import { beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError, get, HttpUncertainError, post } from '../api/client.ts';
import { liquidarYRecuperar } from './recuperarLiquidacion.ts';
vi.mock('../api/client.ts', async () => {
  const real = await vi.importActual<typeof import('../api/client.ts')>('../api/client.ts');
  return { ...real, get: vi.fn(), post: vi.fn() };
});
const r = { success: true, data: { idDisponibilidad: 1, idVentaQr: 2, valorNetoLiberado: 5000,
  idTransaccionLedger: 3, estado: 'LIQUIDADA_ANTICIPADA', tipoLiberacion: 'ANTICIPADA_COMERCIO',
  fechaLiberacion: '2026-12-02T12:00:00Z', nuevoSaldoDisponible: 6000 } };
beforeEach(() => {
  vi.clearAllMocks(); localStorage.clear();
  const user = { idUsuario: 91, idPersona: 92, token: 'synthetic-local-only' };
  localStorage.setItem('xpay_user', JSON.stringify(user)); localStorage.setItem('xpay_token', user.token);
});
describe('Comprobante de liquidación después de perder la respuesta', () => {
  it('devuelve la confirmación original con un solo POST', async () => {
    vi.mocked(post).mockResolvedValue(r);
    await expect(liquidarYRecuperar(1, 2, '/post', '/consulta')).resolves.toEqual(r);
    expect(post).toHaveBeenCalledTimes(1); expect(get).not.toHaveBeenCalled();
  });
  it('recupera por GET después de una respuesta perdida, sin repetir dinero', async () => {
    vi.mocked(post).mockRejectedValue(new HttpUncertainError('Corte sintético'));
    vi.mocked(get).mockResolvedValue(r);
    await expect(liquidarYRecuperar(1, 2, '/post', '/consulta')).resolves.toEqual(r);
    expect(post).toHaveBeenCalledTimes(1); expect(get).toHaveBeenCalledOnce();
  });
  it('recupera el modo automático si la liberación automática ganó la carrera', async () => {
    const auto = { ...r, data: { ...r.data, estado: 'DISPONIBLE', tipoLiberacion: 'AUTOMATICA' } };
    vi.mocked(post).mockRejectedValue(new HttpUncertainError('Corte sintético')); vi.mocked(get).mockResolvedValue(auto);
    await expect(liquidarYRecuperar(1, 2, '/post', '/consulta')).resolves.toEqual(auto);
    expect(post).toHaveBeenCalledOnce();
  });
  it('no presenta el comprobante de otra venta como liquidación exitosa', async () => {
    vi.mocked(post).mockResolvedValue({ ...r, data: { ...r.data, idVentaQr: 999 } });
    vi.mocked(get).mockResolvedValue({ ...r, data: { ...r.data, idVentaQr: 999 } });
    await expect(liquidarYRecuperar(1, 2, '/post', '/consulta')).rejects.toBeInstanceOf(HttpUncertainError);
    expect(post).toHaveBeenCalledOnce();
  });
  it('no transforma una denegación de permisos en un reintento', async () => {
    vi.mocked(post).mockRejectedValue(new ApiError('No autorizado', 403));
    await expect(liquidarYRecuperar(1, 2, '/post', '/consulta')).rejects.toMatchObject({ status: 403 });
    expect(get).not.toHaveBeenCalled(); expect(post).toHaveBeenCalledOnce();
  });
  it('si se pierde también GET conserva la incertidumbre y no vuelve a escribir', async () => {
    vi.mocked(post).mockRejectedValue(new HttpUncertainError('Corte sintético')); vi.mocked(get).mockRejectedValue(new Error('Corte GET'));
    await expect(liquidarYRecuperar(1, 2, '/post', '/consulta')).rejects.toBeInstanceOf(HttpUncertainError);
    expect(post).toHaveBeenCalledOnce();
  });
  it('no consulta ni presenta resultados bajo una sesión cambiada', async () => {
    vi.mocked(post).mockImplementation(async () => { localStorage.setItem('xpay_token', 'another-synthetic-session'); throw new HttpUncertainError('Corte sintético'); });
    await expect(liquidarYRecuperar(1, 2, '/post', '/consulta')).rejects.toThrow(/sesión cambió/);
    expect(get).not.toHaveBeenCalled();
  });
});
