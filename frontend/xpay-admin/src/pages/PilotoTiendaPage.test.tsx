import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { PilotoTiendaPage } from './PilotoTiendaPage.tsx';
const mocks = vi.hoisted(() => ({ user: null as any, access: vi.fn(), navigate: vi.fn() }));
vi.mock('../auth/AuthContext.tsx', () => ({ useAuth: () => ({ user: mocks.user }) }));
vi.mock('../api/pilotoTienda.ts', () => ({ accesoTiendaPiloto: mocks.access, navegarTiendaPiloto: mocks.navigate }));
beforeEach(() => {
  mocks.user = { token: 'SYNTHETIC-JWT', roles: ['COMERCIO'] };
  mocks.access.mockReset(); mocks.navigate.mockReset();
});
describe('Entrada explícita a tienda privada', () => {
  it('GET de disponibilidad no navega; el botón hace POST antes de entrar', async () => {
    mocks.access.mockResolvedValue('https://api.xpaycol.com/piloto-tienda');
    render(<MemoryRouter><PilotoTiendaPage /></MemoryRouter>);
    const button = await screen.findByRole('button', { name: 'Abrir tienda privada' });
    expect(mocks.access).toHaveBeenCalledExactlyOnceWith('SYNTHETIC-JWT'); expect(mocks.navigate).not.toHaveBeenCalled();
    fireEvent.click(button);
    await waitFor(() => expect(mocks.access).toHaveBeenLastCalledWith('SYNTHETIC-JWT', true));
    await waitFor(() => expect(mocks.navigate).toHaveBeenCalledExactlyOnceWith('https://api.xpaycol.com/piloto-tienda'));
  });
  it('404/defaultOFF no muestra botón ni hace POST', async () => {
    mocks.access.mockResolvedValue(null); render(<MemoryRouter><PilotoTiendaPage /></MemoryRouter>);
    await screen.findByText('La tienda no está disponible para esta sesión.');
    expect(screen.queryByRole('button')).not.toBeInTheDocument(); expect(mocks.access).toHaveBeenCalledTimes(1);
  });
  it('rol contable combinado no alcanza el launcher', () => {
    mocks.user.roles.push('CONSULTA_CONTABLE_XPAY'); render(<MemoryRouter><PilotoTiendaPage /></MemoryRouter>);
    expect(mocks.access).not.toHaveBeenCalled(); expect(screen.queryByRole('button')).not.toBeInTheDocument();
  });
  it('un error al abrir no vuelve a enviar el POST automáticamente', async () => {
    mocks.access.mockResolvedValueOnce('https://api.xpaycol.com/piloto-tienda').mockRejectedValueOnce(new Error('synthetic response lost'));
    render(<MemoryRouter><PilotoTiendaPage /></MemoryRouter>); fireEvent.click(await screen.findByRole('button', { name: 'Abrir tienda privada' }));
    await screen.findByText('No pudimos abrir la tienda. Vuelve a intentarlo.');
    expect(mocks.access).toHaveBeenCalledTimes(2); expect(mocks.navigate).not.toHaveBeenCalled();
  });
  it('no abre una respuesta pendiente de la sesión anterior después de cambiar de usuario', async () => {
    let resolve!: (url: string) => void;
    mocks.access.mockResolvedValueOnce('https://api.xpaycol.com/piloto-tienda')
      .mockReturnValueOnce(new Promise<string>(r => { resolve = r; })).mockResolvedValueOnce(null);
    const view = render(<MemoryRouter><PilotoTiendaPage /></MemoryRouter>);
    fireEvent.click(await screen.findByRole('button', { name: 'Abrir tienda privada' }));
    mocks.user = { token: 'OTHER-JWT', roles: ['COMERCIO'] }; view.rerender(<MemoryRouter><PilotoTiendaPage /></MemoryRouter>);
    resolve('https://api.xpaycol.com/piloto-tienda');
    await screen.findByText('La tienda no está disponible para esta sesión.'); expect(mocks.navigate).not.toHaveBeenCalled();
  });
});
