import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { beforeEach, expect, it, vi } from 'vitest';
import { AccesosEmpresaSection, InvitarAdministradorComercio } from './AccesosNegocioAdmin.tsx';
import { ApiError, HttpUncertainError } from '../api/client.ts';
const mocks = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn(), uid: 81, roles: ['ADMIN_XPAY'] }));
vi.mock('../api/client.ts', async () => ({ ...(await vi.importActual('../api/client.ts')), get: mocks.get, post: mocks.post }));
vi.mock('../auth/AuthContext.tsx', () => ({ useAuth: () => ({ user: { idUsuario: mocks.uid, roles: mocks.roles } }) }));
const merchant = { idComercioAliado: 7, nombreComercial: 'Comercio sintético' };
const requested = { idUsuarioSolicitado: 13, nombres: 'Contacto sintético', correo: 'negocio@example.invalid', rolSolicitado: 'ADMIN_COMERCIO', idEstablecimiento: null };
const base = '/api/admin/accesos-negocio/comercios/7/solicitudes/13';
const a = 'a'.repeat(64), b = 'b'.repeat(64), c = 'c'.repeat(64);
const raw = (changes: Record<string, unknown> = {}) => ({ success: true, data: {
 idAcceso: null, idUsuario: null, tipo: 'COMERCIO', estado: 'SIN_CUENTA', idComercioAliado: 7, idSolicitudUsuarioComercio: 13,
 idConvenio: null, idEstablecimiento: null, nombreEstablecimiento: null, nombreNegocio: 'Comercio sintético', usuario: null,
 correo: 'negocio@example.invalid', nombres: 'Contacto sintético', rol: 'ADMIN_COMERCIO', mensaje: 'Invita al administrador.', revision: a,
 puedeInvitar: true, puedeReenviar: false, puedeDesactivar: false, puedeReactivar: false, estadoEnvio: null, ...changes,
} });
const pending = (changes: Record<string, unknown> = {}) => raw({ idAcceso: 95, idUsuario: 93, estado: 'PENDIENTE_CORREO', usuario: 'negocio.sintetico', revision: b, puedeInvitar: false, puedeReenviar: true, puedeDesactivar: true, estadoEnvio: 'ENVIADO', mensaje: 'Invitación enviada.', ...changes });
const active = (changes: Record<string, unknown> = {}) => pending({ estado: 'ACTIVO', puedeReenviar: false, mensaje: 'Acceso activo.', ...changes });
const inactive = () => active({ estado: 'INACTIVO', puedeDesactivar: false, puedeReactivar: true, revision: c, mensaje: 'Acceso desactivado.' });
function view(comercio = merchant, solicitud = requested) { return <InvitarAdministradorComercio comercio={comercio} solicitud={solicitud} />; }
async function open() { fireEvent.click(screen.getByRole('button', { name: 'Invitar administrador' })); await waitFor(() => expect(screen.getByRole('button', { name: 'Consultar acceso' })).toBeEnabled()); }
async function reviewInvite() { await open(); fireEvent.change(screen.getByLabelText('Usuario para ingresar'), { target: { value: 'negocio.sintetico' } }); fireEvent.click(screen.getByRole('button', { name: 'Enviar invitación' })); }
beforeEach(() => { mocks.uid = 81; mocks.roles = ['ADMIN_XPAY']; mocks.get.mockReset(); mocks.post.mockReset(); mocks.get.mockResolvedValue(raw()); mocks.post.mockResolvedValue(pending()); });

