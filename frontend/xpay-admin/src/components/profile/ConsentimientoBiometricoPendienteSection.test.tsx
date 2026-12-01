import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { HttpUncertainError } from '../../api/client.ts';
import { ConsentimientoBiometricoPendienteSection } from './ConsentimientoBiometricoPendienteSection.tsx';

const mockGet = vi.fn();
const mockPost = vi.fn();
vi.mock('../../api/client.ts', async () => ({
  ...await vi.importActual<typeof import('../../api/client.ts')>('../../api/client.ts'),
  get: (...args: unknown[]) => mockGet(...args), post: (...args: unknown[]) => mockPost(...args),
}));
const ENDPOINT = '/api/usuarios/alta-publica/consentimiento-kyc';
const PENDIENTE = {
  documento: { version: '1.3', fecha: '2026-11-22', url: 'https://app.xpaycol.com/legal/v1.3/autorizaciones.pdf' },
  textoCasilla: 'Autorizo expresamente el tratamiento de mis datos biométricos para verificar mi identidad.',
  aceptado: false, habilitado: true,
};
const PERFIL = { emailVerificado: true, identidadVerificada: true, estadoKycActual: 'APROBADO' };
let consentimiento: typeof PENDIENTE;
beforeEach(() => {
  mockGet.mockReset(); mockPost.mockReset();
  consentimiento = structuredClone(PENDIENTE);
  mockGet.mockImplementation((url: string) => {
    if (url === ENDPOINT) return Promise.resolve({ success: true, data: consentimiento });
    if (url === '/api/usuarios/mi-perfil') return Promise.resolve({ success: true, data: PERFIL });
    return Promise.reject(new Error('No se autorizó otra lectura.'));
  });
});
const mostrar = (onActualizado = vi.fn()) => render(<MemoryRouter>
  <ConsentimientoBiometricoPendienteSection actor="11:22" onActualizado={onActualizado} />
</MemoryRouter>);

