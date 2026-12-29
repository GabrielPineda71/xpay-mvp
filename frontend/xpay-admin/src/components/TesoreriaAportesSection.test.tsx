import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { ApiError, HttpUncertainError, get, post } from '../api/client.ts';
import { APORTES_API, iniciarAportePendiente, leerAportePendiente, type TesoreriaAporteCaso,
  type TesoreriaAporteRecibo, type TesoreriaAporteSnapshot } from '../api/tesoreriaAportes.ts';
import type { ActorTesoreria } from '../api/tesoreria.ts';
import { TesoreriaAportesSection } from './TesoreriaAportesSection.tsx';
vi.mock('../api/client.ts', async () => ({ ...await vi.importActual<typeof import('../api/client.ts')>('../api/client.ts'), get: vi.fn(), post: vi.fn() }));
const actor: ActorTesoreria = { idUsuario: 801, idPersona: 802, token: 'synthetic-aporte-ui-session', roles: ['ADMIN_XPAY'], estado: 'ACTIVO', requiereCambioClave: false };
const soporte = 'Documento sintético de préstamo 01';
const caso: TesoreriaAporteCaso = { idCaso: 811, huellaRevision: 'b'.repeat(64), valor: 1500, moneda: 'COP', pagoEnmascarado: '***abcd',
  fecha: '2026-01-02T12:00:00Z', estado: 'PENDIENTE', motivo: 'Ingreso por revisar.', puedeRegistrar: true };
const snapshot: TesoreriaAporteSnapshot = { idCaso: caso.idCaso, huellaRevision: caso.huellaRevision, valorEsperado: caso.valor!, origen: 'PRESTAMO_SOCIOS',
  referenciaSoporte: soporte, confirmoFondosEmpresa: true };
