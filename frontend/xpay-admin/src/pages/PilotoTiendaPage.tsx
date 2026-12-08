import { useEffect, useRef, useState } from 'react';
import { Navigate } from 'react-router-dom';
import { useAuth } from '../auth/AuthContext.tsx';
import { accesoTiendaPiloto, navegarTiendaPiloto } from '../api/pilotoTienda.ts';

export function PilotoTiendaPage() {
  const { user } = useAuth();
  const allowed = !!user?.roles.includes('COMERCIO') && !user.roles.includes('CONSULTA_CONTABLE_XPAY');
  const [availableFor, setAvailableFor] = useState<string | null>(null);
  const [checking, setChecking] = useState(true);
  const [opening, setOpening] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const currentToken = useRef(user?.token);
  currentToken.current = user?.token;
  const mounted = useRef(true);
  useEffect(() => { mounted.current = true; return () => { mounted.current = false; }; }, []);
  useEffect(() => {
    let active = true; setAvailableFor(null); setError(null); setChecking(true);
    if (user && allowed) void accesoTiendaPiloto(user.token)
      .then(url => { if (active && url) setAvailableFor(user.token); })
      .catch(() => { if (active) setError('No pudimos consultar el acceso. Actualiza esta página.'); })
      .finally(() => { if (active) setChecking(false); });
    else setChecking(false);
    return () => { active = false; };
  }, [user?.token, allowed]);
  if (!user) return <Navigate to="/login" replace />;
  if (!allowed) return <p>La tienda no está disponible para esta sesión.</p>;
  async function open() {
    if (opening || !user || availableFor !== user.token) return;
    const token = user.token;
    setOpening(true); setError(null);
    try {
      const url = await accesoTiendaPiloto(token, true);
      if (!mounted.current || currentToken.current !== token) return;
      if (!url) { setAvailableFor(null); setError('La tienda no está disponible para esta sesión.'); return; }
      navegarTiendaPiloto(url);
    } catch { setError('No pudimos abrir la tienda. Vuelve a intentarlo.'); }
    finally { setOpening(false); }
  }
  return <section className="card" style={{ maxWidth: 560, margin: '24px auto', padding: 24 }}>
    <h1>Tienda privada</h1>
    {checking ? <p role="status">Consultando acceso…</p> : availableFor === user.token ? <>
      <p>Abre la tienda para revisar tu pedido y continuar con el pago.</p>
      <button type="button" className="btn btn-primary" disabled={opening} onClick={() => void open()}>
        {opening ? 'Abriendo…' : 'Abrir tienda privada'}
      </button>
    </> : <p>La tienda no está disponible para esta sesión.</p>}
    {error && <p role="status">{error}</p>}
  </section>;
}