it('la fila consulta su estado sin crear cuenta ni enviar correos', async () => {
 render(view()); await waitFor(() => expect(mocks.get).toHaveBeenCalledWith(base));
 expect(screen.getByText('Sin cuenta de acceso')).toBeInTheDocument(); expect(mocks.post).not.toHaveBeenCalled();
 await reviewInvite(); expect(screen.getByRole('dialog')).toHaveTextContent('Comercio sintético'); expect(screen.getByRole('dialog')).toHaveTextContent('negocio@example.invalid'); expect(mocks.post).not.toHaveBeenCalled();
 fireEvent.click(screen.getByRole('button', { name: 'Cancelar' })); expect(mocks.post).not.toHaveBeenCalled();
});
it('la invitación pendiente es visible al recargar, aunque la solicitud aún esté pendiente', async () => {
 mocks.get.mockResolvedValue(pending()); render(view()); await screen.findByText('Invitación enviada: falta confirmar el correo'); expect(mocks.post).not.toHaveBeenCalled();
});
it('exige un usuario para ingresar distinto del campo de nombres de la solicitud', async () => {
 render(view()); await open(); expect(screen.getByLabelText('Usuario para ingresar')).toHaveValue('');
 fireEvent.click(screen.getByRole('button', { name: 'Enviar invitación' })); expect(screen.getByText(/Escribe un usuario de 3/)).toBeInTheDocument(); expect(mocks.post).not.toHaveBeenCalled();
});
it('la confirmación explícita envía una sola invitación y solo el usuario y revisión', async () => {
 let resolve!: (value: unknown) => void; mocks.post.mockReturnValue(new Promise(r => { resolve = r; })); render(view()); await reviewInvite();
 fireEvent.click(screen.getByRole('button', { name: 'Confirmar enviar invitación' })); fireEvent.click(screen.getByRole('button', { name: 'Procesando...' }));
 expect(mocks.post).toHaveBeenCalledTimes(1); expect(mocks.post).toHaveBeenCalledWith(base + '/invitar', { nombreUsuario: 'negocio.sintetico', revision: a });
 await act(async () => resolve(pending())); expect(screen.getByRole('dialog')).toHaveTextContent('Pendiente de confirmar el correo');
 expect(screen.queryByLabelText(/contraseña/i)).not.toBeInTheDocument();
});
it('al perder la respuesta de invitación consulta el resultado sin enviar de nuevo', async () => {
 mocks.post.mockImplementation(async () => { mocks.get.mockResolvedValue(pending()); throw new HttpUncertainError('synthetic response lost'); });
 render(view()); await reviewInvite(); fireEvent.click(screen.getByRole('button', { name: 'Confirmar enviar invitación' }));
 await screen.findByText('Invitación enviada: falta confirmar el correo'); expect(mocks.post).toHaveBeenCalledTimes(1);
 expect(mocks.get).toHaveBeenCalledTimes(3); expect(screen.queryByRole('note')).not.toBeInTheDocument();
});
it('un resultado incierto que sigue sin cuenta cierra nuevos envíos incluso al reabrir', async () => {
 mocks.post.mockRejectedValue(new HttpUncertainError('synthetic timeout')); render(view()); await reviewInvite(); fireEvent.click(screen.getByRole('button', { name: 'Confirmar enviar invitación' }));
 await screen.findByRole('note'); await waitFor(() => expect(screen.getByRole('button', { name: 'Cerrar' })).toBeEnabled());
 expect(screen.getByRole('button', { name: 'Enviar invitación' })).toBeDisabled();
 fireEvent.click(screen.getByRole('button', { name: 'Cerrar' })); await open(); expect(screen.getByRole('button', { name: 'Enviar invitación' })).toBeDisabled(); expect(mocks.post).toHaveBeenCalledTimes(1);
});
it('un 503 después del envío conserva la recuperación sin repetirlo', async () => {
 mocks.post.mockRejectedValue(new ApiError('Resultado no disponible.', 503)); render(view()); await reviewInvite(); fireEvent.click(screen.getByRole('button', { name: 'Confirmar enviar invitación' }));
 await screen.findByRole('note'); expect(mocks.post).toHaveBeenCalledTimes(1); expect(mocks.get).toHaveBeenCalledTimes(3);
});
it('reenviar exige confirmación y advierte que el enlace anterior deja de servir', async () => {
 mocks.get.mockResolvedValue(pending()); render(view()); await open(); fireEvent.click(screen.getByRole('button', { name: 'Reenviar invitación' }));
 expect(screen.getByRole('group', { name: 'Confirmar acción' })).toHaveTextContent('el enlace anterior'); expect(mocks.post).not.toHaveBeenCalled();
 mocks.post.mockResolvedValue(pending({ revision: c })); fireEvent.click(screen.getByRole('button', { name: 'Confirmar reenviar invitación' }));
 await waitFor(() => expect(screen.getByRole('button', { name: 'Reenviar invitación' })).toBeEnabled());
 expect(mocks.post).toHaveBeenCalledWith(base + '/reenviar', { revision: b }); expect(mocks.post).toHaveBeenCalledTimes(1);
});
it('el mismo pendiente sin cambio de revisión no confirma un reenvío incierto', async () => {
 mocks.get.mockResolvedValue(pending()); mocks.post.mockRejectedValue(new HttpUncertainError('synthetic timeout')); render(view()); await open(); fireEvent.click(screen.getByRole('button', { name: 'Reenviar invitación' })); fireEvent.click(screen.getByRole('button', { name: 'Confirmar reenviar invitación' }));
 await screen.findByRole('note'); expect(screen.getByRole('button', { name: 'Reenviar invitación' })).toBeDisabled(); expect(mocks.post).toHaveBeenCalledTimes(1);
 mocks.get.mockResolvedValue(pending({ revision: c })); fireEvent.click(screen.getByRole('button', { name: 'Consultar acceso' }));
 await waitFor(() => expect(screen.queryByRole('note')).not.toBeInTheDocument()); expect(mocks.post).toHaveBeenCalledTimes(1);
});
it('desactivar y reactivar conservan confirmaciones separadas y no se ejecutan al consultar', async () => {
 mocks.get.mockResolvedValue(active()); mocks.post.mockResolvedValue(inactive()); render(view()); await open();
 fireEvent.click(screen.getByRole('button', { name: 'Desactivar acceso' })); expect(mocks.post).not.toHaveBeenCalled();
 fireEvent.click(screen.getByRole('button', { name: 'Confirmar desactivar acceso' })); await waitFor(() => expect(screen.getByRole('button', { name: 'Reactivar acceso' })).toBeEnabled());
 expect(mocks.post).toHaveBeenCalledWith(base + '/desactivar', { revision: b });
 mocks.post.mockResolvedValue(active({ revision: 'd'.repeat(64) })); fireEvent.click(screen.getByRole('button', { name: 'Reactivar acceso' })); expect(mocks.post).toHaveBeenCalledTimes(1);
 fireEvent.click(screen.getByRole('button', { name: 'Confirmar reactivar acceso' })); await waitFor(() => expect(mocks.post).toHaveBeenCalledTimes(2));
 expect(mocks.post).toHaveBeenLastCalledWith(base + '/reactivar', { revision: c });
});
it('una revisión vencida vuelve a consultar y pide otra confirmación manual', async () => {
 mocks.post.mockImplementationOnce(async () => { mocks.get.mockResolvedValue(raw({ revision: c })); throw new ApiError('La revisión cambió.', 409); });
 render(view()); await reviewInvite(); fireEvent.click(screen.getByRole('button', { name: 'Confirmar enviar invitación' }));
 await waitFor(() => expect(screen.getByRole('button', { name: 'Enviar invitación' })).toBeEnabled()); expect(mocks.post).toHaveBeenCalledTimes(1);
 fireEvent.click(screen.getByRole('button', { name: 'Enviar invitación' })); fireEvent.click(screen.getByRole('button', { name: 'Confirmar enviar invitación' }));
 await waitFor(() => expect(mocks.post).toHaveBeenCalledTimes(2)); expect(mocks.post).toHaveBeenLastCalledWith(base + '/invitar', { nombreUsuario: 'negocio.sintetico', revision: c });
});
it.each([['COMERCIO'], ['OPERADOR_XPAY'], ['CONSULTA_CONTABLE_XPAY'], ['ADMIN_XPAY', 'CONSULTA_CONTABLE_XPAY']])('los roles %j no pueden consultar ni invitar', (...roles) => {
 mocks.roles = roles; const page = render(view()); expect(page.container).toBeEmptyDOMElement(); expect(mocks.get).not.toHaveBeenCalled(); expect(mocks.post).not.toHaveBeenCalled();
});
it('otro rol solicitado no muestra una acción de administrador', () => {
 const page = render(view(merchant, { ...requested, rolSolicitado: 'CAJERO' })); expect(page.container).toBeEmptyDOMElement(); expect(mocks.get).not.toHaveBeenCalled();
});
it.each([{ idComercioAliado: 77 }, { idSolicitudUsuarioComercio: 33 }, { rol: 'SUPERUSUARIO' }, { idEstablecimiento: 19 }, { correo: 'otra@example.invalid' }, { revision: 'bad' }, { estado: 'UNKNOWN' }, { puedeReenviar: true }, { idUsuario: 99 }, { nombres: { unexpected: true } }])('una respuesta incoherente no permite invitar %j', async changes => {
 mocks.get.mockResolvedValue(raw(changes)); render(view()); await open(); expect(screen.queryByRole('button', { name: 'Enviar invitación' })).not.toBeInTheDocument(); expect(mocks.post).not.toHaveBeenCalled();
});
it('una respuesta de otra cuenta tras POST obliga a recuperar el resultado', async () => {
 mocks.post.mockResolvedValue(pending({ usuario: 'otra.cuenta' })); render(view()); await reviewInvite(); fireEvent.click(screen.getByRole('button', { name: 'Confirmar enviar invitación' }));
 await screen.findByRole('note'); expect(mocks.post).toHaveBeenCalledTimes(1); expect(mocks.get).toHaveBeenCalledTimes(3);
});
it('navegar durante un POST no mezcla la respuesta con otra solicitud', async () => {
 let resolve!: (value: unknown) => void; mocks.post.mockReturnValue(new Promise(r => { resolve = r; })); const page = render(view()); await reviewInvite(); fireEvent.click(screen.getByRole('button', { name: 'Confirmar enviar invitación' }));
 page.rerender(view({ ...merchant, idComercioAliado: 29 }, { ...requested, idUsuarioSolicitado: 30 }));
 await act(async () => resolve(pending())); expect(screen.queryByRole('dialog')).not.toBeInTheDocument(); expect(mocks.post).toHaveBeenCalledTimes(1);
});
it('la revocación del perfil mientras se revisa cierra el formulario', async () => {
 const page = render(view()); await reviewInvite(); mocks.roles = ['CONSULTA_CONTABLE_XPAY', 'ADMIN_XPAY']; page.rerender(view());
 expect(screen.queryByRole('dialog')).not.toBeInTheDocument(); expect(mocks.post).not.toHaveBeenCalled();
});
it('un acceso gestionado con ficha inconsistente permite solo retirarlo con confirmación', async () => {
 mocks.get.mockResolvedValue(active({ estado: 'REQUIERE_REVISION', correo: 'anterior@example.invalid', mensaje: 'Revisa la ficha.' }));
 mocks.post.mockResolvedValue(active({ estado: 'INACTIVO', correo: 'anterior@example.invalid', puedeDesactivar: false, puedeReactivar: false, mensaje: 'Acceso desactivado.' })); render(view()); await open();
 expect(screen.getByRole('dialog')).toHaveTextContent('anterior@example.invalid'); expect(screen.getByText(/Solo puedes retirar este acceso/)).toBeInTheDocument();
 expect(screen.queryByRole('button', { name: 'Enviar invitación' })).not.toBeInTheDocument();
 expect(screen.queryByRole('button', { name: 'Reenviar invitación' })).not.toBeInTheDocument();
 fireEvent.click(screen.getByRole('button', { name: 'Desactivar acceso' })); expect(mocks.post).not.toHaveBeenCalled();
 fireEvent.click(screen.getByRole('button', { name: 'Confirmar desactivar acceso' }));
 await waitFor(() => expect(mocks.post).toHaveBeenCalledTimes(1)); expect(mocks.post).toHaveBeenCalledWith(base + '/desactivar', { revision: b });
});
it('el modo de revisión nunca permite conceder ni retirar una cuenta no identificada', async () => {
 mocks.get.mockResolvedValue(raw({ estado: 'REQUIERE_REVISION', puedeInvitar: false, puedeDesactivar: true }));
 render(view()); await open(); expect(screen.queryByRole('button', { name: 'Desactivar acceso' })).not.toBeInTheDocument(); expect(mocks.post).not.toHaveBeenCalled();
});

