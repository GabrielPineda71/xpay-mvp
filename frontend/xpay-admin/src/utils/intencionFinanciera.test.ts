import { beforeEach, describe, expect, it, vi } from 'vitest';
import { actorFinanciero, prepararIntencion, finalizarIntencion, intencionPendiente, cabecerasFinancieras } from './intencionFinanciera.ts';
const actor = { idUsuario: 31, idPersona: 41, token: 'token-sintetico-no-valido' };
const ruta = '/api/wallets/transferencia';
function sesion(u = actor) {
  localStorage.setItem('xpay_user', JSON.stringify(u)); localStorage.setItem('xpay_token', u.token);
}
beforeEach(() => { localStorage.clear(); sesion(); });
describe('Journal durable de una intención financiera', () => {
  it('conserva GUID por actor, ruta y payload canónico sin guardar PIN, token o payload', async () => {
    const uno = await prepararIntencion(actor, ruta, { valor: 5000, idWalletDestino: 7 });
    const dos = await prepararIntencion(actor, ruta, { idWalletDestino: 7, valor: Number('5000.0') });
    expect(dos.intencion.key).toBe(uno.intencion.key); expect(dos.recuperado).toBe(true);
    const journal = Object.keys(localStorage).filter(k => k.startsWith('xpay_operacion_pendiente:')).map(k => localStorage.getItem(k)).join('');
    expect(journal).not.toContain(actor.token); expect(journal).not.toContain('idWalletDestino');
    expect(journal).not.toContain('258014'); expect(JSON.parse(journal)).not.toHaveProperty('pin');
    expect(intencionPendiente(actor, ruta)?.key).toBe(uno.intencion.key);
  });
  it('un payload distinto no abandona una operación pendiente', async () => {
    const primero = await prepararIntencion(actor, ruta, { valor: 5000 });
    await expect(prepararIntencion(actor, ruta, { valor: 6000 })).rejects.toThrow('operación pendiente');
    expect(intencionPendiente(actor, ruta)?.key).toBe(primero.intencion.key);
  });
  it('después de confirmación terminal permite otra operación legítima idéntica con GUID nuevo', async () => {
    const primero = await prepararIntencion(actor, ruta, { valor: 5000 });
    finalizarIntencion(actor, primero.intencion);
    const segundo = await prepararIntencion(actor, ruta, { valor: 5000 });
    expect(segundo.intencion.key).not.toBe(primero.intencion.key);
    finalizarIntencion(actor, primero.intencion);
    expect(intencionPendiente(actor, ruta)?.key).toBe(segundo.intencion.key);
  });
  it('si no puede persistir la intención no obtiene una clave utilizable para enviar', async () => {
    const guardar = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new DOMException('Sin espacio sintético', 'QuotaExceededError'); });
    try { await expect(prepararIntencion(actor, ruta, { valor: 5000 })).rejects.toThrow(); }
    finally { guardar.mockRestore(); }
    expect(intencionPendiente(actor, ruta)).toBeNull();
  });
  it.each(['logout', 'otro_actor', 'otro_token', 'token_vacio'])('no reutiliza el formulario tras %s', async caso => {
    const pendiente = await prepararIntencion(actor, ruta, { valor: 5000 });
    if (caso === 'logout') { localStorage.removeItem('xpay_user'); localStorage.removeItem('xpay_token'); }
    if (caso === 'otro_actor') sesion({ idUsuario: 32, idPersona: 42, token: 'otro-token' });
    if (caso === 'otro_token') sesion({ ...actor, token: 'sesion-renovada' });
    if (caso === 'token_vacio') localStorage.setItem('xpay_token', '');
    expect(() => actorFinanciero(actor)).toThrow();
    expect(() => cabecerasFinancieras(actor, pendiente.intencion)).toThrow();
    await expect(prepararIntencion(actor, ruta, { valor: 5000 })).rejects.toThrow();
  });
  it('un journal dañado no se reemplaza silenciosamente con otra operación', async () => {
    const i = await prepararIntencion(actor, ruta, { valor: 5000 });
    const key = Object.keys(localStorage).find(k => k.startsWith('xpay_operacion_pendiente:'))!;
    localStorage.setItem(key, '{dañado');
    await expect(prepararIntencion(actor, ruta, { valor: 5000 })).rejects.toThrow('Contacta a XPAY');
    expect(localStorage.getItem(key)).toBe('{dañado'); expect(i.intencion.key).toBeTruthy();
  });
  it('rechaza incluir un PIN en el descriptor de intención', async () => {
    await expect(prepararIntencion(actor, ruta, { valor: 5000, pin: '258014' })).rejects.toThrow('credenciales');
    expect(intencionPendiente(actor, ruta)).toBeNull();
  });
  it('rechaza también credenciales anidadas, sin persistir su huella', async () => {
    await expect(prepararIntencion(actor, ruta, { valor: 5000, datos: { pin: '258014' } })).rejects.toThrow('credenciales');
    expect(intencionPendiente(actor, ruta)).toBeNull();
  });
  it('logout mientras se prepara la huella impide crear la intención y sus headers', async () => {
    const digestReal = await crypto.subtle.digest('SHA-256', new TextEncoder().encode('descriptor sintético'));
    let completar!: (value: ArrayBuffer) => void;
    const digest = vi.spyOn(crypto.subtle, 'digest').mockImplementationOnce(() => new Promise(resolve => { completar = resolve; }));
    try {
      const preparando = prepararIntencion(actor, ruta, { valor: 5000 });
      localStorage.removeItem('xpay_user'); localStorage.removeItem('xpay_token'); completar(digestReal);
      await expect(preparando).rejects.toThrow('sesión cambió');
      expect(Object.keys(localStorage).filter(k => k.startsWith('xpay_operacion_pendiente:'))).toHaveLength(0);
    } finally { digest.mockRestore(); }
  });
});

describe('Preparación opaca de Bre-B por operación', () => {
  const breb = '/api/breb/envios/comercios/7/confirmar';
  const idPreparacion = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
  it('persiste sólo idPreparacion y monto, reusa GUID y rechaza destino diferente', async () => {
    const a = await prepararIntencion(actor, breb, { Monto: 5000, idPreparacion });
    expect(a.intencion.preparacion).toBe(idPreparacion);
    const b = await prepararIntencion(actor, breb, { idPreparacion, Monto: 5000 }); expect(b.intencion.key).toBe(a.intencion.key);
    await expect(prepararIntencion(actor, breb, { Monto: 5000, idPreparacion: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb' })).rejects.toThrow('operación pendiente');
    expect(intencionPendiente(actor, breb)?.key).toBe(a.intencion.key);
  });
  it('una preparación vacía o inválida no genera intención utilizable', async () => {
    for (const id of ['no-guid','00000000-0000-0000-0000-000000000000']) {
      await expect(prepararIntencion(actor, breb, { Monto: 5000, idPreparacion: id })).rejects.toThrow('preparación');
      expect(intencionPendiente(actor, breb)).toBeNull();
    }
  });
  it('el journal de un comercio no se confunde con otro comercio', async () => {
    const a = await prepararIntencion(actor, breb, { Monto: 5000, idPreparacion });
    expect(intencionPendiente(actor, '/api/breb/envios/comercios/8/confirmar')).toBeNull();
    expect(intencionPendiente(actor, breb)?.key).toBe(a.intencion.key);
  });
});
