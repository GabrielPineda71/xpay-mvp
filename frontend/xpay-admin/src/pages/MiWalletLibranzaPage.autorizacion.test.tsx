import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MiWalletLibranzaPage } from './MiWalletLibranzaPage.tsx';
import { ApiError } from '../api/client.ts';
import { prepararIntencion } from '../utils/intencionFinanciera.ts';

const getMock = vi.fn();
const postMock = vi.fn();
const ACTOR = { idUsuario: 31, idPersona: 41, token: 'sesion-sintetica-autorizacion' };
const RUTA = '/api/libranza/cliente/anticipos';
const VERSION = 'ANTICIPO_DESCUENTO_NOMINA_20261210_V1';
const TEXTO = 'Autorizo de forma expresa e irrevocable el descuento del valor total de este anticipo del próximo pago de mi nómina o de mi liquidación si termina mi contrato antes del descuento, dentro de los límites legales aplicables.';
const CUPO = {
  idConvenio: 5, nombreEmpresa: 'Empresa sintética', idEmpleado: 8, nombresEmpleado: 'Persona sintética',
  numeroDocumento: 'DOC-SINTETICO', periodicidadPago: 'MENSUAL', anticiposActivos: [], historialAnticipos: [],
  puedeSolicitarAnticipo: true, versionAutorizacionDescuento: VERSION, textoAutorizacionDescuento: TEXTO,
  corteVigente: { diaPago: 30, periodoInicio: 1, periodoFin: 29, fechaPago: '2026-12-30', valorPagoProgramado: 1000000,
    porcentajeCupo: 30, cupoBase: 300000, cupoUsado: 0, cupoDisponible: 300000, esDiaPago: false },
};
const ANTICIPO = { idAnticipo: 17, valorSolicitado: 100000, valorNetoDesembolsado: 100000,
  valorComision: 0, valorIva: 0, valorTotalACobrar: 100000 };

vi.mock('../api/client.ts', async () => ({
  ...await vi.importActual<typeof import('../api/client.ts')>('../api/client.ts'),
  get: (...args: unknown[]) => getMock(...args), post: (...args: unknown[]) => postMock(...args),
}));

beforeEach(() => {
  localStorage.clear(); sessionStorage.clear();
  localStorage.setItem('xpay_user', JSON.stringify(ACTOR));
  localStorage.setItem('xpay_token', ACTOR.token);
  getMock.mockReset().mockResolvedValue({ success: true, data: CUPO });
  postMock.mockReset().mockResolvedValue({ success: true, data: ANTICIPO });
});

function llenar() {
  fireEvent.change(screen.getByPlaceholderText('100000'), { target: { value: '100000' } });
  fireEvent.change(screen.getByLabelText(/PIN transaccional/), { target: { value: '258014' } });
}
const check = () => screen.getByRole('checkbox', { name: TEXTO });

