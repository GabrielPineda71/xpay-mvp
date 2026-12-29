// All identities and financial figures below are synthetic. No bank requests are made.
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { AuthUser } from '../auth/AuthContext.tsx';
import { get, post } from '../api/client.ts';
import { prepararLineasTesoreria, type TesoreriaCalculo } from '../api/tesoreria.ts';
import { AdminTesoreriaPage } from './AdminTesoreriaPage.tsx';
import App from '../App.tsx';

const estado = vi.hoisted(() => ({ user: null as AuthUser | null }));
vi.mock('../auth/AuthContext.tsx', async () => ({
  ...await vi.importActual<typeof import('../auth/AuthContext.tsx')>('../auth/AuthContext.tsx'),
  useAuth: () => ({ user: estado.user, logout: vi.fn() }),
}));
vi.mock('../api/client.ts', async () => ({
  ...await vi.importActual<typeof import('../api/client.ts')>('../api/client.ts'), get: vi.fn(), post: vi.fn(),
}));
const base = '/api/admin/tesoreria';
const actor: AuthUser = { idUsuario: 951, idPersona: 952, usuario: 'admin.sintetico', estado: 'ACTIVO',
  roles: ['ADMIN_XPAY'], token: 'synthetic-session-treasury', requiereCambioClave: false };
const cuenta = { cuenta: { saldoDisponible: 900000, saldoPendiente: 10000, currency: 'COP',
  consultadoEnUtc: '2026-01-02T12:00:00Z', estado: 'ACTIVE' }, disponibleParaGastos: null, estado: 'CONCILIACION_PENDIENTE' };
const presupuesto = { idCuentaOperativa: 901, version: 0, topeSolicitado: 0, fondosAsignados: 0, reservasBrutasActivas: 0, netoLiquidado: 0, retencionesPendientes: 0, disponiblePresupuesto: 0, moneda: 'COP', modo: 'DECLARACION_ADMINISTRADOR', asignacionHabilitada: false, motivoBloqueo: 'COBERTURA_PENDIENTE' };
const calculo: TesoreriaCalculo = { moneda: 'COP', lineas: [{ concepto: 'Servicio sintético', base: 100000,
  impuestos: 19000, retenciones: 4000, bruto: 119000, neto: 115000 }], totalBase: 100000,
  totalImpuestos: 19000, totalRetenciones: 4000, netoProveedor: 115000, reservaBruta: 119000 };
const respuesta = <T,>(data: T) => ({ success: true, data });
function sesion(user: AuthUser) {
  estado.user = user;
  localStorage.setItem('xpay_user', JSON.stringify(user)); localStorage.setItem('xpay_token', user.token);
}
async function formulario() {
  const u = userEvent.setup();
  await screen.findByRole('heading', { name: 'Preparar gasto administrativo' });
  await u.type(screen.getByLabelText('Concepto 1'), 'Servicio sintético');
  await u.type(screen.getByLabelText('Base 1 (COP)'), '100000');
  await u.clear(screen.getByLabelText('Impuestos 1 (COP)')); await u.type(screen.getByLabelText('Impuestos 1 (COP)'), '19000');
  await u.clear(screen.getByLabelText('Retenciones 1 (COP)')); await u.type(screen.getByLabelText('Retenciones 1 (COP)'), '4000');
  return u;
}
function total(etiqueta: string) { return screen.getByText(etiqueta).nextElementSibling; }

beforeEach(() => {
  vi.clearAllMocks(); localStorage.clear(); sessionStorage.clear(); sesion({ ...actor, roles: [...actor.roles] });
  vi.mocked(get).mockImplementation(async ruta => {
    if (ruta === base + '/presupuesto') return respuesta(presupuesto) as never;
    if (ruta === base + '/config') return respuesta({ habilitada: true, pagosHabilitados: false }) as never;
    if (ruta === base + '/cuenta') return respuesta(cuenta) as never;
    throw new Error('Consulta inesperada en prueba: ' + ruta);
  });
  vi.mocked(post).mockResolvedValue(respuesta(calculo) as never);
});

