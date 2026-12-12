import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { IntegracionesPage } from './IntegracionesPage.tsx';
const mocked = vi.hoisted(() => ({ lista: vi.fn(), crear: vi.fn(), sedes: vi.fn(), rol: 'ADMIN_COMERCIO',
  user: { idUsuario: 101, idPersona: 201, usuario: 'comercio-sintetico', estado: 'ACTIVO', roles: ['COMERCIO'], token: 'TOKEN-SINTETICO', requiereCambioClave: false } }));
vi.mock('../../auth/AuthContext.tsx', () => ({ useAuth: () => ({ user: mocked.user }) }));
vi.mock('../../auth/useComercioScope.ts', () => ({ useComercioScope: () => ({ scope: { rolComercio: mocked.rol, idComercioExistente: 31 }, loading: false, error: null }) }));
vi.mock('../../api/pasarela.ts', async () => ({ ...await vi.importActual('../../api/pasarela.ts'), listarIntegraciones: mocked.lista,
  crearIntegracion: mocked.crear, listarEstablecimientos: mocked.sedes }));
function sesion() { localStorage.setItem('xpay_user', JSON.stringify(mocked.user)); localStorage.setItem('xpay_token', mocked.user.token); }
beforeEach(() => {
  mocked.user = { idUsuario: 101, idPersona: 201, usuario: 'comercio-sintetico', estado: 'ACTIVO', roles: ['COMERCIO'], token: 'TOKEN-SINTETICO', requiereCambioClave: false };
  localStorage.clear(); sesion(); mocked.rol = 'ADMIN_COMERCIO'; mocked.lista.mockReset().mockResolvedValue([]);
  mocked.sedes.mockReset().mockResolvedValue([{ idEstablecimiento: 7, nombre: 'Sede autorizada' }]);
  mocked.crear.mockReset().mockResolvedValue({ idIntegracion: '47869ea7-e6c1-4da8-9887-96644ea54016', nombre: 'Tienda sintética', tiendaOrigen: 'https://tienda.example/', estado: 'PENDING', apiKey: 'API-KEY-SINTETICA-UNA-VEZ', webhookSecret: 'WEBHOOK-SINTETICO-UNA-VEZ' });
});
describe('Credenciales de integración del comercio', () => {
  it('cajero no consulta ni crea credenciales', async () => {
    mocked.rol = 'CAJERO'; render(<MemoryRouter><IntegracionesPage /></MemoryRouter>);
    await screen.findByText('Esta opción está disponible para el administrador del comercio.');
    expect(mocked.lista).not.toHaveBeenCalled(); expect(mocked.crear).not.toHaveBeenCalled();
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
