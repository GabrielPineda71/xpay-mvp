// App y rutas reales; únicamente se sustituyen las respuestas de la API.
// Todas las cuentas, transacciones y contraseñas de estas pruebas son sintéticas.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import App from './App.tsx';
import { ROL_CONSULTA_CONTABLE, type AuthUser } from './auth/AuthContext.tsx';

const api = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn(), patch: vi.fn() }));
vi.mock('./api/client.ts', async () => ({
  ...await vi.importActual<typeof import('./api/client.ts')>('./api/client.ts'),
  get: (...args: unknown[]) => api.get(...args),
  post: (...args: unknown[]) => api.post(...args),
  patch: (...args: unknown[]) => api.patch(...args),
}));

const cuenta: AuthUser = {
  idUsuario: 800, idPersona: 801, usuario: 'contador.sintetico', estado: 'ACTIVO',
  roles: [ROL_CONSULTA_CONTABLE], token: 'synthetic-session-contable', requiereCambioClave: false,
  requierePerfil: true, esUsuarioEmpresa: false,
};
const transaccion = {
  idTransaccionLedger: 51, tipoTransaccion: 'TRANSFERENCIA', referenciaTipo: 'SINTETICA', referenciaId: 52,
  descripcion: 'Asiento sintético de prueba', valorTotal: 10000, fechaTransaccion: '2026-01-02T12:00:00Z', creadoPor: null,
};
const detalle = {
  idTransaccion: 51, tipoTransaccion: 'TRANSFERENCIA', descripcion: 'Asiento sintético de prueba',
  valorTotal: 10000, estado: 'CONFIRMADA', fecha: '2026-01-02T12:00:00Z', totalDebitos: 10000, totalCreditos: 10000,
  balanceado: true, movimientos: [
    { idMovimiento: 51, idCuenta: 1, naturaleza: 'D', valor: 10000, concepto: 'Débito sintético', descripcion: 'Cuenta de prueba A', fecha: '2026-01-02T12:00:00Z' },
    { idMovimiento: 52, idCuenta: 2, naturaleza: 'C', valor: 10000, concepto: 'Crédito sintético', descripcion: 'Cuenta de prueba B', fecha: '2026-01-02T12:00:00Z' },
  ],
};

function montar(ruta = '/', usuario = cuenta) {
  localStorage.setItem('xpay_user', JSON.stringify(usuario));
  localStorage.setItem('xpay_token', usuario.token);
  window.history.replaceState({}, '', ruta);
  return render(<App />);
}

function soloConsultasLedger() {
  expect(api.post).not.toHaveBeenCalled();
  expect(api.patch).not.toHaveBeenCalled();
  for (const [ruta] of api.get.mock.calls) {
    expect(String(ruta)).toMatch(/^\/api\/(?:admin\/ledger-transacciones(?:\?.*)?|reportes\/ledger\/transaccion\/51)$/);
  }
}

beforeEach(() => {
  localStorage.clear(); sessionStorage.clear();
  vi.stubEnv('VITE_XPAY_ENV', 'PROD');
  api.get.mockReset(); api.post.mockReset(); api.patch.mockReset();
  api.get.mockImplementation((ruta: string) => {
    if (ruta.startsWith('/api/admin/ledger-transacciones')) return Promise.resolve({ success: true, data: { items: [transaccion], total: 1, page: 1, pageSize: 20 } });
    if (ruta === '/api/reportes/ledger/transaccion/51') return Promise.resolve({ success: true, data: detalle });
    if (ruta.startsWith('/api/admin/usuarios?')) return Promise.resolve({ success: true, data: { items: [], total: 0, page: 1, pageSize: 20 } });
    return Promise.reject(new Error('La prueba no admite esta consulta: ' + ruta));
  });
});
afterEach(() => { vi.restoreAllMocks(); vi.unstubAllEnvs(); });

