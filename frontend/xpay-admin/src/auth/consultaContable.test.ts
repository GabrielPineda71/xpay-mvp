import { describe, expect, it } from 'vitest';
import { getViewForUser, isAdminUser, ROL_CONSULTA_CONTABLE, type AuthUser } from './AuthContext.tsx';
import { perfilSesionVisible } from './sessionDisplay.ts';

const cuenta: AuthUser = {
  idUsuario: 900, idPersona: 901, usuario: 'consulta.sintetica', estado: 'ACTIVO',
  roles: [ROL_CONSULTA_CONTABLE], token: 'synthetic-only', requiereCambioClave: false,
};

describe('Consulta contable — prioridad de la restricción', () => {
  it.each([
    [], ['USUARIO_FINAL'], ['ADMIN_XPAY'], ['SUPERUSUARIO'], ['OPERADOR_XPAY'],
    ['COMERCIO'], ['SUPERUSUARIO', 'ADMIN_XPAY', 'USUARIO_FINAL', 'COMERCIO'],
  ].map(otros => ({ otros })))('conserva la vista de consulta aunque existan otros roles: $otros', ({ otros }) => {
    const usuario = { ...cuenta, roles: [ROL_CONSULTA_CONTABLE, ...otros], esUsuarioEmpresa: true, requierePerfil: true };
    expect(getViewForUser(usuario)).toBe('contabilidad');
    expect(isAdminUser(usuario)).toBe(false);
    expect(perfilSesionVisible(usuario, 'ADMIN_COMERCIO')).toBe('Consulta contable');
  });

  it.each(['ADMIN_XPAY', 'SUPERUSUARIO', 'OPERADOR_XPAY'])('conserva la vista administrativa de %s sin el rol de consulta', rol => {
    const usuario = { ...cuenta, roles: [rol], esUsuarioEmpresa: true };
    expect(getViewForUser(usuario)).toBe('admin');
    expect(isAdminUser(usuario)).toBe(true);
  });
});
