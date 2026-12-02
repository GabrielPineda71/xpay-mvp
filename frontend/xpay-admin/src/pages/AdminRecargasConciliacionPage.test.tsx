import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { get, post, HttpUncertainError } from '../api/client.ts';
import { AdminRecargasConciliacionPage, type CasoRecarga } from './AdminRecargasConciliacionPage.tsx';

const estado = vi.hoisted(() => ({ user: { idUsuario: 91, idPersona: 92, usuario: 'admin.sintetico',
  token: 'synthetic-local-only', roles: ['SUPERUSUARIO'] } }));
vi.mock('../auth/AuthContext.tsx', () => ({ useAuth: () => ({ user: estado.user }) }));
vi.mock('../api/client.ts', async () => {
  const real = await vi.importActual<typeof import('../api/client.ts')>('../api/client.ts');
  return { ...real, get: vi.fn(), post: vi.fn() };
});
const base = '/api/admin/recargas-breb/conciliacion';
const pendiente: CasoRecarga = { idCaso: 1, pagoEnmascarado: '***0001', fecha: '2026-12-02T12:00:00Z',
  valor: 5000, moneda: 'COP', estado: 'PENDIENTE', motivo: 'Falta identificar a la persona que recargó.',
  fuente: 'CONSULTA_PASSPORT', referenciaQr: null, ultimaConsulta: '2026-12-02T12:00:00Z',
  huellaRevision: 'a'.repeat(64), puedeAsignar: true, idUsuarioDestino: null, usuarioDestino: null, idRecarga: null };
const aplicada: CasoRecarga = { ...pendiente, estado: 'APLICADA', puedeAsignar: false,
  idUsuarioDestino: 101, usuarioDestino: 'persona.sintetica', idRecarga: 77, motivo: 'Abono confirmado.' };
