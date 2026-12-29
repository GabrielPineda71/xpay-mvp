import { beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError, get, post } from './client.ts';
import { aceptarReciboAporte, APORTES_API, consultarOperacionAporte, iniciarAportePendiente, leerAportePendiente,
  listarCasosAporte, registrarAporteEmpresa, validarCasoAporte, type TesoreriaAporteCaso, type TesoreriaAporteRecibo,
  type TesoreriaAporteSnapshot } from './tesoreriaAportes.ts';
import type { ActorTesoreria } from './tesoreria.ts';
vi.mock('./client.ts', async () => ({ ...await vi.importActual<typeof import('./client.ts')>('./client.ts'), get: vi.fn(), post: vi.fn() }));
const actor: ActorTesoreria = { idUsuario: 701, idPersona: 702, token: 'synthetic-aporte-session', roles: ['SUPERUSUARIO'], estado: 'ACTIVO', requiereCambioClave: false };
const snapshot: TesoreriaAporteSnapshot = { idCaso: 711, huellaRevision: 'a'.repeat(64), valorEsperado: 150,
  origen: 'PRESTAMO_SOCIOS', referenciaSoporte: 'Documento sintético 001', confirmoFondosEmpresa: true };
const caso: TesoreriaAporteCaso = { idCaso: 711, huellaRevision: 'a'.repeat(64), valor: 150, moneda: 'COP', pagoEnmascarado: '***abcd',
  fecha: '2026-01-02T12:00:00Z', estado: 'PENDIENTE', motivo: 'Ingreso por revisar.', puedeRegistrar: true };
const recibo = (idOperacion: string): TesoreriaAporteRecibo => ({ idAporte: 721, idOperacion, idCaso: 711, valor: 150,
  moneda: 'COP', origen: 'PRESTAMO_SOCIOS', referenciaSoporte: snapshot.referenciaSoporte, fechaAplicacion: '2026-01-02T12:01:00Z', estado: 'APLICADO', yaAplicado: false });
beforeEach(() => {
  vi.clearAllMocks(); localStorage.clear(); localStorage.setItem('xpay_user', JSON.stringify(actor)); localStorage.setItem('xpay_token', actor.token);
});
describe('Contrato y continuidad del aporte de empresa', () => {
  it('conserva sólo identidad/importe/huellas antes de enviar y bloquea un segundo registro', async () => {
    const p = await iniciarAportePendiente(actor, snapshot);
    expect(leerAportePendiente(actor)?.idOperacion).toBe(p.idOperacion);
    const value = Object.keys(localStorage).filter(k => k.startsWith('xpay_tesoreria_aporte:')).map(k => localStorage.getItem(k)).join();
    expect(value).not.toMatch(/synthetic-aporte-session|Documento|pin|referenciaSoporte/i);
    await expect(iniciarAportePendiente(actor, { ...snapshot, idCaso: 712 })).rejects.toThrow('pendiente');
    expect(post).not.toHaveBeenCalled();
  });
  it('no elimina el journal ante recibo de otro caso, importe o soporte y cierra sólo el recibo exacto', async () => {
    const p = await iniciarAportePendiente(actor, snapshot);
    for (const r of [{ ...recibo(p.idOperacion), idCaso: 712 }, { ...recibo(p.idOperacion), valor: 149 }, { ...recibo(p.idOperacion), referenciaSoporte: 'Otro documento sintético' }])
      await expect(aceptarReciboAporte(actor, p, r)).rejects.toThrow('no corresponde');
    expect(leerAportePendiente(actor)?.idOperacion).toBe(p.idOperacion);
    await aceptarReciboAporte(actor, p, recibo(p.idOperacion)); expect(leerAportePendiente(actor)).toBeNull();
  });
  it('conserva un journal corrupto y rechaza otra operación', async () => {
    const k = 'xpay_tesoreria_aporte:v1:701:702'; localStorage.setItem(k, '{corrupto');
    expect(() => leerAportePendiente(actor)).toThrow('requiere revisión');
    await expect(iniciarAportePendiente(actor, snapshot)).rejects.toThrow('requiere revisión');
    expect(localStorage.getItem(k)).toBe('{corrupto');
  });
  it('GET404 conserva la identidad y no repite POST', async () => {
    const p = await iniciarAportePendiente(actor, snapshot); vi.mocked(get).mockRejectedValue(new ApiError('No encontrado', 404));
    expect(await consultarOperacionAporte(actor, p.idOperacion)).toBeNull(); expect(leerAportePendiente(actor)?.idOperacion).toBe(p.idOperacion);
    expect(post).not.toHaveBeenCalled();
  });
  it('filtra el payload de registro y comprueba recibo/UUID, sin enviar datos extra ni cambiar destino', async () => {
    const p = await iniciarAportePendiente(actor, snapshot); vi.mocked(post).mockResolvedValue({ success: true, data: recibo(p.idOperacion) });
    const r = await registrarAporteEmpresa(actor, { ...snapshot, idOperacion: p.idOperacion, pin: '258014', peligro: 'no-enviar' } as never);
    expect(r.idOperacion).toBe(p.idOperacion); const call = vi.mocked(post).mock.calls[0];
    expect(call).toEqual([APORTES_API + '/registrar', { ...snapshot, idOperacion: p.idOperacion, pin: '258014' },
      { Authorization: 'Bearer ' + actor.token, 'Idempotency-Key': p.idOperacion }, 45_000]);
    expect(JSON.stringify(call[1])).not.toContain('peligro');
  });
  it('rechaza lista con casos repetidos y revisión elegible sin COP confirmado', async () => {
    vi.mocked(get).mockResolvedValue({ success: true, data: { items: [caso, caso], total: 2, pagina: 1, tamanio: 20, registroHabilitado: true } });
    await expect(listarCasosAporte(actor)).rejects.toThrow('repetidos');
    expect(() => validarCasoAporte({ ...caso, moneda: 'USD' })).toThrow('COP confirmado');
    expect(() => validarCasoAporte({ ...caso, valor: null })).toThrow('COP confirmado');
    expect(() => validarCasoAporte({ ...caso, fecha: '2026-01-02T12:00:00' })).toThrow('no confirmó');
  });
  it('una sesión o rol contable invalida la consulta antes de cualquier solicitud', async () => {
    localStorage.setItem('xpay_user', JSON.stringify({ ...actor, roles: ['SUPERUSUARIO', 'CONSULTA_CONTABLE_XPAY'] }));
    await expect(listarCasosAporte(actor)).rejects.toThrow('administrador'); expect(get).not.toHaveBeenCalled();
    localStorage.setItem('xpay_user', JSON.stringify(actor)); localStorage.setItem('xpay_token', 'synthetic-other-session');
    await expect(listarCasosAporte(actor)).rejects.toThrow('sesión cambió'); expect(get).not.toHaveBeenCalled();
  });
});
