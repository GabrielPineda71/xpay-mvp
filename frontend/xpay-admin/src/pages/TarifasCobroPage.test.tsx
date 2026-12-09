import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter, useNavigate } from 'react-router-dom';
import { TarifasCobroPage } from './TarifasCobroPage.tsx';
import { HttpUncertainError, ApiError } from '../api/client.ts';

const m = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn(), put: vi.fn(), roles: ['ADMIN_XPAY'] }));
vi.mock('../api/client.ts', async () => ({ ...(await vi.importActual('../api/client.ts')), get: m.get, post: m.post, put: m.put }));
vi.mock('../auth/AuthContext.tsx', () => ({ useAuth: () => ({ user: { idUsuario: 17, idPersona: 31, token: 'synthetic-session', roles: m.roles } }) }));
const BASE = '/api/comercios-aliados/admin/tarifas-cobro';
const general = { idVersion: 11, idComercioAliado: null, vigenteDesdeUtc: '2026-12-09T12:00:00Z', heredarGeneral: false,
  tipoTarifa: 'FIJO', valorFijo: 100, porcentaje: 0, modoIva: 'SIN_IVA', porcentajeIva: 0 };
const propia = { ...general, idVersion: 21, idComercioAliado: 7, tipoTarifa: 'MIXTO', valorFijo: 300, porcentaje: 1.5 };
const view = (merchant = false) => merchant ? { versionScope: 21, general, propia, efectiva: propia }
  : { versionScope: 11, general, propia: general, efectiva: general };
const lista = [{ idComercioAliado: 7, nombreComercial: 'Siete' }, { idComercioAliado: 29, nombreComercial: 'Veintinueve' }];
function RouteChange() { const n = useNavigate(); return <button onClick={() => n('/admin/tarifas-cobro?idComercioAliado=29')}>Cambiar URL</button>; }
function page(search = '') { return render(<MemoryRouter initialEntries={['/admin/tarifas-cobro' + search]}><RouteChange /><TarifasCobroPage /></MemoryRouter>); }
async function ready() { await waitFor(() => expect(screen.getByRole('button', { name: 'Guardar tarifa' })).toBeEnabled()); }
beforeEach(() => {
  m.roles = ['ADMIN_XPAY']; m.get.mockReset(); m.post.mockReset(); m.put.mockReset();
  m.get.mockImplementation(async (url: string) => ({ success: true, data: url === '/api/comercios-aliados/admin' ? lista : url.endsWith('=7') ? view(true) : view() }));
  m.put.mockResolvedValue({ success: true, data: view() });
  m.post.mockResolvedValue({ success: true, data: { montoBruto: 5000, comision: 100, valorIva: 19, totalDescuento: 119, neto: 4881 } });
});

