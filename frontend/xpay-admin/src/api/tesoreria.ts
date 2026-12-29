import { get, post, HttpUncertainError } from './client.ts';
import type { AuthUser } from '../auth/AuthContext.tsx';

export const TESORERIA_API = '/api/admin/tesoreria';
export const MAX_LINEAS_TESORERIA = 100;
export type ActorTesoreria = Pick<AuthUser, 'idUsuario' | 'token' | 'roles' | 'estado' | 'requiereCambioClave'>;
export interface TesoreriaConfig { habilitada: boolean; pagosHabilitados: false; }
export interface TesoreriaCuenta {
  cuenta: { saldoDisponible: number | null; saldoPendiente: number | null; currency: 'COP'; consultadoEnUtc: string | null; estado: string; };
  disponibleParaGastos: null;
  estado: 'CONCILIACION_PENDIENTE';
}
export interface TesoreriaLinea { concepto: string; base: number; impuestos: number; retenciones: number; }
export interface TesoreriaLineaCalculada extends TesoreriaLinea { bruto: number; neto: number; }
export interface TesoreriaCalculo {
  lineas: TesoreriaLineaCalculada[]; totalBase: number; totalImpuestos: number; totalRetenciones: number;
  netoProveedor: number; reservaBruta: number; moneda: 'COP';
}
export interface TesoreriaLineaFormulario { concepto: string; base: string; impuestos: string; retenciones: string; }
interface Envelope<T> { success: boolean; data?: T; }

