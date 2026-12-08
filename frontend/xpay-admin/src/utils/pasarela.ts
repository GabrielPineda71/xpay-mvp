import { ApiError } from '../api/client.ts';

export const GUID_COBRO = /^(?!00000000-0000-0000-0000-000000000000$)[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

export function fechaBogota(): string {
  return new Intl.DateTimeFormat('en-CA', { timeZone: 'America/Bogota' }).format(new Date());
}

export function importeCop(texto: string): number | null {
  if (!/^\d+(?:\.\d{1,2})?$/.test(texto)) return null;
  const valor = Number(texto);
  return Number.isFinite(valor) && valor > 0 && Number.isSafeInteger(Math.round(valor * 100)) ? valor : null;
}

export function estadoCobro(estado: string): { texto: string; clase: string } {
  switch (estado) {
    case 'PAID': return { texto: 'Pago confirmado', clase: 'paid' };
    case 'CREATING': return { texto: 'Preparando QR', clase: 'pending' };
    case 'PENDING': return { texto: 'Esperando pago', clase: 'pending' };
    case 'EXPIRED': return { texto: 'Vencido', clase: 'muted' };
    case 'CANCELLED': return { texto: 'Cancelado', clase: 'muted' };
    case 'GENERATION_UNCERTAIN': return { texto: 'Confirmando generación', clase: 'review' };
    default: return { texto: 'En revisión', clase: 'review' };
  }
}

export function cobroFinalizado(estado: string): boolean {
  return ['PAID', 'EXPIRED', 'CANCELLED'].includes(estado);
}

// Sólo URLs absolutas recibidas del API. Nunca se leen URLs de retorno de la
// query del navegador ni se cambia el estado de pago al volver a la tienda.
export function enlaceHttps(valor: string | null | undefined): string | null {
  if (!valor || valor !== valor.trim() || !/^https:\/\//i.test(valor)) return null;
  try {
    const url = new URL(valor);
    return url.protocol === 'https:' && !url.username && !url.password ? url.href : null;
  } catch { return null; }
}

export function mensajePasarela(error: unknown): string {
  if (error instanceof DOMException && error.name === 'QuotaExceededError') return 'No pudimos guardar la solicitud en este dispositivo. No se ha enviado el cobro.';
  if (error instanceof ApiError && error.status === 503) return 'Cobros bancarios no habilitados.';
  if (error instanceof ApiError && error.status === 403) return 'Tu perfil no tiene permiso para esta opción.';
  return error instanceof Error ? error.message : 'No pudimos consultar los cobros. Intenta de nuevo.';
}

export function bloquearConsultaAutomatica(error: unknown): boolean {
  return error instanceof ApiError && [401, 403, 404, 503].includes(error.status);
}
