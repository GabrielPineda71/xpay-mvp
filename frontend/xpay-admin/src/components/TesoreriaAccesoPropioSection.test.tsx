// Synthetic sessions only: no real email, PIN, credentials or bank calls.
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { ApiError, get, post } from '../api/client.ts';
import type { AuthUser } from '../auth/AuthContext.tsx';
import { iniciarPresupuestoTesoreria, leerPendientePresupuestoTesoreria } from '../api/tesoreriaContinuidad.ts';
import { TesoreriaAccesoPropioSection } from './TesoreriaAccesoPropioSection.tsx';
import { AdminTesoreriaPage } from '../pages/AdminTesoreriaPage.tsx';
const sesion = vi.hoisted(() => ({ user: null as AuthUser | null }));
vi.mock('../auth/AuthContext.tsx', async () => ({ ...await vi.importActual<typeof import('../auth/AuthContext.tsx')>('../auth/AuthContext.tsx'), useAuth: () => ({ user: sesion.user, logout: vi.fn() }) }));
vi.mock('../api/client.ts', async () => ({ ...await vi.importActual<typeof import('../api/client.ts')>('../api/client.ts'), get: vi.fn(), post: vi.fn() }));
const actor: AuthUser = { idUsuario: 981, idPersona: 982, usuario: 'admin.sintetico.acceso', estado: 'ACTIVO', roles: ['ADMIN_XPAY'], token: 'synthetic-own-session', requiereCambioClave: false };
const sinPin = { configurado: false, bloqueado: false, requiereActualizacion: false, longitudRequerida: 6, restablecido: false, intentosRestantes: 5 };
const base = '/api/admin/tesoreria';
const ok = <T,>(data: T) => ({ success: true, data });
let correo: boolean, pinCreado: boolean;
function establecer(user = actor) { sesion.user = user; localStorage.setItem('xpay_user', JSON.stringify(user)); localStorage.setItem('xpay_token', user.token); }
async function revisar() { await userEvent.click(screen.getByRole('button', { name: 'Revisar mi acceso' })); await screen.findByRole('button', { name: 'Crear PIN' }); }
async function verificarCorreo() {
  await userEvent.click(screen.getByRole('button', { name: 'Verificar correo' }));
  await userEvent.click(screen.getByRole('button', { name: 'Enviar código al correo' }));
  await userEvent.type(await screen.findByLabelText('Código de verificación'), '482916');
  await userEvent.click(screen.getByRole('button', { name: 'Confirmar código' }));
}
beforeEach(() => {
  vi.clearAllMocks(); localStorage.clear(); sessionStorage.clear(); establecer(); correo = false; pinCreado = false;
  vi.mocked(get).mockImplementation(async ruta => {
    if (ruta === '/api/contactos/estado') return ok({ emailVerificado: correo, canalEmailDisponible: true, celularVerificado: false }) as never;
    if (ruta === '/api/pin/estado') return ok({ ...sinPin, configurado: pinCreado }) as never;
    if (ruta === base + '/config') return ok({ habilitada: false, pagosHabilitados: false }) as never;
    throw new Error('Consulta sintética inesperada');
  });
  vi.mocked(post).mockResolvedValue({ success: true } as never);
});
describe('Preparación de la propia cuenta desde Tesorería', () => {
  it('no consulta ni envía códigos al entrar; revisar, abrir y solicitar son acciones explícitas', async () => {
    render(<TesoreriaAccesoPropioSection onActualizado={vi.fn()} />);
    expect(get).not.toHaveBeenCalled(); expect(post).not.toHaveBeenCalled();
    await revisar(); expect(get).toHaveBeenCalledTimes(2); expect(post).not.toHaveBeenCalled();
    await userEvent.click(screen.getByRole('button', { name: 'Verificar correo' })); expect(post).not.toHaveBeenCalled();
    await userEvent.click(screen.getByRole('button', { name: 'Enviar código al correo' }));
    expect(post).toHaveBeenCalledExactlyOnceWith('/api/contactos/email/codigo', { aceptaServicioWhatsApp: false });
    expect(screen.queryByRole('button', { name: 'Verificar celular' })).not.toBeInTheDocument();
  });
  it.each(['red', 'correo', 'pin'])('falla cerrado al consultar un estado no confirmado (%s)', async tipo => {
    vi.mocked(get).mockImplementation(async ruta => {
      if (tipo === 'red') throw new Error('Fallo sintético');
      return ok(ruta === '/api/contactos/estado' ? { emailVerificado: tipo === 'correo' ? 'true' : false, canalEmailDisponible: true }
        : { ...sinPin, longitudRequerida: tipo === 'pin' ? 5 : 6 }) as never;
    });
    render(<TesoreriaAccesoPropioSection onActualizado={vi.fn()} />);
    await userEvent.click(screen.getByRole('button', { name: 'Revisar mi acceso' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('No pudimos confirmar el estado de tu cuenta');
    expect(screen.queryByRole('button', { name: 'Crear PIN' })).not.toBeInTheDocument(); expect(post).not.toHaveBeenCalled();
  });
  it('el POST del código no basta: el correo debe confirmarse en una consulta posterior', async () => {
    const actualizado = vi.fn(); render(<TesoreriaAccesoPropioSection onActualizado={actualizado} />);
    await revisar(); await verificarCorreo(); await waitFor(() => expect(get).toHaveBeenCalledTimes(4));
    expect(screen.getByText('Tu correo está pendiente de verificación.')).toBeInTheDocument(); expect(actualizado).not.toHaveBeenCalled();
  });
  it('crea sólo el PIN propio con contraseña y borra secretos sin persistirlos', async () => {
    const actualizado = vi.fn(); vi.mocked(post).mockImplementation(async ruta => { if (ruta === '/api/pin') pinCreado = true; return { success: true } as never; });
    render(<TesoreriaAccesoPropioSection onActualizado={actualizado} />); await revisar();
    await userEvent.click(screen.getByRole('button', { name: 'Crear PIN' }));
    await userEvent.type(screen.getByLabelText('Contraseña de ingreso'), 'clave-sintetica');
    await userEvent.type(screen.getByLabelText('Nuevo PIN (6 dígitos)'), '482916'); await userEvent.type(screen.getByLabelText('Confirmar PIN'), '482916');
    await userEvent.click(screen.getByRole('button', { name: 'Crear PIN' })); await screen.findByRole('button', { name: 'Cambiar PIN' });
    expect(post).toHaveBeenCalledExactlyOnceWith('/api/pin', { claveActual: 'clave-sintetica', pin: '482916', confirmacionPin: '482916' });
    expect(actualizado).toHaveBeenCalledTimes(1); expect(JSON.stringify({ ...localStorage, ...sessionStorage })).not.toMatch(/clave-sintetica|482916/);
    await userEvent.click(screen.getByRole('button', { name: 'Cambiar PIN' })); expect(screen.getByLabelText('Confirmar PIN')).toHaveValue('');
  });
  it('funciona con config403, reconsulta tras OTP sin perder sesión, PIN en edición ni UUID pendiente', async () => {
    const pendiente = iniciarPresupuestoTesoreria(actor, 'PLANIFICAR', 0);
    vi.mocked(get).mockImplementation(async ruta => {
      if (ruta === '/api/contactos/estado') return ok({ emailVerificado: correo, canalEmailDisponible: true }) as never;
      if (ruta === '/api/pin/estado') return ok(sinPin) as never;
      if (ruta === base + '/config') { if (!correo) throw new ApiError('Sin permiso sintético', 403); return ok({ habilitada: true, pagosHabilitados: false }) as never; }
      if (ruta === base + '/cuenta') return ok({ cuenta: { saldoDisponible: 100, saldoPendiente: 0, currency: 'COP', consultadoEnUtc: null, estado: 'ACTIVE' }, disponibleParaGastos: null, estado: 'CONCILIACION_PENDIENTE' }) as never;
      if (ruta === base + '/presupuesto/operaciones/' + pendiente.idOperacion) throw new ApiError('No encontrado sintético', 404);
      throw new Error('Consulta sintética no disponible');
    });
    vi.mocked(post).mockImplementation(async ruta => { if (ruta === '/api/contactos/email/verificar') correo = true; return { success: true } as never; });
    render(<AdminTesoreriaPage />); await screen.findByText('No pudimos confirmar la disponibilidad de Tesorería.'); await revisar();
    await userEvent.click(screen.getByRole('button', { name: 'Crear PIN' })); await userEvent.type(screen.getByLabelText('Contraseña de ingreso'), 'secreto-sintetico-en-edicion');
    await verificarCorreo(); await screen.findByText('Correo verificado en el servidor.'); await screen.findByRole('heading', { name: 'Preparar gasto administrativo' });
    await waitFor(() => expect(get).toHaveBeenCalledWith(base + '/presupuesto/operaciones/' + pendiente.idOperacion));
    expect(screen.getByLabelText('Contraseña de ingreso')).toHaveValue('secreto-sintetico-en-edicion');
    expect(vi.mocked(get).mock.calls.filter(([ruta]) => ruta === base + '/config')).toHaveLength(2);
    expect(leerPendientePresupuestoTesoreria(actor)?.idOperacion).toBe(pendiente.idOperacion); expect(localStorage.getItem('xpay_token')).toBe(actor.token);
    expect(vi.mocked(post).mock.calls.map(([ruta]) => ruta)).toEqual(['/api/contactos/email/codigo', '/api/contactos/email/verificar']);
    const consultas = vi.mocked(get).mock.calls.length;
    await act(async () => { window.dispatchEvent(new Event('focus')); document.dispatchEvent(new Event('visibilitychange')); });
    expect(get).toHaveBeenCalledTimes(consultas); expect(screen.getByLabelText('Contraseña de ingreso')).toHaveValue('secreto-sintetico-en-edicion');
  });
  it('ignora una respuesta tardía de la sesión anterior al cambiar de identidad', async () => {
    let resolver!: (value: unknown) => void;
    vi.mocked(get).mockImplementation(async ruta => {
      if (ruta === '/api/contactos/estado') return await new Promise<unknown>(resolve => { resolver = resolve; }) as never;
      if (ruta === '/api/pin/estado') return ok(sinPin) as never;
      return ok({ habilitada: false, pagosHabilitados: false }) as never;
    });
    const vista = render(<AdminTesoreriaPage />); await userEvent.click(screen.getByRole('button', { name: 'Revisar mi acceso' }));
    establecer({ ...actor, idUsuario: 983, token: 'synthetic-next-own-session' }); vista.rerender(<AdminTesoreriaPage />);
    await act(async () => resolver(ok({ emailVerificado: true, canalEmailDisponible: true })));
    expect(screen.queryByText('Correo verificado en el servidor.')).not.toBeInTheDocument(); expect(screen.queryByRole('button', { name: 'Crear PIN' })).not.toBeInTheDocument();
    expect(localStorage.getItem('xpay_token')).toBe('synthetic-next-own-session'); expect(post).not.toHaveBeenCalled();
  });
});
