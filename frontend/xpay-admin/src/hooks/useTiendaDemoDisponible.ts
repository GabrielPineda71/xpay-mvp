import { useEffect, useState } from 'react';
import { useAuth } from '../auth/AuthContext.tsx';
import { consultarConfigTiendaDemo } from '../api/tiendaDemo.ts';
export function useTiendaDemoDisponible(enabled = true): boolean {
  const { user } = useAuth();
  const identidad = enabled && user?.token && user.roles.includes('COMERCIO') && !user.roles.includes('CONSULTA_CONTABLE_XPAY') ? `${user.idUsuario}:${user.token}` : null;
  const [disponible, setDisponible] = useState<string|null>(null);
  useEffect(() => {
    let actual = true;setDisponible(null);
    if (identidad && user) void consultarConfigTiendaDemo(user).then(() => { if (actual) setDisponible(identidad); }).catch(() => { /* Cerrado por defecto. */ });
    return () => { actual = false; };
  }, [identidad]);
  return identidad !== null && disponible === identidad;
}