describe('Preparación de Tesorería XPAY', () => {
  it.each([['OPERADOR_XPAY'], ['CONSULTA_CONTABLE_XPAY'], ['SUPERUSUARIO', 'CONSULTA_CONTABLE_XPAY']])(
    'el perfil %j no consulta datos ni ofrece el formulario', (...roles) => {
      sesion({ ...actor, roles }); render(<AdminTesoreriaPage />);
      expect(screen.getByRole('alert')).toHaveTextContent('No tienes acceso a esta sección.');
      expect(get).not.toHaveBeenCalled(); expect(post).not.toHaveBeenCalled();
    });
  it('permanece cerrada cuando el servidor no habilita la preparación', async () => {
    vi.mocked(get).mockResolvedValue(respuesta({ habilitada: false, pagosHabilitados: false }) as never);
    render(<AdminTesoreriaPage />);
    await screen.findByText('La preparación de gastos aún no está habilitada.');
    expect(get).toHaveBeenCalledExactlyOnceWith(base + '/config');
    expect(screen.queryByRole('button', { name: 'Calcular gasto' })).not.toBeInTheDocument();
  });
  it('una configuración sin indicador de pagos válido no abre la página', async () => {
    vi.mocked(get).mockResolvedValue(respuesta({ habilitada: true, pagosHabilitados: 'true' }) as never);
    render(<AdminTesoreriaPage />);
    await screen.findByRole('alert');
    expect(get).toHaveBeenCalledTimes(1); expect(post).not.toHaveBeenCalled();
    expect(screen.queryByRole('button', { name: 'Calcular gasto' })).not.toBeInTheDocument();
  });
  it('una configuración tardía de otra sesión no habilita el formulario vigente', async () => {
    let resolver!: (valor: unknown) => void;
    vi.mocked(get).mockImplementationOnce(() => new Promise(resolve => { resolver = resolve; }) as never)
      .mockRejectedValue(new Error('Configuración no disponible'));
    const vista = render(<AdminTesoreriaPage />);
    sesion({ ...actor, idUsuario: 954, token: 'synthetic-next-session' }); vista.rerender(<AdminTesoreriaPage />);
    await screen.findByRole('alert');
    await act(async () => resolver(respuesta({ habilitada: true, pagosHabilitados: false })));
    expect(screen.queryByRole('button', { name: 'Calcular gasto' })).not.toBeInTheDocument();
    expect(get).toHaveBeenCalledTimes(2);
  });
  it('distingue saldo bancario de fondos para gastos sin ofrecer pagos ni PIN', async () => {
    render(<AdminTesoreriaPage />);
    await screen.findByText('ACTIVE');
    expect(total('Saldo disponible en banco')).toHaveTextContent('$ 900.000 COP');
    expect(total('Saldo pendiente en banco')).toHaveTextContent('$ 10.000 COP');
    expect(screen.getByText('Saldo bancario informativo')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: /enviar|pagar|confirmar pago/i })).not.toBeInTheDocument();
    expect(screen.queryByLabelText(/PIN/i)).not.toBeInTheDocument(); expect(post).not.toHaveBeenCalled();
  });
  it('un saldo desconocido permanece sin informar y nunca aparece como cero', async () => {
    vi.mocked(get).mockImplementation(async ruta => ruta.endsWith('/presupuesto') ? respuesta(presupuesto) as never : respuesta(ruta.endsWith('/config')
      ? { habilitada: true, pagosHabilitados: false }
      : { ...cuenta, cuenta: { ...cuenta.cuenta, saldoDisponible: null, saldoPendiente: null } }) as never);
    render(<AdminTesoreriaPage />); await screen.findByText('ACTIVE');
    expect(total('Saldo disponible en banco')).toHaveTextContent('No informado');
    expect(total('Saldo pendiente en banco')).toHaveTextContent('No informado');
  });
  it('un fallo bancario conserva el estado pendiente y permite reconsultar sin datos inventados', async () => {
    vi.mocked(get).mockImplementation(async ruta => {
    if (ruta === base + '/presupuesto') return respuesta(presupuesto) as never;
      if (ruta.endsWith('/config')) return respuesta({ habilitada: true, pagosHabilitados: false }) as never;
      throw new Error('Banco no disponible en prueba');
    });
    render(<AdminTesoreriaPage />); await screen.findByText('Banco no disponible en prueba');
    expect(screen.getByText('Saldo bancario informativo')).toBeInTheDocument();
    expect(screen.queryByText('Saldo disponible en banco')).not.toBeInTheDocument();
    vi.mocked(get).mockResolvedValue(respuesta(cuenta) as never);
    await userEvent.click(screen.getByRole('button', { name: 'Actualizar consulta' }));
    await screen.findByText('ACTIVE'); expect(post).not.toHaveBeenCalled();
  });
  it('no presenta importes bancarios cuando la moneda o la disponibilidad de gastos son contradictorias', async () => {
    vi.mocked(get).mockImplementation(async ruta => ruta.endsWith('/presupuesto') ? respuesta(presupuesto) as never : respuesta(ruta.endsWith('/config')
      ? { habilitada: true, pagosHabilitados: false }
      : { ...cuenta, cuenta: { ...cuenta.cuenta, currency: 'USD' }, disponibleParaGastos: 900000 }) as never);
    render(<AdminTesoreriaPage />);
    expect(await screen.findByRole('alert')).toHaveTextContent('No pudimos confirmar la información bancaria.');
    expect(screen.queryByText('Saldo disponible en banco')).not.toBeInTheDocument();
    expect(screen.getByText('Saldo bancario informativo')).toBeInTheDocument();
  });
  it('envía sólo los conceptos al cálculo y distingue neto, retenciones y reserva bruta', async () => {
    render(<AdminTesoreriaPage />); const u = await formulario();
    await u.click(screen.getByRole('button', { name: 'Calcular gasto' }));
    await screen.findByRole('heading', { name: 'Cálculo del gasto' });
    expect(post).toHaveBeenCalledExactlyOnceWith(base + '/calcular', { lineas: [{ concepto: 'Servicio sintético',
      base: 100000, impuestos: 19000, retenciones: 4000 }] }, { Authorization: 'Bearer synthetic-session-treasury' });
    expect(total('Neto al proveedor')).toHaveTextContent('$ 115.000 COP');
    expect(total('Total retenciones')).toHaveTextContent('$ 4.000 COP');
    expect(total('Reserva bruta requerida')).toHaveTextContent('$ 119.000 COP');
  });
  it('admite varios conceptos, decimales con coma y campos tributarios en cero', async () => {
    const dos: TesoreriaCalculo = { moneda: 'COP', lineas: [
      { concepto: 'A', base: 100.25, impuestos: 0, retenciones: 0, bruto: 100.25, neto: 100.25 },
      { concepto: 'B', base: 200, impuestos: 38, retenciones: 8, bruto: 238, neto: 230 }],
    totalBase: 300.25, totalImpuestos: 38, totalRetenciones: 8, netoProveedor: 330.25, reservaBruta: 338.25 };
    vi.mocked(post).mockResolvedValue(respuesta(dos) as never);
    render(<AdminTesoreriaPage />); await screen.findByRole('button', { name: 'Agregar concepto' });
    const u = userEvent.setup(); await u.type(screen.getByLabelText('Concepto 1'), 'A');
    await u.type(screen.getByLabelText('Base 1 (COP)'), '100,25');
    await u.click(screen.getByRole('button', { name: 'Agregar concepto' }));
    await u.type(screen.getByLabelText('Concepto 2'), 'B'); await u.type(screen.getByLabelText('Base 2 (COP)'), '200');
    await u.clear(screen.getByLabelText('Impuestos 2 (COP)')); await u.type(screen.getByLabelText('Impuestos 2 (COP)'), '38');
    await u.clear(screen.getByLabelText('Retenciones 2 (COP)')); await u.type(screen.getByLabelText('Retenciones 2 (COP)'), '8');
    await u.click(screen.getByRole('button', { name: 'Calcular gasto' })); await screen.findByRole('heading', { name: 'Cálculo del gasto' });
    expect(post).toHaveBeenCalledWith(base + '/calcular', { lineas: dos.lineas.map(({ bruto, neto, ...linea }) => linea) }, expect.any(Object));
    expect(total('Neto al proveedor')).toHaveTextContent('$ 330,25 COP');
  });
  it('rechaza campos vacíos, negativos, precisión extra y retenciones excesivas antes de consultar', async () => {
    render(<AdminTesoreriaPage />); const u = await formulario();
    for (const valor of ['', '-1', '1.001', '1e3', '1000000000000']) {
      await u.clear(screen.getByLabelText('Base 1 (COP)')); if (valor) await u.type(screen.getByLabelText('Base 1 (COP)'), valor);
      await u.click(screen.getByRole('button', { name: 'Calcular gasto' }));
      expect(await screen.findByRole('alert')).toBeInTheDocument(); expect(post).not.toHaveBeenCalled();
    }
    await u.clear(screen.getByLabelText('Base 1 (COP)')); await u.type(screen.getByLabelText('Base 1 (COP)'), '1');
    await u.clear(screen.getByLabelText('Retenciones 1 (COP)')); await u.type(screen.getByLabelText('Retenciones 1 (COP)'), '20000');
    await u.click(screen.getByRole('button', { name: 'Calcular gasto' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Las retenciones de cada concepto no pueden superar su base más impuestos.');
    expect(post).not.toHaveBeenCalled();
  });
  it('borra el cálculo al editar, agregar o quitar conceptos', async () => {
    render(<AdminTesoreriaPage />); const u = await formulario();
    await u.click(screen.getByRole('button', { name: 'Calcular gasto' })); await screen.findByRole('heading', { name: 'Cálculo del gasto' });
    await u.type(screen.getByLabelText('Concepto 1'), ' actualizado');
    expect(screen.queryByRole('heading', { name: 'Cálculo del gasto' })).not.toBeInTheDocument();
    await u.click(screen.getByRole('button', { name: 'Agregar concepto' }));
    expect(screen.getByLabelText('Concepto 2')).toBeInTheDocument();
    await u.click(screen.getByRole('button', { name: 'Quitar concepto 2' }));
    expect(screen.queryByLabelText('Concepto 2')).not.toBeInTheDocument();
    expect(post).toHaveBeenCalledTimes(1);
  });
  it('descarta un cálculo que responde después de editar y permite consultar el formulario actual', async () => {
    let resolver!: (valor: unknown) => void;
    vi.mocked(post).mockImplementationOnce(() => new Promise(resolve => { resolver = resolve; }) as never);
    render(<AdminTesoreriaPage />); const u = await formulario();
    await u.click(screen.getByRole('button', { name: 'Calcular gasto' }));
    await u.type(screen.getByLabelText('Concepto 1'), ' actual');
    await act(async () => resolver(respuesta(calculo)));
    expect(screen.queryByRole('heading', { name: 'Cálculo del gasto' })).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Calcular gasto' })).toBeEnabled();
  });
  it('un cambio de sesión borra el formulario y no muestra respuestas del administrador anterior', async () => {
    let resolver!: (valor: unknown) => void;
    vi.mocked(post).mockImplementationOnce(() => new Promise(resolve => { resolver = resolve; }) as never);
    const vista = render(<AdminTesoreriaPage />); const u = await formulario();
    await u.click(screen.getByRole('button', { name: 'Calcular gasto' }));
    sesion({ ...actor, idUsuario: 953, token: 'synthetic-other-session' }); vista.rerender(<AdminTesoreriaPage />);
    await screen.findByLabelText('Concepto 1'); await act(async () => resolver(respuesta(calculo)));
    expect(screen.getByLabelText('Concepto 1')).toHaveValue('');
    expect(screen.queryByRole('heading', { name: 'Cálculo del gasto' })).not.toBeInTheDocument();
  });
  it('no consulta el cálculo con un token cambiado fuera del contexto de sesión', async () => {
    render(<AdminTesoreriaPage />); const u = await formulario(); localStorage.setItem('xpay_token', 'synthetic-invalidated');
    await u.click(screen.getByRole('button', { name: 'Calcular gasto' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('Tu sesión cambió.'); expect(post).not.toHaveBeenCalled();
  });
  it('rechaza cálculos inconsistentes o rechazados por el servidor sin presentar éxito', async () => {
    vi.mocked(post).mockResolvedValue(respuesta({ ...calculo, reservaBruta: 115000 }) as never);
    render(<AdminTesoreriaPage />); const u = await formulario();
    await u.click(screen.getByRole('button', { name: 'Calcular gasto' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('totales inconsistentes');
    expect(screen.queryByRole('heading', { name: 'Cálculo del gasto' })).not.toBeInTheDocument();
    vi.mocked(post).mockResolvedValue({ success: false, data: calculo } as never);
    await u.click(screen.getByRole('button', { name: 'Calcular gasto' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('No pudimos confirmar la respuesta');
  });
  it('la ruta real muestra el enlace sólo después de la habilitación del servidor', async () => {
    window.history.replaceState({}, '', '/admin/tesoreria'); render(<App />);
    expect(await screen.findByRole('link', { name: 'Tesorería' })).toHaveAttribute('href', '/admin/tesoreria');
    await screen.findByRole('heading', { name: 'Preparar gasto administrativo' });
    expect(screen.queryByRole('button', { name: /enviar|pagar/i })).not.toBeInTheDocument();
  });
  it('la ruta contable no muestra Tesorería ni hace consultas a su API', async () => {
    sesion({ ...actor, roles: ['SUPERUSUARIO', 'CONSULTA_CONTABLE_XPAY'] });
    vi.mocked(get).mockResolvedValue(respuesta({ items: [], total: 0, page: 1, pageSize: 20 }) as never);
    window.history.replaceState({}, '', '/admin/tesoreria'); render(<App />);
    await screen.findByRole('heading', { name: 'Transacciones ledger' });
    expect(screen.queryByRole('link', { name: 'Tesorería' })).not.toBeInTheDocument();
    expect(vi.mocked(get).mock.calls.some(([ruta]) => ruta.startsWith(base))).toBe(false);
  });
});

describe('Validación de los conceptos', () => {
  it('limita las líneas y no redondea decimales silenciosamente', () => {
    const linea = { concepto: 'Concepto sintético', base: '1', impuestos: '0', retenciones: '0' };
    expect(() => prepararLineasTesoreria([])).toThrow('entre 1 y 100');
    expect(() => prepararLineasTesoreria(Array.from({ length: 101 }, () => linea))).toThrow('entre 1 y 100');
    expect(() => prepararLineasTesoreria([{ ...linea, base: '1.005' }])).toThrow();
    expect(() => prepararLineasTesoreria([{ ...linea, concepto: '\nConcepto' }])).not.toThrow();
    expect(() => prepararLineasTesoreria([{ ...linea, concepto: 'Concepto\ninterno' }])).toThrow();
    expect(() => prepararLineasTesoreria([{ ...linea, retenciones: '1' }])).toThrow('neto al proveedor');
  });
});