let habilitado: boolean, receipt: TesoreriaAporteRecibo | null, pinBloqueado: boolean;
const respuesta = <T,>(data: T) => ({ success: true, data });
const posts = () => vi.mocked(post).mock.calls.filter(([ruta]) => ruta === APORTES_API + '/registrar');
const checkbox = () => screen.getByLabelText('Declaro que este ingreso pertenece a XPAY y corresponde a un préstamo de socios');
async function preparar() {
  const u = userEvent.setup();
  await u.click(screen.getByRole('button', { name: 'Consultar ingresos de empresa' }));
  await u.click(await screen.findByRole('button', { name: 'Revisar ingreso 811' }));
  await screen.findByLabelText('PIN para registrar el aporte');
  await u.type(screen.getByLabelText('Referencia del soporte del préstamo'), soporte);
  return u;
}
beforeEach(() => {
  vi.clearAllMocks(); localStorage.clear(); localStorage.setItem('xpay_user', JSON.stringify(actor)); localStorage.setItem('xpay_token', actor.token);
  habilitado = true; receipt = null; pinBloqueado = false;
  vi.mocked(get).mockImplementation(async ruta => {
    if (ruta === APORTES_API + '/casos?pagina=1&tamanio=20') return respuesta({ items: [{ ...caso, puedeRegistrar: habilitado }], total: 1, pagina: 1, tamanio: 20, registroHabilitado: habilitado }) as never;
    if (ruta === APORTES_API + '/casos/811') return respuesta({ ...caso, puedeRegistrar: habilitado }) as never;
    if (ruta.startsWith(APORTES_API + '/operaciones/')) {
      if (receipt && ruta.endsWith(receipt.idOperacion)) return respuesta(receipt) as never;
      throw new ApiError('No encontrado', 404);
    }
    if (ruta === '/api/pin/estado') return respuesta({ configurado: true, bloqueado: pinBloqueado, restablecido: false, intentosRestantes: pinBloqueado ? 0 : 4,
      longitudRequerida: 6, requiereActualizacion: false }) as never;
    throw new Error('Consulta inesperada: ' + ruta);
  });
  vi.mocked(post).mockImplementation(async (ruta, body) => {
    if (ruta !== APORTES_API + '/registrar') throw new Error('POST inesperado');
    const r = body as { idOperacion: string; referenciaSoporte: string };
    expect(leerAportePendiente(actor)?.idOperacion).toBe(r.idOperacion);
    receipt = { idAporte: 821, idOperacion: r.idOperacion, idCaso: 811, valor: 1500, moneda: 'COP', origen: 'PRESTAMO_SOCIOS',
      referenciaSoporte: r.referenciaSoporte, fechaAplicacion: '2026-01-02T12:01:00Z', estado: 'APLICADO', yaAplicado: false };
    return respuesta(receipt) as never;
  });
});
describe('Registro manual de ingresos propios', () => {
  it('no consulta ni registra automáticamente y respeta el cierre del servidor', async () => {
    habilitado = false; render(<TesoreriaAportesSection actor={actor} />); expect(get).not.toHaveBeenCalled(); expect(post).not.toHaveBeenCalled();
    await userEvent.click(screen.getByRole('button', { name: 'Consultar ingresos de empresa' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Revisar ingreso 811' }));
    await screen.findByText('Revisión del ingreso 811');
    expect(screen.getByRole('button', { name: 'Registrar aporte de empresa' })).toBeDisabled();
    expect(screen.queryByLabelText('PIN para registrar el aporte')).not.toBeInTheDocument(); expect(post).not.toHaveBeenCalled();
  });
  it('exige declaración, soporte y PIN y conserva el UUID antes del POST sin abonar ni asignar presupuesto', async () => {
    render(<TesoreriaAportesSection actor={actor} />); const u = await preparar();
    const boton = screen.getByRole('button', { name: 'Registrar aporte de empresa' }); expect(boton).toBeDisabled();
    await u.type(screen.getByLabelText('PIN para registrar el aporte'), '258014'); expect(boton).toBeDisabled();
    await u.click(checkbox()); await u.click(boton); await screen.findByText('Aporte de empresa registrado');
    expect(posts()).toHaveLength(1); const [ruta, body, headers, timeout] = posts()[0];
    expect(ruta).toBe(APORTES_API + '/registrar');
    expect(body).toEqual({ ...snapshot, idOperacion: expect.any(String), pin: '258014' });
    expect(headers).toEqual({ Authorization: 'Bearer ' + actor.token, 'Idempotency-Key': (body as { idOperacion: string }).idOperacion }); expect(timeout).toBe(45_000);
    expect(leerAportePendiente(actor)).toBeNull(); expect(screen.getByText('El presupuesto de gastos permanece separado; no se abonó una Wallet.')).toBeInTheDocument();
  });
  it('recupera una respuesta perdida al remontar sólo por GET y no vuelve a registrar', async () => {
    const original = vi.mocked(post).getMockImplementation()!;
    vi.mocked(post).mockImplementation(async (...args) => { await original(...args); throw new HttpUncertainError('Respuesta perdida'); });
    const view = render(<TesoreriaAportesSection actor={actor} />); const u = await preparar();
    await u.type(screen.getByLabelText('PIN para registrar el aporte'), '258014'); await u.click(checkbox());
    await u.click(screen.getByRole('button', { name: 'Registrar aporte de empresa' })); await screen.findByText(/Estamos confirmando el registro del aporte/);
    const p = leerAportePendiente(actor)!;
    expect(localStorage.getItem('xpay_tesoreria_aporte:v1:801:802')).not.toMatch(/258014|synthetic-aporte-ui-session|Documento/);
    view.unmount(); render(<TesoreriaAportesSection actor={actor} />); await screen.findByText('Aporte de empresa registrado');
    expect(get).toHaveBeenCalledWith(APORTES_API + '/operaciones/' + p.idOperacion); expect(posts()).toHaveLength(1); expect(leerAportePendiente(actor)).toBeNull();
  });
  it('un PIN incorrecto se corrige explícitamente con el mismo UUID y snapshot', async () => {
    const original = vi.mocked(post).getMockImplementation()!; let calls = 0;
    vi.mocked(post).mockImplementation(async (...args) => { if (++calls === 1) throw new ApiError('PIN incorrecto', 400, 'PIN_INCORRECTO'); return original(...args); });
    render(<TesoreriaAportesSection actor={actor} />); const u = await preparar();
    await u.type(screen.getByLabelText('PIN para registrar el aporte'), '258014'); await u.click(checkbox()); await u.click(screen.getByRole('button', { name: 'Registrar aporte de empresa' }));
    await screen.findByText(/El PIN fue rechazado antes del registro/); expect(posts()).toHaveLength(1);
    expect(screen.getByLabelText('PIN para registrar el aporte')).toHaveValue('');
    await u.type(screen.getByLabelText('PIN para registrar el aporte'), '369025'); await u.click(checkbox());
    await u.click(screen.getByRole('button', { name: 'Confirmar el mismo aporte con otro PIN' })); await screen.findByText('Aporte de empresa registrado');
    expect(posts()).toHaveLength(2); const first = posts()[0][1] as Record<string, unknown>, second = posts()[1][1] as Record<string, unknown>;
    expect({ ...second, pin: first.pin }).toEqual(first); expect(second.pin).toBe('369025');
  });
  it.each([new HttpUncertainError('Respuesta perdida'), new ApiError('No disponible', 400, 'DATO_NO_VALIDO'), new ApiError('Cambio de estado', 409, 'CONFLICTO')])('no concede reenvío por un fallo incierto o distinto de PIN', async failure => {
    vi.mocked(post).mockRejectedValue(failure); render(<TesoreriaAportesSection actor={actor} />); const u = await preparar();
    await u.type(screen.getByLabelText('PIN para registrar el aporte'), '258014'); await u.click(checkbox()); await u.click(screen.getByRole('button', { name: 'Registrar aporte de empresa' }));
    await screen.findByText(/Hay un registro de aporte pendiente/);
    expect(screen.queryByRole('button', { name: 'Confirmar el mismo aporte con otro PIN' })).not.toBeInTheDocument();
    await u.click(screen.getByRole('button', { name: 'Consultar resultado del aporte' })); await screen.findByText(/El registro aún no aparece confirmado/);
    expect(posts()).toHaveLength(1); expect(leerAportePendiente(actor)).not.toBeNull();
  });
  it('GET404 tras remontar conserva el registro y bloquea otra selección sin crear UUID nuevo', async () => {
    const p = await iniciarAportePendiente(actor, snapshot); render(<TesoreriaAportesSection actor={actor} />);
    await screen.findByText(/El registro aún no aparece confirmado/);
    expect(screen.getByRole('button', { name: 'Consultar ingresos de empresa' })).toBeDisabled(); expect(post).not.toHaveBeenCalled(); expect(leerAportePendiente(actor)?.idOperacion).toBe(p.idOperacion);
  });
  it.each([409, 502])('tras HTTP%s y GET404 permite sólo una confirmación manual del UUID y contenido originales', async status => {
    const original = vi.mocked(post).getMockImplementation()!; let intentos = 0;
    vi.mocked(post).mockImplementation(async (...args) => {
      if (++intentos === 1) throw new ApiError('Diagnóstico sintético original', status, status === 409 ? 'APORTE_REQUIERE_REVISION' : 'BANCO_NO_DISPONIBLE');
      return original(...args);
    });
    render(<TesoreriaAportesSection actor={actor} />); const u = await preparar();
    await u.type(screen.getByLabelText('PIN para registrar el aporte'), '258014'); await u.click(checkbox());
    await u.click(screen.getByRole('button', { name: 'Registrar aporte de empresa' }));
    const pendiente = leerAportePendiente(actor)!;
    await u.click(await screen.findByRole('button', { name: 'Consultar resultado del aporte' }));
    await screen.findByText(/El registro aún no aparece confirmado/); expect(posts()).toHaveLength(1);
    expect(screen.getByText(new RegExp('Resultado original al registrar: HTTP ' + status))).toHaveTextContent('Diagnóstico sintético original');
    await u.type(screen.getByLabelText('Referencia original del soporte del préstamo'), soporte);
    await u.click(screen.getByRole('button', { name: 'Preparar el mismo registro' }));
    await screen.findByText(/El soporte coincide con el contenido original/); expect(posts()).toHaveLength(1);
    expect(checkbox()).not.toBeChecked(); expect(screen.getByLabelText('PIN para registrar el aporte')).toHaveValue('');
    await u.click(checkbox()); await u.type(screen.getByLabelText('PIN para registrar el aporte'), '369025');
    await u.click(screen.getByRole('button', { name: 'Confirmar el mismo registro pendiente' }));
    await screen.findByText('Aporte de empresa registrado'); expect(posts()).toHaveLength(2);
    const first = posts()[0][1] as Record<string, unknown>, second = posts()[1][1] as Record<string, unknown>;
    expect({ ...second, pin: first.pin }).toEqual(first); expect(second.idOperacion).toBe(pendiente.idOperacion); expect(second.pin).toBe('369025');
    expect(receipt?.idOperacion).toBe(pendiente.idOperacion); expect(leerAportePendiente(actor)).toBeNull();
  });
  it('tras recargar exige soporte exacto y no persiste ese soporte ni el PIN para retomar', async () => {
    const p = await iniciarAportePendiente(actor, snapshot); render(<TesoreriaAportesSection actor={actor} />);
    await screen.findByRole('heading', { name: 'Retomar el mismo registro pendiente' });
    const campo = screen.getByLabelText('Referencia original del soporte del préstamo'); expect(campo).toHaveValue('');
    await userEvent.type(campo, 'Otro soporte sintético'); await userEvent.click(screen.getByRole('button', { name: 'Preparar el mismo registro' }));
    await screen.findByText(/La referencia del soporte no coincide/); expect(post).not.toHaveBeenCalled();
    expect(screen.queryByRole('button', { name: 'Confirmar el mismo registro pendiente' })).not.toBeInTheDocument();
    expect(leerAportePendiente(actor)?.idOperacion).toBe(p.idOperacion);
    expect(localStorage.getItem('xpay_tesoreria_aporte:v1:801:802')).not.toMatch(/Documento|Otro soporte|pin/i);
  });
  it('un caso o importe distinto al preparar queda bloqueado sin enviar', async () => {
    await iniciarAportePendiente(actor, snapshot); const original = vi.mocked(get).getMockImplementation()!;
    vi.mocked(get).mockImplementation(async (...args) => args[0] === APORTES_API + '/casos/811'
      ? respuesta({ ...caso, valor: 1501 }) as never : original(...args));
    render(<TesoreriaAportesSection actor={actor} />); await screen.findByRole('heading', { name: 'Retomar el mismo registro pendiente' });
    await userEvent.type(screen.getByLabelText('Referencia original del soporte del préstamo'), soporte);
    await userEvent.click(screen.getByRole('button', { name: 'Preparar el mismo registro' })); await screen.findByText(/El ingreso cambió/);
    expect(post).not.toHaveBeenCalled(); expect(leerAportePendiente(actor)).not.toBeNull();
  });
  it('prefiere un recibo que aparece después de preparar y no repite POST', async () => {
    const p = await iniciarAportePendiente(actor, snapshot); render(<TesoreriaAportesSection actor={actor} />);
    await screen.findByRole('heading', { name: 'Retomar el mismo registro pendiente' });
    await userEvent.type(screen.getByLabelText('Referencia original del soporte del préstamo'), soporte);
    await userEvent.click(screen.getByRole('button', { name: 'Preparar el mismo registro' })); await screen.findByText(/El soporte coincide/);
    await userEvent.click(checkbox()); await userEvent.type(screen.getByLabelText('PIN para registrar el aporte'), '369025');
    receipt = { idAporte: 821, idOperacion: p.idOperacion, idCaso: 811, valor: 1500, moneda: 'COP', origen: 'PRESTAMO_SOCIOS',
      referenciaSoporte: soporte, fechaAplicacion: '2026-01-02T12:01:00Z', estado: 'APLICADO', yaAplicado: true };
    await userEvent.click(screen.getByRole('button', { name: 'Confirmar el mismo registro pendiente' }));
    await screen.findByText('Aporte de empresa registrado'); expect(post).not.toHaveBeenCalled(); expect(leerAportePendiente(actor)).toBeNull();
  });
  it('un cambio de sesión mientras revisa el caso no habilita el reenvío', async () => {
    const p = await iniciarAportePendiente(actor, snapshot), original = vi.mocked(get).getMockImplementation()!;
    vi.mocked(get).mockImplementation(async (...args) => {
      if (args[0] === APORTES_API + '/casos/811') { localStorage.setItem('xpay_token', 'synthetic-changed-session'); return respuesta(caso) as never; }
      return original(...args);
    });
    render(<TesoreriaAportesSection actor={actor} />); await screen.findByRole('heading', { name: 'Retomar el mismo registro pendiente' });
    await userEvent.type(screen.getByLabelText('Referencia original del soporte del préstamo'), soporte);
    await userEvent.click(screen.getByRole('button', { name: 'Preparar el mismo registro' })); await screen.findByText(/Tu sesión cambió/);
    expect(post).not.toHaveBeenCalled(); expect(JSON.parse(localStorage.getItem('xpay_tesoreria_aporte:v1:801:802')!).idOperacion).toBe(p.idOperacion);
  });
  it('no prepara el registro si el journal cambia durante la última consulta de PIN', async () => {
    const p = await iniciarAportePendiente(actor, snapshot), original = vi.mocked(get).getMockImplementation()!;
    const raw = JSON.stringify({ ...p, fecha: p.fecha + 1 });
    vi.mocked(get).mockImplementation(async (...args) => {
      if (args[0] === '/api/pin/estado') localStorage.setItem('xpay_tesoreria_aporte:v1:801:802', raw);
      return original(...args);
    });
    render(<TesoreriaAportesSection actor={actor} />); await screen.findByRole('heading', { name: 'Retomar el mismo registro pendiente' });
    await userEvent.type(screen.getByLabelText('Referencia original del soporte del préstamo'), soporte);
    await userEvent.click(screen.getByRole('button', { name: 'Preparar el mismo registro' }));
    await screen.findByText(/El registro pendiente cambió/);
    expect(screen.queryByText(/El soporte coincide con el contenido original/)).not.toBeInTheDocument();
    expect(post).not.toHaveBeenCalled(); expect(localStorage.getItem('xpay_tesoreria_aporte:v1:801:802')).toBe(raw);
  });
  it('no envía si el journal cambia durante la consulta de PIN al confirmar el mismo registro', async () => {
    const p = await iniciarAportePendiente(actor, snapshot), original = vi.mocked(get).getMockImplementation()!;
    const raw = JSON.stringify({ ...p, fecha: p.fecha + 1 }); let consultasPin = 0;
    vi.mocked(get).mockImplementation(async (...args) => {
      if (args[0] === '/api/pin/estado' && ++consultasPin === 2) localStorage.setItem('xpay_tesoreria_aporte:v1:801:802', raw);
      return original(...args);
    });
    render(<TesoreriaAportesSection actor={actor} />); await screen.findByRole('heading', { name: 'Retomar el mismo registro pendiente' });
    await userEvent.type(screen.getByLabelText('Referencia original del soporte del préstamo'), soporte);
    await userEvent.click(screen.getByRole('button', { name: 'Preparar el mismo registro' })); await screen.findByText(/El soporte coincide/);
    await userEvent.click(checkbox()); await userEvent.type(screen.getByLabelText('PIN para registrar el aporte'), '369025');
    await userEvent.click(screen.getByRole('button', { name: 'Confirmar el mismo registro pendiente' }));
    await screen.findByText(/El registro pendiente cambió/);
    expect(post).not.toHaveBeenCalled(); expect(localStorage.getItem('xpay_tesoreria_aporte:v1:801:802')).toBe(raw);
  });
  it('conserva un journal dañado y cierra todas las altas', async () => {
    localStorage.setItem('xpay_tesoreria_aporte:v1:801:802', '{dañado'); render(<TesoreriaAportesSection actor={actor} />);
    await screen.findByText(/El registro pendiente del aporte requiere revisión/); expect(screen.getByRole('button', { name: 'Consultar ingresos de empresa' })).toBeDisabled();
    expect(localStorage.getItem('xpay_tesoreria_aporte:v1:801:802')).toBe('{dañado'); expect(post).not.toHaveBeenCalled();
  });
});
