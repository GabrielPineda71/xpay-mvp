import { useCallback, useEffect, useRef, useState } from 'react';
import { get } from '../api/client.ts';
import { estadoPinValido, type EstadoPin } from '../utils/pinTransaccional.ts';
import { PinTransaccionalSection } from './profile/PinTransaccionalSection.tsx';
import { VerificarContacto } from './profile/VerificarContacto.tsx';

interface ContactosPropios { emailVerificado: boolean; canalEmailDisponible: boolean; }

// Both endpoints identify the current user from the session. No user ID,
// email, role or financial operation is submitted by this section.
export function TesoreriaAccesoPropioSection({ onActualizado }: { onActualizado: () => void }) {
  const [contactos, setContactos] = useState<ContactosPropios | null>(null);
  const [pin, setPin] = useState<EstadoPin | null>(null);
  const [cargando, setCargando] = useState(false), [error, setError] = useState('');
  const vigente = useRef(true), secuencia = useRef(0);
  useEffect(() => {
    vigente.current = true;
    return () => { vigente.current = false; ++secuencia.current; };
  }, []);

  const consultar = useCallback(async (refrescar = false) => {
    const intento = ++secuencia.current;
    setCargando(true); setError('');
    try {
      const [correo, estadoPin] = await Promise.all([
        get<{ success: boolean; data: ContactosPropios }>('/api/contactos/estado'),
        get<{ success: boolean; data: EstadoPin }>('/api/pin/estado'),
      ]);
      if (!vigente.current || intento !== secuencia.current) return;
      if (!correo.success || typeof correo.data?.emailVerificado !== 'boolean'
        || typeof correo.data?.canalEmailDisponible !== 'boolean'
        || !estadoPin.success || !estadoPinValido(estadoPin.data))
        throw new Error('No pudimos confirmar el estado de tu cuenta. Vuelve a revisarlo.');
      setContactos(correo.data); setPin(estadoPin.data);
      if (refrescar && correo.data.emailVerificado) onActualizado();
    } catch {
      if (vigente.current && intento === secuencia.current)
        setError('No pudimos confirmar el estado de tu cuenta. Vuelve a revisarlo.');
    } finally { if (vigente.current && intento === secuencia.current) setCargando(false); }
  }, [onActualizado]);
  const correoConfirmado = useCallback(() => { void consultar(true); }, [consultar]);
  const pinActualizado = useCallback((estado: EstadoPin) => {
    if (!vigente.current || !estadoPinValido(estado)) return;
    setPin(estado); onActualizado();
  }, [onActualizado]);

  return <div className="tesoreria-page"><section className="tesoreria-card" aria-labelledby="tesoreria-acceso-propio">
    <h2 id="tesoreria-acceso-propio">Tu cuenta para Tesorería</h2>
    <p>Verifica tu correo y administra el PIN de tu propia cuenta. Cada aporte, asignación o pago requiere las validaciones del servidor.</p>
    <button type="button" className="tesoreria-secondary" disabled={cargando} onClick={() => void consultar(true)}>
      {cargando ? 'Consultando mi acceso…' : 'Revisar mi acceso'}</button>
    {error && <p role="alert" className="tesoreria-error">{error}</p>}
    {contactos && <div>
      {!error && !cargando && <p role="status">{contactos.emailVerificado ? 'Correo verificado en el servidor.' : 'Tu correo está pendiente de verificación.'}</p>}
      {!contactos.emailVerificado && (contactos.canalEmailDisponible
        ? <VerificarContacto canal="email" onVerificado={correoConfirmado} />
        : <p>La verificación por correo no está disponible. Comunícate con XPAY.</p>)}
    </div>}
    {pin && <PinTransaccionalSection estadoInicial={pin} compacto notificarCargaInicial={false} onActualizado={pinActualizado} />}
  </section></div>;
}
