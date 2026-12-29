import { useEffect, useState } from 'react';
import { useAuth } from '../auth/AuthContext.tsx';
import { consultarConfigTesoreria, tieneAccesoTesoreria } from '../api/tesoreria.ts';

export function useTesoreriaDisponible(enabled = true): { disponible: boolean; pagosHabilitados: boolean; asignacionHabilitada: boolean; cargando: boolean; error: string; } {
  const { user } = useAuth();
  const identidad = enabled && tieneAccesoTesoreria(user) ? `${user.idUsuario}:${user.token}` : null;
  const [estado, setEstado] = useState<{ identidad: string; disponible: boolean; pagosHabilitados: boolean; asignacionHabilitada: boolean; error: string; } | null>(null);
  useEffect(() => {
    let actual = true;
    setEstado(null);
    if (identidad && user) void consultarConfigTesoreria(user).then(config => {
      if (actual) setEstado({ identidad, disponible: config.habilitada, pagosHabilitados: config.pagosHabilitados, asignacionHabilitada: config.asignacionHabilitada, error: '' });
    }).catch(() => {
      if (actual) setEstado({ identidad, disponible: false, pagosHabilitados: false, asignacionHabilitada: false, error: 'No pudimos confirmar la disponibilidad de Tesorería.' });
    });
    return () => { actual = false; };
  }, [identidad]);
  const vigente = identidad !== null && estado?.identidad === identidad;
  return { disponible: vigente && estado.disponible, pagosHabilitados: vigente && estado.pagosHabilitados,
    asignacionHabilitada: vigente && estado.asignacionHabilitada, cargando: identidad !== null && !vigente, error: vigente ? estado.error : '' };
}
