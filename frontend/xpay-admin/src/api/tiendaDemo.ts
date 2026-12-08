import { get, post } from './client.ts';
import { GUID_COBRO, importeCop } from '../utils/pasarela.ts';
import { comprobarActorTiendaDemo, type ActorTiendaDemo } from '../utils/tiendaDemoIntento.ts';
export const TIENDA_DEMO_API = '/api/comercio/tienda-demo';
export interface TiendaDemoConfig { disponible: true; producto: string; monto: number; moneda: 'COP'; comercio: string; idEstablecimiento: number; nombreEstablecimiento: string; puedeCrear: boolean; maxPedidos: number; pedidosCreados: number; }
export interface TiendaDemoPedido { id: string; producto: string; monto: number; moneda: 'COP'; referencia: string; comercio: string; estado: 'CREATING'|'PENDING'|'PAID'|'EXPIRED'|'CANCELLED'|'REVIEW'; qrData: string|null; venceUtc: string|null; completado: boolean; idEstablecimiento: number; nombreEstablecimiento: string; }
interface Envelope<T> { success: boolean; data?: T; }
const texto = (v: unknown, max: number): v is string => typeof v === 'string' && !!v.trim() && v.length <= max;
function datos<T>(v: Envelope<T>): T { if (!v || v.success !== true || !v.data) throw new Error('El servidor no confirmó los datos de la tienda.');return v.data; }
export function validarConfigTiendaDemo(v: TiendaDemoConfig): TiendaDemoConfig {
  if (!v || v.disponible !== true || !texto(v.producto, 200) || !texto(v.comercio, 200) || !texto(v.nombreEstablecimiento, 200)
    || v.moneda !== 'COP' || !Number.isFinite(v.monto) || v.monto <= 0 || v.monto > 5000 || importeCop(String(v.monto)) !== v.monto || !Number.isSafeInteger(Math.round(v.monto * 100))
    || !Number.isSafeInteger(v.idEstablecimiento) || v.idEstablecimiento <= 0 || typeof v.puedeCrear !== 'boolean' || v.maxPedidos !== 1
    || !Number.isSafeInteger(v.pedidosCreados) || v.pedidosCreados < 0 || v.pedidosCreados > v.maxPedidos || v.puedeCrear && v.pedidosCreados >= v.maxPedidos)
    throw new Error('No pudimos confirmar la configuración de la tienda demo.');
  return v;
}
export function validarPedidoTiendaDemo(v: TiendaDemoPedido): TiendaDemoPedido {
  if (!v || !GUID_COBRO.test(v.id) || !texto(v.producto, 200) || !texto(v.comercio, 200) || !texto(v.referencia, 80) || !texto(v.nombreEstablecimiento, 200)
    || !Number.isFinite(v.monto) || v.monto <= 0 || v.monto > 5000 || importeCop(String(v.monto)) !== v.monto || v.moneda !== 'COP' || !Number.isSafeInteger(v.idEstablecimiento) || v.idEstablecimiento <= 0
    || !['CREATING','PENDING','PAID','EXPIRED','CANCELLED','REVIEW'].includes(v.estado) || typeof v.completado !== 'boolean'
    || v.completado && v.estado !== 'PAID' || !(v.qrData === null || typeof v.qrData === 'string' && !!v.qrData && v.qrData.length <= 65536)
    || v.estado !== 'PENDING' && v.qrData !== null || v.venceUtc !== null && (typeof v.venceUtc !== 'string' || !/(?:Z|\+00:00)$/.test(v.venceUtc) || !Number.isFinite(Date.parse(v.venceUtc))))
    throw new Error('No pudimos confirmar los datos del pedido. Conservamos la misma solicitud.');
  return v;
}
export async function consultarConfigTiendaDemo(actor: ActorTiendaDemo): Promise<TiendaDemoConfig> {
  comprobarActorTiendaDemo(actor);const data = await get<Envelope<TiendaDemoConfig>>(TIENDA_DEMO_API + '/configuracion');comprobarActorTiendaDemo(actor);return validarConfigTiendaDemo(datos(data));
}
export async function consultarPedidoTiendaDemo(actor: ActorTiendaDemo, id: string): Promise<TiendaDemoPedido> {
  comprobarActorTiendaDemo(actor);if (!GUID_COBRO.test(id)) throw new Error('El pedido no es válido.');
  const data = await get<Envelope<TiendaDemoPedido>>(TIENDA_DEMO_API + '/pedidos/' + id);comprobarActorTiendaDemo(actor);return validarPedidoTiendaDemo(datos(data));
}
async function nullable(actor: ActorTiendaDemo, path: string): Promise<TiendaDemoPedido|null> {
  comprobarActorTiendaDemo(actor);
  try { const data = await get<Envelope<TiendaDemoPedido>>(path);comprobarActorTiendaDemo(actor);return validarPedidoTiendaDemo(datos(data)); }
  catch (error) { comprobarActorTiendaDemo(actor);if (error && typeof error === 'object' && 'status' in error && error.status === 404) return null;throw error; }
}
export function consultarIntentoTiendaDemo(actor: ActorTiendaDemo, intento: string): Promise<TiendaDemoPedido|null> {
  if (!GUID_COBRO.test(intento)) return Promise.reject(new Error('La solicitud pendiente requiere revisión.'));
  return nullable(actor, TIENDA_DEMO_API + '/intentos/' + intento);
}
export const consultarPedidoActualTiendaDemo = (actor: ActorTiendaDemo) => nullable(actor, TIENDA_DEMO_API + '/pedido-actual');
export async function crearPedidoTiendaDemo(actor: ActorTiendaDemo, intento: string): Promise<TiendaDemoPedido> {
  comprobarActorTiendaDemo(actor);if (!GUID_COBRO.test(intento)) throw new Error('La solicitud no es válida.');
  const data = await post<Envelope<TiendaDemoPedido>>(TIENDA_DEMO_API + '/pedidos', { intento }, { Authorization: `Bearer ${actor.token}` }, 30_000);
  comprobarActorTiendaDemo(actor);return validarPedidoTiendaDemo(datos(data));
}
