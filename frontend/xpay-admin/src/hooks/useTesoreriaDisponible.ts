import { useEffect, useState } from 'react';
import { useAuth } from '../auth/AuthContext.tsx';
import { consultarConfigTesoreria, tieneAccesoTesoreria } from '../api/tesoreria.ts';

export function useTesoreriaDisponible(enabled = true): { disponible: boolean; cargando: boolean; error: string; } {
  const { user } = useAuth();
  const identidad = enabled && tieneAccesoTesoreria(user) ? `${user.idUsuario}:${user.token}` : null;
  const [estado, setEstado] = useState<{ identidad: string; disponible: boolean; error: string; } | null>(null);
  useEffect(() => {
    let actual = true;
    setEstado(null);
    if (identidad && user) void consultarConfigTesoreria(user).then(config => {
      if (actual) setEstado({ identidad, disponible: config.habilitada, error: '' });
    }).catch(() => {
      if (actual) setEstado({ identidad, disponible: false, error: 'No pudimos confirmar la disponibilidad de Tesorería.' });
    });
    return () => { actual = false; };
  }, [identidad]);
  const vigente = identidad !== null && estado?.identidad === identidad;
  return { disponible: vigente && estado.disponible, cargando: identidad !== null && !vigente, error: vigente ? estado.error : '' };
}
