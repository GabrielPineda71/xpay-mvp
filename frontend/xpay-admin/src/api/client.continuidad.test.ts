// Pruebas de aceptación QA: cliente HTTP REAL, fetch totalmente sustituido.
// Los fallos rojos documentan brechas; no se llama a un servidor/proveedor.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError, get, HttpUncertainError, post } from './client.ts';

const fetchSimulado = vi.fn();
beforeEach(() => { fetchSimulado.mockReset(); vi.stubGlobal('fetch', fetchSimulado); });
afterEach(() => { vi.unstubAllGlobals(); });

describe('Continuidad QA del cliente HTTP tras perder una respuesta financiera', () => {
  it.each([
    ['TypeError por corte de conexión', () => new TypeError('Failed to fetch sintético')],
    ['AbortError de transporte', () => new DOMException('Conexión interrumpida sintética', 'AbortError')],
    ['TimeoutError de transporte', () => new DOMException('Espera agotada sintética', 'TimeoutError')],
  ])('%s mantiene incertidumbre y nunca reenvía automáticamente', async (_caso, crearError) => {
    let aceptacionesSimuladas = 0;
    fetchSimulado.mockImplementation(async () => {
      aceptacionesSimuladas++; // El receptor simulado ya aceptó, pero se pierde la respuesta.
      throw crearError();
    });
    const resultado = await post('/api/breb/retiros/real', { Monto: 5000, Pin: '258014' }).catch(e => e);
    expect(aceptacionesSimuladas).toBe(1);
    expect(fetchSimulado).toHaveBeenCalledTimes(1);
    expect(resultado).toBeInstanceOf(HttpUncertainError);
  });

  it.each([
    ['JSON truncado después de HTTP 200', () => new Response('{"success":true,"data":', { status: 200 })],
    ['TimeoutError descargando el cuerpo después de headers', () => {
      const respuesta = new Response('{}', { status: 200 });
      vi.spyOn(respuesta, 'json').mockRejectedValue(new DOMException('Cuerpo incompleto sintético', 'TimeoutError'));
      return respuesta;
    }],
    ['AbortError descargando el cuerpo después de headers', () => {
      const respuesta = new Response('{}', { status: 200 });
      vi.spyOn(respuesta, 'json').mockRejectedValue(new DOMException('Cuerpo interrumpido sintético', 'AbortError'));
      return respuesta;
    }],
  ])('%s conserva incertidumbre después de la aceptación', async (_caso, crearRespuesta) => {
    let aceptacionesSimuladas = 0;
    fetchSimulado.mockImplementation(async () => { aceptacionesSimuladas++; return crearRespuesta(); });
    const resultado = await post('/api/wallets/transferencia', { idWalletDestino: 4, valor: 5000,
      descripcion: 'Enviado a receptor.sintetico — Wallet #4', usuarioDestinoEsperado: 'receptor.sintetico', pin: '258014',
    }, { 'Idempotency-Key': '11111111-1111-4111-8111-111111111111' }).catch(e => e);
    expect(aceptacionesSimuladas).toBe(1);
    expect(fetchSimulado).toHaveBeenCalledTimes(1);
    expect(resultado).toBeInstanceOf(HttpUncertainError);
  });

  it('una denegación HTTP explícita conserva su error y no se transforma en éxito o reintento', async () => {
    fetchSimulado.mockResolvedValue(new Response(JSON.stringify({ message: 'Validación sintética denegada.' }), { status: 400 }));
    const resultado = await post('/api/breb/retiros/real', { Monto: 5000 }).catch(e => e);
    expect(resultado).toBeInstanceOf(ApiError);
    expect(resultado).toMatchObject({ status: 400 });
    expect(fetchSimulado).toHaveBeenCalledTimes(1);
  });

  it.each([400, 500])('HTTP %s sin denegación JSON completa conserva incertidumbre', async status => {
    fetchSimulado.mockResolvedValue(new Response('<html>respuesta incompleta', { status }));
    await expect(post('/api/breb/retiros/real', { Monto: 5000 })).rejects.toBeInstanceOf(HttpUncertainError);
    expect(fetchSimulado).toHaveBeenCalledTimes(1);
  });

  it('HTTP 500 cuyo cuerpo aborta conserva incertidumbre', async () => {
    const respuesta = new Response('{}', { status: 500 });
    vi.spyOn(respuesta, 'json').mockRejectedValue(new DOMException('Cuerpo perdido sintético', 'AbortError'));
    fetchSimulado.mockResolvedValue(respuesta);
    await expect(post('/api/breb/retiros/real', { Monto: 5000 })).rejects.toBeInstanceOf(HttpUncertainError);
    expect(fetchSimulado).toHaveBeenCalledTimes(1);
  });

  it('un GET interrumpido no afirma un efecto financiero ni provoca un POST', async () => {
    fetchSimulado.mockRejectedValue(new TypeError('Lectura sin conexión sintética'));
    await expect(get('/api/breb/mis-retiros')).rejects.toBeInstanceOf(Error);
    expect(fetchSimulado).toHaveBeenCalledTimes(1);
    expect(fetchSimulado.mock.calls[0][1]).not.toHaveProperty('method', 'POST');
  });
});
