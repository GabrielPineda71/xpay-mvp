// Unit checks for budget accounting and continuity; all data is synthetic.
import { beforeEach, describe, expect, it } from 'vitest';
import { validarPresupuestoTesoreria, type ActorTesoreria, type TesoreriaGasto, type TesoreriaPresupuesto } from './tesoreria.ts';
import { aceptarRecuperacionGastoTesoreria, iniciarConfirmacionGastoTesoreria, iniciarPresupuestoTesoreria, leerPendienteGastoTesoreria, leerPendientePresupuestoTesoreria } from './tesoreriaContinuidad.ts';
const actor: ActorTesoreria = { idUsuario: 701, idPersona: 702, token: 'synthetic-unit-session', estado: 'ACTIVO', roles: ['ADMIN_XPAY'], requiereCambioClave: false };
const presupuesto: TesoreriaPresupuesto = { idCuentaOperativa: 711, version: 3, topeSolicitado: 900, fondosAsignados: 600, reservasBrutasActivas: 119, netoLiquidado: 115, retencionesPendientes: 4, disponiblePresupuesto: 362, moneda: 'COP', modo: 'DECLARACION_ADMINISTRADOR', asignacionHabilitada: false, motivoBloqueo: 'COBERTURA_PENDIENTE' };
const gasto: TesoreriaGasto = { idGasto: '33333333-3333-4333-8333-333333333333', idCuentaOperativa: 711, version: 1, estado: 'BORRADOR', moneda: 'COP', totalBase: 100, totalImpuestos: 19, totalRetenciones: 4, netoProveedor: 115, reservaBruta: 119,
  lineas: [{ concepto: 'Concepto sintético', base: 100, impuestos: 19, retenciones: 4, bruto: 119, neto: 115 }], fechaCreacion: '2026-01-02T00:00:00Z', fechaActualizacion: '2026-01-02T00:00:00Z', destino: null, intento: null };
const preparacion = '44444444-4444-4444-8444-444444444444';
beforeEach(() => { localStorage.clear(); localStorage.setItem('xpay_user', JSON.stringify(actor)); localStorage.setItem('xpay_token', actor.token); });
describe('Presupuesto y continuidad de Tesorería', () => {
  it('sustrae cada compromiso una sola vez sin convertir el tope en fondos asignados', () => {
    expect(validarPresupuestoTesoreria(presupuesto).disponiblePresupuesto).toBe(362);
    expect(validarPresupuestoTesoreria({ ...presupuesto, topeSolicitado: 1200 }).fondosAsignados).toBe(600);
    expect(() => validarPresupuestoTesoreria({ ...presupuesto, disponiblePresupuesto: 366 })).toThrow('compromisos inconsistentes');
    expect(() => validarPresupuestoTesoreria({ ...presupuesto, fondosAsignados: null as never })).toThrow();
    expect(() => validarPresupuestoTesoreria({ ...presupuesto, modo: 'CONCILIADO' as never })).toThrow();
  });
  it('guarda sólo identidad de una declaración y bloquea otra hasta recuperar la primera', () => {
    const p = iniciarPresupuestoTesoreria(actor, 'PLANIFICAR', 0);
    expect(leerPendientePresupuestoTesoreria(actor)?.idOperacion).toBe(p.idOperacion);
    expect(() => iniciarPresupuestoTesoreria(actor, 'ASIGNAR', 0)).toThrow('pendiente');
    const almacenado = Object.keys(localStorage).filter(k => k.startsWith('xpay_tesoreria_presupuesto:')).map(k => localStorage.getItem(k)).join();
    expect(almacenado).not.toMatch(/synthetic-unit-session|pin|observacion|concepto|fondosAsignados/i);
  });
  it('no finaliza un journal si el GET devuelve otra preparación o un neto distinto', async () => {
    const p = await iniciarConfirmacionGastoTesoreria(actor, gasto, preparacion);
    const resultado = { ...gasto, estado: 'LIQUIDADO', intento: { idIntento: '55555555-5555-4555-8555-555555555555', idOperacion: p.intencion.key, idGasto: gasto.idGasto, idPreparacion: preparacion, estado: 'LIQUIDADO', netoProveedor: 115, moneda: 'COP' as const, paymentIdFingerprint: null, codigoError: null, fechaCreacion: gasto.fechaCreacion, fechaEnvioPassport: null, fechaFinalizacion: null } };
    expect(() => aceptarRecuperacionGastoTesoreria(actor, p, { ...resultado, netoProveedor: 114 })).toThrow('no corresponde');
    expect(() => aceptarRecuperacionGastoTesoreria(actor, p, { ...resultado, intento: { ...resultado.intento, idPreparacion: gasto.idGasto } })).toThrow('no corresponde');
    expect(leerPendienteGastoTesoreria(actor)?.intencion.key).toBe(p.intencion.key);
    expect(aceptarRecuperacionGastoTesoreria(actor, p, { ...resultado, estado: 'ENVIADO_PASSPORT' })).toBe(false);
    expect(leerPendienteGastoTesoreria(actor)?.intencion.key).toBe(p.intencion.key);
    expect(aceptarRecuperacionGastoTesoreria(actor, p, resultado)).toBe(true); expect(leerPendienteGastoTesoreria(actor)).toBeNull();
  });
  it('no persiste nuevos identificadores con una sesión que cambió', () => {
    localStorage.setItem('xpay_token', 'synthetic-other-session');
    expect(() => iniciarPresupuestoTesoreria(actor, 'PLANIFICAR', 0)).toThrow('sesión cambió');
    expect(Object.keys(localStorage).some(k => k.startsWith('xpay_tesoreria_presupuesto:'))).toBe(false);
  });
  it.each(['NO_ENVIADO_DESTINO_VENCIDO', 'NO_ENVIADO_AUTORIZACION_REVOCADA', 'NO_ENVIADO_LIMITE_ACTUAL'])('cierra la espera sólo con cancelación demostrada antes del envío: %s', async codigoError => {
    const p = await iniciarConfirmacionGastoTesoreria(actor, gasto, preparacion);
    const resultado = { ...gasto, estado: 'ERROR', intento: { idIntento: p.intencion.key, idOperacion: p.intencion.key,
      idGasto: gasto.idGasto, idPreparacion: preparacion, estado: 'ERROR', netoProveedor: gasto.netoProveedor,
      moneda: 'COP' as const, paymentIdFingerprint: null, codigoError, fechaCreacion: gasto.fechaCreacion,
      fechaEnvioPassport: null, fechaFinalizacion: gasto.fechaCreacion } };
    expect(aceptarRecuperacionGastoTesoreria(actor, p, { ...resultado, intento: { ...resultado.intento, codigoError: 'ENVIO_INCIERTO' } })).toBe(false);
    expect(leerPendienteGastoTesoreria(actor)).not.toBeNull();
    expect(aceptarRecuperacionGastoTesoreria(actor, p, resultado)).toBe(true);
    expect(leerPendienteGastoTesoreria(actor)).toBeNull();
  });
});
