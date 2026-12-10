// XPAY-392 — B/C/D/E/F: ProfilePage (ruta mi-wallet/perfil) + BrebMyKeySection.
// CERO red real: api/client.ts está completamente mockeado (vi.mock).
import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Routes, Route } from 'react-router-dom';
import { ProfilePage } from './ProfilePage.tsx';
import type { AuthUser } from '../auth/AuthContext.tsx';
import { ApiError } from '../api/client.ts';

const mockGet = vi.fn();
const mockPost = vi.fn();
const mockPatch = vi.fn();
const mockLogout = vi.fn();

vi.mock('../api/client.ts', async () => {
  const actual = await vi.importActual<typeof import('../api/client.ts')>('../api/client.ts');
  return {
    ...actual,
    // Estos casos prueban el carril anterior, con OFF explícito del servidor.
    get: (...args: unknown[]) => args[0] === '/api/breb/envios/config' ? Promise.resolve({ success: true, data: { habilitado: false } }) : mockGet(...args),
    post: (...args: unknown[]) => mockPost(...args),
    patch: (...args: unknown[]) => mockPatch(...args),
  };
});

const mockUser: AuthUser = {
  idUsuario: 3, idPersona: 3, usuario: 'qa.usuario1', estado: 'ACTIVO',
  roles: [], token: 'synthetic-test-token', requiereCambioClave: false,
};

vi.mock('../auth/AuthContext.tsx', async () => {
  const actual = await vi.importActual('../auth/AuthContext.tsx');
  return { ...actual, useAuth: () => ({ user: mockUser, login: vi.fn(), logout: mockLogout, actualizarToken: vi.fn() }) };
});

function renderProfilePage(initialPath = '/mi-wallet/perfil') {
  // B — misma ruta declarada en App.tsx (mi-wallet/perfil), aislada aquí
  // sin el resto del árbol de guards (PrivateRoute/RequireView/etc.), que
  // no son objeto de esta prueba.
  return render(
    <MemoryRouter initialEntries={[initialPath]}>
      <Routes>
        <Route path="/mi-wallet/perfil" element={<ProfilePage />} />
        <Route path="/mi-wallet" element={<div>MI_WALLET_HOME</div>} />
        <Route path="/login" element={<div>INGRESO</div>} />
      </Routes>
    </MemoryRouter>,
  );
}

const MI_PERFIL_BASE = {
  usuario: 'qa.usuario1',
  primerNombre: 'Juana', segundoNombre: null, primerApellido: 'Pérez', segundoApellido: null,
  tipoDocumento: 'CC', numeroDocumento: '123456789', fechaNacimiento: '1990-05-14T00:00:00',
  celular: '3001234567', email: 'juana@correo.com',
  direccion: 'Calle 1', ciudad: 'Bogota', departamento: 'Cundinamarca', pais: 'Colombia',
  identidadVerificada: true, estadoKycActual: 'APROBADO',
  emailVerificado: false, celularVerificado: false,
};

beforeEach(() => {
  delete mockUser.requierePerfil;
  mockLogout.mockReset();
  mockGet.mockReset();
  mockPost.mockReset();
  mockPatch.mockReset();
  mockGet.mockImplementation((path: string) => {
    if (path === '/api/usuarios/preparacion-wallet') return Promise.reject(new ApiError('No disponible', 404));
    if (path === '/api/kyc/mi-estado') return Promise.resolve({ success: true, data: { estadoKyc: 'APROBADO' } });
    if (path === '/api/usuarios/alta-publica/consentimiento-kyc') return Promise.resolve({ success: true, data: { documento: null, textoCasilla: '', aceptado: false, habilitado: false } });
    if (path === '/api/breb/mi-llave') return Promise.resolve({ success: true, data: null });
    if (path === '/api/usuarios/mi-perfil') return Promise.resolve({ success: true, data: MI_PERFIL_BASE });
    return Promise.reject(new Error(`unmocked GET ${path}`));
  });
});

