// The cookie must be issued on the same host that serves the private store.
// No key, webhook secret, cookie value or token appears in a navigation URL.
export const PILOTO_TIENDA_URL = 'https://api.xpaycol.com/piloto-tienda';
const ACCESO = 'https://api.xpaycol.com/api/piloto-tienda/acceso';
export function validarUrlTiendaPiloto(value: unknown): string {
  if (value !== PILOTO_TIENDA_URL) throw new Error('La dirección de la tienda no fue confirmada.');
  return value;
}
export async function accesoTiendaPiloto(token: string, abrir = false): Promise<string | null> {
  if (!token) return null;
  const response = await fetch(ACCESO, {
    method: abrir ? 'POST' : 'GET', credentials: 'include', cache: 'no-store', redirect: 'error',
    headers: { Authorization: `Bearer ${token}`, Accept: 'application/json', ...(abrir ? { 'Content-Type': 'application/json' } : {}) },
    ...(abrir ? { body: '{}' } : {}), signal: AbortSignal.timeout(20_000),
  });
  if (response.status === 404 || response.status === 403) return null;
  if (!response.ok) throw new Error('No pudimos confirmar el acceso. Vuelve a intentarlo.');
  const envelope = await response.json() as { success?: boolean; data?: { disponible?: boolean; url?: unknown } };
  if (envelope.success !== true || envelope.data?.disponible !== true) return null;
  return validarUrlTiendaPiloto(envelope.data.url);
}
export function navegarTiendaPiloto(url: string): void { window.location.assign(validarUrlTiendaPiloto(url)); }
