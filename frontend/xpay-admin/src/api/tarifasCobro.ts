import { get, post, put } from './client.ts';

const BASE = '/api/comercios-aliados/admin/tarifas-cobro';
export type TipoTarifaCobro = 'FIJO' | 'PORCENTAJE' | 'MIXTO';
export type ModoIvaCobro = 'SIN_IVA' | 'ADICIONAL' | 'INCLUIDO';
export interface DatosTarifaCobro {
  tipoTarifa: TipoTarifaCobro;
  valorFijo: number;
  porcentaje: number;
  modoIva: ModoIvaCobro;
  porcentajeIva: number;
}
export interface VersionTarifaCobro extends DatosTarifaCobro {
  idVersion: number;
  idComercioAliado: number | null;
  heredarGeneral: boolean;
  vigenteDesdeUtc: string;
  vigenteHastaUtc?: string | null;
}
export interface VistaTarifasCobro {
  versionScope: number | null;
  general: VersionTarifaCobro | null;
  propia: VersionTarifaCobro | null;
  efectiva: VersionTarifaCobro | null;
}
export interface GuardarTarifaCobro extends DatosTarifaCobro {
  versionEsperada: number | null;
  heredarGeneral: boolean;
}
export interface SimulacionTarifaCobro {
  montoBruto: number;
  comision: number;
  valorIva: number;
  totalDescuento: number;
  neto: number;
}
interface Envelope<T> { success: boolean; data?: T; message?: string; }
function dato<T>(r: Envelope<T>): T {
  if (!r.success || r.data == null) throw new Error(r.message || 'No pudimos confirmar la respuesta de XPAY.');
  return r.data;
}
function consulta(id: number | null): string {
  if (id === null) return '';
  if (!Number.isSafeInteger(id) || id <= 0) throw new Error('Selecciona un comercio válido.');
  return `?idComercioAliado=${id}`;
}
export async function consultarTarifasCobro(id: number | null): Promise<VistaTarifasCobro> {
  return dato(await get<Envelope<VistaTarifasCobro>>(`${BASE}${consulta(id)}`));
}
export async function guardarTarifaCobro(id: number | null, datos: GuardarTarifaCobro): Promise<VistaTarifasCobro> {
  return dato(await put<Envelope<VistaTarifasCobro>>(`${BASE}${consulta(id)}`, datos));
}
export async function simularTarifaCobro(id: number | null, datos: GuardarTarifaCobro, monto: number): Promise<SimulacionTarifaCobro> {
  return dato(await post<Envelope<SimulacionTarifaCobro>>(`${BASE}/simular${consulta(id)}`, { ...datos, monto }));
}
