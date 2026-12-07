import { StrictMode } from 'react';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { createMemoryRouter, RouterProvider } from 'react-router-dom';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { ActivarAccesoNegocioPage } from './ActivarAccesoNegocioPage.tsx';
import { ApiError, HttpUncertainError } from '../api/client.ts';
const mocks = vi.hoisted(() => ({ post: vi.fn(), snapshots: [] as { hash: string; search: string }[] }));
vi.mock('../api/client.ts', async () => ({ ...(await vi.importActual('../api/client.ts')), post: mocks.post }));
const TOKEN = 'Ab3_-'.repeat(8) + 'Xy9';
const PASSWORD = 'Synthetic!Pass2026';
const consulta = (changes: Record<string, unknown> = {}) => ({ success: true, data: {
 valida: true, estado: 'VALIDA', usuario: 'negocio.sintetico', tipo: 'COMERCIO', nombreNegocio: 'Comercio sintético',
 correoEnmascarado: 'n***@example.invalid', mensaje: 'Invitación disponible.',
 terminos: { version: '1.3', fecha: '2026-11-22', url: '/legal/v1.3/terminos.pdf' },
 politicaDatos: { version: '1.3', fecha: '2026-11-22', url: '/legal/v1.3/politica.pdf' }, ...changes,
} });
function renderPage(entry = '/activar-acceso-negocio#token=' + TOKEN) {
 const router = createMemoryRouter([
  { path: '/activar-acceso-negocio', element: <ActivarAccesoNegocioPage /> },
  { path: '/login', element: <p>PANTALLA LOGIN</p> },
 ], { initialEntries: [entry] });
 mocks.post.mockImplementation(async (path: string) => {
  mocks.snapshots.push({ hash: router.state.location.hash, search: router.state.location.search });
  return path.endsWith('/consultar') ? consulta() : { success: true, data: { activado: true, mensaje: 'Acceso activado.' } };
 });
 render(<StrictMode><RouterProvider router={router} /></StrictMode>);
 return router;
}
async function ready() { await screen.findByRole('button', { name: 'Confirmar correo y activar acceso' }); }
function fill(password = PASSWORD, confirmation = password, consents = true) {
 fireEvent.change(screen.getByLabelText('Contraseña', { exact: true }), { target: { value: password } });
 fireEvent.change(screen.getByLabelText('Confirmar contraseña', { exact: true }), { target: { value: confirmation } });
 if (consents) { fireEvent.click(screen.getByLabelText('Acepto los Términos y Condiciones.')); fireEvent.click(screen.getByLabelText('Autorizo el tratamiento de mis datos personales.')); }
}
function submit() { fireEvent.click(screen.getByRole('button', { name: 'Confirmar correo y activar acceso' })); }
function stored() {
 const values: string[] = [document.cookie];
 for (const storage of [localStorage, sessionStorage]) for (let i = 0; i < storage.length; i++) { const key = storage.key(i)!; values.push(key, storage.getItem(key)!); }
 return values.join('|');
}
beforeEach(() => { mocks.post.mockReset(); mocks.snapshots = []; localStorage.clear(); sessionStorage.clear(); });
afterEach(() => { vi.restoreAllMocks(); });

