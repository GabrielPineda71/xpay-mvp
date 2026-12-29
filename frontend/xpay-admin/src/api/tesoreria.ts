import { get, post, HttpUncertainError, ApiError } from './client.ts';
import type { AuthUser } from '../auth/AuthContext.tsx';

export const TESORERIA_API = '/api/admin/tesoreria';
export const MAX_LINEAS_TESORERIA = 100;
export type ActorTesoreria = Pick<AuthUser, 'idUsuario' | 'idPersona' | 'token' | 'roles' | 'estado' | 'requiereCambioClave'>;
export interface TesoreriaConfig { habilitada: boolean; pagosHabilitados: boolean; asignacionHabilitada: boolean; }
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
export function centavosTesoreria(v: unknown): number {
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
export function importeFormularioTesoreria(v: string): number {
  const normal = v.trim().replace(',', '.');
  if (!/^\d{1,12}(?:\.\d{1,2})?$/.test(normal))
    throw new Error('Revisa los importes. Usa valores no negativos de hasta 999.999.999.999,99 COP y dos decimales.');
  const valor = Number(normal);
  centavosTesoreria(valor);
  return valor;
}
export function prepararLineasTesoreria(formulario: TesoreriaLineaFormulario[]): TesoreriaLinea[] {
  const lineas = formulario.map(linea => ({ concepto: linea.concepto.trim(), base: importeFormularioTesoreria(linea.base),
    impuestos: importeFormularioTesoreria(linea.impuestos), retenciones: importeFormularioTesoreria(linea.retenciones) }));
  validarLineas(lineas);
  return lineas;
}
function validarLineas(lineas: TesoreriaLinea[]): void {
  if (!Array.isArray(lineas) || lineas.length < 1 || lineas.length > MAX_LINEAS_TESORERIA)
    throw new Error('Agrega entre 1 y 100 conceptos.');
  const netos: number[] = [], brutos: number[] = [];
  for (const linea of lineas) {
    if (!linea || !texto(linea.concepto)) throw new Error('Cada concepto debe tener entre 1 y 200 caracteres sin saltos de línea.');
    const base = centavosTesoreria(linea.base), impuestos = centavosTesoreria(linea.impuestos), retenciones = centavosTesoreria(linea.retenciones);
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
  const config = datos(await get<Envelope<Omit<TesoreriaConfig, 'asignacionHabilitada'> & { asignacionHabilitada?: boolean }>>(TESORERIA_API + '/config'));
  comprobarActor(actor);
  if (typeof config.habilitada !== 'boolean' || typeof config.pagosHabilitados !== 'boolean'
    || config.asignacionHabilitada !== undefined && typeof config.asignacionHabilitada !== 'boolean')
    throw new Error('No pudimos confirmar la disponibilidad de Tesorería.');
  return { ...config, asignacionHabilitada: config.asignacionHabilitada === true };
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
  for (const saldo of [cuenta.saldoDisponible, cuenta.saldoPendiente]) if (saldo !== null) centavosTesoreria(saldo);
  return respuesta;
}
export interface TesoreriaCorteInformativo {
  idCuentaOperativa: number; versionCobertura: number; moneda: 'COP'; saldoBancario: number; saldoPendiente: number;
  walletsCantidad: number; walletsDisponible: number; walletsRetenido: number; walletsTransito: number; walletsContingencia: number;
  obligacionesProtegidas: number | null; presupuestoNoConsumido: number; margenFueraCompromisos: number | null;
  coberturaConocida: boolean; coherente: boolean; motivoBloqueo: string | null; consultadoUtc: string;
}
export async function consultarRespaldoTesoreria(actor: ActorTesoreria): Promise<TesoreriaCorteInformativo> {
  comprobarActor(actor);
  const r = datos(await get<Envelope<TesoreriaCorteInformativo>>(TESORERIA_API + '/preflight'));
  comprobarActor(actor);
  if (r.moneda !== 'COP' || !Number.isSafeInteger(r.idCuentaOperativa) || r.idCuentaOperativa <= 0
    || !Number.isSafeInteger(r.versionCobertura) || r.versionCobertura < 0
    || !Number.isSafeInteger(r.walletsCantidad) || r.walletsCantidad < 0
    || typeof r.coberturaConocida !== 'boolean' || typeof r.coherente !== 'boolean'
    || r.coberturaConocida !== (r.obligacionesProtegidas !== null)
    || typeof r.consultadoUtc !== 'string' || !/(?:Z|\+00:00)$/.test(r.consultadoUtc) || !Number.isFinite(Date.parse(r.consultadoUtc))
    || r.motivoBloqueo !== null && !texto(r.motivoBloqueo))
    throw new Error('No pudimos confirmar el corte de respaldo. Vuelve a consultar.');
  for (const v of [r.saldoBancario, r.saldoPendiente, r.walletsDisponible, r.walletsRetenido, r.walletsTransito,
    r.walletsContingencia, r.presupuestoNoConsumido]) centavosTesoreria(v);
  if (r.obligacionesProtegidas !== null) centavosTesoreria(r.obligacionesProtegidas);
  if (r.margenFueraCompromisos !== null) centavosTesoreria(Math.abs(r.margenFueraCompromisos));
  if ((r.obligacionesProtegidas === null) !== (r.margenFueraCompromisos === null)
    || r.obligacionesProtegidas !== null && r.margenFueraCompromisos !== null
      && Math.round(r.saldoBancario * 100) - Math.round(r.obligacionesProtegidas * 100) - Math.round(r.presupuestoNoConsumido * 100)
        !== Math.round(r.margenFueraCompromisos * 100))
    throw new Error('El corte de respaldo recibido es inconsistente. Vuelve a consultar.');
  return r;
}
export function validarCalculoTesoreria(calculo: TesoreriaCalculo, solicitadas: TesoreriaLinea[]): TesoreriaCalculo {
  if (!calculo || calculo.moneda !== 'COP' || !Array.isArray(calculo.lineas) || calculo.lineas.length !== solicitadas.length)
    throw new Error('El servidor no confirmó el cálculo de estos conceptos.');
  const bases: number[] = [], impuestos: number[] = [], retenciones: number[] = [], brutos: number[] = [], netos: number[] = [];
  calculo.lineas.forEach((linea, indice) => {
    const original = solicitadas[indice];
    if (!linea || linea.concepto !== original.concepto || linea.base !== original.base
      || linea.impuestos !== original.impuestos || linea.retenciones !== original.retenciones)
      throw new Error('El cálculo recibido no corresponde a los conceptos actuales.');
    const base = centavosTesoreria(linea.base), impuesto = centavosTesoreria(linea.impuestos), retencion = centavosTesoreria(linea.retenciones);
    const bruto = centavosTesoreria(linea.bruto), neto = centavosTesoreria(linea.neto);
    if (bruto !== sumar([base, impuesto]) || neto !== bruto - retencion)
      throw new Error('El servidor devolvió un cálculo inconsistente. Vuelve a consultar.');
    bases.push(base); impuestos.push(impuesto); retenciones.push(retencion); brutos.push(bruto); netos.push(neto);
  });
  if (centavosTesoreria(calculo.totalBase) !== sumar(bases) || centavosTesoreria(calculo.totalImpuestos) !== sumar(impuestos)
    || centavosTesoreria(calculo.totalRetenciones) !== sumar(retenciones) || centavosTesoreria(calculo.reservaBruta) !== sumar(brutos)
    || centavosTesoreria(calculo.netoProveedor) !== sumar(netos))
    throw new Error('El servidor devolvió totales inconsistentes. Vuelve a consultar.');
  return calculo;
}
export async function calcularGastoTesoreria(actor: ActorTesoreria, lineas: TesoreriaLinea[]): Promise<TesoreriaCalculo> {
  comprobarActor(actor); validarLineas(lineas);
  try {
    const respuesta = datos(await post<Envelope<TesoreriaCalculo>>(TESORERIA_API + '/calcular', { lineas }, { Authorization: `Bearer ${actor.token}` }));
    comprobarActor(actor);
    return validarCalculoTesoreria(respuesta, lineas);
  } catch (error) {
    if (error instanceof HttpUncertainError) throw new Error('No pudimos consultar el cálculo. Puedes volver a calcular; este paso no registra ni paga gastos.');
    throw error;
  }
}

export const ORIGENES_TESORERIA = ['PRESTAMO_SOCIOS', 'APORTE_CAPITAL', 'INGRESOS_OPERACION', 'OTRO_DOCUMENTADO'] as const;
export type OrigenTesoreria = typeof ORIGENES_TESORERIA[number];
export interface TesoreriaPresupuesto {
  idCuentaOperativa: number; version: number; topeSolicitado: number; fondosAsignados: number;
  reservasBrutasActivas: number; netoLiquidado: number; retencionesPendientes: number; disponiblePresupuesto: number;
  moneda: 'COP'; modo: 'DECLARACION_ADMINISTRADOR'; asignacionHabilitada: boolean; motivoBloqueo: string | null;
}
export interface TesoreriaPlanRequest {
  idOperacion: string; versionEsperada: number; topeSolicitado: number; origen: OrigenTesoreria; observacion: string;
}
export interface TesoreriaAsignacionRequest extends TesoreriaPlanRequest { fondosAsignados: number; pin: string; }
export interface TesoreriaDestino {
  idPreparacion: string; idGasto: string; versionGasto: number; netoProveedor: number; moneda: 'COP'; keyType: string; keyValueMasked: string;
  titularNombreMasked: string; entidadFinanciera: string; cuentaMasked: string; vigenteHasta: string;
}
export interface TesoreriaIntento {
  idIntento: string; idOperacion: string; idGasto: string; idPreparacion: string; estado: string;
  netoProveedor: number; moneda: 'COP'; paymentIdFingerprint: string | null; codigoError: string | null;
  fechaCreacion: string; fechaEnvioPassport: string | null; fechaFinalizacion: string | null;
}
export interface TesoreriaGasto extends TesoreriaCalculo {
  idGasto: string; idCuentaOperativa: number; version: number; estado: string;
  fechaCreacion: string; fechaActualizacion: string; destino: TesoreriaDestino | null; intento: TesoreriaIntento | null;
}
const GUID_TESORERIA = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
export const esGuidTesoreria = (id: unknown): id is string => typeof id === 'string' && GUID_TESORERIA.test(id)
  && id !== '00000000-0000-0000-0000-000000000000';
const versionValida = (n: unknown): n is number => typeof n === 'number' && Number.isSafeInteger(n) && n >= 0;
const fechaValida = (n: unknown): n is string => typeof n === 'string' && Number.isFinite(Date.parse(n));
export function validarPresupuestoTesoreria(p: TesoreriaPresupuesto): TesoreriaPresupuesto {
  if (!p || !Number.isSafeInteger(p.idCuentaOperativa) || p.idCuentaOperativa <= 0 || !versionValida(p.version)
    || p.moneda !== 'COP' || p.modo !== 'DECLARACION_ADMINISTRADOR' || typeof p.asignacionHabilitada !== 'boolean'
    || p.motivoBloqueo !== null && !texto(p.motivoBloqueo)) throw new Error('No pudimos confirmar el presupuesto declarado.');
  const asignado = centavosTesoreria(p.fondosAsignados), reserva = centavosTesoreria(p.reservasBrutasActivas);
  const neto = centavosTesoreria(p.netoLiquidado), retenciones = centavosTesoreria(p.retencionesPendientes);
  centavosTesoreria(p.topeSolicitado);
  if (centavosTesoreria(p.disponiblePresupuesto) !== asignado - sumar([reserva, neto, retenciones]))
    throw new Error('El presupuesto recibido tiene compromisos inconsistentes. Actualiza la consulta.');
  return p;
}
function validarPlan(p: TesoreriaPlanRequest): void {
  if (!esGuidTesoreria(p.idOperacion) || !versionValida(p.versionEsperada) || !ORIGENES_TESORERIA.includes(p.origen)
    || typeof p.observacion !== 'string' || !p.observacion.trim() || p.observacion.length > 1000
    || /[\u0000-\u001f\u007f]/.test(p.observacion)) throw new Error('Revisa el origen y la nota de la declaración.');
  centavosTesoreria(p.topeSolicitado);
}
export async function consultarPresupuestoTesoreria(actor: ActorTesoreria): Promise<TesoreriaPresupuesto> {
  comprobarActor(actor);
  const p = datos(await get<Envelope<TesoreriaPresupuesto>>(TESORERIA_API + '/presupuesto'));
  comprobarActor(actor); return validarPresupuestoTesoreria(p);
}
export async function planificarPresupuestoTesoreria(actor: ActorTesoreria, request: TesoreriaPlanRequest): Promise<TesoreriaPresupuesto> {
  comprobarActor(actor); validarPlan(request);
  const { idOperacion, versionEsperada, topeSolicitado, origen, observacion } = request;
  const p = datos(await post<Envelope<TesoreriaPresupuesto>>(TESORERIA_API + '/presupuesto/planificar',
    { idOperacion, versionEsperada, topeSolicitado, origen, observacion },
    { Authorization: `Bearer ${actor.token}`, 'Idempotency-Key': request.idOperacion }));
  comprobarActor(actor); return validarPresupuestoTesoreria(p);
}
export async function asignarPresupuestoTesoreria(actor: ActorTesoreria, request: TesoreriaAsignacionRequest): Promise<TesoreriaPresupuesto> {
  comprobarActor(actor); validarPlan(request); centavosTesoreria(request.fondosAsignados);
  if (!/^\d{6}$/.test(request.pin)) throw new Error('El PIN transaccional debe tener 6 dígitos.');
  const p = datos(await post<Envelope<TesoreriaPresupuesto>>(TESORERIA_API + '/presupuesto/asignar', request,
    { Authorization: `Bearer ${actor.token}`, 'Idempotency-Key': request.idOperacion }, 45_000));
  comprobarActor(actor); return validarPresupuestoTesoreria(p);
}
export function validarGastoTesoreria(gasto: TesoreriaGasto, idGasto?: string): TesoreriaGasto {
  if (!gasto || !esGuidTesoreria(gasto.idGasto) || idGasto !== undefined && gasto.idGasto !== idGasto
    || !Number.isSafeInteger(gasto.idCuentaOperativa) || gasto.idCuentaOperativa <= 0 || !versionValida(gasto.version)
    || !texto(gasto.estado) || !fechaValida(gasto.fechaCreacion) || !fechaValida(gasto.fechaActualizacion)
    || !Array.isArray(gasto.lineas)) throw new Error('No pudimos confirmar el gasto registrado. Consulta su estado antes de repetirlo.');
  validarLineas(gasto.lineas); validarCalculoTesoreria(gasto, gasto.lineas);
  if (gasto.intento !== null && (!gasto.intento || !esGuidTesoreria(gasto.intento.idOperacion) || !texto(gasto.intento.estado)
    || !esGuidTesoreria(gasto.intento.idIntento) || !esGuidTesoreria(gasto.intento.idPreparacion) || gasto.intento.idGasto !== gasto.idGasto
    || gasto.intento.netoProveedor !== gasto.netoProveedor || gasto.intento.moneda !== 'COP'
    || !fechaValida(gasto.intento.fechaCreacion)))
    throw new Error('El intento del gasto requiere revisión. No repitas el pago.');
  if (gasto.intento && ['LIQUIDADO', 'RECHAZADO', 'CANCELADO'].includes(gasto.estado) && gasto.intento.estado !== gasto.estado)
    throw new Error('El estado del gasto requiere revisión. No repitas el pago.');
  return gasto;
}
export async function consultarGastoTesoreria(actor: ActorTesoreria, idGasto: string): Promise<TesoreriaGasto | null> {
  comprobarActor(actor); if (!esGuidTesoreria(idGasto)) throw new Error('El identificador del gasto no es válido.');
  try {
    const gasto = datos(await get<Envelope<TesoreriaGasto>>(TESORERIA_API + '/gastos/' + idGasto));
    comprobarActor(actor); return validarGastoTesoreria(gasto, idGasto);
  } catch (error) { comprobarActor(actor); if (error instanceof ApiError && error.status === 404) return null; throw error; }
}
export async function consultarGastosTesoreria(actor: ActorTesoreria): Promise<TesoreriaGasto[]> {
  comprobarActor(actor);
  const gastos = datos(await get<Envelope<TesoreriaGasto[]>>(TESORERIA_API + '/gastos'));
  comprobarActor(actor);
  if (!Array.isArray(gastos)) throw new Error('No pudimos confirmar el listado de gastos.');
  return gastos.map(gasto => validarGastoTesoreria(gasto));
}
export async function crearGastoTesoreria(actor: ActorTesoreria, idGasto: string, lineas: TesoreriaLinea[]): Promise<TesoreriaGasto> {
  comprobarActor(actor); validarLineas(lineas);
  if (!esGuidTesoreria(idGasto)) throw new Error('El identificador del gasto no es válido.');
  const gasto = datos(await post<Envelope<TesoreriaGasto>>(TESORERIA_API + '/gastos', { idGasto, lineas },
    { Authorization: `Bearer ${actor.token}`, 'Idempotency-Key': idGasto }));
  comprobarActor(actor); validarGastoTesoreria(gasto, idGasto); validarCalculoTesoreria(gasto, lineas); return gasto;
}
export function validarDestinoTesoreria(destino: TesoreriaDestino, monto: number): TesoreriaDestino {
  if (!destino || !esGuidTesoreria(destino.idPreparacion) || destino.moneda !== 'COP' || destino.netoProveedor !== monto || !esGuidTesoreria(destino.idGasto) || !versionValida(destino.versionGasto)
    || !['ID', 'PHONE', 'EMAIL', 'ALPHA', 'BCODE'].includes(destino.keyType)
    || ![destino.keyValueMasked, destino.titularNombreMasked, destino.entidadFinanciera, destino.cuentaMasked].every(texto)
    || !fechaValida(destino.vigenteHasta) || Date.parse(destino.vigenteHasta) <= Date.now()
    || Date.parse(destino.vigenteHasta) > Date.now() + 301_000)
    throw new Error('El servidor no confirmó un destinatario vigente para este gasto.');
  return destino;
}
export async function prepararDestinoTesoreria(actor: ActorTesoreria, gasto: TesoreriaGasto, llave: string): Promise<TesoreriaDestino> {
  comprobarActor(actor); validarGastoTesoreria(gasto);
  if (!['BORRADOR', 'PREPARADO'].includes(gasto.estado) || gasto.intento) throw new Error('Este gasto ya tiene una operación. Consulta su resultado.');
  if (!llave.trim() || llave.length > 200 || /[\u0000-\u001f\u007f]/.test(llave)) throw new Error('Ingresa una llave válida.');
  const destino = datos(await post<Envelope<TesoreriaDestino>>(TESORERIA_API + '/gastos/' + gasto.idGasto + '/destino',
    { llave: llave.trim() }, { Authorization: `Bearer ${actor.token}` }));
  comprobarActor(actor); validarDestinoTesoreria(destino, gasto.netoProveedor);
  if (destino.idGasto !== gasto.idGasto || destino.versionGasto !== gasto.version) throw new Error('La preparación no corresponde a la versión actual del gasto.');
  return destino;
}
export async function confirmarGastoTesoreria(actor: ActorTesoreria, gasto: TesoreriaGasto, destino: TesoreriaDestino,
  idOperacion: string, pin: string, titularConfirmado: boolean): Promise<TesoreriaGasto> {
  comprobarActor(actor); validarGastoTesoreria(gasto); validarDestinoTesoreria(destino, gasto.netoProveedor);
  if (destino.idGasto !== gasto.idGasto || destino.versionGasto !== gasto.version) throw new Error('Actualiza el destino para la versión actual de este gasto.');
  if (!esGuidTesoreria(idOperacion) || !/^\d{6}$/.test(pin) || titularConfirmado !== true)
    throw new Error('Confirma el titular y tu PIN transaccional de 6 dígitos.');
  const resultado = datos(await post<Envelope<TesoreriaGasto>>(TESORERIA_API + '/gastos/' + gasto.idGasto + '/confirmar',
    { idOperacion, idPreparacion: destino.idPreparacion, versionEsperada: gasto.version, pin, titularConfirmado: true },
    { Authorization: `Bearer ${actor.token}`, 'Idempotency-Key': idOperacion }, 45_000));
  comprobarActor(actor); validarGastoTesoreria(resultado, gasto.idGasto);
  if (resultado.intento?.idOperacion !== idOperacion || resultado.netoProveedor !== gasto.netoProveedor)
    throw new Error('El resultado requiere revisión. Conserva este gasto y no repitas el pago.');
  return resultado;
}
// Este endpoint consulta el payment_id persistido. No crea un segundo envío.
export async function actualizarGastoTesoreria(actor: ActorTesoreria, idGasto: string): Promise<TesoreriaGasto> {
  comprobarActor(actor); if (!esGuidTesoreria(idGasto)) throw new Error('El identificador del gasto no es válido.');
  const gasto = datos(await post<Envelope<TesoreriaGasto>>(TESORERIA_API + '/gastos/' + idGasto + '/actualizar', {},
    { Authorization: `Bearer ${actor.token}` }));
  comprobarActor(actor); return validarGastoTesoreria(gasto, idGasto);
}
export interface TesoreriaRevisionPresupuesto {
  idOperacion: string; tipo: 'PLANIFICACION' | 'ASIGNACION'; versionResultado: number; presupuesto: TesoreriaPresupuesto;
}
export async function consultarOperacionPresupuestoTesoreria(actor: ActorTesoreria, idOperacion: string): Promise<TesoreriaRevisionPresupuesto | null> {
  comprobarActor(actor); if (!esGuidTesoreria(idOperacion)) throw new Error('La operación no es válida.');
  try {
    const r = datos(await get<Envelope<TesoreriaRevisionPresupuesto>>(TESORERIA_API + '/presupuesto/operaciones/' + idOperacion));
    comprobarActor(actor);
    if (r.idOperacion !== idOperacion || !['PLANIFICACION', 'ASIGNACION'].includes(r.tipo) || !versionValida(r.versionResultado))
      throw new Error('No pudimos confirmar la declaración pendiente. No la repitas.');
    validarPresupuestoTesoreria(r.presupuesto);
    if (r.presupuesto.version < r.versionResultado) throw new Error('El presupuesto de la declaración requiere revisión.');
    return r;
  } catch (error) { comprobarActor(actor); if (error instanceof ApiError && error.status === 404) return null; throw error; }
}
export async function consultarOperacionGastoTesoreria(actor: ActorTesoreria, idOperacion: string, idGasto: string): Promise<TesoreriaGasto | null> {
  comprobarActor(actor);
  if (!esGuidTesoreria(idOperacion) || !esGuidTesoreria(idGasto)) throw new Error('La operación del gasto no es válida.');
  try {
    const g = datos(await get<Envelope<TesoreriaGasto>>(TESORERIA_API + '/gastos/operaciones/' + idOperacion));
    comprobarActor(actor); validarGastoTesoreria(g, idGasto);
    if (g.intento?.idOperacion !== idOperacion) throw new Error('El resultado no corresponde al pago pendiente. No lo repitas.');
    return g;
  } catch (error) { comprobarActor(actor); if (error instanceof ApiError && error.status === 404) return null; throw error; }
}
