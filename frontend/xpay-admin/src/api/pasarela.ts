import { API_BASE_URL, ApiError, get, post } from './client.ts';
import { GUID_COBRO } from '../utils/pasarela.ts';

const BASE = '/api/comercio/pasarela';
interface Envelope<T> { success: boolean; data?: T; message?: string; }
function dato<T>(respuesta: Envelope<T>): T {
  if (!respuesta.success || respuesta.data == null) throw new Error(respuesta.message ?? 'El servidor no confirmó el resultado.');
  return respuesta.data;
}
export interface PagoPasarela { idPublico: string; estado: string; monto: number; moneda: string; fecha: string; motivo?: string | null; }
export interface LiquidacionPasarela { comision: number; iva: number; totalDescuento: number; neto: number; origen: string; idVersion: number | null; }
export interface CobroPasarela {
  idPublico: string; referenciaPedido: string; descripcion?: string | null; monto: number; moneda: string;
  estado: string; checkoutUrl: string; qrData?: string | null; venceUtc: string; creadoUtc: string;
  compradorNombre?: string | null; compradorEmail?: string | null; pago?: PagoPasarela | null;
  canal?: string; idEstablecimiento?: number; nombreEstablecimiento?: string | null;
  liquidacion?: LiquidacionPasarela | null;
  qrRequiereRenovacion?: boolean;
}
export interface CobroPublico {
  idPublico: string; comercio: string; referenciaPedido: string; monto: number; moneda: string;
  estado: string; qrData?: string | null; venceUtc: string; pago?: PagoPasarela | null; retornoUrl?: string | null;
  qrRequiereRenovacion?: boolean;
}
export interface CrearCobro {
  monto: number; referenciaPedido: string; descripcion?: string | null; idEstablecimiento?: number;
  compradorNombre?: string | null; compradorEmail?: string | null;
}
export interface QrFijoPasarela { idPublico: string; nombre: string; estado: string; qrData?: string | null; idEstablecimiento: number; creadoUtc: string; qrRequiereRenovacion?: boolean; }
export interface IngresoPasarela extends PagoPasarela { idCobroPublico?: string | null; idQrFijoPublico?: string | null; liquidacion?: LiquidacionPasarela | null; }
export interface PaginaCobros { items: CobroPasarela[]; pagina: number; tamano: number; total: number; }
export interface ResumenPasarela {
  cobrosPagados: number; totalCobros: number; ingresosQrFijo: number; totalQrFijo: number;
  pagosEnRevision: number; fondosEnRevision: number; moneda: string;
  cobrosPendientes?: number; totalPendiente?: number;
  puedeCrearCobros?: boolean;
  puedeCrearQrFijos?: boolean;
  totalComisiones?: number; totalIva?: number; totalDescuentos?: number; totalNeto?: number;
}
export interface FiltrosCobros { pagina?: number; tamano?: number; estado?: string; referenciaPedido?: string; desde?: string; hasta?: string; idEstablecimiento?: number; canal?: string; }
export interface EstablecimientoPasarela { idEstablecimiento: number; nombre: string; }
export async function listarEstablecimientos(): Promise<EstablecimientoPasarela[]> {
  return dato(await get<Envelope<EstablecimientoPasarela[]>>(`${BASE}/establecimientos`));
}
function query(filtros: FiltrosCobros): string {
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries(filtros)) if (value !== undefined && value !== '') params.set(key, String(value));
  return params.size ? `?${params.toString()}` : '';
}
function idValido(id: string): string {
  if (!GUID_COBRO.test(id)) throw new Error('El identificador del cobro no es válido.');
  return id;
}
export function pagoConfirmado(cobro: Pick<CobroPasarela, 'estado' | 'monto' | 'moneda' | 'pago'>): boolean {
  return cobro.estado === 'PAID' && cobro.moneda === 'COP' && Number.isFinite(cobro.monto) && cobro.monto > 0
    && cobro.pago?.estado === 'PAID' && GUID_COBRO.test(cobro.pago.idPublico)
    && cobro.pago.monto === cobro.monto && cobro.pago.moneda === 'COP';
}
export function validarCobro<T extends CobroPasarela | CobroPublico>(cobro: T): T {
  if (!cobro || !GUID_COBRO.test(cobro.idPublico) || !Number.isFinite(cobro.monto) || cobro.monto <= 0
    || cobro.moneda !== 'COP' || typeof cobro.estado !== 'string' || !cobro.referenciaPedido)
    throw new Error('No pudimos confirmar los datos de este cobro. Consulta de nuevo.');
  if (cobro.estado === 'PAID' && !pagoConfirmado(cobro))
    throw new Error('Estamos confirmando el comprobante del pago. Actualiza el estado antes de continuar.');
  return cobro;
}
export async function crearCobro(datos: CrearCobro, headers: Record<string, string>): Promise<CobroPasarela> {
  return validarCobro(dato(await post<Envelope<CobroPasarela>>(`${BASE}/cobros`, datos, headers, 45_000)));
}
export async function recuperarCobro(key: string): Promise<CobroPasarela> {
  return validarCobro(dato(await get<Envelope<CobroPasarela>>(`${BASE}/intentos/${idValido(key)}`)));
}
export async function consultarCobro(id: string): Promise<CobroPasarela> {
  return validarCobro(dato(await get<Envelope<CobroPasarela>>(`${BASE}/cobros/${idValido(id)}`)));
}
export async function listarCobros(filtros: FiltrosCobros = {}): Promise<PaginaCobros> {
  const pagina = dato(await get<Envelope<PaginaCobros>>(`${BASE}/cobros${query(filtros)}`));
  pagina.items.forEach(validarCobro);
  return pagina;
}
export async function resumenCobros(filtros: FiltrosCobros = {}): Promise<ResumenPasarela> {
  return dato(await get<Envelope<ResumenPasarela>>(`${BASE}/resumen${query(filtros)}`));
}
export async function listarQrFijos(): Promise<QrFijoPasarela[]> {
  return dato(await get<Envelope<QrFijoPasarela[]>>(`${BASE}/qrs-fijos`));
}
export async function crearQrFijo(nombre: string, headers: Record<string, string>, idEstablecimiento?: number): Promise<QrFijoPasarela> {
  return dato(await post<Envelope<QrFijoPasarela>>(`${BASE}/qrs-fijos`, { nombre, ...(idEstablecimiento ? { idEstablecimiento } : {}) }, headers, 45_000));
}
export async function recuperarQrFijo(key: string): Promise<QrFijoPasarela> {
  return dato(await get<Envelope<QrFijoPasarela>>(`${BASE}/qrs-fijos/intentos/${idValido(key)}`));
}
export async function listarIngresos(): Promise<IngresoPasarela[]> {
  return dato(await get<Envelope<IngresoPasarela[]>>(`${BASE}/ingresos`));
}

