import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { get, post } from '../api/client.ts';
import { consultarRespaldoTesoreria, type ActorTesoreria, type TesoreriaCorteInformativo } from '../api/tesoreria.ts';
import { TesoreriaRespaldoSection } from './TesoreriaRespaldoSection.tsx';
vi.mock('../api/client.ts', async () => ({ ...await vi.importActual<typeof import('../api/client.ts')>('../api/client.ts'), get: vi.fn(), post: vi.fn() }));
const actor: ActorTesoreria = { idUsuario: 901, idPersona: 902, token: 'synthetic-backing-ui-session', roles: ['ADMIN_XPAY'], estado: 'ACTIVO', requiereCambioClave: false };
const corte = (): TesoreriaCorteInformativo => ({ idCuentaOperativa: 91, versionCobertura: 3, moneda: 'COP', saldoBancario: 900,
  saldoPendiente: 7, walletsCantidad: 4, walletsDisponible: 100, walletsRetenido: 20, walletsTransito: 30, walletsContingencia: 40,
  obligacionesProtegidas: 250, presupuestoNoConsumido: 500, margenFueraCompromisos: 150,
  coberturaConocida: true, coherente: true, motivoBloqueo: null, consultadoUtc: '2026-01-02T12:00:00Z' });
beforeEach(() => {
  vi.clearAllMocks(); localStorage.clear(); localStorage.setItem('xpay_user', JSON.stringify(actor)); localStorage.setItem('xpay_token', actor.token);
  vi.mocked(get).mockResolvedValue({ success: true, data: corte() });
});
describe('Consulta informativa del respaldo', () => {
  it('solo consulta a petición del administrador y muestra los cuatro saldos y otros compromisos sin hacer operaciones', async () => {
    render(<TesoreriaRespaldoSection actor={actor} />); expect(get).not.toHaveBeenCalled();
    await userEvent.click(screen.getByRole('button', { name: 'Consultar respaldo' }));
    await screen.findByText('Wallets · En tránsito');
    for (const nombre of ['Wallets · Disponible', 'Wallets · Retenido', 'Wallets · Contingencia', 'Obligaciones protegidas totales', 'Presupuesto empresarial no consumido'])
      expect(screen.getByText(nombre)).toBeInTheDocument();
    expect(get).toHaveBeenCalledExactlyOnceWith('/api/admin/tesoreria/preflight'); expect(post).not.toHaveBeenCalled();
    expect(screen.getByText(/no certifica una conciliación bancaria completa/)).toBeInTheDocument();
  });
  it('no presenta margen calculado cuando las obligaciones son desconocidas', async () => {
    vi.mocked(get).mockResolvedValue({ success: true, data: { ...corte(), obligacionesProtegidas: null, margenFueraCompromisos: null,
      coberturaConocida: false, motivoBloqueo: 'OBLIGACIONES_PENDIENTES_DE_CONCILIAR' } });
    render(<TesoreriaRespaldoSection actor={actor} />); await userEvent.click(screen.getByRole('button', { name: 'Consultar respaldo' }));
    await screen.findByText('Hay obligaciones pendientes de conciliar. El margen aún no se puede determinar.');
    expect(screen.getAllByText('Pendiente de conciliar')).toHaveLength(2); expect(post).not.toHaveBeenCalled();
  });
  it('reemplaza el corte anterior por un error si la siguiente lectura falla', async () => {
    render(<TesoreriaRespaldoSection actor={actor} />); await userEvent.click(screen.getByRole('button', { name: 'Consultar respaldo' }));
    await screen.findByText('Wallets · En tránsito'); vi.mocked(get).mockRejectedValueOnce(new Error('Banco no disponible'));
    await userEvent.click(screen.getByRole('button', { name: 'Consultar respaldo' })); await screen.findByRole('alert');
    expect(screen.queryByText('Wallets · En tránsito')).not.toBeInTheDocument(); expect(post).not.toHaveBeenCalled();
  });
  it('conserva un déficit como negativo y rechaza un margen inventado o una sesión que cambió durante la consulta', async () => {
    vi.mocked(get).mockResolvedValueOnce({ success: true, data: { ...corte(), saldoBancario: 600, margenFueraCompromisos: -150, motivoBloqueo: 'SALDO_INSUFICIENTE' } });
    expect((await consultarRespaldoTesoreria(actor)).margenFueraCompromisos).toBe(-150);
    vi.mocked(get).mockResolvedValueOnce({ success: true, data: { ...corte(), margenFueraCompromisos: 200 } });
    await expect(consultarRespaldoTesoreria(actor)).rejects.toThrow('inconsistente');
    vi.mocked(get).mockImplementationOnce(async () => { localStorage.setItem('xpay_token', 'different-session'); return { success: true, data: corte() }; });
    await expect(consultarRespaldoTesoreria(actor)).rejects.toThrow('sesión'); expect(post).not.toHaveBeenCalled();
  });
});
