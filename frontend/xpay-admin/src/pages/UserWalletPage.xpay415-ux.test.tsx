// Wallet: saludo con nombres canónicos, tarjeta privada y acceso al historial.
// Los controles KYC y las operaciones existentes conservan sus contratos.
// CERO red real: api/client.ts está completamente mockeado.
import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { createMemoryRouter, RouterProvider } from 'react-router-dom';
import { UserWalletPage } from './UserWalletPage.tsx';
import type { AuthUser } from '../auth/AuthContext.tsx';

const mockGet = vi.fn();
const mockPost = vi.fn();

vi.mock('../api/client.ts', async () => {
  const actual = await vi.importActual<typeof import('../api/client.ts')>('../api/client.ts');
  return {
    ...actual,
    get: (...args: unknown[]) => mockGet(...args),
    post: (...args: unknown[]) => mockPost(...args),
  };
});

const mockUser: AuthUser = {
  idUsuario: 3, idPersona: 3, usuario: 'qa.usuario1', estado: 'ACTIVO',
  roles: [], token: 'synthetic-test-token', requiereCambioClave: false,
};

vi.mock('../auth/AuthContext.tsx', async () => {
  const actual = await vi.importActual('../auth/AuthContext.tsx');
  return { ...actual, useAuth: () => ({ user: mockUser, login: vi.fn(), logout: vi.fn(), actualizarToken: vi.fn() }) };
});

// UserWalletPage importa qrcode/html5-qrcode a nivel de módulo (Recibir/
// Enviar/Comprar con QR) — se mockean igual que en el resto de la suite
// aunque estos tests no ejerciten esos tabs, para que el módulo cargue sin
// intentar acceso real a canvas/cámara.
vi.mock('qrcode', () => ({ default: { toDataURL: vi.fn(() => Promise.resolve('data:image/mock;text,x')) } }));
vi.mock('html5-qrcode', () => ({
  Html5Qrcode: class {
    start() { return new Promise(() => { /* never settles */ }); }
    stop() { return Promise.resolve(); }
    clear() {}
  },
}));

function movimiento(n: number) {
  return {
    idMovimiento: n,
    fecha: `2026-09-${String(20 - n).padStart(2, '0')}T10:00:00`,
    tipoMovimiento: 'TRANSFERENCIA_SALIDA',
    naturaleza: n % 2 === 0 ? 'C' : 'D',
    valor: 1000 * n,
    saldoDespues: 96112 - n,
    descripcion: `Movimiento sintético ${n}`,
    referenciaTipo: null,
    referenciaId: null,
  };
}

// 15 movimientos — más de los 10 que deben mostrarse en el bloque de Mi
// Wallet (el tab "Movimientos" completo sigue mostrando todos, sin cambios).
const QUINCE_MOVIMIENTOS = Array.from({ length: 15 }, (_, i) => movimiento(i + 1));

const CUENTA_BASE = {
  idWallet: 2, nombreWallet: 'Wallet qa.usuario1', estado: 'ACTIVA',
  saldoDisponible: 96112, saldoRetenido: 0, movimientos: QUINCE_MOVIMIENTOS,
};

function apiRoutedGet(path: string) {
  if (path === '/api/wallets/mi-wallet') return Promise.resolve({ success: true, data: { idWallet: 2, idPersona: 3, nombreWallet: 'Wallet qa.usuario1', nombres: 'Juana María', estado: 'ACTIVA' } });
  if (path === '/api/reportes/mi-estado-cuenta') return Promise.resolve({ success: true, data: CUENTA_BASE });
  if (path === '/api/kyc/mi-estado') return Promise.resolve({ success: true, data: { estadoKyc: 'APROBADO' } });
  if (path === '/api/breb/mi-llave') return Promise.resolve({ success: true, data: null });
  if (path === '/api/breb/mis-retiros') return Promise.resolve({ success: true, data: [] });
  return Promise.reject(new Error(`unmocked GET ${path}`));
}

function renderWalletAt(initialTab = 'saldo', getImpl: (path: string) => Promise<unknown> = apiRoutedGet) {
  mockGet.mockImplementation(getImpl);
  const router = createMemoryRouter(
    [{ path: '/mi-wallet', element: <UserWalletPage /> }],
    { initialEntries: [`/mi-wallet?tab=${initialTab}`] },
  );
  const utils = render(<RouterProvider router={router} />);
  return { ...utils, router };
}

