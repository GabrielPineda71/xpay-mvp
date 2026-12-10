import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { MiCarteraOrdinariaPage } from './MiCarteraOrdinariaPage.tsx';
import { ApiError } from '../api/client.ts';

const mockGet = vi.fn(); const mockPost = vi.fn();
vi.mock('../api/client.ts', async () => ({ ...await vi.importActual<typeof import('../api/client.ts')>('../api/client.ts'),
  get: (...a: unknown[]) => mockGet(...a), post: (...a: unknown[]) => mockPost(...a) }));
let estado: string; let errorCupo: ApiError | null;
const actor = { idUsuario: 31, idPersona: 41, token: 'sesion-sintetica-productos' };
beforeEach(() => {
  localStorage.clear(); sessionStorage.clear();
  localStorage.setItem('xpay_user', JSON.stringify(actor)); localStorage.setItem('xpay_token', actor.token);
  estado = 'ACTIVO'; errorCupo = null; mockGet.mockReset(); mockPost.mockReset();
  mockGet.mockImplementation((url: string) => {
    if (url.endsWith('/mi-cupo')) return errorCupo ? Promise.reject(errorCupo) : Promise.resolve({ idCupo: 1, idWallet: 2,
      cupoAprobado: 500000, cupoUsado: 0, cupoDisponible: 500000, estado, fechaVencimiento: null });
    if (url.endsWith('/mis-creditos')) return Promise.resolve([]);
    if (url.startsWith('/api/reportes/wallet/')) return Promise.resolve({ data: { saldoDisponible: 0 } });
    if (url.endsWith('/disponibilidad')) return Promise.resolve({ disponible: true, habilitado: true,
      requierePrimerApellido: false, estado: 'DISPONIBLE', mensaje: 'Disponible.' });
    if (url.endsWith('/mi-solicitud-actual')) return Promise.resolve({ solicitud: null });
    return Promise.reject(new Error('Lectura sintética fuera de alcance.'));
  });
});
const mostrar = () => render(<MemoryRouter><MiCarteraOrdinariaPage /></MemoryRouter>);

describe('Productos y uso del cupo existente', () => {
  it.each(['ACTIVO', 'INACTIVO', 'SUSPENDIDO', 'CANCELADO', 'VENCIDO'])('cupo %s no ofrece una solicitud nueva', async value => {
    estado = value; mostrar();
    expect(await screen.findByRole('region', { name: 'Resumen del cupo' })).toHaveTextContent(value);
    await screen.findByText('Tu cupo ya está registrado. Consulta su estado en esta pantalla.');
    expect(screen.queryByRole('button', { name: 'Solicitar mi cupo' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Reintentar solicitud' })).not.toBeInTheDocument();
    expect(mockPost).not.toHaveBeenCalled();
  });
  it('cupo activo muestra formas de uso y el simulador sólo se abre por elección', async () => {
    mostrar();
    expect(await screen.findByRole('button', { name: 'Desembolsar a mi Wallet' })).toBeEnabled();
    expect(screen.getByRole('link', { name: 'Comprar con QR' })).toHaveAttribute('href', '/mi-wallet?tab=pagar');
    expect(screen.queryByLabelText('Monto (COP)')).not.toBeInTheDocument();
    await userEvent.setup().click(screen.getByRole('button', { name: 'Simular un crédito' }));
    expect(screen.getByLabelText('Monto (COP)')).toBeInTheDocument();
    expect(mockPost).not.toHaveBeenCalled();
  });
  it('un error al leer el cupo no equivale a ausencia ni habilita solicitudes', async () => {
    errorCupo = new ApiError('Error sintético de lectura', 503); mostrar();
    await screen.findByRole('button', { name: 'Actualizar estado del cupo' });
    expect(screen.queryByRole('button', { name: 'Solicitar mi cupo' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Desembolsar a mi Wallet' })).not.toBeInTheDocument();
    expect(mockPost).not.toHaveBeenCalled();
  });
  it('sólo una ausencia 404 confirmada permite solicitar', async () => {
    errorCupo = new ApiError('No existe cupo', 404); mostrar();
    expect(await screen.findByRole('button', { name: 'Solicitar mi cupo' })).toBeEnabled();
    expect(mockPost).not.toHaveBeenCalled();
  });
});
