// Aceptación de continuidad QA. UserWalletPage y api/client son REALES.
// fetch, identidad, cámara, backend y banco están sustituidos. No hay red,
// pagos, usuarios ni datos reales. El receptor simula commit ANTES del corte.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { UserWalletPage } from './UserWalletPage.tsx';
import type { AuthUser } from '../auth/AuthContext.tsx';

const usuario: AuthUser = { idUsuario: 3, idPersona: 3, usuario: 'continuidad.sintetica', estado: 'ACTIVO',
  roles: ['USUARIO_FINAL'], token: 'token-sintetico-sin-validez', requiereCambioClave: false };
vi.mock('../auth/AuthContext.tsx', async () => ({
  ...await vi.importActual('../auth/AuthContext.tsx'),
  useAuth: () => ({ user: usuario, login: vi.fn(), logout: vi.fn(), actualizarToken: vi.fn() }),
}));
vi.mock('qrcode', () => ({ default: { toDataURL: vi.fn(async () => 'data:image/mock;text,sintetico') } }));
vi.mock('html5-qrcode', () => ({ Html5Qrcode: class {
  start() { return new Promise(() => {}); } stop() { return Promise.resolve(); } clear() {}
} }));

type Corte = 'TypeError' | 'AbortError' | 'TimeoutError' | 'JSON_TRUNCADO';
type Intento = { ruta: string; key: string | null; monto: number; resolucion: number };
const retiros = '/api/breb/retiros/real';
const p2p = '/api/wallets/transferencia';
const qr = '/api/qr/pagar';
const fetchSimulado = vi.fn();
let corte: Corte;
let cortarPrimeraRespuesta: boolean;
let resolucion: number;
let intentos: Intento[];
let efectos: { banco: number; p2p: number; qr: number };
let resultados: Map<string, object>;
let pagosBancoPorResolucion: Map<number, number>;
let historial: object[];

