// Synthetic identities and amounts only. All API calls are replaced locally.
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { ApiError, HttpUncertainError, get, post } from '../api/client.ts';
import type { AuthUser } from '../auth/AuthContext.tsx';
import type { TesoreriaCalculo, TesoreriaDestino, TesoreriaGasto, TesoreriaPresupuesto } from '../api/tesoreria.ts';
import { iniciarCreacionGastoTesoreria, leerPendienteGastoTesoreria, leerPendientePresupuestoTesoreria } from '../api/tesoreriaContinuidad.ts';
import { AdminTesoreriaPage } from './AdminTesoreriaPage.tsx';

const estado = vi.hoisted(() => ({ user: null as AuthUser | null }));
vi.mock('../auth/AuthContext.tsx', async () => ({ ...await vi.importActual<typeof import('../auth/AuthContext.tsx')>('../auth/AuthContext.tsx'), useAuth: () => ({ user: estado.user }) }));
vi.mock('../api/client.ts', async () => ({ ...await vi.importActual<typeof import('../api/client.ts')>('../api/client.ts'), get: vi.fn(), post: vi.fn() }));
const actor: AuthUser = { idUsuario: 801, idPersona: 802, usuario: 'administrador.synthetic', token: 'synthetic-treasury-session', estado: 'ACTIVO', roles: ['ADMIN_XPAY'], requiereCambioClave: false };
const base = '/api/admin/tesoreria', preparacionId = '11111111-1111-4111-8111-111111111111', intentoId = '22222222-2222-4222-8222-222222222222';
const calculo: TesoreriaCalculo = { moneda: 'COP', totalBase: 1000, totalImpuestos: 190, totalRetenciones: 40, netoProveedor: 1150, reservaBruta: 1190,
  lineas: [{ concepto: 'Servicio de prueba', base: 1000, impuestos: 190, retenciones: 40, bruto: 1190, neto: 1150 }] };
let presupuesto: TesoreriaPresupuesto, gasto: TesoreriaGasto | null, pagos: boolean, asignacion: boolean | undefined;
const respuesta = <T,>(data: T) => ({ success: true, data });
const postRuta = (ruta: string) => vi.mocked(post).mock.calls.filter(([r]) => r === base + ruta);
const journals = () => Object.keys(localStorage).filter(k => k.startsWith('xpay_operacion_pendiente:') || k.startsWith('xpay_tesoreria_presupuesto:'));
function destino(): TesoreriaDestino { return { idPreparacion: preparacionId, idGasto: gasto!.idGasto, versionGasto: gasto!.version, netoProveedor: gasto!.netoProveedor,
  moneda: 'COP', keyType: 'ALPHA', keyValueMasked: '@s***', titularNombreMasked: 'P*** S***', entidadFinanciera: 'Banco de prueba', cuentaMasked: '***0123', vigenteHasta: new Date(Date.now() + 240_000).toISOString() }; }