const company = { idConvenio: 21, nombreEmpresa: 'Empresa sintética' };
const companyBase = '/api/admin/accesos-negocio/empresas/21';
const companyRow = (changes: Record<string, unknown> = {}) => pending({ tipo: 'EMPRESA', idComercioAliado: null, idSolicitudUsuarioComercio: null, idConvenio: 21, nombreNegocio: 'Empresa sintética', rol: 'ADMIN_EMPRESA', usuario: 'empresa.sintetica', correo: 'empresa@example.invalid', ...changes });
const companyList = (rows: unknown[] = [], revision = a) => ({ success: true, data: { tipo: 'EMPRESA', idConvenio: 21, nombreNegocio: 'Empresa sintética', revision, puedeInvitar: true, accesos: rows } });
async function inviteCompany(username = 'empresa.sintetica') {
 fireEvent.click(screen.getByRole('button', { name: 'Invitar administrador de empresa' }));
 await waitFor(() => expect(screen.getByRole('button', { name: 'Enviar invitación' })).toBeEnabled());
 fireEvent.change(screen.getByLabelText('Nombre del administrador'), { target: { value: 'Administrador sintético' } });
 fireEvent.change(screen.getByLabelText('Correo del administrador'), { target: { value: 'empresa@example.invalid' } });
 fireEvent.change(screen.getByLabelText('Usuario para ingresar'), { target: { value: username } });
 fireEvent.click(screen.getByRole('button', { name: 'Enviar invitación' }));
 fireEvent.click(screen.getByRole('button', { name: 'Confirmar enviar invitación' }));
}
it('empresa invita por nombre/correo/usuario y revisión sin pedir ID ni crear Wallet', async () => {
 mocks.get.mockResolvedValue(companyList()); mocks.post.mockResolvedValue(companyRow()); render(<AccesosEmpresaSection convenio={company} />);
 await inviteCompany(); await waitFor(() => expect(mocks.post).toHaveBeenCalledTimes(1));
 expect(mocks.post).toHaveBeenCalledWith(companyBase + '/invitar', { nombreUsuario: 'empresa.sintetica', correo: 'empresa@example.invalid', nombres: 'Administrador sintético', revision: a });
 expect(screen.queryByLabelText(/ID usuario/)).not.toBeInTheDocument(); expect(screen.queryByLabelText(/contraseña/i)).not.toBeInTheDocument();
});
it('empresa recupera una invitación perdida usando el listado y su cuenta exacta', async () => {
 mocks.get.mockResolvedValue(companyList()); mocks.post.mockImplementation(async () => { mocks.get.mockResolvedValue(companyList([companyRow().data], b)); throw new HttpUncertainError('synthetic lost'); });
 render(<AccesosEmpresaSection convenio={company} />); await inviteCompany();
 await waitFor(() => expect(within(screen.getByRole('dialog')).getByText('Pendiente de confirmar el correo')).toBeInTheDocument());
 expect(mocks.post).toHaveBeenCalledTimes(1); expect(screen.queryByRole('note')).not.toBeInTheDocument();
});
it('una empresa distinta o accesos duplicados no permiten una invitación', async () => {
 mocks.get.mockResolvedValue(companyList([companyRow().data, companyRow().data])); render(<AccesosEmpresaSection convenio={company} />);
 fireEvent.click(screen.getByRole('button', { name: 'Invitar administrador de empresa' })); await screen.findAllByText('Los accesos de la empresa requieren revisión.');
 expect(screen.queryByRole('button', { name: 'Enviar invitación' })).not.toBeInTheDocument(); expect(mocks.post).not.toHaveBeenCalled();
});


