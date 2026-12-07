// Journal de continuidad, no autorización. No guarda payload, PIN, token,
// documento ni datos de la cuenta bancaria. El servidor sigue siendo autoridad.
export interface ActorFinanciero { idUsuario: number; idPersona: number; token: string; }
export interface IntencionFinanciera { version: 1; actor: string; ruta: string; key: string; huella: string; fecha: number; importe: number; recurso?: number; referencia?: number; preparacion?: string; }
export interface IntentoFinanciero { intencion: IntencionFinanciera; recuperado: boolean; }
const PREFIJO = 'xpay_operacion_pendiente:v1:';
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const AVANCE_LEGADO = 'xpay_avance_wallet_idempotency';
const AVANCE_RUTA = '/api/cartera-ordinaria/confirmar-avance-wallet';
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
    || i.referencia !== undefined && (!Number.isSafeInteger(i.referencia) || i.referencia <= 0)
    || i.preparacion !== undefined && (typeof i.preparacion !== 'string' || !GUID.test(i.preparacion) || i.preparacion === '00000000-0000-0000-0000-000000000000'))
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
    const importe = Number(datosSinSecretos.Monto ?? datosSinSecretos.valor ?? datosSinSecretos.valorPago
      ?? datosSinSecretos.valorCapital ?? datosSinSecretos.valorCompra ?? datosSinSecretos.valorSolicitado);
    if (!Number.isFinite(importe) || importe <= 0) throw new Error('El monto de la operación no es válido.');
    const intencion: IntencionFinanciera = { version: 1, actor, ruta, key: crypto.randomUUID(), huella, fecha: Date.now(), importe };
    if (datosSinSecretos.idPreparacion !== undefined) {
      if (typeof datosSinSecretos.idPreparacion !== 'string' || !GUID.test(datosSinSecretos.idPreparacion)
        || datosSinSecretos.idPreparacion === '00000000-0000-0000-0000-000000000000')
        throw new Error('La preparación del envío no es válida. Vuelve a validar el destino.');
      intencion.preparacion = datosSinSecretos.idPreparacion;
    }
    if (Number.isSafeInteger(datosSinSecretos.idUtilizacion) && Number(datosSinSecretos.idUtilizacion) > 0)
      intencion.referencia = Number(datosSinSecretos.idUtilizacion);
    localStorage.setItem(storageKey(actor, ruta), JSON.stringify(intencion));
    if (intencionPendiente(user, ruta)?.key !== intencion.key) throw new Error('No pudimos guardar la operación. No se ha enviado.');
    return { intencion, recuperado: false };
  };
  return navigator.locks ? navigator.locks.request(storageKey(actor, ruta), preparar) : preparar();
}

// El cliente anterior guardaba un intento de avance sin actor en sessionStorage.
// Se conserva exactamente su GUID: la pertenencia se comprueba por GET propio en
// el servidor, nunca suponiendo que el registro local autoriza un desembolso.
export function migrarAvanceLegado(user: ActorFinanciero): Promise<IntencionFinanciera | null> {
  return migrarRegistroLegado(user, AVANCE_LEGADO, AVANCE_RUTA, texto => {
    const partes = texto.split('|');
    const importe = Number(partes[1]); const plazo = Number(partes[2]);
    if (partes.length !== 4 || partes[0] !== 'AVANCE_WALLET' || !montoLegadoValido(partes[1])
      || !/^[1-9]\d*$/.test(partes[2]) || !Number.isSafeInteger(plazo) || plazo > 2147483647
      || !['MENSUAL', 'QUINCENAL'].includes(partes[3]))
      throw new Error('Los datos del desembolso anterior requieren revisión. Contacta a XPAY antes de solicitar otro.');
    return { importe, datos: { tipoUtilizacion: 'AVANCE_WALLET', valorCapital: importe, plazoMeses: plazo, frecuencia: partes[3] } };
  });
}
export function migrarAnticipoLegado(user: ActorFinanciero): Promise<IntencionFinanciera | null> {
  return migrarRegistroLegado(user, 'xpay_libranza_anticipo_idempotency', '/api/libranza/cliente/anticipos', texto => {
    const partes = texto.split('|');
    const fecha = partes[1] || null;
    const fechaValida = fecha === null || /^\d{4}-\d{2}-\d{2}$/.test(fecha)
      && Number.isFinite(Date.parse(fecha + 'T00:00:00Z')) && new Date(fecha + 'T00:00:00Z').toISOString().slice(0, 10) === fecha;
    if (partes.length !== 2 || !montoLegadoValido(partes[0]) || !fechaValida)
      throw new Error('Los datos del anticipo anterior requieren revisión. Contacta a XPAY antes de solicitar otro.');
    const importe = Number(partes[0]);
    return { importe, datos: { valorSolicitado: importe, fechaSimulada: fecha } };
  });
}
function montoLegadoValido(texto: string): boolean {
  const importe = Number(texto);
  return /^(0|[1-9]\d*)\.\d{2}$/.test(texto) && Number.isFinite(importe) && importe > 0
    && Number.isSafeInteger(Math.round(importe * 100)) && importe.toFixed(2) === texto;
}
async function migrarRegistroLegado(user: ActorFinanciero, origen: string, ruta: string,
  interpretar: (texto: string) => { datos: Record<string, unknown>; importe: number }): Promise<IntencionFinanciera | null> {
  const actor = actorFinanciero(user);
  const raw = sessionStorage.getItem(origen);
  if (raw === null) return intencionPendiente(user, ruta);
  let legado: { key?: unknown; intencion?: unknown } | null = null;
  try { legado = JSON.parse(raw); } catch { /* Nunca tratar corrupción como ausencia. */ }
  if (!legado || Object.keys(legado).some(k => !['key', 'intencion'].includes(k)) || typeof legado.key !== 'string' || !GUID.test(legado.key)
    || legado.key === '00000000-0000-0000-0000-000000000000' || typeof legado.intencion !== 'string')
    throw new Error('No pudimos recuperar un desembolso anterior. Contacta a XPAY antes de solicitar otro.');
  const { datos, importe } = interpretar(legado.intencion);
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(canonico(datos)));
  const huella = Array.from(new Uint8Array(digest), b => b.toString(16).padStart(2, '0')).join('');
  const key = legado.key;
  const migrar = () => {
    if (actorFinanciero(user) !== actor) throw new Error('Tu sesión cambió. Vuelve a ingresar.');
    const previa = intencionPendiente(user, ruta);
    if (previa && (previa.key !== key || previa.huella !== huella || previa.importe !== importe))
      throw new Error('Hay dos registros de desembolso pendientes de revisar. Contacta a XPAY antes de solicitar otro.');
    const actualLegado = sessionStorage.getItem(origen);
    if (actualLegado !== raw && !(actualLegado === null && previa?.key === key))
      throw new Error('El desembolso anterior cambió mientras lo recuperábamos. Actualiza la página antes de continuar.');
    const intencion: IntencionFinanciera = previa ?? { version: 1, actor, ruta: ruta, key, huella, fecha: Date.now(), importe };
    if (!previa) localStorage.setItem(storageKey(actor, ruta), JSON.stringify(intencion));
    const confirmada = intencionPendiente(user, ruta);
    if (confirmada?.key !== key || confirmada.huella !== huella)
      throw new Error('No pudimos conservar el desembolso anterior. Contacta a XPAY antes de solicitar otro.');
    // Nunca se elimina la única copia antes de confirmar la persistencia nueva.
    sessionStorage.removeItem(origen);
    return confirmada;
  };
  return navigator.locks ? navigator.locks.request(storageKey(actor, ruta), migrar) : migrar();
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
