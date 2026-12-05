import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { beforeEach, expect, it, vi } from 'vitest';
import { HabilitarComercioOperativoSection } from './HabilitarComercioOperativoSection.tsx';
import { ApiError, HttpUncertainError } from '../../api/client.ts';
const mocks = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn(), uid: 81, roles: ['ADMIN_XPAY'], done: vi.fn() }));
vi.mock('../../api/client.ts', async () => ({ ...(await vi.importActual('../../api/client.ts')), get: mocks.get, post: mocks.post }));
vi.mock('../../auth/AuthContext.tsx', () => ({ useAuth: () => ({ user: { idUsuario: mocks.uid, roles: mocks.roles } }) }));
const merchant = { idComercioAliado: 7, nombreComercial: 'Comercio sintético', nit: 'TEST-ONLY-7', estado: 'ACTIVO', fechaInicioConvenio: '2020-01-01', fechaFinConvenio: '2099-12-31' };
const absent = (id = 7) => ({ success: true, data: { idComercioAliado: id, habilitado: false, idComercio: null, idWallet: null, creado: false, estado: 'ACTIVO' } });
const enabled = (id = 7) => ({ success: true, data: { idComercioAliado: id, habilitado: true, idComercio: 93, idWallet: 105, creado: true, estado: 'ACTIVO' } });
function view(value = merchant) { return <HabilitarComercioOperativoSection comercio={value} onHabilitado={mocks.done} />; }
async function review() { await waitFor(() => expect(screen.getByRole('button', { name: 'Habilitar comercio' })).toBeEnabled()); fireEvent.click(screen.getByRole('button', { name: 'Habilitar comercio' })); }
beforeEach(() => { mocks.uid = 81; mocks.roles = ['ADMIN_XPAY']; mocks.get.mockReset(); mocks.post.mockReset(); mocks.done.mockReset(); mocks.get.mockResolvedValue(absent()); mocks.post.mockResolvedValue(enabled()); });

it('registrar o consultar una ficha nunca habilita automáticamente la Wallet', async () => {
 render(view()); await review(); expect(screen.getByRole('dialog')).toHaveTextContent('saldo $0'); expect(mocks.post).not.toHaveBeenCalled();
 fireEvent.click(screen.getByRole('button', { name: 'Cancelar' })); expect(mocks.post).not.toHaveBeenCalled();
});
it('la confirmación explícita envía una sola habilitación aunque se pulse dos veces', async () => {
 let resolve!: (value: unknown) => void; mocks.post.mockReturnValue(new Promise(r => { resolve = r; })); render(view()); await review();
 fireEvent.click(screen.getByRole('button', { name: 'Confirmar habilitación' })); fireEvent.click(screen.getByRole('button', { name: 'Habilitando...' }));
 expect(mocks.post).toHaveBeenCalledTimes(1); expect(mocks.post).toHaveBeenCalledWith('/api/comercios-aliados/admin/7/habilitar-operativo', {});
 await act(async () => resolve(enabled())); expect(screen.getByText('Wallet #105 · Activa')).toBeInTheDocument(); expect(mocks.done).toHaveBeenCalledWith(93);
});
it('un comercio ya habilitado recupera la misma Wallet mediante una consulta', async () => {
 mocks.get.mockResolvedValue(enabled()); render(view()); await screen.findByText('Wallet #105 · Activa'); expect(mocks.post).not.toHaveBeenCalled();
 expect(screen.queryByRole('button', { name: 'Habilitar comercio' })).not.toBeInTheDocument();
});
it('al perder la respuesta del POST consulta el resultado y no crea otra Wallet', async () => {
 mocks.post.mockImplementation(async () => { mocks.get.mockResolvedValue(enabled()); throw new HttpUncertainError('synthetic lost response'); });
 render(view()); await review(); fireEvent.click(screen.getByRole('button', { name: 'Confirmar habilitación' })); await screen.findByText('Wallet #105 · Activa');
 expect(mocks.post).toHaveBeenCalledTimes(1); expect(mocks.get).toHaveBeenCalledTimes(2);
});
it('si el resultado sigue desconocido mantiene cerrada otra habilitación', async () => {
 mocks.post.mockRejectedValue(new HttpUncertainError('synthetic timeout')); render(view()); await review();
 fireEvent.click(screen.getByRole('button', { name: 'Confirmar habilitación' })); await screen.findByText(/No pudimos confirmar el resultado/);
 await waitFor(() => expect(screen.getByRole('button', { name: 'Consultar habilitación' })).toBeEnabled());
 expect(screen.getByRole('button', { name: 'Habilitar comercio' })).toBeDisabled(); expect(mocks.post).toHaveBeenCalledTimes(1);
});
it.each([['COMERCIO'], ['OPERADOR_XPAY'], ['CONSULTA_CONTABLE_XPAY'], ['ADMIN_XPAY', 'CONSULTA_CONTABLE_XPAY']])('no ofrece habilitar con roles %j', (...roles) => {
 mocks.roles = roles; const page = render(view()); expect(page.container).toBeEmptyDOMElement(); expect(mocks.get).not.toHaveBeenCalled(); expect(mocks.post).not.toHaveBeenCalled();
});
it('un comercio inactivo conserva la consulta y no permite habilitarlo', async () => {
 render(view({ ...merchant, estado: 'INACTIVO' })); await waitFor(() => expect(screen.getByRole('button', { name: 'Consultar habilitación' })).toBeEnabled()); expect(screen.getByRole('button', { name: 'Habilitar comercio' })).toBeDisabled();
});
it('explica las fechas faltantes del convenio antes de permitir la confirmación', async () => {
 render(view({ ...merchant, fechaFinConvenio: '' })); await screen.findByText('Completa las fechas de inicio y fin del convenio en la ficha del comercio.');
 expect(screen.getByRole('button', { name: 'Habilitar comercio' })).toBeDisabled(); expect(mocks.post).not.toHaveBeenCalled();
});
it('un estado de otro comercio cierra la acción', async () => {
 mocks.get.mockResolvedValue(enabled(29)); render(view()); await screen.findByText('La respuesta no corresponde a este comercio.'); expect(screen.getByRole('button', { name: 'Habilitar comercio' })).toBeDisabled(); expect(mocks.done).not.toHaveBeenCalled();
});
it('una API que aún no tiene el servicio no se trata como permiso para crear', async () => {
 mocks.get.mockRejectedValue(new ApiError('Servicio no instalado', 404)); render(view()); await screen.findByText('Servicio no instalado'); expect(screen.getByRole('button', { name: 'Habilitar comercio' })).toBeDisabled();
});
it('navegar durante un POST no mezcla el resultado ni deja bloqueado el nuevo comercio', async () => {
 let resolve!: (value: unknown) => void; mocks.post.mockReturnValue(new Promise(r => { resolve = r; }));
 mocks.get.mockImplementation(async (url: string) => absent(url.includes('/29/') ? 29 : 7));
 const page = render(view()); await review(); fireEvent.click(screen.getByRole('button', { name: 'Confirmar habilitación' }));
 page.rerender(view({ ...merchant, idComercioAliado: 29, nombreComercial: 'Otro comercio' }));
 await act(async () => resolve(enabled())); await waitFor(() => expect(screen.getByRole('button', { name: 'Habilitar comercio' })).toBeEnabled());
 expect(screen.queryByText('Wallet #105 · Activa')).not.toBeInTheDocument(); expect(mocks.done).not.toHaveBeenCalled();
});