const json = (body: unknown) => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
async function backendSimulado(input: RequestInfo | URL, init?: RequestInit): Promise<Response> {
  const url = new URL(String(input), 'https://qa-sintetico.invalid');
  const ruta = url.pathname;
  const metodo = init?.method ?? 'GET';
  if (metodo === 'GET') {
    if (ruta === '/api/wallets/mi-wallet') return json({ success: true, data: { idWallet: 2, idPersona: 3, estado: 'ACTIVA' } });
    if (ruta === '/api/reportes/mi-estado-cuenta') return json({ success: true, data: {
      idWallet: 2, nombreWallet: 'Wallet sintética', estado: 'ACTIVA', saldoDisponible: 100000, saldoRetenido: 0, movimientos: [],
    } });
    if (ruta === '/api/kyc/mi-estado') return json({ success: true, data: { estadoKyc: 'APROBADO' } });
    if (ruta === '/api/breb/mi-llave') return json({ success: true, data: { idBrebLlave: 8, tipoSujeto: 'USUARIO',
      keyType: 'BCODE', keyValueMasked: '***0268', estado: 'VALIDADA', resolucionVerificadaPassport: true } });
    if (ruta === '/api/breb/mis-retiros') return json({ success: true, data: historial });
    if (ruta.startsWith('/api/breb/retiros/real/intentos/')) {
      const previo = resultados.get(`${retiros}:${ruta.substring(ruta.lastIndexOf('/') + 1)}`);
      return previo ? json(previo) : new Response(JSON.stringify({ message: 'Sin resultado confirmado sintético.' }), { status: 404 });
    }
    if (ruta === '/api/wallets/destinatario/4') return json({ success: true, data: {
      idWallet: 4, usuario: 'receptor.sintetico', nombreVisible: 'Persona sintética',
    } });
    if (ruta === '/api/qr/resolver') return json({ success: true, data: {
      codigoQr: 'QR-ESTATICO-SINTETICO', idComercio: 9, nombreComercio: 'Comercio sintético', idTienda: 9, nombreTienda: 'Tienda sintética',
    } });
  }
  if (metodo === 'POST' && ruta === '/api/breb/mi-llave/resolver') {
    resolucion++; // Nueva resolución al volver a verificar, no se presupone dedup del banco.
    return json({ success: true, data: { idBrebLlave: 8, keyType: 'BCODE', keyValueMasked: '***0268', estado: 'VALIDADA',
      resolucionVerificadaPassport: true, titularNombreMasked: 'Persona ***', cuentaMasked: '***0013' } });
  }
  if (metodo === 'POST' && [retiros, p2p, qr].includes(ruta)) {
    const body = JSON.parse(String(init?.body));
    const key = new Headers(init?.headers).get('Idempotency-Key');
    const monto = Number(body.Monto ?? body.valor);
    intentos.push({ ruta, key, monto, resolucion });
    const identificador = `${ruta}:${key ?? `sin-clave-${intentos.length}`}`;
    const previo = resultados.get(identificador);
    if (previo) return json(previo);
    // Modelo de las operaciones auditadas: mismo GUID reproduce el resultado;
    // GUID distinto representa una nueva operación. QR estático reutilizable.
    let data: object;
    if (ruta === retiros) {
      // El banco simulado deduplica una misma resolution_id, como el contrato
      // de Passport. Solo resolver nuevamente (resolucion++) permite otro pago;
      // no se presupone que repetir una resolución produzca dos pagos externos.
      // Los dos retiros locales y sus restricciones SQL se prueban en backend.
      if (!pagosBancoPorResolucion.has(resolucion)) pagosBancoPorResolucion.set(resolucion, ++efectos.banco);
      const retiroLocal = historial.length + 1;
      data = { idBrebRetiro: retiroLocal, valor: monto, moneda: 'COP', estado: 'LIQUIDADO',
        fechaSolicitud: '2026-11-30T23:00:00Z', referenciaInterna: `REF-SINTETICA-${retiroLocal}` };
      historial.push(data);
    } else if (ruta === p2p) { efectos.p2p++; data = { idTransaccion: efectos.p2p, valor: monto }; }
    else { efectos.qr++; data = { idVentaQr: efectos.qr, valor: monto }; }
    const respuesta = { success: true, data };
    resultados.set(identificador, respuesta);
    if (cortarPrimeraRespuesta) {
      cortarPrimeraRespuesta = false;
      if (corte === 'JSON_TRUNCADO') return new Response('{"success":true,"data":', { status: 200 });
      if (corte === 'TypeError') throw new TypeError('Respuesta perdida después del commit sintético');
      throw new DOMException('Respuesta perdida después del commit sintético', corte);
    }
    return json(respuesta);
  }
  throw new Error(`Transporte cerrado: ruta simulada no prevista ${metodo} ${ruta}`);
}

beforeEach(() => {
  corte = 'TypeError'; cortarPrimeraRespuesta = true; resolucion = 0;
  intentos = []; efectos = { banco: 0, p2p: 0, qr: 0 }; resultados = new Map(); pagosBancoPorResolucion = new Map(); historial = [];
  localStorage.clear(); sessionStorage.clear();
  localStorage.setItem('xpay_user', JSON.stringify(usuario)); localStorage.setItem('xpay_token', usuario.token);
  fetchSimulado.mockReset(); fetchSimulado.mockImplementation(backendSimulado); vi.stubGlobal('fetch', fetchSimulado);
});
afterEach(() => { vi.unstubAllGlobals(); });
function mostrar(tab: 'retirar-breb' | 'enviar' | 'pagar') {
  return render(<MemoryRouter initialEntries={[`/mi-wallet?tab=${tab}`]}><UserWalletPage /></MemoryRouter>);
}
async function retirar(user: ReturnType<typeof userEvent.setup>, soloSiDisponible = false) {
  await waitFor(() => expect(screen.queryByText('Cargando wallet...')).not.toBeInTheDocument());
  const llave = soloSiDisponible ? screen.queryByPlaceholderText(/Escríbela igual que al registrarla/) : await screen.findByPlaceholderText(/Escríbela igual que al registrarla/);
  if (!llave) return;
  await user.type(llave, 'llave-sintetica');
  const verificar = screen.getByRole('button', { name: 'Verificar mi llave' });
  if (soloSiDisponible && verificar.hasAttribute('disabled')) return;
  await user.click(verificar);
  const monto = soloSiDisponible ? screen.queryByPlaceholderText('Ej: 5000') : await screen.findByPlaceholderText('Ej: 5000');
  if (!monto) return;
  await user.type(monto, '5000'); await user.click(screen.getByRole('button', { name: 'Continuar' }));
  const pin = soloSiDisponible ? screen.queryByLabelText(/PIN transaccional/) : await screen.findByLabelText(/PIN transaccional/);
  if (!pin) return;
  await user.type(pin, '258014');
  const confirmar = screen.getByRole('button', { name: 'Confirmar retiro' });
  if (soloSiDisponible && confirmar.hasAttribute('disabled')) return;
  await user.click(confirmar);
}
async function enviar(user: ReturnType<typeof userEvent.setup>) {
  await user.click(await screen.findByText('Otras opciones'));
  await user.click(screen.getByText('Ingresar destino manualmente →'));
  await user.type(screen.getByLabelText('ID de wallet destino'), '4');
  await user.click(screen.getByRole('button', { name: 'Confirmar destino' }));
  await screen.findByText('Destino verificado');
  await user.type(screen.getByLabelText(/Valor a transferir/), '5000');
  await user.type(screen.getByLabelText(/PIN transaccional/), '258014');
  await user.click(screen.getByRole('button', { name: 'Enviar dinero' }));
}
async function pagar(user: ReturnType<typeof userEvent.setup>) {
  await user.click(await screen.findByText('Otras opciones'));
  fireEvent.change(screen.getByLabelText('Pegar código QR o contenido JSON'), { target: { value: 'QR-ESTATICO-SINTETICO' } });
  await user.click(screen.getByRole('button', { name: 'Usar código pegado' }));
  await user.click(await screen.findByRole('button', { name: '💳 Pagar con Wallet' }));
  await user.type(screen.getByLabelText(/Valor a pagar/), '5000');
  await user.type(screen.getByLabelText(/PIN transaccional/), '258014');
  await user.click(screen.getByRole('button', { name: 'Pagar QR con Wallet' }));
}

