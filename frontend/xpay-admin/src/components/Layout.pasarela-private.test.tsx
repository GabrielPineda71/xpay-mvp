import { beforeEach, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { Layout } from './Layout.tsx';
const mocks = vi.hoisted(() => ({ allowed: false }));
vi.mock('../auth/AuthContext.tsx', () => ({ useAuth: () => ({ user: { usuario: 'synthetic', idUsuario: 1, roles: ['COMERCIO'] }, logout: vi.fn() }), getViewForUser: () => 'comercio' }));
vi.mock('../auth/useComercioScope.ts', () => ({ useComercioScope: () => ({ scope: { rolComercio: 'ADMIN_COMERCIO' } }) }));
vi.mock('../hooks/usePasarelaCompleta.ts', () => ({ usePasarelaCompleta: () => mocks.allowed }));
vi.mock('./comercio/CommerceNotificationsContext.tsx', () => ({ CommerceNotificationsProvider: ({ children }: { children: React.ReactNode }) => children }));
vi.mock('./comercio/CommerceNotificationBell.tsx', () => ({ CommerceNotificationBell: () => null }));
beforeEach(() => { mocks.allowed = false; });
it('con capacidad apagada o piloto privado no amplía el menú existente del comercio', () => {
  render(<MemoryRouter><Layout /></MemoryRouter>);
  expect(screen.getByRole('link', { name: 'Mi Comercio' })).toBeInTheDocument();
  for (const name of ['Cobrar con QR', 'Mis cobros', 'Integraciones', 'Tienda privada']) expect(screen.queryByRole('link', { name })).not.toBeInTheDocument();
});
it('capacidad comercial explícita muestra sólo la navegación general, nunca el enlace privado', () => {
  mocks.allowed = true; render(<MemoryRouter><Layout /></MemoryRouter>);
  for (const name of ['Cobrar con QR', 'Mis cobros', 'Integraciones']) expect(screen.getByRole('link', { name })).toBeInTheDocument();
  expect(screen.queryByRole('link', { name: 'Tienda privada' })).not.toBeInTheDocument();
});