// El checkout es público de verdad: no adjunta el JWT de una sesión abierta ni
// credenciales de la tienda. Sólo consulta el token opaco recibido en la ruta.
export async function consultarCheckout(token: string): Promise<CobroPublico> {
  if (!/^[A-Za-z0-9_-]{43}$/.test(token)) throw new Error('Este enlace de pago no es válido. Solicita uno nuevo al comercio.');
  const respuesta = await fetch(`${API_BASE_URL}/api/pasarela/publico/${encodeURIComponent(token)}`, {
    method: 'GET', credentials: 'omit', cache: 'no-store', headers: { Accept: 'application/json' }, signal: AbortSignal.timeout(20_000),
  });
  if (!respuesta.ok) {
    if (respuesta.status === 503) throw new ApiError('Cobros bancarios no habilitados.', 503);
    if (respuesta.status === 404) throw new ApiError('Este enlace de pago no está disponible. Consulta con el comercio.', 404);
    throw new Error('No pudimos consultar este pago. Actualiza el estado cuando tengas conexión.');
  }
  return validarCobro(dato(await respuesta.json() as Envelope<CobroPublico>));
}

export interface IntegracionPasarela {
  idIntegracion: string; nombre: string; tiendaOrigen: string; callbackPath: string;
  idEstablecimiento: number; estado: string; fechaCreacionUtc: string;
}
export interface IntegracionCreada extends IntegracionPasarela { apiKey: string; webhookSecret: string; }
export interface CrearIntegracion { nombre: string; tiendaOrigen: string; callbackPath: string; idEstablecimiento?: number; }
export async function listarIntegraciones(): Promise<IntegracionPasarela[]> {
  return dato(await get<Envelope<IntegracionPasarela[]>>(`${BASE}/integraciones`));
}
export async function crearIntegracion(datos: CrearIntegracion, headers: Record<string, string>): Promise<IntegracionCreada> {
  return dato(await post<Envelope<IntegracionCreada>>(`${BASE}/integraciones`, datos, headers, 45_000));
}
export async function verificarCallback(id: string, headers: Record<string, string>): Promise<IntegracionPasarela> {
  return dato(await post<Envelope<IntegracionPasarela>>(`${BASE}/integraciones/${idValido(id)}/verificar-callback`, {}, headers, 45_000));
}
export async function revocarIntegracion(id: string, token: string): Promise<void> {
  const respuesta = await fetch(`${API_BASE_URL}${BASE}/integraciones/${idValido(id)}`, {
    method: 'DELETE', credentials: 'omit', headers: { Authorization: `Bearer ${token}` }, signal: AbortSignal.timeout(20_000),
  });
  if (respuesta.status === 204) return;
  throw new ApiError('No pudimos confirmar la revocación. Actualiza la lista antes de repetirla.', respuesta.status);
}
