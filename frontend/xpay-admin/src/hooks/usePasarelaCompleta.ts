import { useEffect, useState } from 'react';
import { useAuth } from '../auth/AuthContext.tsx';
import { get } from '../api/client.ts';

// A missing capability endpoint on an older API is a normal hidden feature.
// Never cache a previous actor's authorization or turn an outage into permission.
export function usePasarelaCompleta(enabled = true): boolean {
  const { user } = useAuth();
  const identity = enabled && user?.roles?.includes('COMERCIO') && !user.roles.includes('CONSULTA_CONTABLE_XPAY')
    ? `${user.idUsuario}:${user.token}` : null;
  const [allowedIdentity, setAllowedIdentity] = useState<string | null>(null);
  useEffect(() => {
    let current = true;
    setAllowedIdentity(null);
    if (identity) void get<{ success?: boolean; data?: { fullGatewayAvailable?: boolean } }>('/api/comercio/pasarela/capacidades')
      .then(value => { if (current && value?.success === true && value.data?.fullGatewayAvailable === true) setAllowedIdentity(identity); })
      .catch(() => { /* Default OFF, old API 404, or transient outage: stay hidden. */ });
    return () => { current = false; };
  }, [identity]);
  return identity !== null && identity === allowedIdentity;
}