async function calcularYGuardar() {
  const u = userEvent.setup();
  await screen.findByLabelText('Concepto 1');
  await u.type(screen.getByLabelText('Concepto 1'), 'Servicio de prueba'); await u.type(screen.getByLabelText('Base 1 (COP)'), '1000');
  await u.clear(screen.getByLabelText('Impuestos 1 (COP)')); await u.type(screen.getByLabelText('Impuestos 1 (COP)'), '190');
  await u.clear(screen.getByLabelText('Retenciones 1 (COP)')); await u.type(screen.getByLabelText('Retenciones 1 (COP)'), '40');
  await u.click(screen.getByRole('button', { name: 'Calcular gasto' })); await screen.findByRole('heading', { name: 'Cálculo del gasto' });
  await u.click(screen.getByRole('button', { name: 'Guardar gasto inmutable' })); return u;
}
async function prepararPago() {
  const u = await calcularYGuardar(); await screen.findByRole('heading', { name: 'Gasto registrado' });
  await u.type(screen.getByLabelText('Llave del proveedor'), '@proveedor.synthetic');
  await u.click(screen.getByRole('button', { name: 'Validar destinatario' }));
  await screen.findByLabelText('PIN transaccional de 6 dígitos'); return u;
}
async function prepararAsignacion() {
  const u = userEvent.setup(); await screen.findByLabelText('PIN para asignar fondos');
  await u.clear(screen.getByLabelText('Tope solicitado (COP)')); await u.type(screen.getByLabelText('Tope solicitado (COP)'), '4000');
  await u.clear(screen.getByLabelText('Fondos efectivamente asignados (COP)')); await u.type(screen.getByLabelText('Fondos efectivamente asignados (COP)'), '3000');
  await u.type(screen.getByLabelText('Nota y soporte de la declaración'), 'Soporte de asignación sintético');
  return u;
}
beforeEach(() => {
  vi.clearAllMocks(); localStorage.clear(); estado.user = { ...actor, roles: [...actor.roles] };
  localStorage.setItem('xpay_user', JSON.stringify(estado.user)); localStorage.setItem('xpay_token', actor.token);
  pagos = false; asignacion = false; gasto = null;
  presupuesto = { idCuentaOperativa: 811, version: 0, topeSolicitado: 0, fondosAsignados: 0, reservasBrutasActivas: 0, netoLiquidado: 0, retencionesPendientes: 0, disponiblePresupuesto: 0,
    moneda: 'COP', modo: 'DECLARACION_ADMINISTRADOR', asignacionHabilitada: false, motivoBloqueo: 'COBERTURA_PENDIENTE' };
  vi.mocked(get).mockImplementation(async ruta => {
    if (ruta === base + '/config') return respuesta({ habilitada: true, pagosHabilitados: pagos,
      ...(asignacion === undefined ? {} : { asignacionHabilitada: asignacion }) }) as never;
    if (ruta === base + '/cuenta') return respuesta({ cuenta: { saldoDisponible: 88888, saldoPendiente: null, currency: 'COP', consultadoEnUtc: '2026-01-02T12:00:00Z', estado: 'ACTIVE' }, disponibleParaGastos: null, estado: 'CONCILIACION_PENDIENTE' }) as never;
    if (ruta === base + '/presupuesto') return respuesta(presupuesto) as never;
    if (ruta.startsWith(base + '/presupuesto/operaciones/')) return respuesta({ idOperacion: ruta.slice(ruta.lastIndexOf('/') + 1), tipo: 'PLANIFICACION', versionResultado: presupuesto.version, presupuesto }) as never;
    if (ruta === base + '/gastos') return respuesta(gasto ? [gasto] : []) as never;
    if (ruta.startsWith(base + '/gastos/operaciones/') && gasto?.intento && ruta.endsWith(gasto.intento.idOperacion)) return respuesta(gasto) as never;
    if (ruta.startsWith(base + '/gastos/')) { if (gasto && ruta.endsWith(gasto.idGasto)) return respuesta(gasto) as never; throw new ApiError('No encontrado', 404); }
    if (ruta === '/api/pin/estado') return respuesta({ configurado: true, bloqueado: false, restablecido: false, intentosRestantes: 3, longitudRequerida: 6, requiereActualizacion: false }) as never;
    throw new Error('Consulta inesperada de prueba: ' + ruta);
  });
  vi.mocked(post).mockImplementation(async (ruta, body) => {
    if (ruta === base + '/calcular') return respuesta(calculo) as never;
    if (ruta === base + '/presupuesto/planificar') {
      const r = body as { idOperacion: string; topeSolicitado: number };
      expect(leerPendientePresupuestoTesoreria(actor)?.idOperacion).toBe(r.idOperacion);
      presupuesto = { ...presupuesto, version: presupuesto.version + 1, topeSolicitado: r.topeSolicitado };
      return respuesta(presupuesto) as never;
    }
    if (ruta === base + '/presupuesto/asignar') {
      const r = body as { idOperacion: string; topeSolicitado: number; fondosAsignados: number };
      expect(leerPendientePresupuestoTesoreria(actor)?.idOperacion).toBe(r.idOperacion);
      presupuesto = { ...presupuesto, version: presupuesto.version + 1, topeSolicitado: r.topeSolicitado,
        fondosAsignados: r.fondosAsignados, disponiblePresupuesto: r.fondosAsignados };
      return respuesta(presupuesto) as never;
    }
    if (ruta === base + '/gastos') {
      const r = body as { idGasto: string };
      expect(leerPendienteGastoTesoreria(actor)?.idGasto).toBe(r.idGasto);
      gasto = { ...calculo, idGasto: r.idGasto, idCuentaOperativa: 811, version: 1, estado: 'BORRADOR', fechaCreacion: '2026-01-02T12:00:00Z', fechaActualizacion: '2026-01-02T12:00:00Z', destino: null, intento: null };
      return respuesta(gasto) as never;
    }
    if (ruta.endsWith('/destino')) return respuesta(destino()) as never;
    if (ruta.endsWith('/confirmar')) {
      const r = body as { idOperacion: string; idPreparacion: string };
      expect(leerPendienteGastoTesoreria(actor)?.intencion.key).toBe(r.idOperacion);
      gasto = { ...gasto!, version: 2, estado: 'LIQUIDADO', intento: { idIntento: intentoId, idOperacion: r.idOperacion, idGasto: gasto!.idGasto, idPreparacion: r.idPreparacion, estado: 'LIQUIDADO', netoProveedor: 1150, moneda: 'COP', paymentIdFingerprint: 'synthetic-payment-fingerprint', codigoError: null, fechaCreacion: '2026-01-02T12:00:00Z', fechaEnvioPassport: '2026-01-02T12:00:01Z', fechaFinalizacion: '2026-01-02T12:00:02Z' } };
      return respuesta(gasto) as never;
    }
    throw new Error('Escritura inesperada de prueba: ' + ruta);
  });
});

