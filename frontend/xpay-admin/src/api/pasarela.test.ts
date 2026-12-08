import { beforeEach, describe, expect, it, vi } from 'vitest';
import { consultarCheckout, pagoConfirmado, validarCobro } from './pasarela.ts';
import { enlaceHttps, importeCop } from '../utils/pasarela.ts';

const id = '47869ea7-e6c1-4da8-9887-96644ea54016';
const cobro = { idPublico: id, comercio: 'Comercio sintético', referenciaPedido: 'PEDIDO-1', monto: 5000, moneda: 'COP', estado: 'PENDING', venceUtc: '2099-01-01T10:00:00Z', qrData: 'QR-SINTETICO' };
beforeEach(() => { vi.restoreAllMocks(); localStorage.clear(); });
describe('Contrato público y estados de pasarela', () => {
  it('sólo acepta PAID con un comprobante del mismo importe y moneda', () => {
    expect(pagoConfirmado(cobro)).toBe(false);
    expect(() => validarCobro({ ...cobro, estado: 'PAID' })).toThrow('comprobante');
    for (const pago of [{ idPublico: id, estado: 'PENDING', monto: 5000, moneda: 'COP', fecha: '' },
      { idPublico: id, estado: 'PAID', monto: 4000, moneda: 'COP', fecha: '' },
      { idPublico: id, estado: 'PAID', monto: 5000, moneda: 'USD', fecha: '' }])
      expect(() => validarCobro({ ...cobro, estado: 'PAID', pago })).toThrow('comprobante');
    expect(pagoConfirmado({ ...cobro, estado: 'PAID', pago: { idPublico: id, estado: 'PAID', monto: 5000, moneda: 'COP', fecha: '' } })).toBe(true);
  });
  it('consulta el token opaco sin enviar la sesión XPAY ni credenciales de tienda', async () => {
    localStorage.setItem('xpay_token', 'JWT-SINTETICO-NUNCA-ENVIAR');
    const fetcher = vi.spyOn(globalThis, 'fetch').mockResolvedValue(new Response(JSON.stringify({ success: true, data: cobro }), { status: 200 }));
    await consultarCheckout('t'.repeat(43));
    expect(fetcher).toHaveBeenCalledTimes(1);
    const [, init] = fetcher.mock.calls[0];
    expect(init?.method).toBe('GET'); expect(init?.credentials).toBe('omit');
    expect(JSON.stringify(init?.headers)).not.toMatch(/JWT|Authorization|X-XPAY-Api-Key/i);
  });
  it('rechaza tokens malformados sin hacer llamadas', async () => {
    const fetcher = vi.spyOn(globalThis, 'fetch');
    await expect(consultarCheckout('../otro?token=secreto')).rejects.toThrow('enlace');
    expect(fetcher).not.toHaveBeenCalled();
  });
  it.each(['javascript:alert(1)', '//tienda.example/pago', 'http://tienda.example', 'https:tienda.example', 'https://usuario:clave@tienda.example', ' https://tienda.example'])('no ofrece un retorno inseguro: %s', url => {
    expect(enlaceHttps(url)).toBeNull();
  });
  it('permite sólo un enlace HTTPS absoluto sin credenciales', () => {
    expect(enlaceHttps('https://tienda.example/pedido/1')).toBe('https://tienda.example/pedido/1');
  });
  it.each(['-5', 'NaN', 'Infinity', '0', '10.001', '1e5', '9,90'])('no prepara un importe inválido: %s', valor => expect(importeCop(valor)).toBeNull());
});