describe('Autorización expresa por cada Anticipo de Nómina', () => {
  it('arranca sin aceptación y el PIN completo no basta, ni siquiera con submit programático', async () => {
    render(<MiWalletLibranzaPage />); await screen.findByRole('checkbox', { name: TEXTO }); llenar();
    expect(check()).not.toBeChecked();
    expect(screen.getByRole('button', { name: 'Solicitar anticipo' })).toBeDisabled();
    fireEvent.submit(screen.getByPlaceholderText('100000').closest('form')!);
    expect(await screen.findByText('Debes autorizar el descuento de este anticipo antes de continuar.')).toBeInTheDocument();
    expect(postMock).not.toHaveBeenCalled();
    expect(Object.keys(localStorage).some(k => k.startsWith('xpay_operacion_pendiente:'))).toBe(false);
  });

  it('envía la aceptación y versión revisada, y limpia la aceptación y el PIN tras el resultado', async () => {
    render(<MiWalletLibranzaPage />); await screen.findByRole('checkbox', { name: TEXTO }); llenar();
    fireEvent.click(check());
    await waitFor(() => expect(screen.getByRole('button', { name: 'Solicitar anticipo' })).toBeEnabled());
    fireEvent.click(screen.getByRole('button', { name: 'Solicitar anticipo' }));
    expect(await screen.findByRole('status')).toHaveTextContent('Anticipo #17 confirmado');
    expect(postMock).toHaveBeenCalledExactlyOnceWith(RUTA, { valorSolicitado: 100000, pin: '258014',
      autorizaDescuentoNomina: true, versionAutorizacionDescuento: VERSION },
    expect.objectContaining({ 'Idempotency-Key': expect.any(String) }));
    expect(check()).not.toBeChecked(); expect(screen.getByLabelText(/PIN transaccional/)).toHaveValue('');
  });

  it.each(['monto', 'fecha'] as const)('cambiar %s exige revisar y aceptar de nuevo', async campo => {
    const view = render(<MiWalletLibranzaPage />); await screen.findByRole('checkbox', { name: TEXTO }); llenar();
    fireEvent.click(check()); expect(check()).toBeChecked();
    if (campo === 'monto') fireEvent.change(screen.getByPlaceholderText('100000'), { target: { value: '120000' } });
    else fireEvent.change(view.container.querySelector('input[type="date"]')!, { target: { value: '2026-12-20' } });
    expect(check()).not.toBeChecked(); expect(postMock).not.toHaveBeenCalled();
    expect(screen.getByRole('button', { name: 'Solicitar anticipo' })).toBeDisabled();
  });

  it.each(['version', 'corte'] as const)('actualizar %s invalida la aceptación del formulario abierto', async cambio => {
    render(<MiWalletLibranzaPage />); await screen.findByRole('checkbox', { name: TEXTO }); llenar();
    fireEvent.click(check()); expect(check()).toBeChecked();
    const actualizado = { success: true, data: { ...CUPO,
      ...(cambio === 'version' ? { versionAutorizacionDescuento: 'VERSION_NUEVA_SINTETICA' }
        : { corteVigente: { ...CUPO.corteVigente, fechaPago: '2027-01-30' } }) } };
    let responder!: (respuesta: typeof actualizado) => void;
    getMock.mockImplementationOnce(() => new Promise(resolve => { responder = resolve; }));
    fireEvent.click(screen.getByRole('button', { name: 'Cargar' }));
    expect(getMock).toHaveBeenCalledTimes(2);
    // El cupo anterior sigue visible mientras el segundo GET está pendiente.
    // Encontrar el mismo checkbox no significa que ya llegó la actualización.
    expect(check()).toBeChecked();
    await act(async () => { responder(actualizado); });
    await waitFor(() => {
      expect(check()).not.toBeChecked();
      expect(screen.getByRole('button', { name: 'Solicitar anticipo' })).toBeDisabled();
    });
    expect(postMock).not.toHaveBeenCalled();
  });

  it('un rechazo de PIN no conserva una autorización marcada para un envío posterior', async () => {
    postMock.mockRejectedValueOnce(new ApiError('PIN sintético incorrecto.', 400));
    render(<MiWalletLibranzaPage />); await screen.findByRole('checkbox', { name: TEXTO }); llenar(); fireEvent.click(check());
    await waitFor(() => expect(screen.getByRole('button', { name: 'Solicitar anticipo' })).toBeEnabled());
    fireEvent.click(screen.getByRole('button', { name: 'Solicitar anticipo' }));
    await screen.findByText('PIN sintético incorrecto.');
    expect(check()).not.toBeChecked(); expect(screen.getByLabelText(/PIN transaccional/)).toHaveValue('');
    expect(postMock).toHaveBeenCalledTimes(1);
  });

  it('recargar la página no recuerda el check ni el PIN', async () => {
    const view = render(<MiWalletLibranzaPage />); await screen.findByRole('checkbox', { name: TEXTO }); llenar(); fireEvent.click(check());
    expect(check()).toBeChecked(); view.unmount(); render(<MiWalletLibranzaPage />);
    expect(await screen.findByRole('checkbox', { name: TEXTO })).not.toBeChecked();
    expect(screen.getByLabelText(/PIN transaccional/)).toHaveValue(''); expect(postMock).not.toHaveBeenCalled();
  });

  it('no ofrece aceptar una autorización sin versión y texto vigentes', async () => {
    getMock.mockResolvedValue({ success: true, data: { ...CUPO, versionAutorizacionDescuento: undefined, textoAutorizacionDescuento: undefined } });
    render(<MiWalletLibranzaPage />); await screen.findByPlaceholderText('100000'); llenar();
    expect(screen.queryByRole('checkbox')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Solicitar anticipo' })).toBeDisabled();
    fireEvent.submit(screen.getByPlaceholderText('100000').closest('form')!);
    expect(await screen.findByText('Actualiza tu cupo para consultar la autorización de descuento vigente.', { selector: '[role="alert"]' })).toBeInTheDocument();
    expect(postMock).not.toHaveBeenCalled();
  });

  it('recupera por GET el recibo propio anterior sin check, PIN ni autorización nueva disponible', async () => {
    const intento = await prepararIntencion(ACTOR, RUTA, { valorSolicitado: 100000, fechaSimulada: null });
    getMock.mockImplementation((url: string) => url.endsWith(`/intentos/${intento.intencion.key}`)
      ? Promise.resolve({ success: true, data: ANTICIPO })
      : Promise.resolve({ success: true, data: { ...CUPO, versionAutorizacionDescuento: undefined, textoAutorizacionDescuento: undefined } }));
    render(<MiWalletLibranzaPage />);
    fireEvent.click(await screen.findByRole('button', { name: 'Consultar anticipo pendiente' }));
    await waitFor(() => expect(screen.getAllByRole('status').some(node => node.textContent?.includes('Anticipo #17 confirmado'))).toBe(true));
    expect(postMock).not.toHaveBeenCalled();
    expect(getMock).toHaveBeenCalledWith(`${RUTA}/intentos/${intento.intencion.key}`);
    expect(Object.keys(localStorage).some(k => k.startsWith('xpay_operacion_pendiente:'))).toBe(false);
  });
});
