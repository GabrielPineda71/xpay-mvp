import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { IntegracionesPage } from './IntegracionesPage.tsx';
const mocked = vi.hoisted(() => ({ lista: vi.fn(), crear: vi.fn(), sedes: vi.fn(), rol: 'ADMIN_COMERCIO', scopeLoading: false, scopeError: null as string | null, hasScope: true,
  user: { idUsuario: 101, idPersona: 201, usuario: 'comercio-sintetico', estado: 'ACTIVO', roles: ['COMERCIO'], token: 'TOKEN-SINTETICO', requiereCambioClave: false } }));
vi.mock('../../auth/AuthContext.tsx', () => ({ useAuth: () => ({ user: mocked.user }) }));
vi.mock('../../auth/useComercioScope.ts', () => ({ useComercioScope: () => ({ scope: mocked.hasScope ? { rolComercio: mocked.rol, idComercioExistente: 31 } : null, loading: mocked.scopeLoading, error: mocked.scopeError }) }));
vi.mock('../../api/pasarela.ts', async () => ({ ...await vi.importActual('../../api/pasarela.ts'), listarIntegraciones: mocked.lista,
  crearIntegracion: mocked.crear, listarEstablecimientos: mocked.sedes }));
function sesion() { localStorage.setItem('xpay_user', JSON.stringify(mocked.user)); localStorage.setItem('xpay_token', mocked.user.token); }
beforeEach(() => {
  mocked.user = { idUsuario: 101, idPersona: 201, usuario: 'comercio-sintetico', estado: 'ACTIVO', roles: ['COMERCIO'], token: 'TOKEN-SINTETICO', requiereCambioClave: false };
  localStorage.clear(); sesion(); mocked.rol = 'ADMIN_COMERCIO'; mocked.scopeLoading = false; mocked.scopeError = null; mocked.hasScope = true; mocked.lista.mockReset().mockResolvedValue([]);
  mocked.sedes.mockReset().mockResolvedValue([{ idEstablecimiento: 7, nombre: 'Sede autorizada' }]);
  mocked.crear.mockReset().mockResolvedValue({ idIntegracion: '47869ea7-e6c1-4da8-9887-96644ea54016', nombre: 'Tienda sintética', tiendaOrigen: 'https://tienda.example/', estado: 'PENDING', apiKey: 'API-KEY-SINTETICA-UNA-VEZ', webhookSecret: 'WEBHOOK-SINTETICO-UNA-VEZ' });
});
describe('Credenciales de integración del comercio', () => {
  it('ofrece los tres archivos versionados del mismo origen al administrador autorizado', async () => {
    render(<MemoryRouter><IntegracionesPage /></MemoryRouter>);
    await screen.findByRole('textbox', { name: 'Nombre' });
    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Sede' })).toHaveValue('7'));
    const descargas = within(screen.getByRole('region', { name: 'Descargas para tu tienda' }));
    expect(descargas.getAllByRole('link')).toHaveLength(3);
    for (const [nombre, archivo] of [
      ['Descargar kit universal 1.0.2', 'Kit_XPAY_Universal_v1.0.2.zip'],
      ['Descargar plugin WooCommerce 1.0.0', 'xpay-qr-1.0.0.zip'],
      ['Guía y kit completo de WooCommerce 1.0.0', 'Kit_XPAY_WooCommerce_v1.0.0.zip'],
    ]) {
      const enlace = descargas.getByRole('link', { name: nombre });
      expect(enlace).toHaveAttribute('href', `/descargas/integraciones/${archivo}`);
      expect(enlace).toHaveAttribute('download', archivo);
    }
    expect(mocked.crear).not.toHaveBeenCalled();
  });
  it.each(['pendiente', 'denegado', 'sin scope'])('no muestra descargas con acceso %s', async estado => {
    mocked.scopeLoading = estado === 'pendiente';
    mocked.scopeError = estado === 'denegado' ? 'Acceso no autorizado' : null;
    mocked.hasScope = estado !== 'sin scope';
    render(<MemoryRouter><IntegracionesPage /></MemoryRouter>);
    await screen.findByRole(estado === 'pendiente' ? 'status' : 'alert');
    expect(screen.queryByRole('region', { name: 'Descargas para tu tienda' })).not.toBeInTheDocument();
    expect(mocked.lista).not.toHaveBeenCalled(); expect(mocked.crear).not.toHaveBeenCalled();
  });

  it.each(['CAJERO', 'ADMIN_SEDE_COMERCIO'])('%s no consulta credenciales ni muestra descargas', async rol => {
    mocked.rol = rol; render(<MemoryRouter><IntegracionesPage /></MemoryRouter>);
    await screen.findByText('Esta opción está disponible para el administrador del comercio.');
    expect(mocked.lista).not.toHaveBeenCalled(); expect(mocked.crear).not.toHaveBeenCalled();
    expect(screen.queryByRole('region', { name: 'Descargas para tu tienda' })).not.toBeInTheDocument();
  });
  it('se muestran una vez en memoria y se ocultan sin persistir secretos', async () => {
    render(<MemoryRouter><IntegracionesPage /></MemoryRouter>);
    const nombre = await screen.findByRole('textbox', { name: 'Nombre' });
    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Sede' })).toHaveValue('7'));
    await userEvent.type(nombre, 'Tienda sintética'); await userEvent.type(screen.getByRole('textbox', { name: 'URL de la tienda' }), 'https://tienda.example');
    await userEvent.type(screen.getByRole('textbox', { name: /Ruta del callback/ }), '/api/xpay/eventos');
    await userEvent.click(screen.getByRole('button', { name: 'Crear credenciales' }));
    await screen.findByText('API-KEY-SINTETICA-UNA-VEZ');
    expect(Object.values(localStorage).join('')).not.toMatch(/API-KEY-SINTETICA|WEBHOOK-SINTETICO/);
    expect(Object.values(sessionStorage).join('')).not.toMatch(/API-KEY-SINTETICA|WEBHOOK-SINTETICO/);
    await userEvent.click(screen.getByRole('button', { name: 'Ya las guardé, ocultar credenciales' }));
    expect(screen.queryByText('API-KEY-SINTETICA-UNA-VEZ')).not.toBeInTheDocument();
    expect(mocked.crear).toHaveBeenCalledTimes(1);
  });
  it('una respuesta tardía de creación nunca revela la clave a otra sesión', async () => {
    let resolver!: (dato: unknown) => void;
    mocked.crear.mockImplementationOnce(() => new Promise(resolve => { resolver = resolve; }));
    const vista = render(<MemoryRouter><IntegracionesPage /></MemoryRouter>);
    await userEvent.type(await screen.findByRole('textbox', { name: 'Nombre' }), 'Tienda sintética');
    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Sede' })).toHaveValue('7'));
    await userEvent.type(screen.getByRole('textbox', { name: 'URL de la tienda' }), 'https://tienda.example');
    await userEvent.type(screen.getByRole('textbox', { name: /Ruta del callback/ }), '/api/xpay/eventos');
    await userEvent.click(screen.getByRole('button', { name: 'Crear credenciales' }));
    mocked.user = { ...mocked.user, idUsuario: 102, idPersona: 202, token: 'OTRO-TOKEN-SINTETICO' }; sesion();
    vista.rerender(<MemoryRouter><IntegracionesPage /></MemoryRouter>);
    await act(async () => { resolver({ idIntegracion: '47869ea7-e6c1-4da8-9887-96644ea54016', apiKey: 'SECRETO-DE-OTRA-SESION', webhookSecret: 'SECRETO-WEBHOOK-OTRA-SESION' }); });
    expect(document.body.textContent).not.toMatch(/SECRETO-DE-OTRA|SECRETO-WEBHOOK-OTRA/);
    expect(Object.values(localStorage).join('')).not.toContain('SECRETO-DE-OTRA');
  });
});