it('elimina token y query antes de consultar y StrictMode hace solo una consulta readonly', async () => {
 const router = renderPage('/activar-acceso-negocio?tracking=synthetic#token=' + TOKEN); await ready();
 expect(router.state.location.hash).toBe(''); expect(router.state.location.search).toBe('');
 expect(mocks.post).toHaveBeenCalledTimes(1); expect(mocks.post).toHaveBeenCalledWith('/api/accesos-negocio/invitacion/consultar', { token: TOKEN });
 expect(mocks.snapshots).toEqual([{ hash: '', search: '' }]); expect(mocks.post).not.toHaveBeenCalledWith(expect.stringContaining('/aceptar'), expect.anything());
});
it('muestra el negocio y la cuenta pero no pide biometría, documento, PIN o Wallet', async () => {
 renderPage(); await ready(); expect(screen.getByText('Comercio sintético')).toBeInTheDocument(); expect(screen.getByText('negocio.sintetico')).toBeInTheDocument();
 expect(screen.queryByLabelText(/documento|PIN|biometría|Wallet|celular/i)).not.toBeInTheDocument();
 expect(screen.queryByText(/Veriff|KYC|prueba piloto/i)).not.toBeInTheDocument();
});
it('aceptar exige contraseña y consentimientos separados no preseleccionados', async () => {
 renderPage(); await ready(); expect(screen.getByLabelText('Acepto los Términos y Condiciones.')).not.toBeChecked();
 expect(screen.getByLabelText('Autorizo el tratamiento de mis datos personales.')).not.toBeChecked();
 fill(PASSWORD, PASSWORD, false); submit(); expect(screen.getByRole('alert')).toHaveTextContent('Acepta los términos');
 expect(mocks.post).toHaveBeenCalledTimes(1);
});
it('solo el titular elige la contraseña y confirma el acceso una vez', async () => {
 renderPage(); await ready(); fill();
 let resolve!: (v: unknown) => void; mocks.post.mockReturnValueOnce(new Promise(r => { resolve = r; }));
 submit(); fireEvent.click(screen.getByRole('button', { name: 'Activando...' }));
 expect(mocks.post).toHaveBeenCalledTimes(2);
 expect(mocks.post).toHaveBeenLastCalledWith('/api/accesos-negocio/invitacion/aceptar', {
  token: TOKEN, claveNueva: PASSWORD, confirmacionClaveNueva: PASSWORD, aceptaTerminos: true, aceptaDatos: true,
  versionTerminos: '1.3', versionDatos: '1.3',
 });
 await act(async () => resolve({ success: true, data: { activado: true, mensaje: 'Acceso activado.' } }));
 expect(screen.getByRole('status')).toHaveTextContent('Correo confirmado y acceso activado');
 expect(screen.queryByLabelText('Contraseña', { exact: true })).not.toBeInTheDocument();
 expect(screen.getByRole('link', { name: 'Ir a iniciar sesión' })).toHaveAttribute('href', '/login');
 expect(stored()).not.toContain(TOKEN); expect(stored()).not.toContain(PASSWORD);
});
it('no guarda ni imprime token o contraseña y no realiza inicio de sesión automático', async () => {
 const spies = ['log', 'info', 'warn', 'error', 'debug'].map(method => vi.spyOn(console, method as 'log'));
 renderPage(); await ready(); fill(); submit(); await screen.findByText(/Correo confirmado y acceso activado/);
 expect(stored()).toBe(''); expect(mocks.post.mock.calls.every(call => !String(call[0]).includes(TOKEN))).toBe(true);
 expect(mocks.post.mock.calls.some(call => String(call[0]).includes('login'))).toBe(false);
 for (const spy of spies) { expect(JSON.stringify(spy.mock.calls)).not.toContain(TOKEN); expect(JSON.stringify(spy.mock.calls)).not.toContain(PASSWORD); }
 expect(document.body.textContent).not.toContain(TOKEN); expect(document.body.textContent).not.toContain(PASSWORD);
});
it.each([
 '/activar-acceso-negocio', '/activar-acceso-negocio?token=' + TOKEN,
 '/activar-acceso-negocio#token=short', '/activar-acceso-negocio#token=' + TOKEN + '&token=' + TOKEN,
 '/activar-acceso-negocio#token=' + TOKEN + '=',
])('un enlace inválido %s no consulta ni activa', async entry => {
 const router = renderPage(entry); await waitFor(() => expect(router.state.location.hash).toBe('')); expect(screen.getByRole('alert')).toHaveTextContent('no es válido');
 expect(mocks.post).not.toHaveBeenCalled(); expect(screen.queryByRole('button', { name: 'Confirmar correo y activar acceso' })).not.toBeInTheDocument();
});
it.each([
 ['short', 'short', 'entre 8 y 128'], ['lowercase1!', 'lowercase1!', 'mayúscula'],
 ['UPPERCASE1!', 'UPPERCASE1!', 'minúscula'], ['SinDigito!', 'SinDigito!', 'dígito'],
 ['SinEspecial123', 'SinEspecial123', 'especial'], [PASSWORD, 'Otra!Clave123', 'no coinciden'],
 ['Negocio.Sintetico!2', 'Negocio.Sintetico!2', 'nombre de usuario'],
])('valida la contraseña sin enviar el intento inválido', async (password, confirmation, message) => {
 renderPage(); await ready(); fill(password, confirmation); submit(); expect(screen.getByRole('alert')).toHaveTextContent(message); expect(mocks.post).toHaveBeenCalledTimes(1);
});
it('un error 400 permite corregir la clave sin otro enlace y borra los campos sensibles', async () => {
 renderPage(); await ready(); mocks.post.mockRejectedValueOnce(new ApiError('La contraseña no cumple la política.', 400)); fill(); submit();
 await screen.findByText('La contraseña no cumple la política.');
 expect(screen.getByLabelText('Contraseña', { exact: true })).toHaveValue(''); expect(screen.getByLabelText('Confirmar contraseña')).toHaveValue('');
 fireEvent.change(screen.getByLabelText('Contraseña', { exact: true }), { target: { value: PASSWORD } });
 fireEvent.change(screen.getByLabelText('Confirmar contraseña'), { target: { value: PASSWORD } }); submit(); await screen.findByText(/Correo confirmado y acceso activado/);
 expect(mocks.post).toHaveBeenCalledTimes(3);
});
it.each([new HttpUncertainError('synthetic timeout'), new ApiError('Resultado incierto.', 503), new Error('synthetic malformed')])('un resultado incierto no repite la aceptación ni promete éxito', async error => {
 renderPage(); await ready(); mocks.post.mockRejectedValueOnce(error); fill(); submit(); await screen.findByText(/No pudimos confirmar el resultado/);
 expect(screen.queryByRole('button', { name: 'Confirmar correo y activar acceso' })).not.toBeInTheDocument();
 expect(screen.queryByLabelText('Contraseña', { exact: true })).not.toBeInTheDocument(); expect(mocks.post).toHaveBeenCalledTimes(2);
 expect(stored()).not.toContain(PASSWORD);
});
it('un enlace ya utilizado muestra ingreso sin pedir ni reenviar una contraseña', async () => {
 renderPage(); await ready();
 // Re-render through a fresh route instance so the mock applies to its readonly load.
 mocks.post.mockResolvedValue(consulta({ valida: false, estado: 'UTILIZADA', usuario: null, terminos: null, politicaDatos: null }));
 const router = createMemoryRouter([{ path: '/activar-acceso-negocio', element: <ActivarAccesoNegocioPage /> }], { initialEntries: ['/activar-acceso-negocio#token=' + TOKEN] });
 const second = render(<RouterProvider router={router} />); await waitFor(() => expect(second.container.textContent).toContain('Este enlace ya fue utilizado.'));
 expect(second.container.querySelector('input[type=password]')).toBeNull();
});
it('los documentos aprobados abren sin compartir el fragmento ni el referrer', async () => {
 renderPage(); await ready(); expect(screen.getByRole('link', { name: 'Leer Términos y Condiciones' })).toHaveAttribute('href', '/legal/v1.3/terminos.pdf');
 expect(screen.getByRole('link', { name: 'Leer Política de Tratamiento de Datos' })).toHaveAttribute('referrerpolicy', 'no-referrer');
 expect(document.querySelector('meta[name=referrer][content=no-referrer]')).not.toBeNull();
});
it.each([
 { terminos: { version: '1.3', fecha: '2026-11-22', url: 'javascript:alert(1)' } },
 { politicaDatos: { version: '1.3', fecha: '2026-11-22', url: 'https://other.invalid/legal/v1.3/politica.pdf' } },
 { terminos: { version: '1.2', fecha: '2026-11-22', url: '/legal/v1.3/terminos.pdf' } },
 { terminos: null }, { correoEnmascarado: { unexpected: true } }, { tipo: 'ADMIN_XPAY' }, { valida: true, estado: 'NO_DISPONIBLE' },
])('metadatos inesperados o documentos ajenos mantienen cerrada la aceptación', async changes => {
 const router = createMemoryRouter([{ path: '/activar-acceso-negocio', element: <ActivarAccesoNegocioPage /> }], { initialEntries: ['/activar-acceso-negocio#token=' + TOKEN] });
 mocks.post.mockResolvedValue(consulta(changes)); render(<RouterProvider router={router} />);
 await screen.findByRole('alert'); expect(screen.queryByRole('button', { name: 'Confirmar correo y activar acceso' })).not.toBeInTheDocument(); expect(mocks.post).toHaveBeenCalledTimes(1);
});
it('una consulta fallida no habilita la aceptación', async () => {
 const router = createMemoryRouter([{ path: '/activar-acceso-negocio', element: <ActivarAccesoNegocioPage /> }], { initialEntries: ['/activar-acceso-negocio#token=' + TOKEN] });
 mocks.post.mockRejectedValue(new ApiError('No disponible.', 503)); render(<RouterProvider router={router} />);
 await screen.findByText(/No pudimos consultar la invitación/); expect(screen.queryByRole('button', { name: 'Confirmar correo y activar acceso' })).not.toBeInTheDocument(); expect(mocks.post).toHaveBeenCalledTimes(1);
});
