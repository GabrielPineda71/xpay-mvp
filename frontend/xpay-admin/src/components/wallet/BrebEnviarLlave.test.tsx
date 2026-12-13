import { beforeEach, afterEach, describe, it, expect, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor, cleanup } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { BrebEnviarLlave } from './BrebEnviarLlave.tsx';
import { ApiError, HttpUncertainError } from '../../api/client.ts';
import { prepararIntencion, intencionPendiente } from '../../utils/intencionFinanciera.ts';
const mocks = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn() }));
vi.mock('../../api/client.ts', async () => ({ ...await vi.importActual('../../api/client.ts'), get: (...args: unknown[]) => mocks.get(...args), post: (...args: unknown[]) => mocks.post(...args) }));
const actor = { idUsuario: 36, idPersona: 46, token: 'synthetic-token-only' };
const base = '/api/breb/envios/usuarios'; const route = base + '/confirmar';
const id = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
const PIN = { configurado: true, bloqueado: false, restablecido: false, intentosRestantes: 5, longitudRequerida: 6, requiereActualizacion: false };
const prep = () => ({ idPreparacion: id, monto: 5000, moneda: 'COP', keyType: 'EMAIL', keyValueMasked: 'pe***@***.test', titularNombreMasked: 'TITULAR ***', entidadFinanciera: 'Banco sintético', cuentaMasked: '***4321', vigenteHasta: new Date(Date.now() + 300_000).toISOString() });
const result = (estado = 'LIQUIDADO') => ({ idBrebRetiro: 57, valor: 5000, moneda: 'COP', estado, idPreparacion: id });
function sesion(user = actor) { localStorage.setItem('xpay_user', JSON.stringify(user)); localStorage.setItem('xpay_token', user.token); }
function deferred<T>() { let resolve!: (value: T) => void; const promise = new Promise<T>(r => { resolve = r; }); return { promise, resolve }; }
function show(props: Partial<Parameters<typeof BrebEnviarLlave>[0]> = {}) { return render(<BrebEnviarLlave user={actor} base={base} saldoDisponible={20_000} {...props} />); }
async function preview(keyValue = 'persona@example.test') {
  const user = userEvent.setup();
  await user.type(screen.getByLabelText('Llave del destinatario'), keyValue);
  await user.type(screen.getByLabelText('Valor a enviar (COP)'), '5000');
  await user.click(screen.getByRole('button', { name: 'Validar destinatario' }));
  await screen.findByText('TITULAR ***'); return user;
}
async function confirm() {
  const user = await preview(); await user.type(await screen.findByLabelText('PIN transaccional de 6 dígitos'), '025801');
  await user.click(screen.getByRole('button', { name: /Confirmar envío de/ })); return user;
}
beforeEach(() => {
  localStorage.clear(); sesion(); mocks.get.mockReset(); mocks.post.mockReset();
  mocks.get.mockImplementation((path: string) => path === '/api/pin/estado' ? Promise.resolve({ success: true, data: PIN })
    : path.includes('/preparaciones/') ? Promise.resolve({ success: true, data: prep() }) : Promise.resolve({ success: true, data: result() }));
  mocks.post.mockImplementation((path: string) => Promise.resolve({ success: true, data: path.endsWith('/preparar') ? prep() : result() }));
});
afterEach(() => { cleanup(); vi.restoreAllMocks(); });
describe('Envío Bre-B con preparación por operación', () => {
  it('valida cualquier llave sin preregistro y muestra titular/banco/cuenta antes de PIN', async () => {
    show(); await preview();
    expect(screen.getByText('Banco sintético')).toBeInTheDocument(); expect(screen.getByText('***4321')).toBeInTheDocument();
    expect(mocks.post).toHaveBeenCalledExactlyOnceWith(base + '/preparar', { keyValue: 'persona@example.test', monto: 5000 });
    expect(mocks.get.mock.calls.every(([url]) => !String(url).includes('mi-llave') && !String(url).includes('kyc'))).toBe(true);
    expect(mocks.post.mock.calls.filter(([url]) => String(url).endsWith('/confirmar'))).toHaveLength(0);
  });
  it.each([
    ['3001234567', 'PHONE', '3001234567'],
    ['3001234567', 'ID', '3001234567'],
    ['  0012345678  ', 'BCODE', '0012345678'],
    ['0000123456', 'ID', '0000123456'],
    ['@SINTETICO123', 'ALPHA', '@SINTETICO123'],
    ['+573001234567', 'PHONE', '+573001234567'],
  ])('consulta %s sin elegir ni inferir tipo y acepta el tipo %s confirmado por el servidor', async (input, resolvedType, sentValue) => {
    mocks.post.mockImplementation((path: string) => Promise.resolve({ success: true, data: path.endsWith('/preparar')
      ? { ...prep(), keyType: resolvedType, keyValueMasked: '***' + sentValue.slice(-4) } : result() }));
    show();
    expect(screen.queryByLabelText('Tipo de llave')).not.toBeInTheDocument();
    expect(screen.queryByRole('combobox')).not.toBeInTheDocument();
    await preview(input);
    expect(mocks.post).toHaveBeenCalledExactlyOnceWith(base + '/preparar', { keyValue: sentValue, monto: 5000 });
    expect(screen.getByText('TITULAR ***')).toBeInTheDocument();
    expect(screen.getByText('Banco sintético')).toBeInTheDocument();
    expect(screen.getByRole('button', { name: /Confirmar envío de/ })).toBeDisabled();
    expect(mocks.post.mock.calls.filter(([url]) => String(url).endsWith('/confirmar'))).toHaveLength(0);
  });
  it.each([undefined, '', 'MOBILE', 'UNKNOWN'])('rechaza una respuesta con tipo no confirmado (%s) sin ofrecer PIN ni enviar', async keyType => {
    mocks.post.mockResolvedValue({ success: true, data: { ...prep(), keyType } });
    show(); const user = userEvent.setup();
    await user.type(screen.getByLabelText('Llave del destinatario'), '3001234567');
    await user.type(screen.getByLabelText('Valor a enviar (COP)'), '5000');
    await user.click(screen.getByRole('button', { name: 'Validar destinatario' }));
    await screen.findByText('No pudimos confirmar el destino. Vuelve a validarlo.');
    expect(screen.queryByLabelText('PIN transaccional de 6 dígitos')).not.toBeInTheDocument();
    expect(mocks.post).toHaveBeenCalledTimes(1);
  });
  it('una llave numérica no evita revisar el titular ni ingresar un PIN de seis dígitos', async () => {
    mocks.post.mockImplementation((path: string) => Promise.resolve({ success: true, data: path.endsWith('/preparar')
      ? { ...prep(), keyType: 'ID', keyValueMasked: '***4567' } : result() }));
    show(); const user = await preview('3001234567');
    expect(screen.getByText('TITULAR ***')).toBeInTheDocument();
    const button = screen.getByRole('button', { name: /Confirmar envío de/ });
    expect(button).toBeDisabled();
    await user.type(screen.getByLabelText('PIN transaccional de 6 dígitos'), '12345');
    expect(button).toBeDisabled(); fireEvent.click(button);
    expect(mocks.post.mock.calls.filter(([url]) => String(url).endsWith('/confirmar'))).toHaveLength(0);
    await user.type(screen.getByLabelText('PIN transaccional de 6 dígitos'), '6');
    await user.click(button); await screen.findByText('Envío completado');
    expect(mocks.post.mock.calls.filter(([url]) => String(url).endsWith('/confirmar'))).toHaveLength(1);
  });
  it('confirma sólo preparación+PIN, GUID durable, sin guardar llave/titular/PIN', async () => {
    show(); await confirm(); await screen.findByText('Envío completado');
    const call = mocks.post.mock.calls.find(([url]) => String(url).endsWith('/confirmar'))!;
    expect(call[1]).toEqual({ idPreparacion: id, Pin: '025801' }); expect(call[2]['Idempotency-Key']).toMatch(/^[a-f0-9-]{36}$/);
    expect(intencionPendiente(actor, route)).toBeNull();
    expect(Object.keys(localStorage).filter(k => k.startsWith('xpay_operacion_pendiente:'))).toHaveLength(0);
  });
  it('guarda únicamente referencia, importe y huella mientras la respuesta es incierta', async () => {
    mocks.post.mockImplementation((path: string) => path.endsWith('/preparar') ? Promise.resolve({ success: true, data: prep() }) : Promise.reject(new HttpUncertainError('Corte sintético')));
    show(); await confirm(); await screen.findByText('Estamos confirmando tu envío', { selector: 'h4' });
    const i = intencionPendiente(actor, route)!; expect(i.preparacion).toBe(id); expect(i.importe).toBe(5000);
    const raw = JSON.stringify(i); for (const value of ['persona@example.test','TITULAR','Banco sintético','025801',actor.token]) expect(raw).not.toContain(value);
    expect(screen.queryByLabelText('PIN transaccional de 6 dígitos')).not.toBeInTheDocument();
  });
  it('rechaza monto con más de dos decimales o mayor al disponible sin llamar Passport', async () => {
    show(); const user = userEvent.setup(); await user.type(screen.getByLabelText('Llave del destinatario'), '12345');
    await user.type(screen.getByLabelText('Valor a enviar (COP)'), '5000.555'); fireEvent.submit(screen.getByRole('button', { name: 'Validar destinatario' }).closest('form')!);
    expect(mocks.post).not.toHaveBeenCalled(); await user.clear(screen.getByLabelText('Valor a enviar (COP)')); await user.type(screen.getByLabelText('Valor a enviar (COP)'), '25000');
    await user.click(screen.getByRole('button', { name: 'Validar destinatario' })); expect(await screen.findByText('El valor supera el saldo disponible.')).toBeInTheDocument(); expect(mocks.post).not.toHaveBeenCalled();
  });
  it('un preview con monto cambiado no permite confirmar', async () => {
    mocks.post.mockResolvedValue({ success: true, data: { ...prep(), monto: 6000 } }); show();
    const user = userEvent.setup(); await user.type(screen.getByLabelText('Llave del destinatario'), 'persona@example.test'); await user.type(screen.getByLabelText('Valor a enviar (COP)'), '5000');
    await user.click(screen.getByRole('button', { name: 'Validar destinatario' })); await screen.findByText('No pudimos confirmar el destino. Vuelve a validarlo.');
    expect(screen.queryByLabelText('PIN transaccional de 6 dígitos')).not.toBeInTheDocument();
  });
  it.each(['titularNombreMasked','entidadFinanciera','cuentaMasked'])('una validación sin %s no ofrece confirmar un destino incompleto', async campo => {
    mocks.post.mockResolvedValue({success:true,data:{...prep(),[campo]:''}});show();
    const user=userEvent.setup();await user.type(screen.getByLabelText('Llave del destinatario'),'persona@example.test');await user.type(screen.getByLabelText('Valor a enviar (COP)'),'5000');await user.click(screen.getByRole('button',{name:'Validar destinatario'}));
    await screen.findByText('No pudimos confirmar el destino. Vuelve a validarlo.');expect(screen.queryByRole('button',{name:/Confirmar envío de/})).not.toBeInTheDocument();
  });
  it('conserva centavos y muestra exactamente el monto confirmado', async () => {
    mocks.post.mockImplementation((path: string) => Promise.resolve({ success: true, data: path.endsWith('/preparar') ? { ...prep(), monto: 5000.25 } : { ...result(), valor: 5000.25 } }));
    show(); const user = userEvent.setup(); await user.type(screen.getByLabelText('Llave del destinatario'), 'persona@example.test'); await user.type(screen.getByLabelText('Valor a enviar (COP)'), '5000.25'); await user.click(screen.getByRole('button', { name: 'Validar destinatario' })); await screen.findByText('TITULAR ***');
    expect(screen.getByText('$ 5.000,25')).toBeInTheDocument(); await user.type(screen.getByLabelText('PIN transaccional de 6 dígitos'), '025801'); await user.click(screen.getByRole('button', { name: 'Confirmar envío de $ 5.000,25' })); await screen.findByText('Envío completado');
    expect(mocks.post.mock.calls[0][1]).toEqual({ keyValue:'persona@example.test',monto:5000.25 });
  });
  it.each([null, undefined, 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb'])('una respuesta sin preparación correcta (%s) no finaliza el journal', async idPreparacion => {
    mocks.post.mockImplementation((path: string) => Promise.resolve({ success: true, data: path.endsWith('/preparar') ? prep() : { ...result(), idPreparacion } }));
    show(); await confirm(); await screen.findByText('El resultado requiere revisión de XPAY. No repitas el envío.'); expect(intencionPendiente(actor, route)).not.toBeNull(); expect(screen.queryByText('Envío completado')).not.toBeInTheDocument();
  });
  it('estado inesperado conserva el intento y no muestra éxito', async () => {
    mocks.post.mockImplementation((path: string) => Promise.resolve({ success: true, data: path.endsWith('/preparar') ? prep() : result('APROBADO_DESCONOCIDO') }));
    show(); await confirm(); await screen.findByText('El resultado requiere revisión de XPAY. No repitas el envío.'); expect(intencionPendiente(actor, route)).not.toBeNull();
  });
  it('CANCELADO es terminal, libera el journal sin afirmar un envío exitoso', async () => {
    mocks.post.mockImplementation((path: string) => Promise.resolve({ success: true, data: path.endsWith('/preparar') ? prep() : result('CANCELADO') }));
    show(); await confirm(); await screen.findByText('Envío cancelado'); expect(intencionPendiente(actor, route)).toBeNull(); expect(screen.queryByText('Envío completado')).not.toBeInTheDocument();
  });
  it('GET con otra preparación no consulta al proveedor ni finaliza el intento', async () => {
    await prepararIntencion(actor, route, { Monto:5000,idPreparacion:id });mocks.get.mockImplementation((path: string) => Promise.resolve({ success:true,data:path === '/api/pin/estado' ? PIN : { ...result('ENVIADO_PASSPORT'), idPreparacion:'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb' } }));
    show(); await userEvent.click(await screen.findByRole('button',{name:'Consultar resultado'}));await screen.findByText('El resultado requiere revisión de XPAY. No repitas el envío.');expect(mocks.post).not.toHaveBeenCalled();expect(intencionPendiente(actor,route)).not.toBeNull();
  });
  it('doble clic financiero sólo produce un POST y conserva el mismo intento', async () => {
    const done = deferred<{ success: boolean; data: ReturnType<typeof result> }>();
    mocks.post.mockImplementation((path: string) => path.endsWith('/preparar') ? Promise.resolve({ success: true, data: prep() }) : done.promise);
    show(); const user = await preview(); await user.type(screen.getByLabelText('PIN transaccional de 6 dígitos'), '025801');
    const button = screen.getByRole('button', { name: /Confirmar envío de/ }); fireEvent.click(button); fireEvent.click(button);
    await waitFor(() => expect(mocks.post.mock.calls.filter(([url]) => String(url).endsWith('/confirmar'))).toHaveLength(1));
    await act(async () => { done.resolve({ success: true, data: result() }); }); await screen.findByText('Envío completado');
  });
  it('al editar descarta preview/PIN y exige otra validación explícita', async () => {
    show(); const user = await preview(); await user.type(screen.getByLabelText('PIN transaccional de 6 dígitos'), '025801');
    await user.click(screen.getByRole('button', { name: 'Cambiar destino o valor' }));
    expect(screen.queryByText('TITULAR ***')).not.toBeInTheDocument(); expect(screen.queryByLabelText('PIN transaccional de 6 dígitos')).not.toBeInTheDocument(); expect(screen.getByLabelText('Llave del destinatario')).toHaveValue('');
  });
  it('una respuesta tardía del comercio anterior no aparece ni se confirma en el nuevo', async () => {
    const late = deferred<{ success: boolean; data: ReturnType<typeof prep> }>(); mocks.post.mockReturnValue(late.promise);
    const rendered = show({ base: '/api/breb/envios/comercios/7' }); const user = userEvent.setup();
    await user.type(screen.getByLabelText('Llave del destinatario'), 'persona@example.test'); await user.type(screen.getByLabelText('Valor a enviar (COP)'), '5000'); await user.click(screen.getByRole('button', { name: 'Validar destinatario' }));
    rendered.rerender(<BrebEnviarLlave user={actor} base="/api/breb/envios/comercios/8" />);
    await act(async () => { late.resolve({ success: true, data: prep() }); }); expect(screen.queryByText('TITULAR ***')).not.toBeInTheDocument(); expect(screen.getByLabelText('Llave del destinatario')).toHaveValue('');
  });
  it('logout antes de confirmar no manda dinero ni borra una intención', async () => {
    show(); const user = await preview(); await user.type(screen.getByLabelText('PIN transaccional de 6 dígitos'), '025801'); localStorage.removeItem('xpay_token');
    await user.click(screen.getByRole('button', { name: /Confirmar envío de/ })); expect(mocks.post.mock.calls.filter(([url]) => String(url).endsWith('/confirmar'))).toHaveLength(0);
  });
  it('recarga tras timeout recupera por GUID sin preparar ni confirmar otra vez', async () => {
    mocks.post.mockImplementation((path: string) => path.endsWith('/preparar') ? Promise.resolve({ success: true, data: prep() }) : Promise.reject(new HttpUncertainError('Corte')));
    const view = show(); await confirm(); await screen.findByText('Estamos confirmando tu envío', { selector: 'h4' }); const i = intencionPendiente(actor, route)!;
    view.unmount(); mocks.post.mockClear(); show(); await userEvent.click(await screen.findByRole('button', { name: 'Consultar resultado' })); await screen.findByText('Envío completado');
    expect(mocks.get).toHaveBeenCalledWith(base + '/intentos/' + i.key); expect(mocks.post).not.toHaveBeenCalled();
  });
  it('404 recupera la preparación original y reintenta explícitamente con misma GUID y PIN nuevo', async () => {
    const i = await prepararIntencion(actor, route, { Monto: 5000, idPreparacion: id });
    mocks.get.mockImplementation((path: string) => path.includes('/intentos/') ? Promise.reject(new ApiError('No encontrado',404)) : Promise.resolve({ success: true, data: path === '/api/pin/estado' ? PIN : prep() }));
    show(); await userEvent.click(await screen.findByRole('button', { name: 'Consultar resultado' })); await screen.findByText('TITULAR ***');
    expect(mocks.post).not.toHaveBeenCalled(); const user = userEvent.setup(); await user.type(screen.getByLabelText('PIN transaccional de 6 dígitos'), '123456'); await user.click(screen.getByRole('button', { name: 'Reintentar este mismo envío' }));
    await screen.findByText('Envío completado'); expect(mocks.post).toHaveBeenCalledExactlyOnceWith(base + '/confirmar', { idPreparacion: id, Pin: '123456' }, expect.objectContaining({ 'Idempotency-Key': i.intencion.key }),45_000);
  });
  it('flag apagado conserva consulta y resultado pendiente, sin preparar/confirmar', async () => {
    await prepararIntencion(actor, route, { Monto: 5000, idPreparacion: id }); show({ permitirNuevo: false });
    expect(screen.queryByLabelText('Llave del destinatario')).not.toBeInTheDocument(); await userEvent.click(await screen.findByRole('button', { name: 'Consultar resultado' })); await screen.findByText('Envío completado');
    expect(mocks.post).not.toHaveBeenCalled(); expect(screen.queryByRole('button', { name: 'Hacer otro envío' })).not.toBeInTheDocument();
  });
  it('la intención antigua se recupera antes de un envío nuevo sin exigir preregistro', async () => {
    const i = await prepararIntencion(actor, '/api/breb/retiros/real', { Monto: 5000 }); show(); await screen.findByText('Revisa tu retiro anterior');
    expect(screen.queryByLabelText('Llave del destinatario')).not.toBeInTheDocument(); await userEvent.click(screen.getByRole('button', { name: 'Consultar resultado' })); await screen.findByText('Envío completado');
    expect(mocks.get).toHaveBeenCalledWith('/api/breb/retiros/real/intentos/' + i.intencion.key); expect(mocks.post).not.toHaveBeenCalled();
  });
  it('sólo la caducidad confirmada sin reserva permite cerrar explícitamente el intento', async () => {
    await prepararIntencion(actor, route, { Monto: 5000, idPreparacion: id });
    mocks.get.mockImplementation((path: string) => path === '/api/pin/estado' ? Promise.resolve({ success: true, data: PIN }) : path.includes('/intentos/') ? Promise.reject(new ApiError('No encontrado',404)) : Promise.reject(new ApiError('Vencida sin reserva',400,'RESOLUCION_VENCIDA')));
    show(); await userEvent.click(await screen.findByRole('button', { name: 'Consultar resultado' }));
    const cerrar = await screen.findByRole('button', { name: 'Cerrar intento sin envío y validar de nuevo' }); expect(intencionPendiente(actor, route)).not.toBeNull(); expect(mocks.post).not.toHaveBeenCalled();
    await userEvent.click(cerrar); expect(intencionPendiente(actor, route)).toBeNull(); expect(screen.getByLabelText('Llave del destinatario')).toBeInTheDocument();
  });
  it('404 o un error genérico de preparación nunca borra el GUID ni autoriza otro destino', async () => {
    const i = await prepararIntencion(actor, route, { Monto: 5000, idPreparacion: id });
    mocks.get.mockImplementation((path: string) => path === '/api/pin/estado' ? Promise.resolve({ success: true, data: PIN }) : Promise.reject(new ApiError('No encontrado',404)));
    show(); await userEvent.click(await screen.findByRole('button', { name: 'Consultar resultado' })); await screen.findByText('No pudimos recuperar la preparación anterior. Consulta nuevamente o contacta a XPAY antes de enviar.');
    expect(intencionPendiente(actor, route)?.key).toBe(i.intencion.key); expect(screen.queryByRole('button', { name: 'Cerrar intento sin envío y validar de nuevo' })).not.toBeInTheDocument(); expect(mocks.post).not.toHaveBeenCalled();
  });
  it('comercio usa su ruta real y PIN, nunca simular, KYC o Wallet personal', async () => {
    show({ base: '/api/breb/envios/comercios/7' }); await confirm(); await screen.findByText('Envío completado');
    expect(mocks.post.mock.calls.map(([url]) => url)).toEqual(['/api/breb/envios/comercios/7/preparar','/api/breb/envios/comercios/7/confirmar']);
    expect(mocks.get.mock.calls.every(([url]) => url === '/api/pin/estado')).toBe(true);
  });
  it('al cerrar el journal antiguo recupera el nuevo aun con el interruptor apagado', async () => {
    await prepararIntencion(actor, '/api/breb/retiros/real', { Monto: 5000 });
    const nuevo = await prepararIntencion(actor, route, { Monto: 5000, idPreparacion: id }); show({ permitirNuevo: false });
    await userEvent.click(await screen.findByRole('button', { name: 'Consultar resultado' }));
    await screen.findByText('Estamos confirmando tu envío', { selector: 'h4' });
    expect(intencionPendiente(actor, route)?.key).toBe(nuevo.intencion.key);
    await userEvent.click(screen.getByRole('button', { name: 'Consultar resultado' })); await screen.findByText('Envío completado');
    expect(intencionPendiente(actor, route)).toBeNull(); expect(mocks.post).not.toHaveBeenCalled();
  });
  it('la consulta tardía del PIN no se descarta al escribir el destinatario', async () => {
    const late = deferred<{ success: boolean; data: typeof PIN }>(); mocks.get.mockReturnValue(late.promise);
    show(); const user = await preview(); expect(screen.getByText('Consultando tu PIN…')).toBeInTheDocument();
    await act(async () => { late.resolve({ success: true, data: PIN }); }); await user.type(await screen.findByLabelText('PIN transaccional de 6 dígitos'), '025801');
    expect(screen.getByRole('button', { name: /Confirmar envío de/ })).toBeEnabled();
  });
  it('un comercio crea su PIN en el flujo actual sin Perfil personal ni KYC', async () => {
    mocks.get.mockResolvedValue({ success: true, data: { ...PIN, configurado: false } });
    show({ base: '/api/breb/envios/comercios/7' }); const user = await preview();
    expect(screen.getByRole('button', { name: 'Crear PIN' })).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Crear PIN' })); expect(screen.getByLabelText('Contraseña de ingreso')).toBeInTheDocument();
    expect(mocks.get.mock.calls.every(([url]) => url === '/api/pin/estado')).toBe(true);
    expect(mocks.post.mock.calls.map(([url]) => url)).toEqual(['/api/breb/envios/comercios/7/preparar']);
  });
  it('sin persistencia durable no confirma el envío', async () => {
    show(); const user = await preview(); await user.type(screen.getByLabelText('PIN transaccional de 6 dígitos'), '025801');
    const setItem = Storage.prototype.setItem;
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(function(this: Storage, key: string, value: string) {
      if (key.startsWith('xpay_operacion_pendiente:')) throw new Error('Almacenamiento no disponible');
      return setItem.call(this, key, value);
    });
    await user.click(screen.getByRole('button', { name: /Confirmar envío de/ })); await screen.findByText('Almacenamiento no disponible');
    expect(mocks.post.mock.calls.filter(([url]) => String(url).endsWith('/confirmar'))).toHaveLength(0);
    expect(screen.getByLabelText('PIN transaccional de 6 dígitos')).toHaveValue('');
  });
  it('503 incierto conserva el GUID y sólo consulta para recuperar el resultado', async () => {
    mocks.post.mockImplementation((path: string) => path.endsWith('/preparar') ? Promise.resolve({ success:true,data:prep() }) : Promise.reject(new ApiError('Envíos deshabilitados',503)));
    show(); await confirm(); const i = intencionPendiente(actor, route)!;
    await userEvent.click(await screen.findByRole('button',{name:'Consultar resultado'})); await screen.findByText('Envío completado');
    expect(mocks.get).toHaveBeenCalledWith(base+'/intentos/'+i.key);
    expect(mocks.post.mock.calls.filter(([url]) => String(url).endsWith('/confirmar'))).toHaveLength(1);
  });
  it('un PIN cambiado consulta su estado sin repetir confirmación ni perder el GUID', async () => {
    let consultado = false;
    mocks.get.mockImplementation((path: string) => path === '/api/pin/estado' ? Promise.resolve({ success:true,data:{...PIN,bloqueado:consultado,intentosRestantes:consultado?0:5} }) : path.includes('/intentos/') ? Promise.reject(new ApiError('No encontrado',404)) : Promise.resolve({success:true,data:prep()}));
    mocks.post.mockImplementation((path: string) => path.endsWith('/preparar') ? Promise.resolve({success:true,data:prep()}) : (consultado=true,Promise.reject(new ApiError('Verifica nuevamente tu PIN antes de enviar.',400,'PIN_CAMBIADO'))));
    show(); await confirm(); const i = intencionPendiente(actor, route)!;
    await waitFor(()=>expect(mocks.get.mock.calls.filter(([url])=>url==='/api/pin/estado')).toHaveLength(2));
    await userEvent.click(await screen.findByRole('button',{name:'Consultar resultado'})); await screen.findByText('Tu PIN está bloqueado por intentos fallidos. Solicita a XPAY su restablecimiento.');
    expect(intencionPendiente(actor, route)?.key).toBe(i.key); expect(screen.queryByRole('button',{name:'Reintentar este mismo envío'})).not.toBeInTheDocument();
  });
  it('journal corrupto bloquea nuevos envíos y nunca se elimina silenciosamente', async () => {
    const key = 'xpay_operacion_pendiente:v1:36:46:' + encodeURIComponent(route); localStorage.setItem(key,'corrupto'); show();
    await screen.findByText('No pudimos recuperar tu operación. Contacta a XPAY antes de repetir un envío.'); expect(screen.queryByRole('button', { name: 'Validar destinatario' })).not.toBeInTheDocument(); expect(localStorage.getItem(key)).toBe('corrupto');
  });
});