describe('Continuidad QA de Wallet con commit confirmado por el receptor simulado y respuesta perdida', () => {
  it.each(['TypeError', 'AbortError', 'JSON_TRUNCADO'] as const)('retiro: %s no vuelve a habilitar confirmación ni pierde incertidumbre', async fallo => {
    corte = fallo; mostrar('retirar-breb'); const user = userEvent.setup(); await retirar(user);
    await waitFor(() => expect(intentos).toHaveLength(1));
    expect(efectos.banco).toBe(1);
    expect.soft(screen.queryByTestId('breb-real-uncertain')).toBeInTheDocument();
    expect.soft(screen.queryByTestId('breb-real-confirm')).not.toBeInTheDocument();
    expect(intentos).toHaveLength(1); // Ningún reenvío automático del cliente.
  });

  it('retiro: TimeoutError conocido bloquea repetir en la misma pantalla y no reenvía solo', async () => {
    corte = 'TimeoutError'; mostrar('retirar-breb'); await retirar(userEvent.setup());
    expect(await screen.findByTestId('breb-real-uncertain')).toBeInTheDocument();
    expect(screen.queryByTestId('breb-real-confirm')).not.toBeInTheDocument();
    expect(intentos).toHaveLength(1); expect(efectos.banco).toBe(1);
  });

  it('retiro: recargar y volver a verificar la llave no crea un segundo pago para la intención sin confirmar', async () => {
    corte = 'TimeoutError'; const vista = mostrar('retirar-breb'); const user = userEvent.setup(); await retirar(user);
    await screen.findByTestId('breb-real-uncertain'); expect(efectos.banco).toBe(1);
    vista.unmount(); mostrar('retirar-breb');
    await screen.findByRole('button', { name: 'Verificar mi llave' });
    await retirar(user, true);
    expect.soft(efectos.banco, 'El banco sintético ya había aceptado la primera intención.').toBe(1);
    expect.soft(new Set(intentos.map(i => i.key)).has(null), 'La intención debe tener identidad durable antes del envío.').toBe(false);
  });

  it('P2P: reintentar sin recargar conserva el GUID y un único débito simulado', async () => {
    mostrar('enviar'); const user = userEvent.setup(); await enviar(user);
    await waitFor(() => expect(intentos).toHaveLength(1));
    await user.type(screen.getByLabelText(/PIN transaccional/), '258014');
    await user.click(screen.getByRole('button', { name: 'Enviar dinero' }));
    await screen.findByText('Transferencia exitosa');
    expect(intentos).toHaveLength(2); expect(intentos[0].key).toBeTruthy();
    expect(intentos[1].key).toBe(intentos[0].key); expect(efectos.p2p).toBe(1);
  });

  it('P2P: tras recargar, el mismo destinatario y monto conserva la intención sin un segundo débito', async () => {
    const vista = mostrar('enviar'); const user = userEvent.setup(); await enviar(user);
    await waitFor(() => expect(intentos).toHaveLength(1)); expect(efectos.p2p).toBe(1);
    vista.unmount(); mostrar('enviar'); await enviar(user);
    await waitFor(() => expect(intentos).toHaveLength(2));
    expect.soft(intentos[1].key).toBe(intentos[0].key);
    expect.soft(efectos.p2p).toBe(1);
  });

  it('QR estático: tras recargar se recupera la intención incierta sin cobrar otra vez', async () => {
    const vista = mostrar('pagar'); const user = userEvent.setup(); await pagar(user);
    await waitFor(() => expect(intentos).toHaveLength(1)); expect(efectos.qr).toBe(1);
    vista.unmount(); mostrar('pagar'); await pagar(user);
    await waitFor(() => expect(intentos).toHaveLength(2));
    expect.soft(intentos[1].key).toBe(intentos[0].key);
    expect.soft(efectos.qr).toBe(1);
  });

  it('retiro: tras recargar consulta por GUID y recupera el resultado sin otro POST ni resolver la llave', async () => {
    corte = 'TimeoutError'; const vista = mostrar('retirar-breb'); const user = userEvent.setup(); await retirar(user);
    await screen.findByTestId('breb-real-uncertain'); const key = intentos[0].key;
    vista.unmount(); mostrar('retirar-breb');
    await user.click(await screen.findByRole('button', { name: 'Ver mis retiros' }));
    expect(await screen.findByText('Retiro completado.')).toBeInTheDocument();
    expect(intentos).toHaveLength(1); expect(efectos.banco).toBe(1); expect(resolucion).toBe(1);
    expect(fetchSimulado.mock.calls.some(([u]) => String(u).endsWith(`/intentos/${key}`))).toBe(true);
    expect(Object.keys(localStorage).filter(k => k.startsWith('xpay_operacion_pendiente:'))).toHaveLength(0);
  });

  it('retiro: GET404 tras un corte permite solo reintento explícito con la misma GUID y PIN nuevo', async () => {
    let corteAntesDeLlegar = true;
    fetchSimulado.mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      if (String(input).endsWith(retiros) && init?.method === 'POST' && corteAntesDeLlegar) {
        corteAntesDeLlegar = false;
        return Promise.reject(new TypeError('Corte antes del receptor sintético'));
      }
      return backendSimulado(input, init);
    });
    cortarPrimeraRespuesta = false;
    const user = userEvent.setup(); mostrar('retirar-breb'); await retirar(user);
    await screen.findByTestId('breb-real-uncertain');
    const primerPost = fetchSimulado.mock.calls.find(([u, i]) => String(u).endsWith(retiros) && i?.method === 'POST')!;
    const primeraKey = new Headers(primerPost[1]?.headers).get('Idempotency-Key');
    await user.click(screen.getByRole('button', { name: 'Ver mis retiros' }));
    expect(efectos.banco).toBe(0);
    await user.click(await screen.findByRole('button', { name: 'Reintentar el mismo retiro' }));
    await user.type(screen.getByLabelText(/PIN transaccional/), '258014');
    await user.click(screen.getByRole('button', { name: 'Confirmar retiro' }));
    await screen.findByText('Retiro completado.');
    expect(intentos).toHaveLength(1); expect(intentos[0].key).toBe(primeraKey);
    expect(efectos.banco).toBe(1); expect(resolucion).toBe(1);
  });

  it('sin espacio para persistir una intención no se envía ninguna transferencia', async () => {
    mostrar('enviar');
    const guardar = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new DOMException('Sin espacio sintético', 'QuotaExceededError'); });
    try {
      await enviar(userEvent.setup());
      await screen.findByText('Sin espacio sintético');
      expect(intentos).toHaveLength(0); expect(efectos.p2p).toBe(0);
    } finally { guardar.mockRestore(); }
  });
});