describe('Aceptación biométrica pendiente de una cuenta verificada', () => {
  it('solo lee al entrar y exige casilla explícita antes de guardar; no repite Veriff', async () => {
    const actualizado = vi.fn();
    mockPost.mockResolvedValue({ success: true, data: { ...PENDIENTE, aceptado: true } });
    mostrar(actualizado);
    const checkbox = await screen.findByRole('checkbox', { name: PENDIENTE.textoCasilla });
    expect(checkbox).not.toBeChecked();
    expect(screen.getByRole('button', { name: 'Guardar autorización' })).toBeDisabled();
    expect(mockGet.mock.calls.map(c => c[0])).toEqual([ENDPOINT, '/api/usuarios/mi-perfil']);
    expect(mockPost).not.toHaveBeenCalled();
    expect(screen.getByRole('link', { name: 'Leer autorización · 1.3' })).toHaveAttribute('href', PENDIENTE.documento.url);
    const user = userEvent.setup();
    await user.click(checkbox);
    await user.dblClick(screen.getByRole('button', { name: 'Guardar autorización' }));
    expect(await screen.findByRole('status')).toHaveTextContent('Autorización registrada.');
    expect(mockPost).toHaveBeenCalledExactlyOnceWith(ENDPOINT, { autorizaBiometria: true, versionDocumento: '1.3' });
    expect(actualizado).toHaveBeenCalledExactlyOnceWith();
    expect(screen.getByRole('link', { name: 'Ir a solicitar mi cupo' })).toHaveAttribute('href', '/mi-wallet/cartera');
  });

  it.each([
    { habilitado: false }, { aceptado: true },
  ])('oculta la sección de Perfil cuando no hay aceptación pendiente: %j', async cambio => {
    consentimiento = { ...consentimiento, ...cambio };
    const vista = mostrar();
    await waitFor(() => expect(vista.container).toBeEmptyDOMElement());
    expect(mockPost).not.toHaveBeenCalled();
  });

  it.each([
    { url: 'https://otro.example/legal/v1.3/autorizaciones.pdf' },
    { url: 'http://app.xpaycol.com/legal/v1.3/autorizaciones.pdf' },
    { url: 'https://app.xpaycol.com/legal/v1.3/autorizaciones.pdf?otro=1' },
    { version: 'version-no-aprobada' },
  ])('un documento no oficial bloquea la aceptación: %j', async documento => {
    consentimiento = { ...consentimiento, documento: { ...consentimiento.documento, ...documento } };
    mostrar();
    expect(await screen.findByRole('alert')).toHaveTextContent('No pudimos consultar');
    expect(screen.queryByRole('checkbox')).not.toBeInTheDocument();
    expect(screen.queryByRole('link')).not.toBeInTheDocument();
    expect(mockPost).not.toHaveBeenCalled();
  });

  it('no permite aceptar con el perfil sin verificar, aunque el estado aislado diga habilitado', async () => {
    mockGet.mockImplementation((url: string) => Promise.resolve({ success: true,
      data: url === ENDPOINT ? consentimiento : { ...PERFIL, emailVerificado: false } }));
    mostrar();
    await screen.findByRole('alert');
    expect(screen.queryByRole('checkbox')).not.toBeInTheDocument();
    expect(mockPost).not.toHaveBeenCalled();
  });

  it('un timeout al leer exige actualización explícita y nunca envía una aceptación', async () => {
    mockGet.mockRejectedValueOnce(new Error('Timeout de lectura sintético'));
    mostrar();
    expect(await screen.findByRole('alert')).toHaveTextContent('No pudimos consultar');
    expect(screen.queryByRole('checkbox')).not.toBeInTheDocument();
    expect(mockPost).not.toHaveBeenCalled();
    await userEvent.setup().click(screen.getByRole('button', { name: 'Actualizar autorización' }));
    expect(await screen.findByRole('checkbox')).not.toBeChecked();
    expect(screen.getByRole('button', { name: 'Guardar autorización' })).toBeDisabled();
    expect(mockPost).not.toHaveBeenCalled();
  });

  it('tras timeout no reenvía ni presume aceptación; recupera por lectura y clic explícito', async () => {
    mockPost.mockRejectedValue(new HttpUncertainError('Timeout sintético'));
    const actualizado = vi.fn();
    mostrar(actualizado);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('checkbox'));
    await user.click(screen.getByRole('button', { name: 'Guardar autorización' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('No pudimos confirmar el guardado');
    expect(screen.queryByRole('checkbox')).not.toBeInTheDocument();
    expect(screen.queryByRole('link', { name: 'Ir a solicitar mi cupo' })).not.toBeInTheDocument();
    expect(actualizado).not.toHaveBeenCalled();
    expect(mockPost).toHaveBeenCalledTimes(1);
    consentimiento = { ...consentimiento, aceptado: true };
    await user.click(screen.getByRole('button', { name: 'Actualizar autorización' }));
    expect(await screen.findByRole('status')).toHaveTextContent('Autorización registrada.');
    expect(mockPost).toHaveBeenCalledTimes(1);
    expect(actualizado).toHaveBeenCalledExactlyOnceWith();
  });

  it('una respuesta con otra versión no habilita volver a solicitar', async () => {
    mockPost.mockResolvedValue({ success: true, data: { ...PENDIENTE, aceptado: true,
      documento: { version: '1.2', fecha: '2026-11-18', url: 'https://app.xpaycol.com/legal/v1.2/autorizaciones.pdf' } } });
    const actualizado = vi.fn();
    mostrar(actualizado);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('checkbox'));
    await user.click(screen.getByRole('button', { name: 'Guardar autorización' }));
    await screen.findByRole('alert');
    expect(actualizado).not.toHaveBeenCalled();
    expect(screen.queryByRole('link', { name: 'Ir a solicitar mi cupo' })).not.toBeInTheDocument();
  });

  it('una aceptación pendiente del actor anterior no actualiza al nuevo titular', async () => {
    let resolver!: (value: unknown) => void;
    mockPost.mockImplementation(() => new Promise(resolve => { resolver = resolve; }));
    const anterior = vi.fn();
    const nuevo = vi.fn();
    const vista = mostrar(anterior);
    const user = userEvent.setup();
    await user.click(await screen.findByRole('checkbox'));
    await user.click(screen.getByRole('button', { name: 'Guardar autorización' }));
    await waitFor(() => expect(mockPost).toHaveBeenCalledTimes(1));
    vista.rerender(<MemoryRouter><ConsentimientoBiometricoPendienteSection actor="33:44" onActualizado={nuevo} /></MemoryRouter>);
    expect(await screen.findByRole('checkbox')).not.toBeChecked();
    resolver({ success: true, data: { ...PENDIENTE, aceptado: true } });
    await waitFor(() => expect(screen.getByRole('button', { name: 'Guardar autorización' })).toBeDisabled());
    expect(anterior).not.toHaveBeenCalled(); expect(nuevo).not.toHaveBeenCalled();
    expect(screen.queryByText('Autorización registrada.')).not.toBeInTheDocument();
  });
});
