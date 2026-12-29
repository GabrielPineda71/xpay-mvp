// Sólo identificadores e importes de continuidad. No contiene PIN, token,
// conceptos, observaciones ni datos del destinatario. GET recupera la autoridad.
import { TESORERIA_API, esGuidTesoreria, type ActorTesoreria, type TesoreriaCalculo, type TesoreriaGasto, type TesoreriaLinea } from './tesoreria.ts';
import { actorFinanciero, finalizarIntencion, intencionPendiente, prepararIntencion, type IntencionFinanciera } from '../utils/intencionFinanciera.ts';
export const RUTA_CREAR_GASTO_TESORERIA = TESORERIA_API + '/gastos';
const PREFIJO_PRESUPUESTO = 'xpay_tesoreria_presupuesto:v1:';
export interface PendienteGastoTesoreria { intencion: IntencionFinanciera; idGasto: string; tipo: 'CREAR' | 'CONFIRMAR'; }
export interface PendientePresupuestoTesoreria { version: 1; actor: string; idOperacion: string; tipo: 'PLANIFICAR' | 'ASIGNAR'; versionEsperada: number; fecha: number; }
export function leerPendienteGastoTesoreria(actor: ActorTesoreria): PendienteGastoTesoreria | null {
  const identidad = actorFinanciero(actor);
  const crear = intencionPendiente(actor, RUTA_CREAR_GASTO_TESORERIA);
  const pendientes: PendienteGastoTesoreria[] = crear ? [{ intencion: crear, idGasto: crear.key, tipo: 'CREAR' }] : [];
  const prefijo = 'xpay_operacion_pendiente:v1:' + identidad + ':';
  for (let i = 0; i < localStorage.length; ++i) {
    const key = localStorage.key(i);
    if (!key?.startsWith(prefijo)) continue;
    let ruta: string;
    try { ruta = decodeURIComponent(key.slice(prefijo.length)); } catch { throw new Error('El registro pendiente requiere revisión. No repitas el pago.'); }
    if (!ruta.startsWith(RUTA_CREAR_GASTO_TESORERIA + '/')) continue;
    const idGasto = ruta.slice((RUTA_CREAR_GASTO_TESORERIA + '/').length).replace(/\/confirmar$/, '');
    if (!ruta.endsWith('/confirmar') || !esGuidTesoreria(idGasto)) throw new Error('El registro pendiente requiere revisión. No repitas el pago.');
    const intencion = intencionPendiente(actor, ruta);
    if (intencion) pendientes.push({ intencion, idGasto, tipo: 'CONFIRMAR' });
  }
  if (pendientes.length > 1) throw new Error('Hay varios registros pendientes. Consulta a XPAY antes de registrar otro gasto.');
  return pendientes[0] ?? null;
}
export async function iniciarCreacionGastoTesoreria(actor: ActorTesoreria, lineas: TesoreriaLinea[], calculo: TesoreriaCalculo): Promise<PendienteGastoTesoreria> {
  if (leerPendienteGastoTesoreria(actor)) throw new Error('Consulta el gasto pendiente antes de registrar otro.');
  const intento = await prepararIntencion(actor, RUTA_CREAR_GASTO_TESORERIA, { valor: calculo.netoProveedor, lineas });
  if (intento.recuperado) throw new Error('Consulta el gasto pendiente antes de registrar otro.');
  return { intencion: intento.intencion, idGasto: intento.intencion.key, tipo: 'CREAR' };
}
export async function iniciarConfirmacionGastoTesoreria(actor: ActorTesoreria, gasto: TesoreriaGasto, idPreparacion: string): Promise<PendienteGastoTesoreria> {
  if (leerPendienteGastoTesoreria(actor)) throw new Error('Consulta la operación pendiente antes de confirmar.');
  const intento = await prepararIntencion(actor, RUTA_CREAR_GASTO_TESORERIA + '/' + gasto.idGasto + '/confirmar',
    { valor: gasto.netoProveedor, idGasto: gasto.idGasto, idPreparacion, versionEsperada: gasto.version });
  if (intento.recuperado) throw new Error('Consulta la operación pendiente antes de confirmar.');
  return { intencion: intento.intencion, idGasto: gasto.idGasto, tipo: 'CONFIRMAR' };
}
export function aceptarRecuperacionGastoTesoreria(actor: ActorTesoreria, pendiente: PendienteGastoTesoreria, gasto: TesoreriaGasto): boolean {
  actorFinanciero(actor);
  if (gasto.idGasto !== pendiente.idGasto || gasto.netoProveedor !== pendiente.intencion.importe
    || pendiente.tipo === 'CONFIRMAR' && (gasto.intento?.idOperacion !== pendiente.intencion.key
      || gasto.intento.idPreparacion !== pendiente.intencion.preparacion))
    throw new Error('El resultado no corresponde a la operación pendiente. No repitas el pago.');
  const noEnviado = gasto.estado === 'ERROR' && gasto.intento?.estado === 'ERROR'
    && ['NO_ENVIADO_DESTINO_VENCIDO', 'NO_ENVIADO_AUTORIZACION_REVOCADA', 'NO_ENVIADO_LIMITE_ACTUAL'].includes(gasto.intento.codigoError ?? '')
    && gasto.intento.fechaEnvioPassport === null && gasto.intento.paymentIdFingerprint === null;
  const cerrada = pendiente.tipo === 'CREAR' || noEnviado
    || ['LIQUIDADO', 'RECHAZADO', 'CANCELADO'].includes(gasto.estado) && gasto.intento?.estado === gasto.estado;
  if (cerrada) finalizarIntencion(actor, pendiente.intencion);
  return cerrada;
}
export function leerPendientePresupuestoTesoreria(actor: ActorTesoreria): PendientePresupuestoTesoreria | null {
  const identidad = actorFinanciero(actor), raw = localStorage.getItem(PREFIJO_PRESUPUESTO + identidad);
  if (raw === null) return null;
  let p: Partial<PendientePresupuestoTesoreria> | null = null;
  try { p = JSON.parse(raw); } catch { /* Corrupción bloquea otra declaración. */ }
  if (!p || p.version !== 1 || p.actor !== identidad || !esGuidTesoreria(p.idOperacion)
    || !['PLANIFICAR', 'ASIGNAR'].includes(p.tipo ?? '') || !Number.isSafeInteger(p.versionEsperada) || Number(p.versionEsperada) < 0
    || typeof p.fecha !== 'number' || !Number.isFinite(p.fecha)) throw new Error('La declaración pendiente requiere revisión. No vuelvas a guardarla.');
  return p as PendientePresupuestoTesoreria;
}
export function iniciarPresupuestoTesoreria(actor: ActorTesoreria, tipo: PendientePresupuestoTesoreria['tipo'], versionEsperada: number): PendientePresupuestoTesoreria {
  const identidad = actorFinanciero(actor);
  if (leerPendientePresupuestoTesoreria(actor)) throw new Error('Consulta la declaración pendiente antes de guardar otra.');
  if (!Number.isSafeInteger(versionEsperada) || versionEsperada < 0) throw new Error('Actualiza el presupuesto antes de guardar.');
  const p: PendientePresupuestoTesoreria = { version: 1, actor: identidad, idOperacion: crypto.randomUUID(), tipo, versionEsperada, fecha: Date.now() };
  localStorage.setItem(PREFIJO_PRESUPUESTO + identidad, JSON.stringify(p));
  if (leerPendientePresupuestoTesoreria(actor)?.idOperacion !== p.idOperacion) throw new Error('No pudimos guardar la declaración. No se ha enviado.');
  return p;
}
export function cerrarPresupuestoTesoreria(actor: ActorTesoreria, pendiente: PendientePresupuestoTesoreria): void {
  if (leerPendientePresupuestoTesoreria(actor)?.idOperacion === pendiente.idOperacion)
    localStorage.removeItem(PREFIJO_PRESUPUESTO + actorFinanciero(actor));
}
