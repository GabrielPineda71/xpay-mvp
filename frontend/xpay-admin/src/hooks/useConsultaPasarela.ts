import { useCallback, useEffect, useRef, useState } from 'react';
import { bloquearConsultaAutomatica, mensajePasarela } from '../utils/pasarela.ts';

interface Consulta<T> { identidad: string; data: T | null; loading: boolean; error: string; actualizado: string | null; }

// Sólo lecturas: al volver a estar visible/en línea consulta el mismo recurso.
// Nunca crea pedidos, reenvía pagos ni interpreta una pérdida de red como fallo.
export function useConsultaPasarela<T>(
  identidad: string, consultar: () => Promise<T>,
  opciones: { enabled?: boolean; poll?: boolean; terminado?: (data: T) => boolean } = {},
) {
  const enabled = opciones.enabled ?? true;
  const poll = opciones.poll ?? false;
  const loadRef = useRef(consultar); loadRef.current = consultar;
  const terminadoRef = useRef(opciones.terminado); terminadoRef.current = opciones.terminado;
  const generacion = useRef(0);
  const refreshRef = useRef<() => void>(() => {});
  const [estado, setEstado] = useState<Consulta<T>>({ identidad, data: null, loading: enabled, error: '', actualizado: null });
  const [enLinea, setEnLinea] = useState(() => navigator.onLine !== false);

  useEffect(() => {
    const actual = ++generacion.current;
    let activo = true;
    let enCurso = false;
    let fallos = 0;
    let terminal = false;
    let suspendida = false;
    let timer: ReturnType<typeof setTimeout> | undefined;
    setEstado({ identidad, data: null, loading: enabled, error: '', actualizado: null });
    const visible = () => document.visibilityState !== 'hidden' && navigator.onLine !== false;
    const vigente = () => activo && generacion.current === actual;

    async function cargar(manual = false) {
      if (!enabled || !vigente() || enCurso || !visible() || (!manual && suspendida)) return;
      clearTimeout(timer);
      enCurso = true;
      setEstado(prev => ({ ...prev, loading: true, error: '' }));
      try {
        const data = await loadRef.current();
        if (!vigente()) return;
        fallos = 0; suspendida = false;
        terminal = terminadoRef.current?.(data) ?? false;
        setEstado({ identidad, data, loading: false, error: '', actualizado: new Date().toISOString() });
      } catch (error) {
        if (!vigente()) return;
        fallos++;
        suspendida = bloquearConsultaAutomatica(error);
        setEstado(prev => ({ ...prev, identidad, loading: false, error: mensajePasarela(error) }));
      } finally {
        enCurso = false;
        if (vigente() && poll && !terminal && !suspendida)
          timer = setTimeout(() => void cargar(), Math.min(60_000, 7_000 * 2 ** Math.min(fallos, 4)));
      }
    }
    const reanudar = () => { setEnLinea(navigator.onLine !== false); if (visible() && !terminal) void cargar(); };
    const desconectar = () => setEnLinea(false);
    refreshRef.current = () => void cargar(true);
    if (enabled) void cargar();
    window.addEventListener('online', reanudar);
    window.addEventListener('offline', desconectar);
    document.addEventListener('visibilitychange', reanudar);
    return () => {
      activo = false; clearTimeout(timer);
      window.removeEventListener('online', reanudar);
      window.removeEventListener('offline', desconectar);
      document.removeEventListener('visibilitychange', reanudar);
      refreshRef.current = () => {};
    };
  }, [identidad, enabled, poll]);

  const refresh = useCallback(() => refreshRef.current(), []);
  // No mostrar ni un fotograma del comercio/usuario anterior al cambiar sesión.
  const actual = estado.identidad === identidad ? estado
    : { identidad, data: null, loading: enabled, error: '', actualizado: null };
  return { ...actual, refresh, enLinea };
}