describe('Tesorería manual', () => {
  it('comienza en cero, distingue banco, plan y asignación, y guardar el tope nunca asigna fondos', async () => {
    render(<AdminTesoreriaPage />); const u = userEvent.setup();
    await screen.findByText('Modo: Declaración del administrador · Versión 0');
    expect(screen.getByLabelText('Tope solicitado (COP)')).toHaveValue('0');
    expect(screen.getByLabelText('Fondos efectivamente asignados (COP)')).toHaveValue('0');
    expect(screen.getByRole('button', { name: 'Asignar fondos declarados' })).toBeDisabled();
    expect(post).not.toHaveBeenCalled();
    await u.clear(screen.getByLabelText('Tope solicitado (COP)')); await u.type(screen.getByLabelText('Tope solicitado (COP)'), '4000');
    await u.type(screen.getByLabelText('Nota y soporte de la declaración'), 'Referencia de soporte sintética');
    await u.click(screen.getByRole('button', { name: 'Guardar tope planificado' }));
    await screen.findByText('Modo: Declaración del administrador · Versión 1');
    expect(screen.getByText('Tope planificado guardado.')).toBeInTheDocument();
    expect(screen.getByText('Guardar el tope planificado no asigna fondos.')).toBeInTheDocument();
    expect(screen.getByText(/Tope actual:/)).toHaveTextContent('Fondos asignados actuales: $ 0 COP');
    const [ruta, body, headers] = postRuta('/presupuesto/planificar')[0];
    expect(ruta).toBe(base + '/presupuesto/planificar'); expect(body).toEqual({ idOperacion: expect.any(String), versionEsperada: 0, topeSolicitado: 4000, origen: 'PRESTAMO_SOCIOS', observacion: 'Referencia de soporte sintética' });
    expect(headers).toEqual({ Authorization: 'Bearer ' + actor.token, 'Idempotency-Key': (body as { idOperacion: string }).idOperacion });
    expect(screen.getByLabelText('Fondos efectivamente asignados (COP)')).toHaveValue('0'); expect(journals()).toHaveLength(0);
    await u.click(screen.getByRole('button', { name: 'Actualizar presupuesto' }));
    await waitFor(() => expect(vi.mocked(get).mock.calls.filter(([ruta]) => ruta === base + '/presupuesto')).toHaveLength(2));
    expect(screen.queryByText('Tope planificado guardado.')).not.toBeInTheDocument();
  });
  it('recupera una respuesta perdida de planificación por GET del UUID, incluso tras recargar', async () => {
    const original = vi.mocked(post).getMockImplementation()!;
    vi.mocked(post).mockImplementation(async (...args) => { const r = await original(...args); if (args[0].endsWith('/planificar')) throw new HttpUncertainError('Respuesta perdida de prueba'); return r; });
    const v = render(<AdminTesoreriaPage />); const u = userEvent.setup(); await screen.findByLabelText('Tope solicitado (COP)');
    await u.type(screen.getByLabelText('Nota y soporte de la declaración'), 'Nota sintética que no se persiste en el navegador');
    await u.click(screen.getByRole('button', { name: 'Guardar tope planificado' }));
    await screen.findByText(/Estamos confirmando tu declaración/); const p = leerPendientePresupuestoTesoreria(actor)!;
    expect(localStorage.getItem(journals()[0])).not.toMatch(/Nota sintética|synthetic-treasury-session|pin/);
    v.unmount(); render(<AdminTesoreriaPage />); await screen.findByText('Modo: Declaración del administrador · Versión 1');
    expect(screen.getByText('Tope planificado recuperado y confirmado.')).toBeInTheDocument();
    expect(get).toHaveBeenCalledWith(base + '/presupuesto/operaciones/' + p.idOperacion); expect(postRuta('/presupuesto/planificar')).toHaveLength(1); expect(journals()).toHaveLength(0);
  });
  it('guarda un UUID durable antes de crear el gasto y presenta líneas inmutables con el pago cerrado', async () => {
    render(<AdminTesoreriaPage />); await calcularYGuardar(); await screen.findByRole('heading', { name: 'Gasto registrado' });
    expect(postRuta('/gastos')).toHaveLength(1); expect(postRuta('/gastos')[0][1]).toEqual({ idGasto: gasto!.idGasto, lineas: [{ concepto: 'Servicio de prueba', base: 1000, impuestos: 190, retenciones: 40 }] });
    expect(screen.getByRole('button', { name: 'Confirmar pago administrativo' })).toBeDisabled(); expect(screen.getByRole('button', { name: 'Validar destinatario' })).toBeDisabled();
    expect(screen.queryByLabelText(/PIN transaccional/)).not.toBeInTheDocument(); expect(journals()).toHaveLength(0);
  });
  it('recupera creación perdida sin repetir POST ni cambiar el UUID al remontar', async () => {
    const original = vi.mocked(post).getMockImplementation()!;
    vi.mocked(post).mockImplementation(async (...args) => { const r = await original(...args); if (args[0] === base + '/gastos') throw new HttpUncertainError('Respuesta perdida'); return r; });
    const v = render(<AdminTesoreriaPage />); await calcularYGuardar(); await screen.findByText(/Estamos confirmando el registro/);
    const p = leerPendienteGastoTesoreria(actor)!; expect(p.idGasto).toBe(gasto!.idGasto);
    expect(localStorage.getItem(journals()[0])).not.toMatch(/Servicio de prueba|synthetic-treasury-session|proveedor/);
    v.unmount(); render(<AdminTesoreriaPage />); await screen.findByRole('heading', { name: 'Gasto registrado' });
    expect(get).toHaveBeenCalledWith(base + '/gastos/' + p.idGasto); expect(postRuta('/gastos')).toHaveLength(1); expect(journals()).toHaveLength(0);
  });
  it('GET 404 conserva el UUID pendiente y bloquea otro registro sin reenviar', async () => {
    const p = await iniciarCreacionGastoTesoreria(actor, calculo.lineas, calculo);
    render(<AdminTesoreriaPage />); await screen.findByText(/El gasto aún no aparece registrado/);
    await userEvent.click(screen.getByRole('button', { name: 'Consultar resultado del gasto' })); await screen.findByText(/El gasto aún no aparece registrado/);
    expect(screen.getByRole('button', { name: 'Guardar gasto inmutable' })).toBeDisabled(); expect(post).not.toHaveBeenCalled(); expect(leerPendienteGastoTesoreria(actor)?.idGasto).toBe(p.idGasto);
  });
  it('permite revalidar un destinatario de un gasto PREPARADO después de recargar', async () => {
    pagos = true;
    const v = render(<AdminTesoreriaPage />); const u = await calcularYGuardar();
    await screen.findByRole('heading', { name: 'Gasto registrado' });
    gasto = { ...gasto!, estado: 'PREPARADO', destino: destino() };
    v.unmount(); render(<AdminTesoreriaPage />);
    await userEvent.click(await screen.findByRole('button', { name: 'Consultar gastos registrados' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Ver gasto' }));
    await screen.findByLabelText('Llave del proveedor');
    expect(screen.getByRole('button', { name: 'Confirmar pago administrativo' })).toBeDisabled();
    await u.type(screen.getByLabelText('Llave del proveedor'), '@proveedor.synthetic');
    await u.click(screen.getByRole('button', { name: 'Validar destinatario' }));
    await screen.findByLabelText('PIN transaccional de 6 dígitos');
    expect(postRuta('/gastos')).toHaveLength(1);
    expect(vi.mocked(post).mock.calls.some(([ruta]) => ruta.endsWith('/confirmar'))).toBe(false);
  });
  it('un journal dañado se conserva y cierra el registro de gastos', async () => {
    const key = 'xpay_operacion_pendiente:v1:801:802:' + encodeURIComponent(base + '/gastos'); localStorage.setItem(key, '{dañado');
    render(<AdminTesoreriaPage />); await screen.findByText(/No pudimos recuperar una operación pendiente/);
    expect(screen.getByRole('button', { name: 'Guardar gasto inmutable' })).toBeDisabled(); expect(localStorage.getItem(key)).toBe('{dañado'); expect(post).not.toHaveBeenCalled();
  });
  it('con habilitación del servidor exige titular y PIN actual, usa neto/version del gasto y un único UUID', async () => {
    pagos = true; render(<AdminTesoreriaPage />); const u = await prepararPago();
    expect(screen.getByText('P*** S***')).toBeInTheDocument(); expect(screen.getByText('Banco de prueba')).toBeInTheDocument(); expect(screen.getByText('***0123')).toBeInTheDocument();
    const confirmar = screen.getByRole('button', { name: 'Confirmar pago administrativo' }); expect(confirmar).toBeDisabled();
    await u.type(screen.getByLabelText('PIN transaccional de 6 dígitos'), '258014'); expect(confirmar).toBeDisabled();
    await u.click(screen.getByLabelText('Confirmo que este es el titular al que debo pagar')); expect(confirmar).toBeEnabled();
    await u.click(confirmar); await screen.findByText('LIQUIDADO');
    const llamada = vi.mocked(post).mock.calls.find(([r]) => r.endsWith('/confirmar'))!;
    expect(llamada[1]).toEqual({ idOperacion: expect.any(String), idPreparacion: preparacionId, versionEsperada: 1, pin: '258014', titularConfirmado: true });
    expect(llamada[2]).toEqual({ Authorization: 'Bearer ' + actor.token, 'Idempotency-Key': (llamada[1] as { idOperacion: string }).idOperacion });
    expect(llamada[3]).toBe(45_000); expect(journals()).toHaveLength(0);
    expect(vi.mocked(post).mock.calls.filter(([r]) => r.endsWith('/confirmar'))).toHaveLength(1);
  });
  it('un pago de resultado perdido se consulta por GET tras recargar y conserva la reserva pendiente', async () => {
    pagos = true; const original = vi.mocked(post).getMockImplementation()!;
    vi.mocked(post).mockImplementation(async (...args) => { const r = await original(...args); if (args[0].endsWith('/confirmar')) { gasto = { ...gasto!, estado: 'ENVIADO_PASSPORT', intento: { ...gasto!.intento!, estado: 'ENVIADO_PASSPORT', fechaFinalizacion: null } }; throw new HttpUncertainError('Respuesta perdida'); } return r; });
    const v = render(<AdminTesoreriaPage />); const u = await prepararPago();
    await u.type(screen.getByLabelText('PIN transaccional de 6 dígitos'), '258014'); await u.click(screen.getByLabelText('Confirmo que este es el titular al que debo pagar'));
    await u.click(screen.getByRole('button', { name: 'Confirmar pago administrativo' })); await screen.findByText(/Estamos confirmando el pago/);
    const p = leerPendienteGastoTesoreria(actor)!; expect(localStorage.getItem(journals()[0])).not.toMatch(/258014|synthetic-treasury-session|proveedor.synthetic|P\*\*\*/);
    v.unmount(); render(<AdminTesoreriaPage />); await screen.findByText('ENVIADO_PASSPORT');
    expect(get).toHaveBeenCalledWith(base + '/gastos/operaciones/' + p.intencion.key);
    expect(vi.mocked(post).mock.calls.filter(([r]) => r.endsWith('/confirmar'))).toHaveLength(1);
    expect(screen.queryByRole('button', { name: 'Confirmar pago administrativo' })).not.toBeInTheDocument(); expect(leerPendienteGastoTesoreria(actor)?.intencion.key).toBe(p.intencion.key);
  });
  it('corrige un PIN rechazado con el mismo UUID, destino y versión, sin reenvío automático', async () => {
    pagos = true; const original = vi.mocked(post).getMockImplementation()!; let confirms = 0;
    vi.mocked(post).mockImplementation(async (...args) => {
      if (args[0].endsWith('/confirmar') && ++confirms === 1) throw new ApiError('PIN incorrecto de prueba', 400, 'PIN_INCORRECTO');
      return original(...args);
    });
    render(<AdminTesoreriaPage />); const u = await prepararPago();
    await u.type(screen.getByLabelText('PIN transaccional de 6 dígitos'), '258014'); await u.click(screen.getByLabelText('Confirmo que este es el titular al que debo pagar'));
    await u.click(screen.getByRole('button', { name: 'Confirmar pago administrativo' }));
    const retry = await screen.findByRole('button', { name: 'Confirmar el mismo pago con otro PIN' });
    await waitFor(() => expect(screen.getByLabelText('PIN transaccional de 6 dígitos')).toHaveValue(''));
    expect(confirms).toBe(1); expect(retry).toBeDisabled(); expect(get).toHaveBeenCalledWith('/api/pin/estado');
    const p = leerPendienteGastoTesoreria(actor)!;
    expect(localStorage.getItem(journals()[0])).not.toMatch(/258014|PIN_INCORRECTO|proveedor.synthetic|Servicio de prueba/);
    await u.type(screen.getByLabelText('PIN transaccional de 6 dígitos'), '851204'); await u.click(screen.getByLabelText('Confirmo que este es el titular al que debo pagar'));
    await u.click(retry); await screen.findByText('LIQUIDADO');
    const calls = vi.mocked(post).mock.calls.filter(([r]) => r.endsWith('/confirmar'));
    expect(calls).toHaveLength(2);
    const [first, second] = calls.map(call => call[1] as Record<string, unknown>);
    expect({ ...first, pin: undefined }).toEqual({ ...second, pin: undefined });
    expect(second.idOperacion).toBe(p.intencion.key); expect(second.pin).toBe('851204'); expect(calls[0][2]).toEqual(calls[1][2]);
    expect(journals()).toHaveLength(0);
  });
  it.each([new ApiError('Genérico', 400), new ApiError('Otro código', 400, 'GASTO_NO_VALIDO'), new ApiError('Conflicto', 409, 'PIN_INCORRECTO'), new HttpUncertainError('Resultado incierto')])('no concede otro POST ante una denegación genérica o incierta: %s', async error => {
    pagos = true; const original = vi.mocked(post).getMockImplementation()!;
    vi.mocked(post).mockImplementation(async (...args) => { if (args[0].endsWith('/confirmar')) throw error; return original(...args); });
    render(<AdminTesoreriaPage />); const u = await prepararPago();
    await u.type(screen.getByLabelText('PIN transaccional de 6 dígitos'), '258014'); await u.click(screen.getByLabelText('Confirmo que este es el titular al que debo pagar'));
    await u.click(screen.getByRole('button', { name: 'Confirmar pago administrativo' }));
    await waitFor(() => expect(screen.getByRole('button', { name: 'Confirmar pago administrativo' })).toBeDisabled());
    expect(screen.queryByRole('button', { name: 'Confirmar el mismo pago con otro PIN' })).not.toBeInTheDocument();
    expect(vi.mocked(post).mock.calls.filter(([r]) => r.endsWith('/confirmar'))).toHaveLength(1); expect(journals()).toHaveLength(1);
  });
  it('un PIN bloqueado refresca el estado pero nunca reintenta automáticamente', async () => {
    pagos = true; const original = vi.mocked(post).getMockImplementation()!, originalGet = vi.mocked(get).getMockImplementation()!;
    let bloqueado = false;
    vi.mocked(post).mockImplementation(async (...args) => { if (args[0].endsWith('/confirmar')) { bloqueado = true; throw new ApiError('PIN bloqueado', 400, 'PIN_BLOQUEADO'); } return original(...args); });
    vi.mocked(get).mockImplementation(async ruta => ruta === '/api/pin/estado' && bloqueado ? respuesta({ configurado: true, bloqueado: true, restablecido: false, intentosRestantes: 0, longitudRequerida: 6, requiereActualizacion: false }) as never : originalGet(ruta));
    render(<AdminTesoreriaPage />); const u = await prepararPago();
    await u.type(screen.getByLabelText('PIN transaccional de 6 dígitos'), '258014'); await u.click(screen.getByLabelText('Confirmo que este es el titular al que debo pagar'));
    await u.click(screen.getByRole('button', { name: 'Confirmar pago administrativo' })); await screen.findByText('PIN bloqueado');
    expect(screen.queryByRole('button', { name: 'Confirmar el mismo pago con otro PIN' })).not.toBeInTheDocument();
    expect(vi.mocked(post).mock.calls.filter(([r]) => r.endsWith('/confirmar'))).toHaveLength(1); expect(journals()).toHaveLength(1);
  });
  it('al recargar tras un rechazo de PIN pierde el permiso en memoria y sólo consulta el mismo UUID', async () => {
    pagos = true; const original = vi.mocked(post).getMockImplementation()!;
    vi.mocked(post).mockImplementation(async (...args) => { if (args[0].endsWith('/confirmar')) throw new ApiError('PIN incorrecto', 400, 'PIN_INCORRECTO'); return original(...args); });
    const v = render(<AdminTesoreriaPage />); const u = await prepararPago();
    await u.type(screen.getByLabelText('PIN transaccional de 6 dígitos'), '258014'); await u.click(screen.getByLabelText('Confirmo que este es el titular al que debo pagar'));
    await u.click(screen.getByRole('button', { name: 'Confirmar pago administrativo' }));
    await screen.findByRole('button', { name: 'Confirmar el mismo pago con otro PIN' }); const p = leerPendienteGastoTesoreria(actor)!;
    v.unmount(); render(<AdminTesoreriaPage />); await screen.findByText(/El gasto aún no aparece registrado/);
    expect(get).toHaveBeenCalledWith(base + '/gastos/operaciones/' + p.intencion.key);
    expect(screen.queryByRole('button', { name: 'Confirmar el mismo pago con otro PIN' })).not.toBeInTheDocument();
    expect(vi.mocked(post).mock.calls.filter(([r]) => r.endsWith('/confirmar'))).toHaveLength(1); expect(leerPendienteGastoTesoreria(actor)?.intencion.key).toBe(p.intencion.key);
  });
  it('corrige el PIN de asignación conservando la declaración, sus importes y el mismo UUID', async () => {
    asignacion = true;
    presupuesto = { ...presupuesto, asignacionHabilitada: true, motivoBloqueo: null };
    const original = vi.mocked(post).getMockImplementation()!; let assignments = 0;
    vi.mocked(post).mockImplementation(async (...args) => {
      if (!args[0].endsWith('/asignar')) return original(...args);
      if (++assignments === 1) throw new ApiError('PIN de asignación incorrecto', 400, 'PIN_INCORRECTO');
      const r = args[1] as { topeSolicitado: number; fondosAsignados: number };
      presupuesto = { ...presupuesto, version: 1, topeSolicitado: r.topeSolicitado, fondosAsignados: r.fondosAsignados, disponiblePresupuesto: r.fondosAsignados };
      return respuesta(presupuesto) as never;
    });
    render(<AdminTesoreriaPage />); const u = userEvent.setup(); await screen.findByLabelText('Tope solicitado (COP)');
    await u.clear(screen.getByLabelText('Tope solicitado (COP)')); await u.type(screen.getByLabelText('Tope solicitado (COP)'), '4000');
    await u.clear(screen.getByLabelText('Fondos efectivamente asignados (COP)')); await u.type(screen.getByLabelText('Fondos efectivamente asignados (COP)'), '3000');
    await u.type(screen.getByLabelText('Nota y soporte de la declaración'), 'Soporte sintético');
    await u.type(screen.getByLabelText('PIN para asignar fondos'), '258014'); await u.click(screen.getByRole('button', { name: 'Asignar fondos declarados' }));
    const retry = await screen.findByRole('button', { name: 'Confirmar la misma asignación con otro PIN' });
    expect(assignments).toBe(1); expect(retry).toBeDisabled();
    await u.type(screen.getByLabelText('PIN para corregir la asignación'), '851204'); await u.click(retry);
    await screen.findByText('Modo: Declaración del administrador · Versión 1');
    expect(screen.getByText('Fondos asignados confirmados tras corregir el PIN.')).toBeInTheDocument();
    const calls = postRuta('/presupuesto/asignar'); expect(calls).toHaveLength(2);
    const [first, second] = calls.map(call => call[1] as Record<string, unknown>);
    expect({ ...first, pin: undefined }).toEqual({ ...second, pin: undefined }); expect(first.idOperacion).toBe(second.idOperacion);
    expect(calls[0][2]).toEqual(calls[1][2]); expect(journals()).toHaveLength(0);
  });
  it('permite asignar con PIN y cobertura mientras destinatario y pagos siguen cerrados', async () => {
    asignacion = true; presupuesto = { ...presupuesto, asignacionHabilitada: true, motivoBloqueo: null };
    render(<AdminTesoreriaPage />); const u = await prepararAsignacion();
    const asignar = screen.getByRole('button', { name: 'Asignar fondos declarados' });
    expect(asignar).toBeDisabled(); expect(post).not.toHaveBeenCalled();
    await u.type(screen.getByLabelText('PIN para asignar fondos'), '58204'); expect(asignar).toBeDisabled();
    await u.type(screen.getByLabelText('PIN para asignar fondos'), '1'); expect(asignar).toBeEnabled();
    expect(post).not.toHaveBeenCalled(); await u.click(asignar);
    await screen.findByText('Modo: Declaración del administrador · Versión 1');
    expect(postRuta('/presupuesto/asignar')).toHaveLength(1);
    expect(postRuta('/presupuesto/asignar')[0][1]).toEqual({ idOperacion: expect.any(String), versionEsperada: 0,
      topeSolicitado: 4000, fondosAsignados: 3000, origen: 'PRESTAMO_SOCIOS', observacion: 'Soporte de asignación sintético', pin: '582041' });
    expect(journals()).toHaveLength(0); expect(screen.getByLabelText('PIN para asignar fondos')).toHaveValue('');
    await calcularYGuardar(); await screen.findByRole('heading', { name: 'Gasto registrado' });
    expect(screen.getByRole('button', { name: 'Validar destinatario' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Confirmar pago administrativo' })).toBeDisabled();
    expect(screen.getByLabelText('Llave del proveedor')).toBeDisabled();
    expect(vi.mocked(post).mock.calls.some(([ruta]) => ruta.endsWith('/destino') || ruta.endsWith('/confirmar'))).toBe(false);
  });
  it.each([false, undefined])('no asigna si el indicador independiente de configuración es %s', async valor => {
    asignacion = valor; presupuesto = { ...presupuesto, asignacionHabilitada: true, motivoBloqueo: null };
    render(<AdminTesoreriaPage />); await screen.findByText('Modo: Declaración del administrador · Versión 0');
    expect(screen.getByRole('button', { name: 'Asignar fondos declarados' })).toBeDisabled();
    expect(screen.queryByLabelText('PIN para asignar fondos')).not.toBeInTheDocument(); expect(post).not.toHaveBeenCalled();
  });
  it('mantiene la asignación cerrada si la cobertura del presupuesto no está habilitada', async () => {
    asignacion = true; render(<AdminTesoreriaPage />);
    await screen.findByText('Modo: Declaración del administrador · Versión 0');
    expect(screen.getByRole('button', { name: 'Asignar fondos declarados' })).toBeDisabled();
    expect(screen.queryByLabelText('PIN para asignar fondos')).not.toBeInTheDocument(); expect(post).not.toHaveBeenCalled();
  });
  it('recupera la asignación incierta por el mismo UUID con pagos cerrados, sin otro POST ni guardar el PIN', async () => {
    asignacion = true; presupuesto = { ...presupuesto, asignacionHabilitada: true, motivoBloqueo: null };
    const original = vi.mocked(post).getMockImplementation()!, originalGet = vi.mocked(get).getMockImplementation()!;
    vi.mocked(post).mockImplementation(async (...args) => {
      const r = await original(...args); if (args[0].endsWith('/asignar')) throw new HttpUncertainError('Respuesta perdida sintética'); return r;
    });
    vi.mocked(get).mockImplementation(async ruta => ruta.startsWith(base + '/presupuesto/operaciones/')
      ? respuesta({ idOperacion: ruta.slice(ruta.lastIndexOf('/') + 1), tipo: 'ASIGNACION', versionResultado: presupuesto.version, presupuesto }) as never
      : originalGet(ruta));
    const vista = render(<AdminTesoreriaPage />); const u = await prepararAsignacion();
    await u.type(screen.getByLabelText('PIN para asignar fondos'), '582041');
    await u.click(screen.getByRole('button', { name: 'Asignar fondos declarados' }));
    await screen.findByText(/Estamos confirmando tu declaración/); const pendiente = leerPendientePresupuestoTesoreria(actor)!;
    expect(pendiente.tipo).toBe('ASIGNAR'); expect(postRuta('/presupuesto/asignar')).toHaveLength(1);
    expect(journals().map(k => localStorage.getItem(k)).join()).not.toMatch(/582041|Soporte de asignación|fondosAsignados/);
    vista.unmount(); render(<AdminTesoreriaPage />);
    await screen.findByText('Modo: Declaración del administrador · Versión 1');
    expect(get).toHaveBeenCalledWith(base + '/presupuesto/operaciones/' + pendiente.idOperacion);
    expect(postRuta('/presupuesto/asignar')).toHaveLength(1); expect(journals()).toHaveLength(0);
    expect(screen.getByText('Asignación recuperada y confirmada.')).toBeInTheDocument();
  });
  it('Enter en PIN, nota e importes no guarda y conserva el borrador completo', async () => {
    asignacion = true; presupuesto = { ...presupuesto, asignacionHabilitada: true, motivoBloqueo: null };
    render(<AdminTesoreriaPage />); const u = await prepararAsignacion();
    await u.type(screen.getByLabelText('PIN para asignar fondos'), '582041');
    for (const etiqueta of ['PIN para asignar fondos', 'Nota y soporte de la declaración', 'Tope solicitado (COP)', 'Fondos efectivamente asignados (COP)'])
      await u.type(screen.getByLabelText(etiqueta), '{Enter}');
    expect(post).not.toHaveBeenCalled(); expect(journals()).toHaveLength(0);
    expect(screen.getByLabelText('PIN para asignar fondos')).toHaveValue('582041');
    expect(screen.getByLabelText('Nota y soporte de la declaración')).toHaveValue('Soporte de asignación sintético');
    expect(screen.getByLabelText('Tope solicitado (COP)')).toHaveValue('4000');
    expect(screen.getByLabelText('Fondos efectivamente asignados (COP)')).toHaveValue('3000');
    expect(screen.getByRole('button', { name: 'Guardar tope planificado' })).toHaveAttribute('type', 'button');
    expect(screen.getByRole('button', { name: 'Asignar fondos declarados' })).toHaveAttribute('type', 'button');
  });
  it('sólo el clic explícito asigna cinco millones y conserva un acuse visible con los importes confirmados', async () => {
    asignacion = true; presupuesto = { ...presupuesto, asignacionHabilitada: true, motivoBloqueo: null };
    render(<AdminTesoreriaPage />); const u = await prepararAsignacion();
    for (const etiqueta of ['Tope solicitado (COP)', 'Fondos efectivamente asignados (COP)']) {
      await u.clear(screen.getByLabelText(etiqueta)); await u.type(screen.getByLabelText(etiqueta), '5000000');
    }
    await u.type(screen.getByLabelText('PIN para asignar fondos'), '582041');
    expect(post).not.toHaveBeenCalled();
    await u.click(screen.getByRole('button', { name: 'Asignar fondos declarados' }));
    await screen.findByText('Fondos asignados confirmados.');
    expect(postRuta('/presupuesto/asignar')).toHaveLength(1); expect(postRuta('/presupuesto/planificar')).toHaveLength(0);
    expect(postRuta('/presupuesto/asignar')[0][1]).toMatchObject({ topeSolicitado: 5000000, fondosAsignados: 5000000 });
    expect(screen.getByText(/Tope actual:/)).toHaveTextContent('Fondos asignados actuales: $ 5.000.000 COP');
    expect(screen.getByText(/Tope actual:/)).toHaveTextContent('Disponible actual: $ 5.000.000 COP');
    expect(screen.getByLabelText('PIN para asignar fondos')).toHaveValue('');
    await u.click(screen.getByRole('button', { name: 'Actualizar presupuesto' }));
    await waitFor(() => expect(vi.mocked(get).mock.calls.filter(([ruta]) => ruta === base + '/presupuesto')).toHaveLength(2));
    expect(screen.queryByText('Fondos asignados confirmados.')).not.toBeInTheDocument();
  });
  it('un aviso externo durante la creación del journal no consulta ni limpia el PIN del envío en curso', async () => {
    asignacion = true; presupuesto = { ...presupuesto, asignacionHabilitada: true, motivoBloqueo: null };
    const original = vi.mocked(post).getMockImplementation()!, originalSet = Storage.prototype.setItem;
    let terminar!: () => Promise<void>, aviso = false;
    vi.mocked(post).mockImplementation(async (...args) => args[0] === base + '/presupuesto/asignar'
      ? new Promise<never>(resolve => { terminar = async () => { resolve(await original(...args) as never); }; })
      : original(...args));
    render(<AdminTesoreriaPage />); const u = await prepararAsignacion();
    await u.type(screen.getByLabelText('PIN para asignar fondos'), '582041');
    const storage = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(function (this: Storage, key: string, value: string) {
      originalSet.call(this, key, value);
      if (!aviso && key.startsWith('xpay_tesoreria_presupuesto:')) {
        aviso = true; window.dispatchEvent(new Event('xpay:tesoreria-presupuesto'));
      }
    });
    try {
      await u.click(screen.getByRole('button', { name: 'Asignar fondos declarados' }));
      expect(aviso).toBe(true); expect(postRuta('/presupuesto/asignar')).toHaveLength(1);
      expect(screen.getByLabelText('PIN para asignar fondos')).toHaveValue('582041');
      expect(vi.mocked(get).mock.calls.some(([ruta]) => ruta.startsWith(base + '/presupuesto/operaciones/'))).toBe(false);
      await act(async () => { await terminar(); });
      await screen.findByText('Fondos asignados confirmados.'); expect(journals()).toHaveLength(0);
    } finally { storage.mockRestore(); }
  });
  it('descarta el acuse anterior si una nueva asignación rechaza el PIN y mantiene visible el error', async () => {
    asignacion = true; presupuesto = { ...presupuesto, asignacionHabilitada: true, motivoBloqueo: null };
    const original = vi.mocked(post).getMockImplementation()!;
    vi.mocked(post).mockImplementation(async (...args) => {
      if (args[0] === base + '/presupuesto/asignar') throw new ApiError('PIN de asignación incorrecto', 400, 'PIN_INCORRECTO');
      return original(...args);
    });
    render(<AdminTesoreriaPage />); let u = await prepararAsignacion();
    await u.click(screen.getByRole('button', { name: 'Guardar tope planificado' }));
    await screen.findByText('Tope planificado guardado.');
    u = await prepararAsignacion(); await u.type(screen.getByLabelText('PIN para asignar fondos'), '582041');
    await u.click(screen.getByRole('button', { name: 'Asignar fondos declarados' }));
    await screen.findByText('PIN de asignación incorrecto');
    expect(screen.queryByText('Tope planificado guardado.')).not.toBeInTheDocument();
    expect(screen.queryByText('Fondos asignados confirmados.')).not.toBeInTheDocument();
    expect(postRuta('/presupuesto/asignar')).toHaveLength(1); expect(leerPendientePresupuestoTesoreria(actor)?.tipo).toBe('ASIGNAR');
  });
  it('el rol contable no obtiene acceso de asignación aunque la configuración lo habilite', () => {
    asignacion = true; presupuesto = { ...presupuesto, asignacionHabilitada: true };
    estado.user = { ...actor, roles: ['ADMIN_XPAY', 'CONSULTA_CONTABLE_XPAY'] };
    localStorage.setItem('xpay_user', JSON.stringify(estado.user)); render(<AdminTesoreriaPage />);
    expect(screen.getByRole('alert')).toHaveTextContent('No tienes acceso a esta sección.');
    expect(get).not.toHaveBeenCalled(); expect(post).not.toHaveBeenCalled();
  });
  it('descarta destinatario vencido antes de solicitar PIN o confirmar', async () => {
    pagos = true; const original = vi.mocked(post).getMockImplementation()!;
    vi.mocked(post).mockImplementation(async (...args) => args[0].endsWith('/destino') ? respuesta({ ...destino(), vigenteHasta: new Date(Date.now() - 1).toISOString() }) as never : original(...args));
    render(<AdminTesoreriaPage />); const u = await calcularYGuardar(); await screen.findByRole('heading', { name: 'Gasto registrado' });
    await u.type(screen.getByLabelText('Llave del proveedor'), '@proveedor.synthetic'); await u.click(screen.getByRole('button', { name: 'Validar destinatario' }));
    await screen.findByText(/El servidor no confirmó un destinatario vigente/); expect(screen.queryByLabelText('PIN transaccional de 6 dígitos')).not.toBeInTheDocument(); expect(get).not.toHaveBeenCalledWith('/api/pin/estado');
  });
});
