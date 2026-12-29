import { ApiError, get, post } from './client.ts';
import { centavosTesoreria, esGuidTesoreria, TESORERIA_API, tieneAccesoTesoreria, type ActorTesoreria } from './tesoreria.ts';
import { actorFinanciero } from '../utils/intencionFinanciera.ts';

export const APORTES_API = TESORERIA_API + '/aportes';
const PREFIJO = 'xpay_tesoreria_aporte:v1:';
const HASH = /^[a-f0-9]{64}$/i;
export interface TesoreriaAporteCaso {
  idCaso: number; huellaRevision: string; valor: number | null; moneda: string | null;
  pagoEnmascarado: string; fecha: string; estado: string; motivo: string; puedeRegistrar: boolean;
}
export interface TesoreriaAporteLista {
  items: TesoreriaAporteCaso[]; total: number; pagina: number; tamanio: number; registroHabilitado: boolean;
}
export interface TesoreriaAporteRequest {
  idOperacion: string; idCaso: number; huellaRevision: string; valorEsperado: number;
  origen: 'PRESTAMO_SOCIOS'; referenciaSoporte: string; confirmoFondosEmpresa: true; pin: string;
}
export type TesoreriaAporteSnapshot = Omit<TesoreriaAporteRequest, 'pin' | 'idOperacion'>;
export interface TesoreriaAporteRecibo {
  idAporte: number; idOperacion: string; idCaso: number; valor: number; moneda: 'COP'; origen: 'PRESTAMO_SOCIOS';
  referenciaSoporte: string; fechaAplicacion: string; estado: 'APLICADO'; yaAplicado: boolean;
}
export interface TesoreriaAportePendiente {
  version: 1; actor: string; idOperacion: string; idCaso: number; huellaRevision: string; valor: number; huella: string; fecha: number;
}
interface Envelope<T> { success: boolean; data: T; }
const idValido = (v: unknown): v is number => Number.isSafeInteger(v) && Number(v) > 0;
const texto = (v: unknown, max: number) => typeof v === 'string' && v.trim().length > 0 && v.length <= max && !/[\u0000-\u001f\u007f]/.test(v);
const utc = (v: unknown) => typeof v === 'string' && /(?:Z|\+00:00)$/.test(v) && Number.isFinite(Date.parse(v));
export function exigirActorAportes(actor: ActorTesoreria): string {
  const identity = actorFinanciero(actor);
  let current: ActorTesoreria | null = null;
  try { current = JSON.parse(localStorage.getItem('xpay_user') ?? 'null'); } catch { /* fail closed */ }
  if (!tieneAccesoTesoreria(actor) || !tieneAccesoTesoreria(current)) throw new Error('Se requiere un administrador activo de XPAY.');
  return identity;
}
const datos = <T,>(r: Envelope<T>): T => {
  if (!r || r.success !== true || !r.data) throw new Error('No pudimos confirmar la respuesta del ingreso de empresa.');
  return r.data;
};
export function validarCasoAporte(c: TesoreriaAporteCaso, idCaso?: number): TesoreriaAporteCaso {
  if (!c || !idValido(c.idCaso) || idCaso !== undefined && c.idCaso !== idCaso || typeof c.huellaRevision !== 'string' || !HASH.test(c.huellaRevision)
    || !texto(c.pagoEnmascarado, 100) || !utc(c.fecha) || !texto(c.estado, 100) || !texto(c.motivo, 1000) || typeof c.puedeRegistrar !== 'boolean'
    || c.moneda !== null && !texto(c.moneda, 10)) throw new Error('El servidor no confirmó los datos de este ingreso.');
  if (c.valor !== null && centavosTesoreria(c.valor) <= 0) throw new Error('El importe del ingreso requiere revisión.');
  if (c.puedeRegistrar && (c.moneda !== 'COP' || c.valor === null)) throw new Error('El ingreso no tiene un importe COP confirmado.');
  return c;
}
export function validarReciboAporte(r: TesoreriaAporteRecibo, operacion?: string): TesoreriaAporteRecibo {
  if (!r || !idValido(r.idAporte) || !idValido(r.idCaso) || !esGuidTesoreria(r.idOperacion)
    || operacion !== undefined && r.idOperacion !== operacion || r.moneda !== 'COP' || r.origen !== 'PRESTAMO_SOCIOS'
    || r.estado !== 'APLICADO' || typeof r.yaAplicado !== 'boolean' || !utc(r.fechaAplicacion)
    || !texto(r.referenciaSoporte, 200) || r.referenciaSoporte.trim().length < 10 || centavosTesoreria(r.valor) <= 0)
    throw new Error('El recibo del aporte requiere revisión. Conserva su identificador y no lo registres otra vez.');
  return r;
}
export function validarSnapshotAporte(s: TesoreriaAporteSnapshot): void {
  if (!idValido(s.idCaso) || typeof s.huellaRevision !== 'string' || !HASH.test(s.huellaRevision)
    || s.origen !== 'PRESTAMO_SOCIOS' || s.confirmoFondosEmpresa !== true || !texto(s.referenciaSoporte, 200)
    || s.referenciaSoporte.trim().length < 10 || s.referenciaSoporte !== s.referenciaSoporte.trim() || centavosTesoreria(s.valorEsperado) <= 0)
    throw new Error('Confirma el ingreso, su referencia de soporte y el origen declarado.');
}
export async function listarCasosAporte(actor: ActorTesoreria, pagina = 1): Promise<TesoreriaAporteLista> {
  exigirActorAportes(actor);
  if (!idValido(pagina)) throw new Error('La página de ingresos no es válida.');
  const l = datos(await get<Envelope<TesoreriaAporteLista>>(`${APORTES_API}/casos?pagina=${pagina}&tamanio=20`));
  exigirActorAportes(actor);
  if (!l || !Array.isArray(l.items) || !Number.isSafeInteger(l.total) || l.total < 0 || l.pagina !== pagina || l.tamanio !== 20
    || l.items.length > 20 || typeof l.registroHabilitado !== 'boolean') throw new Error('No pudimos confirmar la lista de ingresos.');
  l.items.forEach(c => validarCasoAporte(c));
  if (new Set(l.items.map(c => c.idCaso)).size !== l.items.length) throw new Error('El listado de ingresos contiene registros repetidos.');
  return l;
}
export async function consultarCasoAporte(actor: ActorTesoreria, idCaso: number): Promise<TesoreriaAporteCaso> {
  exigirActorAportes(actor); if (!idValido(idCaso)) throw new Error('El ingreso no es válido.');
  const c = datos(await get<Envelope<TesoreriaAporteCaso>>(`${APORTES_API}/casos/${idCaso}`));
  exigirActorAportes(actor); return validarCasoAporte(c, idCaso);
}
export async function consultarOperacionAporte(actor: ActorTesoreria, idOperacion: string): Promise<TesoreriaAporteRecibo | null> {
  exigirActorAportes(actor); if (!esGuidTesoreria(idOperacion)) throw new Error('El identificador de registro no es válido.');
  try {
    const r = datos(await get<Envelope<TesoreriaAporteRecibo>>(`${APORTES_API}/operaciones/${idOperacion}`));
    exigirActorAportes(actor); return validarReciboAporte(r, idOperacion);
  } catch (e) { exigirActorAportes(actor); if (e instanceof ApiError && e.status === 404) return null; throw e; }
}
export async function registrarAporteEmpresa(actor: ActorTesoreria, r: TesoreriaAporteRequest): Promise<TesoreriaAporteRecibo> {
  exigirActorAportes(actor); validarSnapshotAporte(r);
  if (!esGuidTesoreria(r.idOperacion) || !/^\d{6}$/.test(r.pin)) throw new Error('Confirma tu PIN transaccional de 6 dígitos.');
  const payload = { idOperacion: r.idOperacion, idCaso: r.idCaso, huellaRevision: r.huellaRevision, valorEsperado: r.valorEsperado,
    origen: r.origen, referenciaSoporte: r.referenciaSoporte, confirmoFondosEmpresa: r.confirmoFondosEmpresa, pin: r.pin };
  const receipt = datos(await post<Envelope<TesoreriaAporteRecibo>>(`${APORTES_API}/registrar`, payload,
    { Authorization: `Bearer ${actor.token}`, 'Idempotency-Key': r.idOperacion }, 45_000));
  exigirActorAportes(actor); validarReciboAporte(receipt, r.idOperacion);
  if (receipt.idCaso !== r.idCaso || receipt.valor !== r.valorEsperado || receipt.referenciaSoporte !== r.referenciaSoporte)
    throw new Error('El recibo no corresponde al ingreso confirmado. Consulta el mismo registro antes de continuar.');
  return receipt;
}
function clave(actor: string) { return PREFIJO + actor; }
export function leerAportePendiente(actor: ActorTesoreria): TesoreriaAportePendiente | null {
  const identity = exigirActorAportes(actor), raw = localStorage.getItem(clave(identity));
  if (raw === null) return null;
  let p: Partial<TesoreriaAportePendiente> | null = null;
  try { p = JSON.parse(raw); } catch { /* Keep a corrupt record for review. */ }
  if (!p || p.version !== 1 || p.actor !== identity || !esGuidTesoreria(p.idOperacion) || !idValido(p.idCaso)
    || typeof p.huellaRevision !== 'string' || !HASH.test(p.huellaRevision) || typeof p.huella !== 'string' || !HASH.test(p.huella)
    || typeof p.fecha !== 'number' || !Number.isFinite(p.fecha) || typeof p.valor !== 'number' || centavosTesoreria(p.valor) <= 0)
    throw new Error('El registro pendiente del aporte requiere revisión. No lo vuelvas a registrar.');
  return p as TesoreriaAportePendiente;
}
export function exigirMismoAportePendiente(actor: ActorTesoreria, p: TesoreriaAportePendiente): void {
  const actual = leerAportePendiente(actor);
  if (!actual || actual.version !== p.version || actual.actor !== p.actor || actual.idOperacion !== p.idOperacion
    || actual.idCaso !== p.idCaso || actual.huellaRevision !== p.huellaRevision || actual.valor !== p.valor
    || actual.huella !== p.huella || actual.fecha !== p.fecha)
    throw new Error('El registro pendiente cambió. Conserva su identificador y consulta el resultado.');
}
async function hashSnapshot(s: TesoreriaAporteSnapshot): Promise<string> {
  const value = JSON.stringify({ idCaso: s.idCaso, huellaRevision: s.huellaRevision.toUpperCase(), valorEsperado: s.valorEsperado,
    origen: s.origen, referenciaSoporte: s.referenciaSoporte, confirmoFondosEmpresa: s.confirmoFondosEmpresa });
  const bytes = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(value));
  return Array.from(new Uint8Array(bytes), b => b.toString(16).padStart(2, '0')).join('');
}
// A pending journal is continuity, never proof of failure or authorization.
// Rebuild only its original request after a fresh case read and exact support
// hash match. Nothing is saved, cleared, posted or assigned a new UUID here.
export async function reconstruirSnapshotAportePendiente(actor: ActorTesoreria, p: TesoreriaAportePendiente,
  caso: TesoreriaAporteCaso, referenciaSoporte: string): Promise<TesoreriaAporteSnapshot> {
  exigirMismoAportePendiente(actor, p); validarCasoAporte(caso, p.idCaso);
  if (!caso.puedeRegistrar || caso.moneda !== 'COP' || caso.valor !== p.valor
    || caso.huellaRevision.toUpperCase() !== p.huellaRevision.toUpperCase())
    throw new Error('El ingreso cambió o ya tiene una clasificación. Consulta el mismo registro antes de continuar.');
  const snapshot: TesoreriaAporteSnapshot = { idCaso: p.idCaso, huellaRevision: p.huellaRevision, valorEsperado: p.valor,
    origen: 'PRESTAMO_SOCIOS', referenciaSoporte, confirmoFondosEmpresa: true };
  validarSnapshotAporte(snapshot);
  const huella = await hashSnapshot(snapshot);
  exigirMismoAportePendiente(actor, p);
  if (huella !== p.huella) throw new Error('La referencia del soporte no coincide con el registro original. No se cambió su contenido.');
  return Object.freeze(snapshot);
}
export async function iniciarAportePendiente(actor: ActorTesoreria, s: TesoreriaAporteSnapshot): Promise<TesoreriaAportePendiente> {
  const identity = exigirActorAportes(actor); validarSnapshotAporte(s);
  const huella = await hashSnapshot(s);
  const save = () => {
    exigirActorAportes(actor);
    if (leerAportePendiente(actor)) throw new Error('Consulta el registro pendiente del aporte antes de crear otro.');
    const p: TesoreriaAportePendiente = { version: 1, actor: identity, idOperacion: crypto.randomUUID(), idCaso: s.idCaso,
      huellaRevision: s.huellaRevision, valor: s.valorEsperado, huella, fecha: Date.now() };
    localStorage.setItem(clave(identity), JSON.stringify(p));
    if (leerAportePendiente(actor)?.idOperacion !== p.idOperacion) throw new Error('No pudimos conservar el identificador. No se envió el registro.');
    return p;
  };
  return navigator.locks ? navigator.locks.request(clave(identity), save) : save();
}
export async function aceptarReciboAporte(actor: ActorTesoreria, p: TesoreriaAportePendiente, r: TesoreriaAporteRecibo): Promise<void> {
  const identity = exigirActorAportes(actor); validarReciboAporte(r, p.idOperacion);
  const huella = await hashSnapshot({ idCaso: r.idCaso, huellaRevision: p.huellaRevision, valorEsperado: r.valor,
    origen: r.origen, referenciaSoporte: r.referenciaSoporte, confirmoFondosEmpresa: true });
  exigirActorAportes(actor);
  if (r.idCaso !== p.idCaso || r.valor !== p.valor || huella !== p.huella)
    throw new Error('El recibo no corresponde al registro pendiente. Conservamos el identificador para revisión.');
  // Re-read after hashing; another tab may have finished this receipt and
  // started a different journal. No async gap is allowed before removal.
  exigirMismoAportePendiente(actor, p);
  localStorage.removeItem(clave(identity));
}