describe('ProfilePage (XPAY-392/401)', () => {
  it('cerrar sesión queda al final de Perfil y lleva al ingreso', async () => {
    renderProfilePage();
    await screen.findByRole('heading', { name: 'Mi información' });
    const botones = screen.getAllByRole('button');
    expect(botones[botones.length - 1]).toHaveTextContent('Cerrar sesión');
    await userEvent.click(screen.getByRole('button', { name: 'Cerrar sesión' }));
    expect(mockLogout).toHaveBeenCalledOnce();
    expect(screen.getByText('INGRESO')).toBeInTheDocument();
  });

  it('antes de aprobar identidad guía a Mi Wallet sin consultar ni registrar una llave', async () => {
    mockGet.mockImplementation((path: string) => {
      if (path === '/api/kyc/mi-estado') return Promise.resolve({ success: true, data: { estadoKyc: 'NO_INICIADO' } });
      if (path === '/api/usuarios/mi-perfil') return Promise.resolve({ success: true, data: { ...MI_PERFIL_BASE, identidadVerificada: false, estadoKycActual: 'NO_INICIADO' } });
      return Promise.reject(new Error('Consulta no esperada.'));
    });
    renderProfilePage();
    expect(await screen.findByRole('link', { name: 'Verificar identidad en Mi Wallet' })).toBeInTheDocument();
    expect(screen.queryByLabelText('Valor de la llave')).not.toBeInTheDocument();
    expect(mockGet).not.toHaveBeenCalledWith('/api/breb/mi-llave');
    expect(mockPost).not.toHaveBeenCalled();
  });
  it('B: la ruta /mi-wallet/perfil renderiza ProfilePage', async () => {
    renderProfilePage();
    expect(screen.getByText('Perfil')).toBeInTheDocument();
  });

  it('C: Perfil muestra la sección "Mi llave Bre-B"', async () => {
    renderProfilePage();
    expect(await screen.findByRole('heading', { name: 'Mi llave Bre-B' })).toBeInTheDocument();
  });

  it('D: al cargar Perfil se consulta GET /api/breb/mi-llave', async () => {
    renderProfilePage();
    await waitFor(() => expect(mockGet).toHaveBeenCalledWith('/api/breb/mi-llave'));
  });

  it('E: abrir Perfil NUNCA llama a POST /api/breb/mi-llave/resolver', async () => {
    renderProfilePage();
    await waitFor(() => expect(mockGet).toHaveBeenCalledWith('/api/breb/mi-llave'));
    expect(mockPost).not.toHaveBeenCalled();
    expect(mockPost).not.toHaveBeenCalledWith('/api/breb/mi-llave/resolver', expect.anything());
  });

  it('una Wallet ya activa ofrece registrar la autorización biométrica pendiente sin repetir Veriff', async () => {
    mockUser.requierePerfil = false;
    mockGet.mockImplementation((path: string) => {
      if (path === '/api/usuarios/alta-publica/consentimiento-kyc') return Promise.resolve({ success: true, data: {
        documento: { version: '1.3', fecha: '2026-11-22', url: 'https://app.xpaycol.com/legal/v1.3/autorizaciones.pdf' },
        textoCasilla: 'Autorizo expresamente el tratamiento de mis datos biométricos.', aceptado: false, habilitado: true,
      } });
      if (path === '/api/usuarios/mi-perfil') return Promise.resolve({ success: true, data: { ...MI_PERFIL_BASE, emailVerificado: true } });
      if (path === '/api/kyc/mi-estado') return Promise.resolve({ success: true, data: { estadoKyc: 'APROBADO' } });
      if (path === '/api/breb/mi-llave') return Promise.resolve({ success: true, data: null });
      return Promise.reject(new Error('Lectura fuera del contrato.'));
    });
    renderProfilePage();
    expect(await screen.findByRole('checkbox', { name: 'Autorizo expresamente el tratamiento de mis datos biométricos.' })).not.toBeChecked();
    expect(screen.getByRole('button', { name: 'Guardar autorización' })).toBeDisabled();
    expect(screen.queryByRole('heading', { name: 'Completa tu registro' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Iniciar verificación de identidad' })).not.toBeInTheDocument();
    expect(mockPost).not.toHaveBeenCalled();
  });

  it('F: registrar la llave usa POST /api/breb/mi-llave (nunca /resolver, nunca Passport)', async () => {
    const user = userEvent.setup();
    mockPost.mockResolvedValue({
      success: true,
      data: { idBrebLlave: 1, tipoSujeto: 'USUARIO', keyType: 'ID', keyValueMasked: '***7890', estado: 'PENDIENTE_VALIDACION' },
    });
    renderProfilePage();
    await waitFor(() => expect(mockGet).toHaveBeenCalledWith('/api/breb/mi-llave'));

    await user.type(screen.getByLabelText('Valor de la llave'), '1234567890');
    await user.click(screen.getByRole('button', { name: 'Registrar llave' }));

    await waitFor(() => expect(mockPost).toHaveBeenCalledWith(
      '/api/breb/mi-llave',
      { keyType: 'ID', keyValue: '1234567890' },
    ));
    expect(mockPost).not.toHaveBeenCalledWith('/api/breb/mi-llave/resolver', expect.anything());
  });

  // XPAY-401 — las 3 secciones (A/B/C) conviven en la MISMA página, sin
  // crear una segunda ruta de perfil.
  it('XPAY-401: muestra las 3 secciones — Mi información, Seguridad, Mi llave Bre-B', async () => {
    renderProfilePage();
    expect(await screen.findByRole('heading', { name: 'Mi información' })).toBeInTheDocument();
    expect(screen.getByRole('heading', { name: 'Seguridad' })).toBeInTheDocument();
    expect(await screen.findByRole('heading', { name: 'Mi llave Bre-B' })).toBeInTheDocument();
  });

  it('XPAY-401: al entrar consulta GET /api/usuarios/mi-perfil', async () => {
    renderProfilePage();
    await waitFor(() => expect(mockGet).toHaveBeenCalledWith('/api/usuarios/mi-perfil'));
  });

  it('XPAY-401: un fallo en la carga de datos personales no rompe la sección Bre-B', async () => {
    mockGet.mockImplementation((path: string) => {
      if (path === '/api/kyc/mi-estado') return Promise.resolve({ success: true, data: { estadoKyc: 'APROBADO' } });
      if (path === '/api/breb/mi-llave') return Promise.resolve({ success: true, data: null });
      if (path === '/api/usuarios/mi-perfil') return Promise.reject(new Error('Error HTTP 500'));
      return Promise.reject(new Error(`unmocked GET ${path}`));
    });
    renderProfilePage();
    expect(await screen.findByRole('heading', { name: 'Mi llave Bre-B' })).toBeInTheDocument();
    expect(screen.getByText('Error HTTP 500')).toBeInTheDocument();
  });

  it('"← Mi Wallet" navega de regreso a /mi-wallet', async () => {
    const user = userEvent.setup();
    renderProfilePage();
    await user.click(screen.getByRole('button', { name: '← Mi Wallet' }));
    expect(await screen.findByText('MI_WALLET_HOME')).toBeInTheDocument();
  });

  it('orienta a la cuenta de alta limitada sin consultar llave ni PIN', async () => {
    mockUser.requierePerfil = true;
    renderProfilePage();

    expect(await screen.findByRole('heading', { name: 'Mi información' })).toBeInTheDocument();
    expect(screen.getByText('Tu cuenta está activada. En esta etapa puedes consultar y actualizar tu perfil.')).toBeInTheDocument();
    expect(screen.getByText(/La activación de tu Wallet está pendiente/)).toBeInTheDocument();
    expect(screen.getByRole('heading', { name: 'Completa tu registro' })).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Verificar celular' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /Iniciar verificación|Activar Wallet/ })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: '← Mi Wallet' })).not.toBeInTheDocument();
    expect(mockGet).not.toHaveBeenCalledWith('/api/breb/mi-llave');
    expect(mockGet).not.toHaveBeenCalledWith('/api/pin/estado');
  });
});