it('normaliza el usuario antes de mostrar la confirmación y enviar la invitación', async () => {
 render(view()); await open(); fireEvent.change(screen.getByLabelText('Usuario para ingresar'), { target: { value: '  Negocio.Sintetico  ' } });
 fireEvent.click(screen.getByRole('button', { name: 'Enviar invitación' }));
 expect(screen.getByRole('group', { name: 'Confirmar acción' })).toHaveTextContent('negocio.sintetico');
 expect(screen.getByRole('group', { name: 'Confirmar acción' })).not.toHaveTextContent('Negocio.Sintetico');
 fireEvent.click(screen.getByRole('button', { name: 'Confirmar enviar invitación' }));
 await screen.findByText('Invitación enviada: falta confirmar el correo');
 expect(mocks.post).toHaveBeenCalledWith(base + '/invitar', { nombreUsuario: 'negocio.sintetico', revision: a });
 expect(mocks.post).toHaveBeenCalledTimes(1); expect(screen.queryByRole('note')).not.toBeInTheDocument();
});
it('una invitación de empresa con mayúsculas recupera la cuenta normalizada sin reenviar', async () => {
 mocks.get.mockResolvedValue(companyList()); mocks.post.mockImplementation(async () => { mocks.get.mockResolvedValue(companyList([companyRow().data], b)); throw new HttpUncertainError('synthetic response lost'); });
 render(<AccesosEmpresaSection convenio={company} />); await inviteCompany('  Empresa.Sintetica  ');
 await waitFor(() => expect(within(screen.getByRole('dialog')).getByText('Pendiente de confirmar el correo')).toBeInTheDocument());
 expect(mocks.post).toHaveBeenCalledWith(companyBase + '/invitar', { nombreUsuario: 'empresa.sintetica', correo: 'empresa@example.invalid', nombres: 'Administrador sintético', revision: a });
 expect(mocks.post).toHaveBeenCalledTimes(1); expect(screen.queryByRole('note')).not.toBeInTheDocument();
});
