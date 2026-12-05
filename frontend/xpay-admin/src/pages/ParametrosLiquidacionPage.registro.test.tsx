import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter, useNavigate } from 'react-router-dom';
import { ParametrosLiquidacionPage } from './ParametrosLiquidacionPage.tsx';
import { HttpUncertainError } from '../api/client.ts';

const mocks = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn(), put: vi.fn(), postForm: vi.fn(), getBlob: vi.fn(), roles: ['ADMIN_XPAY'] }));
vi.mock('../api/client.ts', async () => ({ ...(await vi.importActual('../api/client.ts')), get: mocks.get, post: mocks.post, put: mocks.put, postForm: mocks.postForm, getBlob: mocks.getBlob }));
vi.mock('../auth/AuthContext.tsx', () => ({ useAuth: () => ({ user: { roles: mocks.roles } }) }));
const list = [{ idComercioAliado: 7, nombreComercial: 'Tienda Siete' }, { idComercioAliado: 29, nombreComercial: 'Tienda Veintinueve' }];
const rule = (id: number | null = 7) => ({ idParametro: 91, idComercioAliado: id, diasFaltantes: 3, porcentajeDescuento: 1.5, aplicaIva: false, porcentajeIva: 0, estado: 'ACTIVO' });
function RouteChange() { const navigate = useNavigate(); return <button onClick={() => navigate('/admin/parametros-liquidacion-comercio?idComercioAliado=29')}>Cambiar URL de prueba</button>; }
function page(search = '') { return render(<MemoryRouter initialEntries={['/admin/parametros-liquidacion-comercio' + search]}><RouteChange /><ParametrosLiquidacionPage /></MemoryRouter>); }
async function select(id = '7') { await screen.findAllByRole('option', { name: '#7 — Tienda Siete' }); fireEvent.change(screen.getByLabelText('Comercio de los parámetros'), { target: { value: id } }); await waitFor(() => expect(screen.getByRole('button', { name: 'Agregar parámetro' })).toBeEnabled()); }
async function form() { await select(); fireEvent.click(screen.getByRole('button', { name: 'Agregar parámetro' })); fireEvent.change(screen.getByLabelText('Días faltantes (0–60)'), { target: { value: '3' } }); fireEvent.change(screen.getByLabelText('Descuento (%)'), { target: { value: '1,5' } }); }
beforeEach(() => {
 mocks.roles = ['ADMIN_XPAY']; mocks.get.mockReset(); mocks.post.mockReset(); mocks.put.mockReset(); mocks.postForm.mockReset(); mocks.getBlob.mockReset();
 mocks.get.mockImplementation(async (url: string) => ({ success: true, data: url === '/api/comercios-aliados/admin' ? list : [] }));
 mocks.post.mockResolvedValue({ success: true, data: rule() });
});

