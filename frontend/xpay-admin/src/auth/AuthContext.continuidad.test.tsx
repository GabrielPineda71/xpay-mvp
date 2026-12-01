import { beforeEach, describe, expect, it } from 'vitest';
import { act, render, screen } from '@testing-library/react';
import { AuthProvider, useAuth } from './AuthContext.tsx';

const primero = { idUsuario: 991, idPersona: 992, usuario: 'continuidad.primero', estado: 'ACTIVO', roles: ['USUARIO_FINAL'], token: 'token-ficticio-primero', requiereCambioClave: false };
const segundo = { ...primero, idUsuario: 993, idPersona: 994, usuario: 'continuidad.segundo', token: 'token-ficticio-segundo' };
function Estado() {
  const { user } = useAuth();
  return <p>{user ? `${user.usuario}:${user.token}` : 'SIN SESION'}</p>;
}
function guardar(user: typeof primero) {
  localStorage.setItem('xpay_user', JSON.stringify(user));
  localStorage.setItem('xpay_token', user.token);
}
function notificar(key: string | null) { act(() => { window.dispatchEvent(new StorageEvent('storage', { key, storageArea: localStorage })); }); }
beforeEach(() => { localStorage.clear(); sessionStorage.clear(); guardar(primero); });

describe('Continuidad de la identidad entre pestañas', () => {
  it('no restaura al arrancar una pareja de usuario y token de titulares diferentes', () => {
    localStorage.setItem('xpay_token', segundo.token);
    render(<AuthProvider><Estado /></AuthProvider>);
    expect(screen.getByText('SIN SESION')).toBeInTheDocument();
  });

  it('deja de usar al titular anterior cuando otra pestaña inicia sesión con otro', () => {
    render(<AuthProvider><Estado /></AuthProvider>);
    guardar(segundo); notificar('xpay_user');
    expect(screen.getByText(`${segundo.usuario}:${segundo.token}`)).toBeInTheDocument();
    expect(screen.queryByText(`${primero.usuario}:${primero.token}`)).not.toBeInTheDocument();
  });

  it('cierra la vista anterior cuando se borra la sesión en otra pestaña', () => {
    render(<AuthProvider><Estado /></AuthProvider>);
    localStorage.clear(); notificar(null);
    expect(screen.getByText('SIN SESION')).toBeInTheDocument();
  });

  it('no combina un token nuevo con el usuario anterior ni borra una actualización incompleta', () => {
    render(<AuthProvider><Estado /></AuthProvider>);
    localStorage.setItem('xpay_token', segundo.token); notificar('xpay_token');
    expect(screen.getByText('SIN SESION')).toBeInTheDocument();
    expect(localStorage.getItem('xpay_token')).toBe(segundo.token);
    expect(JSON.parse(localStorage.getItem('xpay_user')!).idUsuario).toBe(primero.idUsuario);
    localStorage.setItem('xpay_user', JSON.stringify(segundo)); notificar('xpay_user');
    expect(screen.getByText(`${segundo.usuario}:${segundo.token}`)).toBeInTheDocument();
  });

  it('suspende una sesión corrupta sin sobrescribir el almacenamiento compartido', () => {
    render(<AuthProvider><Estado /></AuthProvider>);
    localStorage.setItem('xpay_user', '{truncado'); notificar('xpay_user');
    expect(screen.getByText('SIN SESION')).toBeInTheDocument();
    expect(localStorage.getItem('xpay_user')).toBe('{truncado');
  });
});
