import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { PasarelaCheckoutPage } from './PasarelaCheckoutPage.tsx';
import { ApiError } from '../api/client.ts';

const api = vi.hoisted(() => ({ consultar: vi.fn(), qr: vi.fn() }));
vi.mock('../api/pasarela.ts', async () => ({ ...await vi.importActual('../api/pasarela.ts'), consultarCheckout: api.consultar }));
vi.mock('qrcode', () => ({ default: { toDataURL: api.qr } }));
const id = '47869ea7-e6c1-4da8-9887-96644ea54016';
const inicial = { idPublico: id, comercio: 'Tienda Sintética', referenciaPedido: 'PEDIDO-1', monto: 5000, moneda: 'COP', estado: 'PENDING', venceUtc: '2099-01-01T10:00:00Z', qrData: 'QR-REAL-SINTETICO', compradorNombre: 'NO MOSTRAR PERSONA', compradorEmail: 'no-mostrar@example.invalid', idWallet: 999 };
function abrir(query = '') { return render(<MemoryRouter initialEntries={[`/pagar/${'t'.repeat(43)}${query}`]}><Routes><Route path="/pagar/:token" element={<PasarelaCheckoutPage />} /></Routes></MemoryRouter>); }
beforeEach(() => { vi.stubEnv('VITE_XPAY_ENV', 'PROD'); api.consultar.mockReset().mockResolvedValue(inicial); api.qr.mockReset().mockResolvedValue('data:image/png;base64,cXI='); });
afterEach(() => vi.unstubAllEnvs());
describe('Checkout público XPAY', () => {
  it('QA advierte antes de cargar y conserva el aviso cuando falla la consulta', async () => {
    vi.stubEnv('VITE_XPAY_ENV', 'QA');
    let rechazar!: (error: Error) => void;
    api.consultar.mockImplementationOnce(() => new Promise((_, reject) => { rechazar = reject; }));
    abrir();
    expect(screen.getByRole('note')).toHaveTextContent('Ambiente de pruebas. No envíes dinero real.');
    expect(screen.getByRole('heading', { name: 'Consultando tu pedido' })).toBeInTheDocument();
    await act(async () => { rechazar(new Error('Consulta sintética no disponible')); });
    await screen.findByText('Consulta sintética no disponible');
    expect(screen.getByRole('note')).toHaveTextContent('Ambiente de pruebas. No envíes dinero real.');
  });
  it('PROD no muestra la advertencia de pruebas', async () => {
    abrir(); await screen.findByText('Tienda Sintética');
    expect(screen.queryByText('Ambiente de pruebas. No envíes dinero real.')).not.toBeInTheDocument();
  });
  it('muestra pedido/QR sin identidad privada ni botón que afirme haber pagado', async () => {
    abrir('?returnUrl=javascript:alert(1)&paid=true');
    expect(await screen.findByText('Tienda Sintética')).toBeInTheDocument();
    expect(await screen.findByRole('img', { name: /QR bancario para pagar este pedido/ })).toBeInTheDocument();
    expect(document.body.textContent).not.toMatch(/NO MOSTRAR PERSONA|no-mostrar@example|999|pago está confirmado/);
    expect(screen.queryByRole('button', { name: /he pagado/i })).not.toBeInTheDocument();
    expect(screen.queryByRole('link', { name: /Continuar en la tienda/ })).not.toBeInTheDocument();
  });
  it('recupera PAID por GET y usa sólo el retorno HTTPS del servidor', async () => {
    api.consultar.mockResolvedValueOnce(inicial).mockResolvedValue({ ...inicial, estado: 'PAID', retornoUrl: 'https://tienda.example/pedido/1', pago: { idPublico: id, estado: 'PAID', monto: 5000, moneda: 'COP', fecha: '2026-12-04T12:00:00Z' } });
    abrir('?returnUrl=https://otro.example&paid=true');
    await screen.findByText('Tienda Sintética');
    await userEvent.click(screen.getByRole('button', { name: 'Actualizar estado' }));
    expect(await screen.findByText('Tu pago está confirmado')).toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Continuar en la tienda' })).toHaveAttribute('href', 'https://tienda.example/pedido/1');
    expect(screen.queryByRole('img', { name: /QR bancario/ })).not.toBeInTheDocument();
    expect(api.consultar).toHaveBeenCalledTimes(2);
  });
  it('mantiene incertidumbre y permite consultar sin generar un nuevo cobro', async () => {
    api.consultar.mockRejectedValueOnce(new Error('Sin conexión')).mockResolvedValue(inicial);
    abrir(); await screen.findByText('Sin conexión');
    await userEvent.click(screen.getByRole('button', { name: 'Actualizar estado' }));
    await screen.findByText('Tienda Sintética'); expect(api.consultar).toHaveBeenCalledTimes(2);
  });
  it('503 muestra cobros no habilitados sin QR inventado', async () => {
    api.consultar.mockRejectedValue(new ApiError('off', 503)); abrir();
    await screen.findByText('Cobros bancarios no habilitados.');
    expect(api.qr).not.toHaveBeenCalled();
  });
  it('oculta el QR anterior cuando el banco exige actualización y conserva la consulta del mismo pedido', async () => {
    api.consultar.mockResolvedValue({ ...inicial, qrRequiereRenovacion: true });
    abrir();
    expect(await screen.findByRole('alert')).toHaveTextContent('Este QR requiere actualización bancaria');
    expect(screen.getByText('PEDIDO-1')).toBeInTheDocument();
    expect(screen.queryByRole('img', { name: /QR bancario/ })).not.toBeInTheDocument();
    expect(api.qr).not.toHaveBeenCalled();
    await userEvent.click(screen.getByRole('button', { name: 'Actualizar estado' }));
    await waitFor(() => expect(api.consultar).toHaveBeenCalledTimes(2));
    expect(screen.getByRole('alert')).toHaveTextContent('no vuelvas a pagar');
    expect(screen.queryByRole('link', { name: /Continuar en la tienda/ })).not.toBeInTheDocument();
  });
  it('la actualización de un QR no reabre un pedido que el servidor ya confirmó pagado', async () => {
    api.consultar.mockResolvedValue({ ...inicial, estado: 'PAID', qrRequiereRenovacion: true,
      retornoUrl: 'https://tienda.example/pedido/1', pago: { idPublico: id, estado: 'PAID', monto: 5000, moneda: 'COP', fecha: '2026-12-04T12:00:00Z' } });
    abrir();
    expect(await screen.findByText('Tu pago está confirmado')).toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect(screen.getByRole('link', { name: 'Continuar en la tienda' })).toHaveAttribute('href', 'https://tienda.example/pedido/1');
    expect(api.qr).not.toHaveBeenCalled();
  });
  it('no habilita un enlace javascript aunque venga en un pago confirmado', async () => {
    api.consultar.mockResolvedValue({ ...inicial, estado: 'PAID', retornoUrl: 'javascript:alert(1)', pago: { idPublico: id, estado: 'PAID', monto: 5000, moneda: 'COP', fecha: '' } });
    abrir(); await screen.findByText('Tu pago está confirmado');
    await waitFor(() => expect(screen.queryByRole('link', { name: 'Continuar en la tienda' })).not.toBeInTheDocument());
  });
});