beforeEach(() => {
  localStorage.clear();
  localStorage.setItem('xpay_user', JSON.stringify(mockUser));
  localStorage.setItem('xpay_token', mockUser.token);
  mockGet.mockReset();
  mockPost.mockReset();
});

describe('UserWalletPage — Mi Wallet simplificado (XPAY-415)', () => {
  it('A: ya no muestra el encabezado técnico QA (Usuario:/Wallet #/QA-Demo, auto-refresh, verificación de identidad repetitiva)', async () => {
    renderWalletAt('saldo');
    await screen.findByRole('region', { name: 'Mi Wallet' });

    expect(screen.queryByText(/^Usuario:/)).not.toBeInTheDocument();
    expect(screen.queryByText(/QA \/ Demo/i)).not.toBeInTheDocument();
    expect(screen.queryByText(/Actualización automática activa/i)).not.toBeInTheDocument();
    expect(screen.queryByText('Actualizar ahora')).not.toBeInTheDocument();
    expect(screen.queryByText('Verificación de identidad:')).not.toBeInTheDocument();
    // "Identidad verificada." (nota redundante con Perfil) se elimina.
    expect(screen.queryByText('Identidad verificada.')).not.toBeInTheDocument();
    // XPAY-422 A2 — corrige XPAY-415A: ahora sí se autoriza explícitamente
    // ocultar el bloque KYC completo (badge incluido) cuando el estado es
    // APROBADO y no hay un mensaje transitorio pendiente — ya no aporta
    // nada más allá de repetir "Aprobado", y esa identidad ya vive en
    // Perfil. Ver tests F/G más abajo para los estados NO aprobados, donde
    // el bloque se preserva funcionalmente sin cambios.
    expect(screen.queryByText('Aprobado')).not.toBeInTheDocument();
  });

  it('B: la tarjeta de saldo ya no muestra el nombre técnico interno de la wallet, ni el usuario (XPAY-422 A4)', async () => {
    renderWalletAt('saldo');
    await screen.findByRole('region', { name: 'Mi Wallet' });
    expect(screen.queryByText('Wallet qa.usuario1')).not.toBeInTheDocument();

    expect(screen.getByRole('heading', { name: 'Hola, Juana María' })).toBeInTheDocument();
    expect(screen.queryByText('qa.usuario1')).not.toBeInTheDocument();

    const balanceCard = document.querySelector('.wallet-balance-card');
    expect(balanceCard).not.toBeNull();
    expect(balanceCard).not.toHaveTextContent('qa.usuario1');

    // La tarjeta conserva estado y saldo — nada más se le quitó.
    expect(balanceCard).toHaveTextContent('ACTIVA');
    expect(screen.getByText('Disponible')).toBeInTheDocument();
  });

  it('F: KYC PENDIENTE conserva badge, nota y botón "Actualizar estado" sin cambios (XPAY-422 A2)', async () => {
    renderWalletAt('saldo', (path: string) =>
      path === '/api/kyc/mi-estado'
        ? Promise.resolve({ success: true, data: { estadoKyc: 'PENDIENTE' } })
        : apiRoutedGet(path));
    await waitFor(() => expect(screen.getByText('Pendiente')).toBeInTheDocument());
    expect(screen.getByRole('button', { name: 'Actualizar estado' })).toBeInTheDocument();
    expect(screen.getByRole('heading', { name: 'Hola, Juana María' })).toBeInTheDocument();
  });

  it('G: KYC NO_INICIADO conserva badge, nota y botón "Iniciar verificación" sin cambios (XPAY-422 A2)', async () => {
    renderWalletAt('saldo', (path: string) =>
      path === '/api/kyc/mi-estado'
        ? Promise.resolve({ success: true, data: { estadoKyc: 'NO_INICIADO' } })
        : apiRoutedGet(path));
    await waitFor(() => expect(screen.getByText('No iniciado')).toBeInTheDocument());
    expect(screen.getByRole('button', { name: 'Iniciar verificación' })).toBeInTheDocument();
  });

  it('no expone movimientos ni el enlace antiguo en la pantalla de saldo', async () => {
    renderWalletAt('saldo');
    await screen.findByRole('region', { name: 'Mi Wallet' });
    expect(screen.queryByText('Últimos movimientos')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Ver todos los movimientos' })).not.toBeInTheDocument();
    expect(document.querySelectorAll('.wallet-movement-item')).toHaveLength(0);
    expect(mockPost).not.toHaveBeenCalled();
  });

  it('tocar el saldo abre todos los movimientos conservando el historial', async () => {
    const user = userEvent.setup();
    const { router } = renderWalletAt('saldo');
    await user.click(await screen.findByRole('button', { name: 'Ver movimientos' }));
    expect(router.state.location.search).toContain('tab=movimientos');
    expect(await screen.findByText('Movimientos (15)')).toBeInTheDocument();
    expect(document.querySelectorAll('.wallet-movement-item')).toHaveLength(15);
    expect(mockPost).not.toHaveBeenCalled();
  });

  it('el ojo oculta del DOM saldo disponible y retenido sin impedir abrir movimientos', async () => {
    const user = userEvent.setup();
    renderWalletAt('saldo', path => path === '/api/reportes/mi-estado-cuenta'
      ? Promise.resolve({ success: true, data: { ...CUENTA_BASE, saldoRetenido: 7000 } }) : apiRoutedGet(path));
    await user.click(await screen.findByRole('button', { name: 'Ocultar saldo' }));
    expect(document.body.textContent).not.toMatch(/96[.,]?112|7[.,]?000/);
    expect(screen.getByRole('button', { name: 'Mostrar saldo' })).toHaveAttribute('aria-pressed', 'true');
    expect(screen.getByRole('button', { name: 'Ver movimientos' })).toBeEnabled();
    await user.click(screen.getByRole('button', { name: 'Mostrar saldo' }));
    expect(document.body.textContent).toMatch(/96[.,]?112/);
    expect(screen.getByRole('button', { name: 'Ocultar saldo' })).toHaveAttribute('aria-pressed', 'false');
    expect(mockPost).not.toHaveBeenCalled();
  });

  it('no deduce nombres del usuario ni de nombreWallet cuando faltan nombres canónicos', async () => {
    renderWalletAt('saldo', path => path === '/api/wallets/mi-wallet'
      ? Promise.resolve({ success: true, data: { idWallet: 2, idPersona: 3, nombreWallet: 'Juana Pérez Gómez', estado: 'ACTIVA' } }) : apiRoutedGet(path));
    expect(await screen.findByRole('region', { name: 'Mi Wallet' })).toBeInTheDocument();
    expect(screen.getByRole('heading', { name: 'Hola' })).toBeInTheDocument();
    expect(screen.queryByRole('heading', { name: /Pérez|Gómez|qa.usuario/ })).not.toBeInTheDocument();
  });

  // Nota: las 4 acciones principales (franja verde) viven en
  // WalletShell.tsx/UserPrimaryActions.tsx — NO en UserWalletPage.tsx — y
  // ya están cubiertas exactamente por UserPrimaryActions.test.tsx
  // (XPAY-390), no modificado por XPAY-415. No se duplica aquí para no
  // montar un componente ajeno a este archivo con un doble de props falso.

  it('C: Recibir ya no muestra el texto técnico "QA/Demo · el QR contiene..."', async () => {
    renderWalletAt('recibir');
    await waitFor(() => expect(screen.getByAltText('QR para recibir dinero')).toBeInTheDocument());
    expect(screen.queryByText(/QA\/Demo · el QR contiene/i)).not.toBeInTheDocument();
  });

  it('D: Enviar ya no muestra el texto técnico "QA/Demo · transferencia ficticia..."', async () => {
    renderWalletAt('enviar');
    await waitFor(() => expect(screen.getByText('Escanea el QR del receptor')).toBeInTheDocument());
    expect(screen.queryByText(/QA\/Demo · transferencia ficticia/i)).not.toBeInTheDocument();
  });

  it('E: Comprar con QR ya no muestra el texto técnico "QA/Demo · pago ficticio..."', async () => {
    renderWalletAt('pagar');
    await waitFor(() => expect(screen.getByText('Escanea el QR del comercio')).toBeInTheDocument());
    expect(screen.queryByText(/QA\/Demo · pago ficticio/i)).not.toBeInTheDocument();
  });
});
