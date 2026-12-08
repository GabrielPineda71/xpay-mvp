import { afterEach, describe, expect, it, vi } from 'vitest';
import { accesoTiendaPiloto, PILOTO_TIENDA_URL, validarUrlTiendaPiloto } from './pilotoTienda.ts';
afterEach(() => vi.unstubAllGlobals());
describe('Acceso privado con cookie del host correcto', () => {
  it('consulta sin navegar y crea la sesión sólo por POST explícito con JWT y cookies', async () => {
    const fetcher = vi.fn().mockImplementation(async () => new Response(JSON.stringify({ success: true, data: { disponible: true, url: PILOTO_TIENDA_URL } }), { status: 200 }));
    vi.stubGlobal('fetch', fetcher);
    expect(await accesoTiendaPiloto('SYNTHETIC-JWT')).toBe(PILOTO_TIENDA_URL);
    expect(await accesoTiendaPiloto('SYNTHETIC-JWT', true)).toBe(PILOTO_TIENDA_URL);
    expect(fetcher.mock.calls[0][0]).toBe('https://api.xpaycol.com/api/piloto-tienda/acceso');
    expect(fetcher.mock.calls[0][1]).toMatchObject({ method: 'GET', credentials: 'include', cache: 'no-store', redirect: 'error', headers: { Authorization: 'Bearer SYNTHETIC-JWT' } });
    expect(fetcher.mock.calls[1][1]).toMatchObject({ method: 'POST', body: '{}', credentials: 'include' });
    expect(JSON.stringify(fetcher.mock.calls)).not.toContain('xpay_sk_');
  });
  it.each([404, 403])('no habilita una sesión que recibe %s', async status => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response('', { status })));
    expect(await accesoTiendaPiloto('SYNTHETIC-JWT')).toBeNull();
  });
  it.each(['https://evil.example/piloto-tienda', 'https://api.xpaycol.com.evil.example/piloto-tienda',
    'https://user@api.xpaycol.com/piloto-tienda', 'https://api.xpaycol.com/piloto-tienda?cookie=secret',
    'https://api.xpaycol.com/piloto-tienda#token', '/piloto-tienda', 'http://api.xpaycol.com/piloto-tienda'])('rechaza URL de lanzamiento no exacta: %s', value => {
    expect(() => validarUrlTiendaPiloto(value)).toThrow();
  });
  it('sin JWT no llama al servidor y sin disponible no abre la tienda', async () => {
    const fetcher = vi.fn().mockResolvedValue(new Response(JSON.stringify({ success: true, data: { disponible: false, url: PILOTO_TIENDA_URL } })));
    vi.stubGlobal('fetch', fetcher); expect(await accesoTiendaPiloto('')).toBeNull(); expect(fetcher).not.toHaveBeenCalled();
    expect(await accesoTiendaPiloto('SYNTHETIC-JWT')).toBeNull();
  });
});
