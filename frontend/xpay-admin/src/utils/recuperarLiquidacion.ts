import { ApiError, get, HttpUncertainError, post } from '../api/client.ts';
import { actorSesionFinanciero } from './intencionFinanciera.ts';

export interface ComprobanteLiquidacion {
  idDisponibilidad: number; idVentaQr: number; valorNetoLiberado: number;
  idTransaccionLedger: number; estado: string; tipoLiberacion: string;
  fechaLiberacion: string; nuevoSaldoDisponible: number;
}
interface Respuesta { success: boolean; data: ComprobanteLiquidacion; }

// La identidad natural es la venta/disponibilidad. Nunca se genera otra venta
// para recuperar una liberación cuya respuesta no llegó.
export async function liquidarYRecuperar(
  idDisponibilidad: number, idVentaQr: number, rutaPost: string, rutaConsulta: string,
): Promise<Respuesta> {
  if (!Number.isSafeInteger(idDisponibilidad) || idDisponibilidad <= 0
    || !Number.isSafeInteger(idVentaQr) || idVentaQr <= 0)
    throw new Error('Selecciona una venta válida.');
  const actor = actorSesionFinanciero();
  const validarSesion = () => {
    const actual = actorSesionFinanciero();
    if (actual.idUsuario !== actor.idUsuario || actual.idPersona !== actor.idPersona || actual.token !== actor.token)
      throw new Error('Tu sesión cambió. Vuelve a ingresar antes de consultar la liquidación.');
  };
  const validar = (r: Respuesta) => {
    if (!r.success || r.data?.idDisponibilidad !== idDisponibilidad || r.data.idVentaQr !== idVentaQr
      || !Number.isSafeInteger(r.data.idTransaccionLedger) || r.data.idTransaccionLedger <= 0
      || !Number.isFinite(r.data.valorNetoLiberado) || r.data.valorNetoLiberado < 0
      || !Number.isFinite(r.data.nuevoSaldoDisponible)
      || !['DISPONIBLE', 'LIQUIDADA', 'LIQUIDADA_ANTICIPADA'].includes(r.data.estado))
      throw new HttpUncertainError('No pudimos confirmar el comprobante de esta venta. Consulta su estado antes de continuar.');
    return r;
  };
  try {
    const r = await post<Respuesta>(rutaPost, {}, { Authorization: `Bearer ${actor.token}` }, 60_000);
    validarSesion();
    return validar(r);
  } catch (error) {
    if (!(error instanceof HttpUncertainError) && !(error instanceof ApiError && error.status >= 500)) throw error;
    validarSesion();
    try {
      const r = await get<Respuesta>(rutaConsulta);
      validarSesion();
      return validar(r);
    } catch (consulta) {
      if (consulta instanceof ApiError && [401, 403].includes(consulta.status)) throw consulta;
      throw new HttpUncertainError('La liquidación sigue pendiente de confirmar. Consulta esta misma venta antes de solicitar otra liberación.');
    }
  }
}