let caso = pendiente;
function panel(initial = '/') { return render(<MemoryRouter initialEntries={[initial]}><AdminRecargasConciliacionPage /></MemoryRouter>); }
beforeEach(() => {
  vi.clearAllMocks(); caso = { ...pendiente };
  estado.user = { idUsuario: 91, idPersona: 92, usuario: 'admin.sintetico', token: 'synthetic-local-only', roles: ['SUPERUSUARIO'] };
  localStorage.clear(); localStorage.setItem('xpay_user', JSON.stringify(estado.user)); localStorage.setItem('xpay_token', estado.user.token);
  vi.mocked(get).mockImplementation(async ruta => {
    if (ruta.startsWith(`${base}?`)) return { success: true, data: { items: caso.estado === 'APLICADA' ? [] : [caso], total: caso.estado === 'APLICADA' ? 0 : 1, pagina: 1, tamanio: 20 } } as never;
    if (ruta.startsWith(`${base}/destinatarios?`)) return { success: true, data: [{ idUsuario: 101,
      usuario: 'persona.sintetica', nombreCompleto: 'Persona de prueba', documentoEnmascarado: '***0101' }] } as never;
    if (ruta === `${base}/1`) return { success: true, data: { ...caso } } as never;
    throw new Error(`GET inesperado: ${ruta}`);
  });
});
async function preparar() {
  const u = userEvent.setup(); panel();
  await u.click(await screen.findByRole('button', { name: 'Revisar recarga #1' }));
  await u.click(await screen.findByRole('button', { name: 'Revisar asignación' }));
  await u.type(screen.getByLabelText('Buscar usuario, nombre o documento'), 'persona');
  await u.click(screen.getByRole('button', { name: 'Buscar persona' }));
  await u.click(await screen.findByRole('radio', { name: /Persona de prueba/ }));
  await u.type(screen.getByLabelText('Referencia del soporte bancario o de la revisión'), 'Caso bancario sintético 001');
  await u.click(screen.getByRole('checkbox', { name: /Confirmé con el soporte/ }));
  return u;
}
describe('Conciliación manual de recargas', () => {
  it('un operador sin permiso no consulta datos ni puede asignar dinero', () => {
    estado.user = { ...estado.user, roles: ['OPERADOR_XPAY'] }; panel();
    expect(screen.getByText('No tienes acceso a esta sección.')).toBeInTheDocument();
    expect(get).not.toHaveBeenCalled(); expect(post).not.toHaveBeenCalled();
  });
  it('no permite confirmar sin destinatario, soporte y aceptación del administrador', async () => {
    const u = userEvent.setup(); panel();
    await u.click(await screen.findByRole('button', { name: 'Revisar recarga #1' }));
    await u.click(await screen.findByRole('button', { name: 'Revisar asignación' }));
    expect(screen.getByRole('button', { name: 'Confirmar abono a Wallet' })).toBeDisabled();
    expect(post).not.toHaveBeenCalled();
  });
  it('confirma una sola vez el destinatario y el soporte para el caso revisado', async () => {
    vi.mocked(post).mockImplementation(async () => { caso = { ...aplicada }; return { success: true, data: caso } as never; });
    const u = await preparar(); await u.click(screen.getByRole('button', { name: 'Confirmar abono a Wallet' }));
    await screen.findByText(/Abono registrado en la cuenta persona.sintetica/);
    expect(post).toHaveBeenCalledTimes(1);
    expect(post).toHaveBeenCalledWith(`${base}/1/asignar`, {
      idUsuarioDestino: 101, referenciaSoporte: 'Caso bancario sintético 001', huellaRevision: pendiente.huellaRevision,
      confirmaTitularidad: true,
    }, { Authorization: 'Bearer synthetic-local-only' }, 60_000);
  });
  it('si se pierde la respuesta después del abono recupera por GET y no repite el POST', async () => {
    vi.mocked(post).mockImplementation(async () => { caso = { ...aplicada }; throw new HttpUncertainError('Respuesta perdida sintética'); });
    const u = await preparar(); await u.click(screen.getByRole('button', { name: 'Confirmar abono a Wallet' }));
    await screen.findByText(/Se recuperó el resultado sin repetirlo/);
    expect(post).toHaveBeenCalledTimes(1);
    expect(get).toHaveBeenCalledWith(`${base}/1`);
  });
  it('si también falla la consulta conserva el caso pendiente y bloquea otra confirmación', async () => {
    vi.mocked(post).mockRejectedValue(new HttpUncertainError('Respuesta perdida sintética'));
    const u = await preparar();
    vi.mocked(get).mockRejectedValue(new Error('Corte sintético'));
    await u.click(screen.getByRole('button', { name: 'Confirmar abono a Wallet' }));
    await screen.findByText(/El resultado sigue pendiente/);
    expect(screen.getByRole('button', { name: 'Confirmar abono a Wallet' })).toBeDisabled();
    expect(post).toHaveBeenCalledTimes(1);
  });
  it('recupera un caso confirmado después de recargar la misma URL', async () => {
    caso = { ...aplicada }; panel('/?caso=1');
    await screen.findByText(/Abono registrado en la cuenta persona.sintetica/);
    expect(screen.queryByRole('button', { name: 'Revisar asignación' })).not.toBeInTheDocument();
    expect(post).not.toHaveBeenCalled();
  });
  it('un cambio de sesión impide enviar con el formulario de otro administrador', async () => {
    const u = await preparar();
    localStorage.setItem('xpay_token', 'another-synthetic-session');
    await u.click(screen.getByRole('button', { name: 'Confirmar abono a Wallet' }));
    await waitFor(() => expect(screen.getByRole('button', { name: 'Confirmar abono a Wallet' })).toBeDisabled());
    expect(post).not.toHaveBeenCalled();
  });
  it('un pago con datos contradictorios no ofrece la asignación manual', async () => {
    caso = { ...pendiente, estado: 'REQUIERE_REVISION', puedeAsignar: false };
    const u = userEvent.setup(); panel();
    await u.click(await screen.findByRole('button', { name: 'Revisar recarga #1' }));
    expect(screen.queryByRole('button', { name: 'Revisar asignación' })).not.toBeInTheDocument();
    expect(post).not.toHaveBeenCalled();
  });
});
