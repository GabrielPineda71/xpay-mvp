import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { getBlob } from './client.ts';

beforeEach(() => { localStorage.clear(); vi.stubGlobal('fetch', vi.fn()); });
afterEach(() => vi.unstubAllGlobals());
it('descarga la plantilla protegida con la sesión en cabecera, sin poner credenciales en la URL', async () => {
 localStorage.setItem('xpay_token', 'synthetic-session');
 const blob = new Blob(['dias_faltantes,porcentaje_descuento,aplica_iva,porcentaje_iva'], { type: 'text/csv' });
 vi.mocked(fetch).mockResolvedValue({ ok: true, blob: async () => blob } as Response);
 expect(await getBlob('/api/comercios-aliados/admin/parametros-liquidacion/plantilla')).toBe(blob);
 const [url, options] = vi.mocked(fetch).mock.calls[0];
 expect(url).toMatch(/\/api\/comercios-aliados\/admin\/parametros-liquidacion\/plantilla$/);
 expect(String(url)).not.toContain('synthetic-session');
 expect(options?.headers).toEqual({ Authorization: 'Bearer synthetic-session' }); expect(options?.signal).toBeDefined();
});
it('una sesión rechazada no descarga un archivo y limpia la sesión expirada', async () => {
 localStorage.setItem('xpay_token', 'synthetic-expired'); const blob = vi.fn();
 vi.mocked(fetch).mockResolvedValue({ ok: false, status: 401, blob } as unknown as Response);
 await expect(getBlob('/api/comercios-aliados/admin/parametros-liquidacion/plantilla')).rejects.toMatchObject({ status: 401 });
 expect(blob).not.toHaveBeenCalled(); expect(localStorage.getItem('xpay_token')).toBeNull();
});
