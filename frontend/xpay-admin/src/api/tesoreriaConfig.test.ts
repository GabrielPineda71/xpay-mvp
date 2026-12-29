// Synthetic sessions and responses only; no network or financial operations.
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { get, post } from './client.ts';
import { consultarConfigTesoreria, type ActorTesoreria } from './tesoreria.ts';

vi.mock('./client.ts', async () => ({ ...await vi.importActual<typeof import('./client.ts')>('./client.ts'), get: vi.fn(), post: vi.fn() }));
const actor: ActorTesoreria = { idUsuario: 761, idPersona: 762, token: 'synthetic-assignment-session',
  estado: 'ACTIVO', roles: ['ADMIN_XPAY'], requiereCambioClave: false };
beforeEach(() => {
  vi.clearAllMocks(); localStorage.clear();
  localStorage.setItem('xpay_user', JSON.stringify(actor)); localStorage.setItem('xpay_token', actor.token);
});

describe('Permiso independiente para asignar presupuesto', () => {
  it('acepta asignación explícita sin habilitar pagos', async () => {
    vi.mocked(get).mockResolvedValue({ success: true, data: { habilitada: true, pagosHabilitados: false, asignacionHabilitada: true } } as never);
    expect(await consultarConfigTesoreria(actor)).toEqual({ habilitada: true, pagosHabilitados: false, asignacionHabilitada: true });
    expect(post).not.toHaveBeenCalled();
  });
  it('cierra la asignación si el servidor anterior no envía el campo, incluso con pagos habilitados', async () => {
    vi.mocked(get).mockResolvedValue({ success: true, data: { habilitada: true, pagosHabilitados: true } } as never);
    expect(await consultarConfigTesoreria(actor)).toEqual({ habilitada: true, pagosHabilitados: true, asignacionHabilitada: false });
    expect(post).not.toHaveBeenCalled();
  });
  it.each([null, 'true', 1, {}])('rechaza un indicador de asignación no booleano: %j', async valor => {
    vi.mocked(get).mockResolvedValue({ success: true, data: { habilitada: true, pagosHabilitados: false, asignacionHabilitada: valor } } as never);
    await expect(consultarConfigTesoreria(actor)).rejects.toThrow('disponibilidad de Tesorería');
    expect(post).not.toHaveBeenCalled();
  });
  it('no adopta un permiso de asignación cuando la identidad cambia durante la consulta', async () => {
    vi.mocked(get).mockImplementation(async () => {
      localStorage.setItem('xpay_token', 'synthetic-new-session');
      return { success: true, data: { habilitada: true, pagosHabilitados: false, asignacionHabilitada: true } } as never;
    });
    await expect(consultarConfigTesoreria(actor)).rejects.toThrow('sesión cambió');
    expect(post).not.toHaveBeenCalled();
  });
});
