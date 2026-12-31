import { describe, expect, it, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { QrFijoPanel } from './QrFijoPanel.tsx';
const api = vi.hoisted(() => ({ fijos: vi.fn(), ingresos: vi.fn(), crear: vi.fn() }));
vi.mock('../../api/pasarela.ts', async () => ({ ...await vi.importActual('../../api/pasarela.ts'), listarQrFijos: api.fijos, listarIngresos: api.ingresos, crearQrFijo: api.crear }));
vi.mock('qrcode', () => ({ default: { toDataURL: vi.fn().mockResolvedValue('data:image/png;base64,cXI=') } }));
describe('QR fijo bancario', () => {
  it('no comparte un QR anterior ni crea otro automáticamente, y conserva visibles sus ingresos', async () => {
    const user = { idUsuario: 101, idPersona: 201, usuario: 'sintetico', estado: 'ACTIVO', roles: ['COMERCIO'], token: 'TOKEN-SINTETICO', requiereCambioClave: false };
    localStorage.clear(); localStorage.setItem('xpay_user', JSON.stringify(user)); localStorage.setItem('xpay_token', user.token);
    api.crear.mockReset();
    api.fijos.mockResolvedValue([{ idPublico: '47869ea7-e6c1-4da8-9887-96644ea54016', nombre: 'Mostrador', estado: 'ACTIVE', qrData: 'QR-ANTERIOR-SINTETICO', qrRequiereRenovacion: true, idEstablecimiento: 7, creadoUtc: '' }]);
    api.ingresos.mockResolvedValue([{ idPublico: '47869ea7-e6c1-4da8-9887-96644ea54017', idQrFijoPublico: '47869ea7-e6c1-4da8-9887-96644ea54016', estado: 'PAID', monto: 5000, moneda: 'COP', fecha: '2026-12-04T10:00:00Z' }]);
    render(<QrFijoPanel user={user} establecimientos={[{ idEstablecimiento: 7, nombre: 'Sede' }]} puedeCrearQrFijos={true} />);
    expect(await screen.findByRole('alert')).toHaveTextContent('El historial de ingresos del QR anterior se conserva');
    expect(screen.getByRole('option', { name: 'Mostrador — QR anterior, reemplazar imagen' })).toBeInTheDocument();
    expect(screen.getByRole('alert')).toHaveTextContent('selecciona el QR recién creado');
    expect(screen.queryByRole('img', { name: 'QR bancario fijo del comercio' })).not.toBeInTheDocument();
    expect(await screen.findByText('$ 5.000 COP')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Crear QR fijo' })).toBeInTheDocument();
    expect(api.crear).not.toHaveBeenCalled();
  });
  it('muestra dos ingresos iguales como operaciones independientes, sin inventar comprador o cerrar pedidos', async () => {
    const user = { idUsuario: 101, idPersona: 201, usuario: 'sintetico', estado: 'ACTIVO', roles: ['COMERCIO'], token: 'TOKEN-SINTETICO', requiereCambioClave: false };
    localStorage.clear(); localStorage.setItem('xpay_user', JSON.stringify(user)); localStorage.setItem('xpay_token', user.token);
    api.fijos.mockResolvedValue([{ idPublico: '47869ea7-e6c1-4da8-9887-96644ea54016', nombre: 'Mostrador', estado: 'ACTIVE', qrData: 'QR-FIJO-SINTETICO', idEstablecimiento: 7, creadoUtc: '' }]);
    api.ingresos.mockResolvedValue(['47869ea7-e6c1-4da8-9887-96644ea54017', '47869ea7-e6c1-4da8-9887-96644ea54018'].map(idPublico => ({ idPublico, idQrFijoPublico: '47869ea7-e6c1-4da8-9887-96644ea54016', estado: 'PAID', monto: 5000, moneda: 'COP', fecha: '2026-12-04T10:00:00Z' })));
    render(<QrFijoPanel user={user} establecimientos={[{ idEstablecimiento: 7, nombre: 'Sede' }]} puedeCrearQrFijos={true} />);
    expect(await screen.findByRole('img', { name: 'QR bancario fijo del comercio' })).toBeInTheDocument();
    expect(await screen.findAllByText('$ 5.000 COP')).toHaveLength(2);
    expect(screen.getAllByText('El banco no informó datos del pagador.')).toHaveLength(2);
    expect(screen.queryByText(/pedido completado|Cliente XPAY/i)).not.toBeInTheDocument(); expect(api.crear).not.toHaveBeenCalled();
  });
});
