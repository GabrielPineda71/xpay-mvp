import type { AuthUser } from '../auth/AuthContext.tsx';
import { GUID_COBRO, importeCop } from './pasarela.ts';

export type ActorTiendaDemo = Pick<AuthUser, 'idUsuario' | 'token' | 'roles' | 'estado' | 'requiereCambioClave'>;
export interface IntentoTiendaDemo { version: 1; idUsuario: number; idEstablecimiento: number; monto: number; intento: string | null; pedido: string | null; }
const prefix = 'xpay_tienda_demo_intento:v1:';
export const claveIntentoTiendaDemo = (idUsuario: number) => prefix + idUsuario;
export function comprobarActorTiendaDemo(actor: ActorTiendaDemo): void {
  let actual: Partial<ActorTiendaDemo> | null = null;
  try { actual = JSON.parse(localStorage.getItem('xpay_user') ?? 'null'); } catch { /* Sesión ilegible: detener. */ }
  if (!Number.isSafeInteger(actor.idUsuario) || actor.idUsuario <= 0 || !actor.token?.trim()
    || actor.estado !== 'ACTIVO' || actor.requiereCambioClave !== false || !actor.roles.includes('COMERCIO') || actor.roles.includes('CONSULTA_CONTABLE_XPAY')
    || actual?.idUsuario !== actor.idUsuario || actual.token !== actor.token || localStorage.getItem('xpay_token') !== actor.token
    || actual.estado !== 'ACTIVO' || actual.requiereCambioClave !== false || !actual.roles?.includes('COMERCIO') || actual.roles.includes('CONSULTA_CONTABLE_XPAY'))
    throw new Error('Tu sesión cambió. Vuelve a ingresar para consultar tu pedido.');
}
export function leerIntentoTiendaDemo(actor: ActorTiendaDemo): IntentoTiendaDemo | null {
  comprobarActorTiendaDemo(actor);
  const raw = localStorage.getItem(claveIntentoTiendaDemo(actor.idUsuario));
  if (raw === null) return null;
  let v: Partial<IntentoTiendaDemo> | null = null;
  try { v = JSON.parse(raw); } catch { /* Nunca tratar un intento corrupto como inexistente. */ }
  if (!v || Object.keys(v).some(k => !['version','idUsuario','idEstablecimiento','monto','intento','pedido'].includes(k))
    || v.version !== 1 || v.idUsuario !== actor.idUsuario || !Number.isSafeInteger(v.idEstablecimiento) || Number(v.idEstablecimiento) <= 0
    || typeof v.monto !== 'number' || !Number.isFinite(v.monto) || v.monto <= 0 || v.monto > 5000 || importeCop(String(v.monto)) !== v.monto
    || !(v.intento === null || typeof v.intento === 'string' && GUID_COBRO.test(v.intento))
    || !(v.pedido === null || typeof v.pedido === 'string' && GUID_COBRO.test(v.pedido)) || !v.intento && !v.pedido)
    throw new Error('No pudimos recuperar tu pedido pendiente. Contacta a XPAY antes de crear otro.');
  return v as IntentoTiendaDemo;
}
function guardar(actor: ActorTiendaDemo, value: IntentoTiendaDemo): IntentoTiendaDemo {
  comprobarActorTiendaDemo(actor);localStorage.setItem(claveIntentoTiendaDemo(actor.idUsuario), JSON.stringify(value));
  const saved = leerIntentoTiendaDemo(actor);
  if (!saved || JSON.stringify(saved) !== JSON.stringify(value)) throw new Error('No pudimos conservar tu pedido. No se ha enviado una nueva solicitud.');
  return saved;
}
export async function prepararIntentoTiendaDemo(actor: ActorTiendaDemo, contexto: { idEstablecimiento: number; monto: number }): Promise<{ registro: IntentoTiendaDemo; nuevo: boolean }> {
  const preparar = () => {
    comprobarActorTiendaDemo(actor);const existing = leerIntentoTiendaDemo(actor);
    if (existing) return { registro: existing, nuevo: false };
    if (!Number.isSafeInteger(contexto.idEstablecimiento) || contexto.idEstablecimiento <= 0 || !Number.isFinite(contexto.monto) || contexto.monto <= 0 || contexto.monto > 5000 || importeCop(String(contexto.monto)) !== contexto.monto)
      throw new Error('No pudimos confirmar la configuración de esta compra.');
    const registro = guardar(actor, { version: 1, idUsuario: actor.idUsuario, idEstablecimiento: contexto.idEstablecimiento, monto: contexto.monto, intento: crypto.randomUUID(), pedido: null });
    return { registro, nuevo: true };
  };
  return navigator.locks ? navigator.locks.request(claveIntentoTiendaDemo(actor.idUsuario), preparar) : preparar();
}
export function vincularPedidoTiendaDemo(actor: ActorTiendaDemo, contexto: { idEstablecimiento: number; monto: number }, pedido: string, intentoEsperado?: string | null): IntentoTiendaDemo {
  const existing = leerIntentoTiendaDemo(actor);
  if (!GUID_COBRO.test(pedido) || existing && (existing.idEstablecimiento !== contexto.idEstablecimiento || existing.monto !== contexto.monto
    || existing.pedido !== null && existing.pedido !== pedido || intentoEsperado && existing.intento !== intentoEsperado))
    throw new Error('El pedido requiere revisión. Conservamos la misma solicitud.');
  return guardar(actor, existing ? { ...existing, pedido } : { version: 1, idUsuario: actor.idUsuario, idEstablecimiento: contexto.idEstablecimiento, monto: contexto.monto, pedido, intento: null });
}
