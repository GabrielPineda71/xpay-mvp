// PIN transaccional — el anticipo exige el PIN y lo envía en el cuerpo; un
// rechazo del PIN (4xx) se muestra tal cual. get/post mockeados.
import { describe, it, expect, vi, beforeEach } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MiWalletLibranzaPage } from './MiWalletLibranzaPage.tsx';
import { ApiError } from '../api/client.ts';

const mockGet = vi.fn();
const mockPost = vi.fn();
const VERSION = 'ANTICIPO_DESCUENTO_NOMINA_20261210_V1';
const TEXTO = 'Autorizo de forma expresa e irrevocable el descuento del valor total de este anticipo del próximo pago de mi nómina o de mi liquidación si termina mi contrato antes del descuento, dentro de los límites legales aplicables.';
vi.mock('../api/client.ts', async () => {
  const actual = await vi.importActual<typeof import('../api/client.ts')>('../api/client.ts');
  return { ...actual, get: (...a: unknown[]) => mockGet(...a), post: (...a: unknown[]) => mockPost(...a) };
});

const cupo = {
  idConvenio: 5, nombreEmpresa: 'Empresa Prueba', idEmpleado: 8, nombresEmpleado: 'Ana Prueba',
  numeroDocumento: '1', periodicidadPago: 'MENSUAL', anticiposActivos: [], historialAnticipos: [],
  versionAutorizacionDescuento: VERSION, textoAutorizacionDescuento: TEXTO,
  corteVigente: {
    diaPago: 30, periodoInicio: 1, periodoFin: 30, fechaPago: '2026-11-30', valorPagoProgramado: 600000,
    porcentajeCupo: 30, cupoBase: 180000, cupoUsado: 0, cupoDisponible: 180000, fechaSimulada: '2026-11-12', esDiaPago: false,
  },
};

beforeEach(() => {
  mockGet.mockReset();
  mockPost.mockReset();
  sessionStorage.clear();
  localStorage.clear();
  localStorage.setItem('xpay_user', JSON.stringify({ idUsuario: 31, idPersona: 41, token: 'token-sintetico-nomina' }));
  localStorage.setItem('xpay_token', 'token-sintetico-nomina');
  mockGet.mockResolvedValue({ success: true, data: cupo });
});

async function llenar(pin: string) {
  const user = userEvent.setup();
  render(<MiWalletLibranzaPage />);
  await user.type(await screen.findByPlaceholderText('100000'), '100000');
  if (pin) await user.type(screen.getByLabelText('PIN transaccional (6 dígitos)'), pin);
  await user.click(screen.getByRole('checkbox', { name: TEXTO }));
  return user;
}

describe('MiWalletLibranzaPage — PIN transaccional', () => {
  it('sin PIN completo el botón queda deshabilitado y no se llama al backend', async () => {
    await llenar('258');
    expect(screen.getByRole('button', { name: 'Solicitar anticipo' })).toBeDisabled();
    expect(mockPost).not.toHaveBeenCalled();
  });

  it.each(['25801', '0258014'])('impide enviar un PIN anterior pegado en el formulario: %s', async pin => {
    const user = await llenar('');
    const campo = screen.getByLabelText('PIN transaccional (6 dígitos)');
    await user.click(campo);
    await user.paste(pin);

    expect(campo).toHaveValue(pin);
    const solicitar = screen.getByRole('button', { name: 'Solicitar anticipo' });
    expect(solicitar).toBeDisabled();
    await user.click(solicitar);
    expect(mockPost).not.toHaveBeenCalled();
  });

  it('envía el PIN en el cuerpo del anticipo', async () => {
    mockPost.mockResolvedValue({ success: true, data: { idAnticipo: 6, valorSolicitado: 100000,
      valorNetoDesembolsado: 100000, valorComision: 0, valorIva: 0, valorTotalACobrar: 100000 } });
    const user = await llenar('025801');
    await user.click(screen.getByRole('button', { name: 'Solicitar anticipo' }));

    await waitFor(() => expect(mockPost).toHaveBeenCalledWith(
      '/api/libranza/cliente/anticipos',
      { valorSolicitado: 100000, pin: '025801', autorizaDescuentoNomina: true, versionAutorizacionDescuento: VERSION },
      expect.objectContaining({ 'Idempotency-Key': expect.any(String) }),
    ));
  });

  it('PIN incorrecto: muestra el mensaje del backend y limpia el PIN', async () => {
    mockPost.mockRejectedValue(new ApiError('PIN incorrecto. Te quedan 4 intento(s).', 400));
    const user = await llenar('111124');
    await user.click(screen.getByRole('button', { name: 'Solicitar anticipo' }));

    expect(await screen.findByText('PIN incorrecto. Te quedan 4 intento(s).')).toBeInTheDocument();
    expect((screen.getByLabelText('PIN transaccional (6 dígitos)') as HTMLInputElement).value).toBe('');
  });
});