export function tieneAccesoTesoreria(actor: ActorTesoreria | null): actor is ActorTesoreria {
  return !!actor && actor.estado === 'ACTIVO' && actor.requiereCambioClave === false
    && Array.isArray(actor.roles) && !actor.roles.includes('CONSULTA_CONTABLE_XPAY')
    && actor.roles.some(r => r === 'ADMIN_XPAY' || r === 'SUPERUSUARIO');
}
function comprobarActor(actor: ActorTesoreria): void {
  let guardado: ActorTesoreria | null = null;
  try { guardado = JSON.parse(localStorage.getItem('xpay_user') ?? 'null'); } catch { /* Cerrar ante una sesión ilegible. */ }
  if (!tieneAccesoTesoreria(actor) || !tieneAccesoTesoreria(guardado)
    || !Number.isSafeInteger(actor.idUsuario) || actor.idUsuario <= 0 || !actor.token?.trim()
    || guardado.idUsuario !== actor.idUsuario || guardado.token !== actor.token || localStorage.getItem('xpay_token') !== actor.token)
    throw new Error('Tu sesión cambió. Vuelve a ingresar para consultar Tesorería.');
}
function datos<T>(respuesta: Envelope<T>): T {
  if (!respuesta || respuesta.success !== true || !respuesta.data) throw new Error('No pudimos confirmar la respuesta de Tesorería.');
  return respuesta.data;
}
const texto = (v: unknown): v is string => typeof v === 'string' && v.trim().length > 0 && v.length <= 200 && !/[\u0000-\u001f\u007f]/.test(v);
function centavos(v: unknown): number {
  if (typeof v !== 'number' || !Number.isFinite(v) || v < 0 || !/^\d+(?:\.\d{1,2})?$/.test(String(v)))
    throw new Error('Revisa los importes. Usa valores no negativos con hasta dos decimales.');
  const [entero, fraccion = ''] = String(v).split('.');
  const unidades = Number(entero + fraccion.padEnd(2, '0'));
  if (!Number.isSafeInteger(unidades)) throw new Error('El importe supera el rango que esta pantalla puede representar con precisión.');
  return unidades;
}
function sumar(valores: number[]): number {
  const suma = valores.reduce((total, valor) => total + valor, 0);
  if (!Number.isSafeInteger(suma)) throw new Error('El total supera el rango que esta pantalla puede representar con precisión.');
  return suma;
}
function importeFormulario(v: string): number {
  const normal = v.trim().replace(',', '.');
  if (!/^\d{1,12}(?:\.\d{1,2})?$/.test(normal))
    throw new Error('Revisa los importes. Usa valores no negativos de hasta 999.999.999.999,99 COP y dos decimales.');
  const valor = Number(normal);
  centavos(valor);
  return valor;
}
export function prepararLineasTesoreria(formulario: TesoreriaLineaFormulario[]): TesoreriaLinea[] {
  const lineas = formulario.map(linea => ({ concepto: linea.concepto.trim(), base: importeFormulario(linea.base),
    impuestos: importeFormulario(linea.impuestos), retenciones: importeFormulario(linea.retenciones) }));
  validarLineas(lineas);
  return lineas;
}
function validarLineas(lineas: TesoreriaLinea[]): void {
  if (!Array.isArray(lineas) || lineas.length < 1 || lineas.length > MAX_LINEAS_TESORERIA)
    throw new Error('Agrega entre 1 y 100 conceptos.');
  const netos: number[] = [], brutos: number[] = [];
  for (const linea of lineas) {
    if (!linea || !texto(linea.concepto)) throw new Error('Cada concepto debe tener entre 1 y 200 caracteres sin saltos de línea.');
    const base = centavos(linea.base), impuestos = centavos(linea.impuestos), retenciones = centavos(linea.retenciones);
    if (base <= 0) throw new Error('La base de cada concepto debe ser mayor a cero.');
    const bruto = sumar([base, impuestos]);
    if (retenciones > bruto) throw new Error('Las retenciones de cada concepto no pueden superar su base más impuestos.');
    brutos.push(bruto); netos.push(bruto - retenciones);
  }
  sumar(brutos);
  if (sumar(netos) <= 0) throw new Error('El neto al proveedor debe ser mayor a cero.');
}
export async function consultarConfigTesoreria(actor: ActorTesoreria): Promise<TesoreriaConfig> {
  comprobarActor(actor);
  const config = datos(await get<Envelope<TesoreriaConfig>>(TESORERIA_API + '/config'));
  comprobarActor(actor);
  if (typeof config.habilitada !== 'boolean' || config.pagosHabilitados !== false)
    throw new Error('No pudimos confirmar la disponibilidad de Tesorería.');
  return config;
}
export async function consultarCuentaTesoreria(actor: ActorTesoreria): Promise<TesoreriaCuenta> {
  comprobarActor(actor);
  const respuesta = datos(await get<Envelope<TesoreriaCuenta>>(TESORERIA_API + '/cuenta'));
  comprobarActor(actor);
  const cuenta = respuesta.cuenta;
  if (!cuenta || cuenta.currency !== 'COP' || !texto(cuenta.estado)
    || respuesta.disponibleParaGastos !== null || respuesta.estado !== 'CONCILIACION_PENDIENTE'
    || cuenta.consultadoEnUtc !== null && (typeof cuenta.consultadoEnUtc !== 'string'
      || !/(?:Z|\+00:00)$/.test(cuenta.consultadoEnUtc) || !Number.isFinite(Date.parse(cuenta.consultadoEnUtc))))
    throw new Error('No pudimos confirmar la información bancaria.');
  for (const saldo of [cuenta.saldoDisponible, cuenta.saldoPendiente]) if (saldo !== null) centavos(saldo);
  return respuesta;
}
function validarCalculo(calculo: TesoreriaCalculo, solicitadas: TesoreriaLinea[]): TesoreriaCalculo {
  if (!calculo || calculo.moneda !== 'COP' || !Array.isArray(calculo.lineas) || calculo.lineas.length !== solicitadas.length)
    throw new Error('El servidor no confirmó el cálculo de estos conceptos.');
  const bases: number[] = [], impuestos: number[] = [], retenciones: number[] = [], brutos: number[] = [], netos: number[] = [];
  calculo.lineas.forEach((linea, indice) => {
    const original = solicitadas[indice];
    if (!linea || linea.concepto !== original.concepto || linea.base !== original.base
      || linea.impuestos !== original.impuestos || linea.retenciones !== original.retenciones)
      throw new Error('El cálculo recibido no corresponde a los conceptos actuales.');
    const base = centavos(linea.base), impuesto = centavos(linea.impuestos), retencion = centavos(linea.retenciones);
    const bruto = centavos(linea.bruto), neto = centavos(linea.neto);
    if (bruto !== sumar([base, impuesto]) || neto !== bruto - retencion)
      throw new Error('El servidor devolvió un cálculo inconsistente. Vuelve a consultar.');
    bases.push(base); impuestos.push(impuesto); retenciones.push(retencion); brutos.push(bruto); netos.push(neto);
  });
  if (centavos(calculo.totalBase) !== sumar(bases) || centavos(calculo.totalImpuestos) !== sumar(impuestos)
    || centavos(calculo.totalRetenciones) !== sumar(retenciones) || centavos(calculo.reservaBruta) !== sumar(brutos)
    || centavos(calculo.netoProveedor) !== sumar(netos))
    throw new Error('El servidor devolvió totales inconsistentes. Vuelve a consultar.');
  return calculo;
}
export async function calcularGastoTesoreria(actor: ActorTesoreria, lineas: TesoreriaLinea[]): Promise<TesoreriaCalculo> {
  comprobarActor(actor); validarLineas(lineas);
  try {
    const respuesta = datos(await post<Envelope<TesoreriaCalculo>>(TESORERIA_API + '/calcular', { lineas }, { Authorization: `Bearer ${actor.token}` }));
    comprobarActor(actor);
    return validarCalculo(respuesta, lineas);
  } catch (error) {
    if (error instanceof HttpUncertainError) throw new Error('No pudimos consultar el cálculo. Puedes volver a calcular; este paso no registra ni paga gastos.');
    throw error;
  }
}