describe('Consulta contable — navegación y lectura del ledger', () => {
  it('abre el listado al ingresar y ofrece sólo enlaces del ledger', async () => {
    montar();
    expect(await screen.findByText('Asiento sintético de prueba')).toBeInTheDocument();
    expect(window.location.pathname).toBe('/ledger/listado');
    expect(screen.getByRole('heading', { name: 'Transacciones ledger' })).toBeInTheDocument();
    expect(within(screen.getByRole('group', { name: 'Usuario activo' })).getByText('Consulta contable')).toBeInTheDocument();
    expect(screen.getAllByRole('link').map(enlace => enlace.getAttribute('href'))).toEqual(['/ledger/listado', '/ledger']);
    expect(screen.getByRole('button', { name: 'Cerrar sesión' })).toBeInTheDocument();
    soloConsultasLedger();
  });

  it('filtra transacciones, abre su detalle y consulta los asientos sin enviar cambios', async () => {
    const usuario = userEvent.setup(); montar('/ledger/listado');
    await screen.findByText('Asiento sintético de prueba');
    await usuario.type(screen.getByPlaceholderText('ej. PAGO_QR'), 'TRANSFERENCIA');
    await usuario.click(screen.getByRole('button', { name: 'Buscar' }));
    await waitFor(() => expect(api.get).toHaveBeenCalledWith('/api/admin/ledger-transacciones?tipoTransaccion=TRANSFERENCIA&page=1&pageSize=20'));
    await usuario.click(screen.getByRole('button', { name: 'Ver detalle' }));
    expect(await screen.findByText('Débito sintético')).toBeInTheDocument();
    expect(screen.getByText('Crédito sintético')).toBeInTheDocument();
    expect(screen.getByText('Movimientos ledger (2)')).toBeInTheDocument();
    expect(screen.getByText('SÍ')).toBeInTheDocument();
    expect(window.location.pathname).toBe('/ledger/51');
    soloConsultasLedger();
  });

  it('permite buscar una transacción por su identificador', async () => {
    const usuario = userEvent.setup(); montar('/ledger');
    expect(await screen.findByRole('heading', { name: 'Detalle Transacción Ledger' })).toBeInTheDocument();
    await usuario.type(screen.getByRole('spinbutton'), '51');
    await usuario.click(screen.getByRole('button', { name: 'Buscar' }));
    expect(await screen.findByText('Débito sintético')).toBeInTheDocument();
    soloConsultasLedger();
  });

  it('recorre todas las páginas y vuelve a la primera al aplicar filtros o fechas y al limpiar', async () => {
    const asientos = Array.from({ length: 45 }, (_, indice) => ({ ...transaccion,
      idTransaccionLedger: indice + 1000, descripcion: `Asiento sintético ${indice + 1}` }));
    api.get.mockImplementation((ruta: string) => {
      const url = new URL(ruta, 'https://synthetic.invalid');
      const page = Number(url.searchParams.get('page'));
      const size = Number(url.searchParams.get('pageSize'));
      return Promise.resolve({ success: true, data: {
        items: asientos.slice((page - 1) * size, page * size), total: asientos.length, page, pageSize: size,
      } });
    });
    const usuario = userEvent.setup(); montar('/ledger/listado');
    await screen.findByText('Asiento sintético 1');
    expect(screen.queryByText('Asiento sintético 21')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: '← Anterior' })).toBeDisabled();
    expect(screen.getByText('Página 1 de 3')).toBeInTheDocument();
    await usuario.click(screen.getByRole('button', { name: 'Siguiente →' }));
    await screen.findByText('Asiento sintético 21');
    expect(screen.queryByText('Asiento sintético 1')).not.toBeInTheDocument();
    expect(api.get).toHaveBeenLastCalledWith('/api/admin/ledger-transacciones?page=2&pageSize=20');
    await usuario.click(screen.getByRole('button', { name: 'Siguiente →' }));
    expect(await screen.findByText('Asiento sintético 45')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Siguiente →' })).toBeDisabled();
    expect(screen.getByText('Página 3 de 3')).toBeInTheDocument();
    await usuario.click(screen.getByRole('button', { name: '← Anterior' }));
    await screen.findByText('Asiento sintético 21');
    await usuario.type(screen.getByLabelText('Tipo transacción'), 'TRANSFERENCIA');
    await usuario.click(screen.getByRole('button', { name: 'Buscar' }));
    await screen.findByText('Asiento sintético 1');
    expect(api.get).toHaveBeenLastCalledWith('/api/admin/ledger-transacciones?tipoTransaccion=TRANSFERENCIA&page=1&pageSize=20');
    await usuario.click(screen.getByRole('button', { name: 'Siguiente →' }));
    await screen.findByText('Asiento sintético 21');
    await usuario.type(screen.getByLabelText('Desde'), '2026-01-01');
    await usuario.type(screen.getByLabelText('Hasta'), '2026-01-31');
    await usuario.click(screen.getByRole('button', { name: 'Buscar' }));
    await screen.findByText('Asiento sintético 1');
    expect(api.get).toHaveBeenLastCalledWith('/api/admin/ledger-transacciones?tipoTransaccion=TRANSFERENCIA&desde=2026-01-01&hasta=2026-01-31&page=1&pageSize=20');
    expect(screen.getByRole('button', { name: '← Anterior' })).toBeDisabled();
    await usuario.click(screen.getByRole('button', { name: 'Siguiente →' }));
    await screen.findByText('Asiento sintético 21');
    await usuario.click(screen.getByRole('button', { name: 'Limpiar' }));
    await screen.findByText('Asiento sintético 1');
    expect(api.get).toHaveBeenLastCalledWith('/api/admin/ledger-transacciones?page=1&pageSize=20');
    expect(screen.getByLabelText('Tipo transacción')).toHaveValue('');
    expect(screen.getByLabelText('Desde')).toHaveValue('');
    expect(screen.getByLabelText('Hasta')).toHaveValue('');
    soloConsultasLedger();
  });

  it('deshabilita ambas direcciones cuando no hay movimientos', async () => {
    api.get.mockResolvedValue({ success: true, data: { items: [], total: 0, page: 1, pageSize: 20 } });
    montar('/ledger/listado');
    await screen.findByText('No hay transacciones que coincidan con los filtros.');
    expect(screen.getByText('Página 1 de 1')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: '← Anterior' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Siguiente →' })).toBeDisabled();
    soloConsultasLedger();
  });

  it('descarta una respuesta de página anterior que llega después de aplicar un filtro', async () => {
    let resolverPaginaAnterior!: (respuesta: unknown) => void;
    api.get.mockImplementation((ruta: string) => {
      const url = new URL(ruta, 'https://synthetic.invalid');
      if (url.searchParams.has('tipoTransaccion')) return Promise.resolve({ success: true, data: {
        items: [{ ...transaccion, descripcion: 'Filtro vigente' }], total: 1, page: 1, pageSize: 20,
      } });
      if (url.searchParams.get('page') === '2') return new Promise(resolve => { resolverPaginaAnterior = resolve; });
      return Promise.resolve({ success: true, data: { items: [transaccion], total: 40, page: 1, pageSize: 20 } });
    });
    const usuario = userEvent.setup(); montar('/ledger/listado');
    await screen.findByText('Asiento sintético de prueba');
    await usuario.click(screen.getByRole('button', { name: 'Siguiente →' }));
    await usuario.type(screen.getByLabelText('Tipo transacción'), 'TRANSFERENCIA');
    await usuario.click(screen.getByRole('button', { name: 'Buscar' }));
    await screen.findByText('Filtro vigente');
    await act(async () => { resolverPaginaAnterior({ success: true, data: {
      items: [{ ...transaccion, descripcion: 'Respuesta anterior tardía' }], total: 40, page: 2, pageSize: 20,
    } }); });
    expect(screen.getByText('Filtro vigente')).toBeInTheDocument();
    expect(screen.queryByText('Respuesta anterior tardía')).not.toBeInTheDocument();
    expect(screen.getByText('Página 1 de 1')).toBeInTheDocument();
    soloConsultasLedger();
  });

  it.each([
    '/dashboard', '/wallets/listado', '/comercios/listado', '/ventas-qr/listado', '/retiros/listado',
    '/admin/usuarios', '/admin/usuarios/800', '/admin/cartera-ordinaria', '/admin/libranza-convenios',
    '/admin/recargas-por-conciliar', '/admin/breb-retiros', '/admin/nomina-autorizaciones',
    '/mi-wallet?tab=enviar', '/mi-wallet?tab=retirar-breb', '/mi-wallet/libranza', '/mi-wallet/cartera',
    '/mi-wallet/perfil', '/mi-empresa', '/mi-comercio', '/comercio/mi-caja', '/ruta-inexistente',
  ])('redirige el acceso directo %s al ledger sin montar funciones operativas', async ruta => {
    montar(ruta, { ...cuenta, roles: [ROL_CONSULTA_CONTABLE, 'SUPERUSUARIO', 'USUARIO_FINAL', 'COMERCIO'], esUsuarioEmpresa: true });
    expect(await screen.findByText('Asiento sintético de prueba')).toBeInTheDocument();
    expect(window.location.pathname).toBe('/ledger/listado');
    expect(screen.getAllByRole('link').map(enlace => enlace.getAttribute('href'))).toEqual(['/ledger/listado', '/ledger']);
    soloConsultasLedger();
  });

  it('conserva el cierre de sesión', async () => {
    montar('/ledger/listado'); await screen.findByText('Asiento sintético de prueba');
    soloConsultasLedger();
    await userEvent.click(screen.getByRole('button', { name: 'Cerrar sesión' }));
    expect(await screen.findByRole('heading', { name: 'Inicia sesión' })).toBeInTheDocument();
    expect(localStorage.getItem('xpay_user')).toBeNull();
    expect(localStorage.getItem('xpay_token')).toBeNull();
  });

  it('mantiene el cambio obligatorio de contraseña y luego vuelve al ledger', async () => {
    api.post.mockResolvedValue({ success: true, message: 'Contraseña actualizada.', data: { token: 'synthetic-renewed-session', requiereCambioClave: false } });
    montar('/ledger/listado', { ...cuenta, requiereCambioClave: true });
    expect(await screen.findByText('Cambio de contraseña obligatorio')).toBeInTheDocument();
    expect(api.get).not.toHaveBeenCalled();
    const usuario = userEvent.setup();
    await usuario.type(screen.getByLabelText('Contraseña actual (temporal)'), 'SyntheticCurrent#42');
    await usuario.type(screen.getByLabelText('Contraseña nueva'), 'SyntheticNew#83');
    await usuario.type(screen.getByLabelText('Confirmar contraseña nueva'), 'SyntheticNew#83');
    await usuario.click(screen.getByRole('button', { name: 'Cambiar contraseña' }));
    expect(await screen.findByText('Asiento sintético de prueba')).toBeInTheDocument();
    expect(api.post).toHaveBeenCalledExactlyOnceWith('/api/auth/cambiar-clave-obligatoria', {
      claveActual: 'SyntheticCurrent#42', claveNueva: 'SyntheticNew#83', confirmacionClaveNueva: 'SyntheticNew#83',
    });
    expect(window.location.pathname).toBe('/ledger/listado');
    expect(JSON.parse(localStorage.getItem('xpay_user')!).roles).toEqual([ROL_CONSULTA_CONTABLE]);
    expect(api.patch).not.toHaveBeenCalled();
  });

  it('conserva la navegación administrativa y ofrece el filtro Consulta contable', async () => {
    montar('/ledger/listado', { ...cuenta, roles: ['SUPERUSUARIO'], requierePerfil: false });
    await screen.findByText('Asiento sintético de prueba');
    expect(screen.getByRole('link', { name: 'Dashboard' })).toHaveAttribute('href', '/dashboard');
    await userEvent.click(screen.getByRole('link', { name: 'Usuarios' }));
    expect(await screen.findByRole('heading', { name: 'Usuarios' })).toBeInTheDocument();
    expect(screen.getByRole('option', { name: 'Consulta contable' })).toHaveValue(ROL_CONSULTA_CONTABLE);
    expect(screen.getByRole('button', { name: 'Alta de usuario del piloto' })).toBeInTheDocument();
    expect(api.post).not.toHaveBeenCalled();
  });

  it('permite al administrador asignar y revocar Consulta contable desde Usuarios con el aviso de sesiones', async () => {
    let asignado = false;
    const respuestasHabituales = api.get.getMockImplementation()!;
    const datosUsuario = () => ({
      idUsuario: 901, idPersona: 902, usuario: 'colaborador.sintetico', nombreCompleto: 'Colaborador de prueba',
      tipoDocumento: 'CC', numeroDocumento: 'SINTETICO', email: 'contador@example.invalid', celular: '0000000000',
      direccion: null, ciudad: null, departamento: null, pais: 'Colombia', estado: 'ACTIVO',
      emailVerificado: true, celularVerificado: false, intentosFallidos: 0, fechaBloqueo: null, motivoBloqueo: null,
      ultimoIngreso: null, requiereCambioClave: false, fechaCreacion: '2026-01-02T12:00:00Z', fechaActualizacion: null,
      pinConfigurado: false, pinBloqueado: false,
      roles: asignado ? [{ idRol: 5, codigo: ROL_CONSULTA_CONTABLE, nombre: 'Consulta contable', fechaAsignacion: '2026-01-02T12:00:00Z' }] : [],
    });
    api.get.mockImplementation((ruta: string) => {
      if (ruta === '/api/admin/usuarios/901') return Promise.resolve({ success: true, data: datosUsuario() });
      if (ruta === '/api/admin/roles/asignables') return Promise.resolve({ success: true, data: [{ codigo: ROL_CONSULTA_CONTABLE, nombre: 'Consulta contable' }] });
      return respuestasHabituales(ruta);
    });
    api.post.mockImplementation((ruta: string) => {
      if (ruta === '/api/admin/usuarios/901/roles') asignado = true;
      else if (ruta === '/api/admin/usuarios/901/roles/5/revocar') asignado = false;
      else return Promise.reject(new Error('La prueba no admite esta modificación.'));
      return Promise.resolve({ success: true, message: asignado ? 'Rol asignado correctamente.' : 'Rol revocado correctamente.', data: datosUsuario() });
    });
    const confirmar = vi.spyOn(window, 'confirm').mockReturnValue(true);
    montar('/admin/usuarios/901', { ...cuenta, roles: ['SUPERUSUARIO'], requierePerfil: false });
    const opcion = await screen.findByRole('option', { name: 'Consulta contable (CONSULTA_CONTABLE_XPAY)' });
    const selector = opcion.closest('select')!;
    const usuario = userEvent.setup();
    await usuario.selectOptions(selector, ROL_CONSULTA_CONTABLE);
    expect(screen.getByRole('note')).toHaveTextContent('incluso si la cuenta conserva otros roles');
    await usuario.click(screen.getByRole('button', { name: 'Asignar rol' }));
    expect(await screen.findByText('Rol asignado correctamente.')).toBeInTheDocument();
    expect(confirmar).toHaveBeenLastCalledWith(expect.stringContaining('Este cambio cerrará las sesiones del usuario.'));
    expect(api.post).toHaveBeenNthCalledWith(1, '/api/admin/usuarios/901/roles', { rolCodigo: ROL_CONSULTA_CONTABLE });
    const fila = (await screen.findByText(ROL_CONSULTA_CONTABLE)).closest('tr')!;
    await usuario.click(within(fila).getByRole('button', { name: 'Revocar' }));
    expect(await screen.findByText('Rol revocado correctamente.')).toBeInTheDocument();
    expect(confirmar).toHaveBeenLastCalledWith(expect.stringContaining('Deberá volver a iniciar sesión'));
    expect(api.post).toHaveBeenNthCalledWith(2, '/api/admin/usuarios/901/roles/5/revocar', {});
    expect(api.post).toHaveBeenCalledTimes(2);
    expect(api.patch).not.toHaveBeenCalled();
  });
});