describe('Registro de parámetros de comercios reales', () => {
 it('consulta la lista real y no elige silenciosamente el comercio 1 de QA', async () => {
  page(); await screen.findAllByRole('option', { name: '#29 — Tienda Veintinueve' });
  expect(screen.getByLabelText('Comercio de los parámetros')).toHaveValue('');
  expect(mocks.get).toHaveBeenCalledTimes(1); expect(screen.queryByText(/Demo XPAY/)).not.toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Agregar parámetro' })).toBeDisabled();
 });
 it('el enlace desde un aliado selecciona únicamente un comercio que exista', async () => {
  page('?idComercioAliado=29'); await waitFor(() => expect(screen.getByLabelText('Comercio de los parámetros')).toHaveValue('29'));
  expect(mocks.get).toHaveBeenCalledWith('/api/comercios-aliados/admin/parametros-liquidacion?idComercioAliado=29');
 });
 it('no consulta ni crea parámetros para un identificador desconocido de la URL', async () => {
  page('?idComercioAliado=1'); await screen.findAllByRole('option', { name: '#7 — Tienda Siete' });
  expect(mocks.get).toHaveBeenCalledTimes(1); expect(mocks.post).not.toHaveBeenCalled();
 });
 it('crea para el comercio elegido, convierte la coma decimal y conserva IVA separado', async () => {
  page(); await form(); fireEvent.click(screen.getByRole('button', { name: 'Guardar parámetro' }));
  await screen.findByText('Parámetro creado correctamente.');
  expect(mocks.post).toHaveBeenCalledTimes(1); expect(mocks.post).toHaveBeenCalledWith('/api/comercios-aliados/admin/parametros-liquidacion', {
   idComercioAliado: 7, diasFaltantes: 3, porcentajeDescuento: 1.5, aplicaIva: false, porcentajeIva: 0,
  });
 });
 it('sólo registra parámetros globales después de elegir Global XPAY explícitamente', async () => {
  mocks.post.mockResolvedValue({ success: true, data: rule(null) }); page();
  fireEvent.click(screen.getByLabelText('Global XPAY (default)')); await waitFor(() => expect(screen.getByRole('button', { name: 'Agregar parámetro' })).toBeEnabled());
  fireEvent.click(screen.getByRole('button', { name: 'Agregar parámetro' }));
  fireEvent.change(screen.getByLabelText('Días faltantes (0–60)'), { target: { value: '3' } });
  fireEvent.change(screen.getByLabelText('Descuento (%)'), { target: { value: '1.5' } });
  fireEvent.click(screen.getByRole('button', { name: 'Guardar parámetro' })); await screen.findByText('Parámetro creado correctamente.');
  expect(mocks.post.mock.calls[0][1].idComercioAliado).toBeNull();
 });
 it('rechaza días, descuentos e IVA inválidos antes de escribir', async () => {
  page(); await form(); fireEvent.change(screen.getByLabelText('Días faltantes (0–60)'), { target: { value: '61' } });
  fireEvent.click(screen.getByRole('button', { name: 'Guardar parámetro' })); expect(mocks.post).not.toHaveBeenCalled(); expect(screen.getByRole('status')).toHaveTextContent('Revisa');
 });
 it('bloquea otro envío y el cambio de comercio mientras se guarda', async () => {
  let resolve!: (value: unknown) => void; mocks.post.mockReturnValue(new Promise(r => { resolve = r; }));
  page(); await form(); fireEvent.click(screen.getByRole('button', { name: 'Guardar parámetro' }));
  expect(screen.getByLabelText('Comercio de los parámetros')).toBeDisabled();
  fireEvent.submit(screen.getByRole('button', { name: 'Guardando...' }).closest('form')!); expect(mocks.post).toHaveBeenCalledTimes(1);
  resolve({ success: true, data: rule() }); await screen.findByText('Parámetro creado correctamente.');
 });
 it('si se pierde la respuesta consulta la tabla y no repite la creación', async () => {
  mocks.post.mockRejectedValue(new HttpUncertainError('Respuesta perdida')); page(); await form();
  fireEvent.click(screen.getByRole('button', { name: 'Guardar parámetro' })); await screen.findByText(/No pudimos confirmar si se guardó/);
  expect(screen.getByRole('button', { name: 'Agregar parámetro' })).toBeDisabled(); expect(mocks.post).toHaveBeenCalledTimes(1);
 });
 it('descarta una respuesta atrasada que pertenecía a otro comercio', async () => {
  let resolve!: (value: unknown) => void;
  mocks.get.mockImplementation((url: string) => url === '/api/comercios-aliados/admin' ? Promise.resolve({ success: true, data: list })
   : url.endsWith('=7') ? new Promise(r => { resolve = r; }) : Promise.resolve({ success: true, data: [] }));
  page(); await screen.findAllByRole('option', { name: '#7 — Tienda Siete' });
  fireEvent.change(screen.getByLabelText('Comercio de los parámetros'), { target: { value: '7' } });
  fireEvent.change(screen.getByLabelText('Comercio de los parámetros'), { target: { value: '29' } });
  await waitFor(() => expect(screen.getByRole('button', { name: 'Agregar parámetro' })).toBeEnabled());
  await act(async () => { resolve({ success: true, data: [rule()] }); });
  expect(screen.getByLabelText('Comercio de los parámetros')).toHaveValue('29'); expect(screen.queryByText('91')).not.toBeInTheDocument();
 });
 it('un POST tardío no recarga el comercio anterior después de navegar a otro', async () => {
  let resolve!: (value: unknown) => void; mocks.post.mockReturnValue(new Promise(r => { resolve = r; }));
  page(); await form(); fireEvent.click(screen.getByRole('button', { name: 'Guardar parámetro' }));
  fireEvent.click(screen.getByRole('button', { name: 'Cambiar URL de prueba' }));
  await waitFor(() => expect(screen.getByLabelText('Comercio de los parámetros')).toHaveValue('29'));
  const before = mocks.get.mock.calls.filter(c => String(c[0]).endsWith('=7')).length;
  await act(async () => { resolve({ success: true, data: rule() }); });
  expect(mocks.get.mock.calls.filter(c => String(c[0]).endsWith('=7'))).toHaveLength(before);
  expect(screen.getByLabelText('Comercio de los parámetros')).toHaveValue('29');
  expect(screen.queryByText('Parámetro creado correctamente.')).not.toBeInTheDocument();
 });
 it.each([['OPERADOR_XPAY'], ['CONSULTA_CONTABLE_XPAY'], ['ADMIN_XPAY', 'CONSULTA_CONTABLE_XPAY'], ['COMERCIO']])('no abre administración para roles %j', async (...roles) => {
  mocks.roles = roles; page(); expect(screen.getByRole('alert')).toHaveTextContent('Sólo los administradores'); expect(mocks.get).not.toHaveBeenCalled(); expect(mocks.post).not.toHaveBeenCalled();
 });
 it('cierra la creación si la respuesta del listado pertenece a otro comercio', async () => {
  mocks.get.mockImplementation(async (url: string) => ({ success: true, data: url === '/api/comercios-aliados/admin' ? list : [rule(29)] }));
  page(); await screen.findAllByRole('option', { name: '#7 — Tienda Siete' }); fireEvent.change(screen.getByLabelText('Comercio de los parámetros'), { target: { value: '7' } });
  await screen.findByText('La respuesta no corresponde al comercio seleccionado.'); expect(screen.getByRole('button', { name: 'Agregar parámetro' })).toBeDisabled();
 });
});