describe('Tarifas centrales de los comercios', () => {
  it('muestra la tarifa general sin inventar una tarifa de IVA', async () => {
    page(); await ready(); expect(m.get).toHaveBeenCalledWith(BASE);
    expect(screen.getByLabelText('Configurar tarifa')).toHaveValue('');
    expect(screen.getByLabelText('IVA de la comisión')).toHaveValue('SIN_IVA');
    expect(screen.queryByLabelText('Tarifa de IVA (%)')).not.toBeInTheDocument();
  });
  it('enlaza sólo el comercio existente y carga su versión propia', async () => {
    page('?idComercioAliado=7'); await ready();
    expect(screen.getByLabelText('Configurar tarifa')).toHaveValue('7');
    expect(screen.getByLabelText('Tipo de cobro')).toHaveValue('MIXTO');
    expect(screen.getByLabelText('Usar la tarifa general de XPAY')).not.toBeChecked();
    expect(m.get).toHaveBeenCalledWith(`${BASE}?idComercioAliado=7`);
  });
  it('no consulta ni guarda un comercio desconocido de la URL', async () => {
    page('?idComercioAliado=999'); await screen.findByText('Selecciona un comercio válido para consultar su tarifa.');
    expect(m.get).toHaveBeenCalledTimes(1); expect(m.put).not.toHaveBeenCalled();
    expect(screen.queryByRole('button', { name: 'Guardar tarifa' })).not.toBeInTheDocument();
  });
  it('admite configurar cero explícitamente y conserva el estado inicial sin configurar', async () => {
    m.get.mockImplementation(async (url: string) => ({ success: true, data: url === '/api/comercios-aliados/admin' ? lista : { versionScope: null, general: null, propia: null, efectiva: null } }));
    page(); await ready(); expect(screen.getByText('Sin configurar')).toBeInTheDocument();
    expect(screen.getByLabelText('Valor fijo (COP)')).toHaveValue('');
    fireEvent.change(screen.getByLabelText('Valor fijo (COP)'), { target: { value: '0' } });
    fireEvent.click(screen.getByRole('button', { name: 'Guardar tarifa' }));
    await screen.findByText('Tarifa guardada. Se aplicará a nuevos cobros.');
    expect(m.put).toHaveBeenCalledWith(BASE, { versionEsperada: null, heredarGeneral: false, tipoTarifa: 'FIJO', valorFijo: 0, porcentaje: 0, modoIva: 'SIN_IVA', porcentajeIva: 0 });
  });
  it('guarda mixto más IVA para el comercio sin cambiar el importe de la venta', async () => {
    m.put.mockResolvedValue({ success: true, data: view(true) }); page('?idComercioAliado=7'); await ready();
    fireEvent.change(screen.getByLabelText('Valor fijo (COP)'), { target: { value: '250,25' } });
    fireEvent.change(screen.getByLabelText('Porcentaje de comisión (%)'), { target: { value: '1,2345' } });
    fireEvent.change(screen.getByLabelText('IVA de la comisión'), { target: { value: 'ADICIONAL' } });
    fireEvent.change(screen.getByLabelText('Tarifa de IVA (%)'), { target: { value: '19' } });
    fireEvent.click(screen.getByRole('button', { name: 'Guardar tarifa' }));
    await screen.findByText('Tarifa guardada. Se aplicará a nuevos cobros.');
    expect(m.put).toHaveBeenCalledWith(`${BASE}?idComercioAliado=7`, { versionEsperada: 21, heredarGeneral: false, tipoTarifa: 'MIXTO', valorFijo: 250.25, porcentaje: 1.2345, modoIva: 'ADICIONAL', porcentajeIva: 19 });
  });
  it('restablece la herencia con control de versión y sin copiar valores de otra tarifa', async () => {
    m.put.mockResolvedValue({ success: true, data: { ...view(true), propia: { ...propia, heredarGeneral: true }, efectiva: general } });
    page('?idComercioAliado=7'); await ready(); fireEvent.click(screen.getByLabelText('Usar la tarifa general de XPAY'));
    fireEvent.click(screen.getByRole('button', { name: 'Guardar tarifa' })); await screen.findByText('Tarifa guardada. Se aplicará a nuevos cobros.');
    expect(m.put).toHaveBeenCalledWith(`${BASE}?idComercioAliado=7`, { versionEsperada: 21, heredarGeneral: true, tipoTarifa: 'FIJO', valorFijo: 0, porcentaje: 0, modoIva: 'SIN_IVA', porcentajeIva: 0 });
  });
  it.each([['-1'], ['101'], ['1.12345']])('rechaza porcentajes inválidos %s antes de guardar', async (value) => {
    page('?idComercioAliado=7'); await ready(); fireEvent.change(screen.getByLabelText('Porcentaje de comisión (%)'), { target: { value } });
    fireEvent.click(screen.getByRole('button', { name: 'Guardar tarifa' })); expect(m.put).not.toHaveBeenCalled(); expect(screen.getByRole('alert')).toHaveTextContent('Revisa');
  });
  it('simula con el servidor y muestra neto, comisión e IVA de su respuesta', async () => {
    page(); await ready(); fireEvent.change(screen.getByLabelText('Valor de venta (COP)'), { target: { value: '5000' } });
    fireEvent.click(screen.getByRole('button', { name: 'Calcular neto' })); await screen.findByText('$ 4.881');
    expect(m.post).toHaveBeenCalledTimes(1); expect(m.post.mock.calls[0][0]).toBe(`${BASE}/simular`);
    expect(m.post.mock.calls[0][1]).toMatchObject({ monto: 5000, valorFijo: 100, heredarGeneral: false, versionEsperada: 11 });
    expect(m.put).not.toHaveBeenCalled();
  });
  it('descarta una simulación que llegó después de editar la tarifa', async () => {
    let resolve!: (v: unknown) => void; m.post.mockReturnValue(new Promise(r => { resolve = r; }));
    page(); await ready(); fireEvent.change(screen.getByLabelText('Valor de venta (COP)'), { target: { value: '5000' } }); fireEvent.click(screen.getByRole('button', { name: 'Calcular neto' }));
    fireEvent.change(screen.getByLabelText('Valor fijo (COP)'), { target: { value: '300' } });
    await act(async () => { resolve({ success: true, data: { montoBruto: 5000, comision: 100, valorIva: 0, totalDescuento: 100, neto: 4900 } }); });
    expect(screen.queryByText('$ 4.900')).not.toBeInTheDocument();
  });
  it('bloquea doble guardado y cambio de comercio hasta la respuesta', async () => {
    let resolve!: (v: unknown) => void; m.put.mockReturnValue(new Promise(r => { resolve = r; })); page(); await ready();
    fireEvent.click(screen.getByRole('button', { name: 'Guardar tarifa' }));
    expect(screen.getByLabelText('Configurar tarifa')).toBeDisabled(); fireEvent.submit(screen.getByRole('button', { name: 'Guardando…' }).closest('form')!);
    expect(m.put).toHaveBeenCalledTimes(1); await act(async () => { resolve({ success: true, data: view() }); });
    await screen.findByText('Tarifa guardada. Se aplicará a nuevos cobros.');
  });
  it.each([new HttpUncertainError('red'), new ApiError('versión cambió', 409), new ApiError('servidor', 503)])('tras incertidumbre o conflicto exige lectura y no repite el PUT', async error => {
    m.put.mockRejectedValue(error); page(); await ready(); fireEvent.click(screen.getByRole('button', { name: 'Guardar tarifa' }));
    await screen.findByText('No pudimos confirmar la tarifa guardada. Consúltala antes de volver a editar.');
    expect(screen.getByRole('button', { name: 'Guardar tarifa' })).toBeDisabled(); expect(m.put).toHaveBeenCalledTimes(1);
    fireEvent.click(screen.getByRole('button', { name: 'Consultar tarifa guardada' })); await ready(); expect(m.put).toHaveBeenCalledTimes(1);
  });
  it('no muestra una simulación con importes que no cuadran', async () => {
    m.post.mockResolvedValue({ success: true, data: { montoBruto: 5000, comision: 100, valorIva: 19, totalDescuento: 119, neto: 4900 } });
    page(); await ready(); fireEvent.change(screen.getByLabelText('Valor de venta (COP)'), { target: { value: '5000' } });
    fireEvent.click(screen.getByRole('button', { name: 'Calcular neto' })); await screen.findByText('No pudimos confirmar la simulación.');
    expect(screen.queryByText('$ 4.900')).not.toBeInTheDocument();
  });
  it('rechaza un importe enorme cuyos centavos se perderían al enviarlo', async () => {
    page(); await ready(); fireEvent.change(screen.getByLabelText('Valor fijo (COP)'), { target: { value: '5000000000000000.01' } });
    fireEvent.click(screen.getByRole('button', { name: 'Guardar tarifa' }));
    expect(screen.getByRole('alert')).toHaveTextContent('con sus decimales'); expect(m.put).not.toHaveBeenCalled();
  });
  it('descarta una respuesta de lectura de otro comercio después de navegar', async () => {
    let resolve!: (v: unknown) => void;
    m.get.mockImplementation((url: string) => url === '/api/comercios-aliados/admin' ? Promise.resolve({ success: true, data: lista })
      : url.endsWith('=7') ? new Promise(r => { resolve = r; })
      : Promise.resolve({ success: true, data: { versionScope: null, general, propia: null, efectiva: general } }));
    page('?idComercioAliado=7'); await waitFor(() => expect(m.get).toHaveBeenCalledWith(`${BASE}?idComercioAliado=7`));
    fireEvent.click(screen.getByRole('button', { name: 'Cambiar URL' })); await ready();
    await act(async () => { resolve({ success: true, data: view(true) }); });
    expect(screen.getByLabelText('Configurar tarifa')).toHaveValue('29'); expect(screen.getByLabelText('Usar la tarifa general de XPAY')).toBeChecked();
    expect(screen.queryByLabelText('Valor fijo (COP)')).not.toBeInTheDocument();
  });
  it('una respuesta de guardado tardía no reemplaza la tarifa de la nueva URL', async () => {
    let resolve!: (v: unknown) => void; m.put.mockReturnValue(new Promise(r => { resolve = r; }));
    m.get.mockImplementation(async (url: string) => ({ success: true, data: url === '/api/comercios-aliados/admin' ? lista : url.endsWith('=7') ? view(true) : { versionScope: null, general, propia: null, efectiva: general } }));
    page('?idComercioAliado=7'); await ready(); fireEvent.click(screen.getByRole('button', { name: 'Guardar tarifa' }));
    fireEvent.click(screen.getByRole('button', { name: 'Cambiar URL' })); await ready();
    await act(async () => { resolve({ success: true, data: view(true) }); });
    expect(screen.getByLabelText('Configurar tarifa')).toHaveValue('29'); expect(screen.queryByText('Tarifa guardada. Se aplicará a nuevos cobros.')).not.toBeInTheDocument();
  });
  it.each([['COMERCIO'], ['OPERADOR_XPAY'], ['CONSULTA_CONTABLE_XPAY'], ['ADMIN_XPAY', 'CONSULTA_CONTABLE_XPAY']])('deniega roles %j sin consultar configuración', (...roles) => {
    m.roles = roles; page(); expect(screen.getByRole('alert')).toHaveTextContent('Sólo los administradores'); expect(m.get).not.toHaveBeenCalled(); expect(m.put).not.toHaveBeenCalled();
  });
});
