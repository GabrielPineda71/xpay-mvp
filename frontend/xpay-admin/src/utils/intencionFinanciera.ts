// Journal de continuidad, no autorización. No guarda payload, PIN, token,
// documento ni datos de la cuenta bancaria. El servidor sigue siendo autoridad.
export interface ActorFinanciero { idUsuario: number; idPersona: number; token: string; }
export interface IntencionFinanciera { version: 1; actor: string; ruta: string; key: string; huella: string; fecha: number; importe: number; recurso?: number; referencia?: number; }
export interface IntentoFinanciero { intencion: IntencionFinanciera; recuperado: boolean; }
const PREFIJO = 'xpay_operacion_pendiente:v1:';
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
export function actorSesionFinanciero(): ActorFinanciero {
  const user = JSON.parse(localStorage.getItem('xpay_user') ?? 'null') as ActorFinanciero | null;
  if (!user) throw new Error('Vuelve a ingresar antes de confirmar la operación.');
  actorFinanciero(user);
  return { idUsuario: user.idUsuario, idPersona: user.idPersona, token: user.token };
}

export function actorFinanciero(user: ActorFinanciero): string {
  if (!Number.isSafeInteger(user.idUsuario) || user.idUsuario <= 0 || !Number.isSafeInteger(user.idPersona) || user.idPersona <= 0
    || typeof user.token !== 'string' || !user.token.trim())
    throw new Error('Vuelve a ingresar antes de confirmar la operación.');
  const guardado = localStorage.getItem('xpay_user');
  const token = localStorage.getItem('xpay_token');
  // Logout o cambio de pestaña invalida el formulario antes de enviar dinero.
  {
    let actual: Partial<ActorFinanciero> | null = null;
    try { actual = JSON.parse(guardado ?? 'null'); } catch { /* fail closed */ }
    if (!guardado || !token || actual?.idUsuario !== user.idUsuario || actual?.idPersona !== user.idPersona
      || actual?.token !== user.token || token !== user.token)
      throw new Error('Tu sesión cambió. Vuelve a ingresar antes de confirmar la operación.');
  }
  return `${user.idUsuario}:${user.idPersona}`;
}
const storageKey = (actor: string, ruta: string) => PREFIJO + actor + ':' + encodeURIComponent(ruta);

export function intencionPendiente(user: ActorFinanciero, ruta: string): IntencionFinanciera | null {
  const actor = actorFinanciero(user);
  const raw = localStorage.getItem(storageKey(actor, ruta));
  if (raw === null) return null;
  let i: Partial<IntencionFinanciera> | null = null;
  try { i = JSON.parse(raw); } catch { /* Un journal dañado nunca equivale a ausencia. */ }
  if (!i || i.version !== 1 || i.actor !== actor || i.ruta !== ruta || typeof i.key !== 'string' || !GUID.test(i.key)
    || typeof i.huella !== 'string' || !/^[a-f0-9]{64}$/.test(i.huella) || typeof i.fecha !== 'number'
    || typeof i.importe !== 'number' || !Number.isFinite(i.importe) || i.importe <= 0
    || i.recurso !== undefined && (!Number.isSafeInteger(i.recurso) || i.recurso <= 0)
    || i.referencia !== undefined && (!Number.isSafeInteger(i.referencia) || i.referencia <= 0))
    throw new Error('No pudimos recuperar una operación pendiente. Contacta a XPAY antes de repetirla.');
  return i as IntencionFinanciera;
}
function canonico(valor: unknown): string {
  if (valor === null || typeof valor !== 'object') return JSON.stringify(valor);
  if (Array.isArray(valor)) return '[' + valor.map(canonico).join(',') + ']';
  const obj = valor as Record<string, unknown>;
  return '{' + Object.keys(obj).sort().map(k => JSON.stringify(k) + ':' + canonico(obj[k])).join(',') + '}';
}
function contieneCredenciales(valor: unknown): boolean {
  if (!valor || typeof valor !== 'object') return false;
  return Object.entries(valor).some(([k, v]) => /pin|password|clave|token|secret/i.test(k) || contieneCredenciales(v));
}
export async function prepararIntencion(user: ActorFinanciero, ruta: string, datosSinSecretos: Record<string, unknown>): Promise<IntentoFinanciero> {
  const actor = actorFinanciero(user);
  if (contieneCredenciales(datosSinSecretos))
    throw new Error('La intención no puede incluir credenciales.');
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(canonico(datosSinSecretos)));
  const huella = Array.from(new Uint8Array(digest), b => b.toString(16).padStart(2, '0')).join('');
  const preparar = () => {
    if (actorFinanciero(user) !== actor) throw new Error('Tu sesión cambió. Vuelve a ingresar.');
    const previa = intencionPendiente(user, ruta);
    if (previa) {
      if (previa.huella !== huella) throw new Error('Hay una operación pendiente. Revisa su estado antes de cambiar los datos.');
      return { intencion: previa, recuperado: true };
    }
    const importe = Number(datosSinSecretos.Monto ?? datosSinSecretos.valor ?? datosSinSecretos.valorPago);
    if (!Number.isFinite(importe) || importe <= 0) throw new Error('El monto de la operación no es válido.');
    const intencion: IntencionFinanciera = { version: 1, actor, ruta, key: crypto.randomUUID(), huella, fecha: Date.now(), importe };
    if (Number.isSafeInteger(datosSinSecretos.idUtilizacion) && Number(datosSinSecretos.idUtilizacion) > 0)
      intencion.referencia = Number(datosSinSecretos.idUtilizacion);
    localStorage.setItem(storageKey(actor, ruta), JSON.stringify(intencion));
    if (intencionPendiente(user, ruta)?.key !== intencion.key) throw new Error('No pudimos guardar la operación. No se ha enviado.');
    return { intencion, recuperado: false };
  };
  return navigator.locks ? navigator.locks.request(storageKey(actor, ruta), preparar) : preparar();
}
export function vincularIntencion(user: ActorFinanciero, intencion: IntencionFinanciera, recurso: number): void {
  if (!Number.isSafeInteger(recurso) || recurso <= 0 || intencionPendiente(user, intencion.ruta)?.key !== intencion.key)
    throw new Error('No pudimos confirmar la operación pendiente.');
  localStorage.setItem(storageKey(intencion.actor, intencion.ruta), JSON.stringify({ ...intencion, recurso }));
}
export function finalizarIntencion(user: ActorFinanciero, intencion: IntencionFinanciera): void {
  if (intencionPendiente(user, intencion.ruta)?.key === intencion.key)
    localStorage.removeItem(storageKey(intencion.actor, intencion.ruta));
}
export function cabecerasFinancieras(user: ActorFinanciero, intencion: IntencionFinanciera): Record<string, string> {
  if (actorFinanciero(user) !== intencion.actor) throw new Error('Tu sesión cambió. Vuelve a ingresar.');
  const headers: Record<string, string> = { 'Idempotency-Key': intencion.key };
  // Fija en memoria el token del actor comprobado: un cambio posterior de otra
  // pestaña no puede sustituirlo por el JWT de un titular diferente.
  headers.Authorization = `Bearer ${user.token}`;
  return headers;
}
