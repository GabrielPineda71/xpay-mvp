import { beforeEach, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { usePasarelaCompleta } from './usePasarelaCompleta.ts';
const mocks = vi.hoisted(() => ({ user: { idUsuario: 5, token: 'SYNTHETIC-JWT', roles: ['COMERCIO'] }, get: vi.fn() }));
vi.mock('../auth/AuthContext.tsx', () => ({ useAuth: () => ({ user: mocks.user }) }));
vi.mock('../api/client.ts', () => ({ get: mocks.get }));
function View() { return usePasarelaCompleta() ? <span>Pasarela completa</span> : <span>Oculta</span>; }
beforeEach(() => { mocks.user = { idUsuario: 5, token: 'SYNTHETIC-JWT', roles: ['COMERCIO'] }; mocks.get.mockReset(); });
it.each([{}, { success: true, data: { fullGatewayAvailable: false } }])('defaultOFF o permiso ausente queda oculto sin errores', async value => {
  mocks.get.mockResolvedValue(value); render(<View />); await waitFor(() => expect(mocks.get).toHaveBeenCalled());
  expect(screen.getByText('Oculta')).toBeInTheDocument(); expect(screen.queryByText('Pasarela completa')).not.toBeInTheDocument();
});
it('404 de API anterior no amplía navegación', async () => {
  mocks.get.mockRejectedValue(new Error('404')); render(<View />); await waitFor(() => expect(mocks.get).toHaveBeenCalled());
  expect(screen.getByText('Oculta')).toBeInTheDocument();
});
it('sólo el permiso explícito del actor vigente permite mostrar navegación', async () => {
  mocks.get.mockResolvedValue({ success: true, data: { fullGatewayAvailable: true } }); const view = render(<View />);
  await screen.findByText('Pasarela completa');
  mocks.get.mockReturnValue(new Promise(() => {})); mocks.user = { idUsuario: 6, token: 'ANOTHER-JWT', roles: ['COMERCIO'] }; view.rerender(<View />);
  expect(screen.getByText('Oculta')).toBeInTheDocument();
});
it('el rol contable no pide capacidad comercial', () => {
  mocks.user.roles.push('CONSULTA_CONTABLE_XPAY'); render(<View />); expect(mocks.get).not.toHaveBeenCalled();
});
