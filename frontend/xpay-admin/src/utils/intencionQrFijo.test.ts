import { beforeEach, describe, expect, it, vi } from 'vitest';
import { finalizarQrFijo, prepararQrFijo, qrFijoPendiente } from './intencionQrFijo.ts';
const user = { idUsuario: 101, idPersona: 201, token: 'JWT-SINTETICO' };
function sesion(actor = user) { localStorage.setItem('xpay_user', JSON.stringify(actor)); localStorage.setItem('xpay_token', actor.token); }
beforeEach(() => { localStorage.clear(); sesion(); });
describe('Continuidad de emisión de QR fijo', () => {
  it('conserva la misma GUID sin guardar nombre, credenciales ni importe ficticio', async () => {
    const uno = await prepararQrFijo(user, 'Nombre privado de mostrador', 7);
    const dos = await prepararQrFijo(user, 'Nombre privado de mostrador', 7);
    expect(dos.intencion.key).toBe(uno.intencion.key); expect(dos.recuperado).toBe(true);
    const registro = localStorage.getItem('xpay_pasarela_qr_fijo:v1:101:201')!;
    expect(registro).not.toMatch(/Nombre privado|JWT|token|monto|importe/);
    await expect(prepararQrFijo(user, 'Otro mostrador', 7)).rejects.toThrow('pendiente');
    finalizarQrFijo(user, uno.intencion); expect(qrFijoPendiente(user)).toBeNull();
  });
  it('no recupera ni emite con la sesión de otra persona', async () => {
    await prepararQrFijo(user, 'Mostrador', 7);
    sesion({ idUsuario: 102, idPersona: 202, token: 'OTRO-JWT-SINTETICO' });
    expect(() => qrFijoPendiente(user)).toThrow('sesión cambió');
    await expect(prepararQrFijo(user, 'Mostrador', 7)).rejects.toThrow('sesión cambió');
  });
  it('sin almacenamiento no obtiene una intención para enviar', async () => {
    const guardar = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new DOMException('lleno', 'QuotaExceededError'); });
    try { await expect(prepararQrFijo(user, 'Mostrador', 7)).rejects.toThrow(); }
    finally { guardar.mockRestore(); }
  });
});
