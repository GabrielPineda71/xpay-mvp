import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import App from './App.tsx';
const api = vi.hoisted(() => ({ checkout: vi.fn(), get: vi.fn(), post: vi.fn() }));
vi.mock('./api/pasarela.ts', async () => ({ ...await vi.importActual('./api/pasarela.ts'), consultarCheckout: api.checkout }));
vi.mock('./api/client.ts', async () => ({ ...await vi.importActual('./api/client.ts'), get: api.get, post: api.post }));
beforeEach(() => {
  localStorage.clear(); sessionStorage.clear(); api.get.mockReset(); api.post.mockReset(); api.checkout.mockReset();
  api.checkout.mockResolvedValue({ idPublico: '47869ea7-e6c1-4da8-9887-96644ea54016', comercio: 'Comercio sintético público', referenciaPedido: 'PEDIDO-1', monto: 5000, moneda: 'COP', estado: 'EXPIRED', venceUtc: '2026-01-01T00:00:00Z' });
});
describe('App: checkout fuera de la autorización y navegación privada', () => {
  it('conserva la activación pública por correo de los usuarios de negocio', async () => {
    window.history.replaceState({}, '', '/activar-acceso-negocio');render(<App />);
    expect(await screen.findByRole('heading',{name:'Activa tu acceso'})).toBeInTheDocument();
    expect(window.location.pathname).toBe('/activar-acceso-negocio');expect(api.get).not.toHaveBeenCalled();expect(api.post).not.toHaveBeenCalled();expect(api.checkout).not.toHaveBeenCalled();
  });
  it.each([false, true])('abre el checkout sin entrar en la aplicación privada; sesión guardada=%s', guardada => {
    if (guardada) {
      const user = { idUsuario: 101, idPersona: 201, usuario: 'sesion-sintetica', estado: 'ACTIVO', roles: ['CONSULTA_CONTABLE_XPAY'], token: 'JWT-SINTETICO', requiereCambioClave: false, requierePerfil: true };
      localStorage.setItem('xpay_user', JSON.stringify(user)); localStorage.setItem('xpay_token', user.token);
    }
    window.history.replaceState({}, '', '/pagar/' + 't'.repeat(43));
    render(<App />);
    return screen.findByRole('heading', { name: 'Comercio sintético público' }).then(() => {
      expect(window.location.pathname).toBe('/pagar/' + 't'.repeat(43));
      expect(screen.queryByRole('group', { name: 'Usuario activo' })).not.toBeInTheDocument();
      expect(screen.queryByRole('button', { name: 'Cerrar sesión' })).not.toBeInTheDocument();
      expect(api.get).not.toHaveBeenCalled(); expect(api.post).not.toHaveBeenCalled();
      expect(api.checkout).toHaveBeenCalledExactlyOnceWith('t'.repeat(43));
    });
  });
});
