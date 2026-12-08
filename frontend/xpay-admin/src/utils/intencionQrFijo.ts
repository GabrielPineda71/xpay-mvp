import { actorFinanciero, type ActorFinanciero } from './intencionFinanciera.ts';
import { GUID_COBRO } from './pasarela.ts';

// La emisión de un QR fijo no tiene importe. Conserva sólo la clave por actor,
// sin fabricar una intención monetaria ni guardar nombre, PIN o credenciales.
export interface IntencionQrFijo { actor: string; key: string; huella: string; }
interface IntentoQrFijo { intencion: IntencionQrFijo; recuperado: boolean; }
const storageKey = (actor: string) => `xpay_pasarela_qr_fijo:v1:${actor}`;
export function qrFijoPendiente(user: ActorFinanciero): IntencionQrFijo | null {
  const actor = actorFinanciero(user);
  const raw = localStorage.getItem(storageKey(actor));
  if (raw === null) return null;
  let dato: IntencionQrFijo | null = null;
  try { dato = JSON.parse(raw); } catch { /* No sustituir un intento dañado. */ }
  if (!dato || dato.actor !== actor || !GUID_COBRO.test(dato.key) || !/^[a-f0-9]{64}$/.test(dato.huella))
    throw new Error('Hay una generación de QR pendiente de revisar. Contacta a XPAY antes de crear otra.');
  return dato;
}
export async function prepararQrFijo(user: ActorFinanciero, nombre: string, idEstablecimiento?: number): Promise<IntentoQrFijo> {
  const actor = actorFinanciero(user);
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(JSON.stringify([nombre, idEstablecimiento ?? null])));
  const huella = Array.from(new Uint8Array(digest), b => b.toString(16).padStart(2, '0')).join('');
  const preparar = () => {
    if (actorFinanciero(user) !== actor) throw new Error('Tu sesión cambió. Vuelve a ingresar.');
    const anterior = qrFijoPendiente(user);
    if (anterior) {
      if (anterior.huella !== huella) throw new Error('Consulta primero el QR pendiente antes de cambiar sus datos.');
      return { intencion: anterior, recuperado: true };
    }
    const pendiente = { actor, key: crypto.randomUUID(), huella };
    localStorage.setItem(storageKey(actor), JSON.stringify(pendiente));
    if (qrFijoPendiente(user)?.key !== pendiente.key) throw new Error('No pudimos conservar la solicitud. No se ha enviado.');
    return { intencion: pendiente, recuperado: false };
  };
  return navigator.locks ? navigator.locks.request(storageKey(actor), preparar) : preparar();
}
export function finalizarQrFijo(user: ActorFinanciero, intento: IntencionQrFijo): void {
  if (qrFijoPendiente(user)?.key === intento.key) localStorage.removeItem(storageKey(intento.actor));
}
