import { useEffect, useState } from 'react';
import { get } from '../api/client.ts';

// Sólo configuración de lectura. No resuelve llaves ni mueve dinero al montar.
export function useBrebEnviosConfig(actor?: string, activo = true) {
  const [habilitado, setHabilitado] = useState(false);
  const [conocido, setConocido] = useState(false);
  const [error, setError] = useState(false);
  const [consulta, setConsulta] = useState(0);
  useEffect(() => {
    let vigente = true;
    setHabilitado(false); setConocido(false); setError(false);
    if (!activo) return () => { vigente = false; };
    void Promise.resolve().then(() => get<{ success: boolean; data: { habilitado: boolean } }>('/api/breb/envios/config'))
      .then(r => {
        if (!r || r.success !== true || typeof r.data?.habilitado !== 'boolean') throw new Error('Configuración no disponible.');
        if (vigente) { setHabilitado(r.data.habilitado); setConocido(true); }
      })
      .catch(() => { if (vigente) { setHabilitado(false); setConocido(false); setError(true); } });
    return () => { vigente = false; };
  }, [actor, consulta, activo]);
  return { habilitado, conocido, error, reintentar: () => setConsulta(c => c + 1) };
}

// Sólo una pista de presencia para mantener visible la recuperación con el flag
// apagado. La lectura/autorización estricta sigue en intencionPendiente/servidor.
export function useEnvioBrebPendiente(user: { idUsuario: number; idPersona: number } | null, base: string, incluirLegado = false) {
  const leer = () => {
    if (!user) return false;
    try {
      const prefijo = `xpay_operacion_pendiente:v1:${user.idUsuario}:${user.idPersona}:`;
      return localStorage.getItem(prefijo + encodeURIComponent(base + '/confirmar')) !== null
        || incluirLegado && localStorage.getItem(prefijo + encodeURIComponent('/api/breb/retiros/real')) !== null;
    }
    catch { return true; }
  };
  const [pendiente, setPendiente] = useState(leer);
  useEffect(() => {
    const actualizar = () => setPendiente(leer());
    actualizar(); window.addEventListener('storage', actualizar); window.addEventListener('xpay:breb-intencion', actualizar);
    return () => { window.removeEventListener('storage', actualizar); window.removeEventListener('xpay:breb-intencion', actualizar); };
  }, [user?.idUsuario, user?.idPersona, base, incluirLegado]);
  return pendiente;
}
