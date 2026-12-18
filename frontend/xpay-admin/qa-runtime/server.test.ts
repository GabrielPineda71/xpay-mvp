// @vitest-environment node
// P0-B frontend — qa-runtime/server.cjs: cabeceras de seguridad, no-store en
// index.html/fallback SPA y paths mal codificados sin tumbar el proceso.
// Sin dependencias nuevas: http/fs/os/path de Node; el servidor escucha en
// 127.0.0.1 con puerto efímero sobre un directorio temporal sintético.
import http from 'node:http';
import type { AddressInfo } from 'node:net';
import { copyFileSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { createHash } from 'node:crypto';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';
import { describe, it, expect, beforeAll, afterAll } from 'vitest';

const require = createRequire(import.meta.url);
const { crearManejador } = require('./server.cjs') as {
  crearManejador: (raiz: string) => http.RequestListener;
};

const INDICE = '<!doctype html><title>INDICE SINTETICO</title>';

interface Respuesta { status: number; headers: http.IncomingHttpHeaders; body: string; bytes: Buffer }

const DESCARGAS = [
  { nombre: 'Kit_XPAY_Universal_v1.0.2.zip', bytes: 159370, sha256: '65943ef64ba655ad240ee50644f4141d6e739757f51d4ca43fa8a581da8fdb76' },
  { nombre: 'xpay-qr-1.0.0.zip', bytes: 39308, sha256: '5170c84bdd74ea28bc87f113de7e07fca319b47a63f9f8f2d03744158f21152a' },
  { nombre: 'Kit_XPAY_WooCommerce_v1.0.0.zip', bytes: 47637, sha256: '67a1ebeb56386dacd3580f5ed76c65cd59ce0c66010ae96fde6eeee208448c87' },
];
const PREFIJO_DESCARGAS = '/descargas/integraciones/';

function iniciar(raiz: string): Promise<http.Server> {
  return new Promise(resolve => {
    const servidor = http.createServer(crearManejador(raiz));
    servidor.listen(0, '127.0.0.1', () => resolve(servidor));
  });
}

function pedir(servidor: http.Server, ruta: string, method = 'GET'): Promise<Respuesta> {
  const { port } = servidor.address() as AddressInfo;
  return new Promise((resolve, reject) => {
    const req = http.request({ host: '127.0.0.1', port, path: ruta, method }, res => {
      const partes: Buffer[] = [];
      res.on('data', parte => { partes.push(Buffer.from(parte)); });
      res.on('end', () => {
        const bytes = Buffer.concat(partes);
        resolve({ status: res.statusCode ?? 0, headers: res.headers, body: bytes.toString('utf8'), bytes });
      });
    });
    req.on('error', reject);
    req.end();
  });
}

function esperarCabecerasSeguridad(r: Respuesta) {
  expect(r.headers['referrer-policy']).toBe('no-referrer');
  expect(r.headers['x-content-type-options']).toBe('nosniff');
  expect(r.headers['x-frame-options']).toBe('DENY');
  expect(r.headers['content-security-policy']).toBe("frame-ancestors 'none'");
  expect(r.headers['strict-transport-security']).toBe('max-age=31536000');
}

let raiz = '';
let raizVacia = '';
let servidor: http.Server;
let servidorSinIndice: http.Server;

beforeAll(async () => {
  raiz = mkdtempSync(join(tmpdir(), 'xpay-qa-runtime-'));
  mkdirSync(join(raiz, 'assets'));
  writeFileSync(join(raiz, 'index.html'), INDICE);
  writeFileSync(join(raiz, 'assets', 'app.js'), 'export const x = 1;\n');
  // Mismo contenido que el ZIP desplegado: el servidor y su package.json en la raíz.
  writeFileSync(join(raiz, 'server.cjs'), '// SERVIDOR SINTETICO\n');
  writeFileSync(join(raiz, 'package.json'), '{"name":"PAQUETE SINTETICO"}\n');
  const origenDescargas = fileURLToPath(new URL('../public/descargas/integraciones/', import.meta.url));
  const destinoDescargas = join(raiz, 'descargas', 'integraciones');
  mkdirSync(destinoDescargas, { recursive: true });
  for (const nombre of [...DESCARGAS.map(d => d.nombre), 'manifest.json', 'SHA256SUMS.txt']) {
    copyFileSync(join(origenDescargas, nombre), join(destinoDescargas, nombre));
  }
  // Un archivo presente pero ajeno al catálogo tampoco se expone por ese namespace.
  writeFileSync(join(destinoDescargas, 'no-publicar.txt'), 'NO PUBLICAR\n');
  mkdirSync(join(destinoDescargas, 'directorio'));
  raizVacia = mkdtempSync(join(tmpdir(), 'xpay-qa-runtime-vacia-'));
  servidor = await iniciar(raiz);
  servidorSinIndice = await iniciar(raizVacia);
});

afterAll(async () => {
  await new Promise(resolve => servidor.close(resolve));
  await new Promise(resolve => servidorSinIndice.close(resolve));
  rmSync(raiz, { recursive: true, force: true });
  rmSync(raizVacia, { recursive: true, force: true });
});

describe('qa-runtime/server.cjs (P0-B frontend)', () => {
  it('index.html: 200, cabeceras de seguridad y Cache-Control no-store', async () => {
    const r = await pedir(servidor, '/');
    expect(r.status).toBe(200);
    expect(r.body).toBe(INDICE);
    expect(r.headers['content-type']).toBe('text/html; charset=utf-8');
    expect(r.headers['cache-control']).toBe('no-store');
    esperarCabecerasSeguridad(r);
  });

  it.each(['/verificar-email', '/restablecer-clave', '/recuperar-clave', '/reenviar-verificacion'])(
    'fallback SPA %s: index.html con no-store',
    async ruta => {
      const r = await pedir(servidor, ruta);
      expect(r.status).toBe(200);
      expect(r.body).toBe(INDICE);
      expect(r.headers['cache-control']).toBe('no-store');
      esperarCabecerasSeguridad(r);
    },
  );

  it('asset estático: cabeceras de seguridad, sin no-store', async () => {
    const r = await pedir(servidor, '/assets/app.js');
    expect(r.status).toBe(200);
    expect(r.headers['content-type']).toBe('application/javascript; charset=utf-8');
    expect(r.headers['cache-control']).toBeUndefined();
    esperarCabecerasSeguridad(r);
  });

  it('los tres ZIP reales conservan bytes, SHA-256 y cabeceras de descarga; HEAD no envía cuerpo', async () => {
    for (const descarga of DESCARGAS) {
      const r = await pedir(servidor, PREFIJO_DESCARGAS + descarga.nombre);
      expect(r.status).toBe(200);
      expect(r.bytes.length).toBe(descarga.bytes);
      expect(createHash('sha256').update(r.bytes).digest('hex')).toBe(descarga.sha256);
      expect(r.headers['content-type']).toBe('application/zip');
      expect(r.headers['content-disposition']).toBe(`attachment; filename="${descarga.nombre}"`);
      expect(r.headers['content-length']).toBe(String(descarga.bytes));
      esperarCabecerasSeguridad(r);

      const head = await pedir(servidor, PREFIJO_DESCARGAS + descarga.nombre, 'HEAD');
      expect(head.status).toBe(200);
      expect(head.bytes.length).toBe(0);
      expect(head.headers['content-type']).toBe(r.headers['content-type']);
      expect(head.headers['content-disposition']).toBe(r.headers['content-disposition']);
      expect(head.headers['content-length']).toBe(r.headers['content-length']);
      esperarCabecerasSeguridad(head);
    }
  });

  it('descargas ausentes, directorios y rutas fuera del catálogo devuelven 404 de texto sin fallback SPA', async () => {
    for (const ruta of [
      '/descargas/integraciones', PREFIJO_DESCARGAS,
      PREFIJO_DESCARGAS + 'inexistente.zip', PREFIJO_DESCARGAS + 'directorio',
      PREFIJO_DESCARGAS + 'no-publicar.txt', PREFIJO_DESCARGAS + '../index.html',
      '/assets/../descargas/integraciones/Kit_XPAY_Universal_v1.0.2.zip',
    ]) {
      const r = await pedir(servidor, ruta);
      expect(r.status).toBe(404);
      expect(r.body).toBe('No encontrado.');
      expect(r.headers['content-type']).toBe('text/plain; charset=utf-8');
      expect(r.headers['content-disposition']).toBeUndefined();
      expect(r.headers['cache-control']).toBe('no-store');
      esperarCabecerasSeguridad(r);
    }
    const ausente = await pedir(servidorSinIndice, PREFIJO_DESCARGAS + DESCARGAS[0].nombre);
    expect(ausente.status).toBe(404);
    expect(ausente.body).toBe('No encontrado.');
  });

  it('el catálogo y las sumas públicos coinciden con los ZIP y conservan las cabeceras de seguridad', async () => {
    const r = await pedir(servidor, PREFIJO_DESCARGAS + 'manifest.json');
    expect(r.status).toBe(200);
    expect(r.headers['content-type']).toBe('application/json; charset=utf-8');
    expect(JSON.parse(r.body).files.map((f: { name: string; bytes: number; sha256: string }) => ({
      nombre: f.name, bytes: f.bytes, sha256: f.sha256,
    }))).toEqual(DESCARGAS);
    expect(r.headers['content-disposition']).toBeUndefined();
    esperarCabecerasSeguridad(r);
    const sumas = await pedir(servidor, PREFIJO_DESCARGAS + 'SHA256SUMS.txt');
    expect(sumas.status).toBe(200);
    expect(sumas.headers['content-type']).toBe('text/plain; charset=utf-8');
    expect(sumas.body).toBe(DESCARGAS.map(d => `${d.sha256}  ${d.nombre}\n`).join(''));
    esperarCabecerasSeguridad(sumas);
  });

  it('path mal codificado: 400 fijo, sin reflejar la entrada, y el proceso sigue vivo', async () => {
    const r = await pedir(servidor, '/%E0%A4%A?x=<script>');
    expect(r.status).toBe(400);
    expect(r.body).toBe('Solicitud inválida.');
    expect(r.body).not.toContain('script');
    expect(r.headers['cache-control']).toBe('no-store');
    esperarCabecerasSeguridad(r);

    const despues = await pedir(servidor, '/');
    expect(despues.status).toBe(200);
  });

  it('byte nulo codificado: 400 fijo y el proceso sigue vivo', async () => {
    const r = await pedir(servidor, '/%00');
    expect(r.status).toBe(400);
    expect(r.body).toBe('Solicitud inválida.');
    expect((await pedir(servidor, '/')).status).toBe(200);
  });

  it('path traversal: nunca sale de la raíz (devuelve index.html)', async () => {
    const r = await pedir(servidor, '/../../../../etc/passwd');
    expect(r.status).toBe(200);
    expect(r.body).toBe(INDICE);
  });

  it.each(['/server.cjs', '/package.json', '/SERVER.CJS', '/Package.Json', '/assets/../server.cjs', '/%73erver.cjs'])(
    'archivos del propio servidor %s: 404 fijo, nunca su contenido',
    async ruta => {
      const r = await pedir(servidor, ruta);
      expect(r.status).toBe(404);
      expect(r.body).toBe('No encontrado.');
      expect(r.body).not.toContain('SINTETICO');
      expect(r.headers['cache-control']).toBe('no-store');
      esperarCabecerasSeguridad(r);
    },
  );

  it('sin index.html: 500 fijo en lugar de tumbar el proceso', async () => {
    const r = await pedir(servidorSinIndice, '/verificar-email');
    expect(r.status).toBe(500);
    expect(r.body).toBe('Error interno.');
    esperarCabecerasSeguridad(r);
    expect((await pedir(servidorSinIndice, '/')).status).toBe(500);
  });
});
