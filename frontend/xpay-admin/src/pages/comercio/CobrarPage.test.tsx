import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { CobrarPage } from './CobrarPage.tsx';
import { ApiError, HttpUncertainError } from '../../api/client.ts';
import { intencionPendiente } from '../../utils/intencionFinanciera.ts';
import { prepararQrFijo } from '../../utils/intencionQrFijo.ts';

const mocked = vi.hoisted(() => ({ crear: vi.fn(), recuperar: vi.fn(), resumen: vi.fn(), sedes: vi.fn(), consultar: vi.fn(), fijos: vi.fn(), ingresos: vi.fn(), crearFijo: vi.fn(),
  user: { idUsuario: 101, idPersona: 201, usuario: 'comercio-sintetico', estado: 'ACTIVO', roles: ['COMERCIO'], token: 'TOKEN-SINTETICO', requiereCambioClave: false } }));
vi.mock('../../auth/AuthContext.tsx', () => ({ useAuth: () => ({ user: mocked.user }) }));
vi.mock('../../api/pasarela.ts', async () => ({ ...await vi.importActual('../../api/pasarela.ts'), crearCobro: mocked.crear, recuperarCobro: mocked.recuperar,
  resumenCobros: mocked.resumen, listarEstablecimientos: mocked.sedes, consultarCobro: mocked.consultar,
  listarQrFijos: mocked.fijos, listarIngresos: mocked.ingresos, crearQrFijo: mocked.crearFijo }));
vi.mock('qrcode', () => ({ default: { toDataURL: vi.fn().mockResolvedValue('data:image/png;base64,cXI=') } }));
const id = '47869ea7-e6c1-4da8-9887-96644ea54016';
const cobro = { idPublico: id, referenciaPedido: 'PEDIDO-1', monto: 5000, moneda: 'COP', estado: 'PENDING', checkoutUrl: 'https://app.example/pagar/seguro', qrData: 'qr-sintetico', venceUtc: '2099-01-01T10:00:00Z', creadoUtc: '2026-12-04T10:00:00Z' };
function sesion() { localStorage.setItem('xpay_user', JSON.stringify(mocked.user)); localStorage.setItem('xpay_token', mocked.user.token); }
function abrir() { return render(<MemoryRouter><CobrarPage /></MemoryRouter>); }
async function completar() {
  await screen.findByRole('button', { name: 'Generar QR del pedido' });
  await waitFor(() => expect(screen.getByRole('combobox', { name: 'Sede' })).toHaveValue('7'));
  await userEvent.type(screen.getByRole('spinbutton', { name: /Valor a cobrar/ }), '5000');
  await userEvent.type(screen.getByRole('textbox', { name: 'Pedido o factura' }), 'PEDIDO-1');
}
beforeEach(() => {
  localStorage.clear(); sesion();
  mocked.crear.mockReset().mockResolvedValue(cobro); mocked.recuperar.mockReset().mockResolvedValue(cobro);
  mocked.consultar.mockReset().mockResolvedValue(cobro); mocked.resumen.mockReset().mockResolvedValue({ totalCobros: 0, puedeCrearCobros: true });
  mocked.sedes.mockReset().mockResolvedValue([{ idEstablecimiento: 7, nombre: 'Sede autorizada' }]);
  mocked.fijos.mockReset().mockResolvedValue([]); mocked.ingresos.mockReset().mockResolvedValue([]); mocked.crearFijo.mockReset();
});
describe('POS: emisión y recuperación de cobros', () => {
  it('genera un QR bancario ligado al pedido, sede y valor sin registro personal ni datos técnicos', async () => {
    mocked.crear.mockResolvedValue({...cobro,idEstablecimiento:7,nombreEstablecimiento:'Sede autorizada'});
    mocked.consultar.mockResolvedValue({...cobro,idEstablecimiento:7,nombreEstablecimiento:'Sede autorizada'});
    abrir();await completar();expect(screen.getByText('Información adicional (opcional)').closest('details')).not.toHaveAttribute('open');
    await userEvent.click(screen.getByRole('button',{name:'Generar QR del pedido'}));await screen.findByRole('img',{name:'QR bancario para pagar'});
    expect(mocked.crear).toHaveBeenCalledExactlyOnceWith({monto:5000,referenciaPedido:'PEDIDO-1',descripcion:null,idEstablecimiento:7,compradorNombre:null,compradorEmail:null},expect.objectContaining({'Idempotency-Key':expect.any(String),Authorization:'Bearer TOKEN-SINTETICO'}));
    expect(screen.getByText('Sede autorizada')).toBeInTheDocument();expect(screen.getByRole('link',{name:'Abrir página de pago'})).toBeInTheDocument();
    expect(document.body.textContent).not.toMatch(/JSON|Veriff|registrar.*llave|biometría/i);
  });
  it('dos clics rápidos no generan dos solicitudes', async () => {
    let resolve!:(value:typeof cobro)=>void;mocked.crear.mockImplementation(()=>new Promise(done=>{resolve=done;}));
    abrir();await completar();const boton=screen.getByRole('button',{name:'Generar QR del pedido'});fireEvent.click(boton);fireEvent.click(boton);
    await waitFor(()=>expect(mocked.crear).toHaveBeenCalledTimes(1));await act(async()=>resolve(cobro));await screen.findByText('Detalle del cobro');
  });
  it('en mostrador conserva la referencia automática después de una respuesta perdida', async () => {
    mocked.crear.mockRejectedValue(new HttpUncertainError('Corte sintético'));
    mocked.recuperar.mockImplementation(()=>Promise.resolve({...cobro,referenciaPedido:mocked.crear.mock.calls[0][0].referenciaPedido}));
    abrir();await screen.findByRole('combobox',{name:'Sede'});await waitFor(()=>expect(screen.getByRole('combobox',{name:'Sede'})).toHaveValue('7'));
    await userEvent.click(screen.getByRole('checkbox',{name:'Generar una referencia de mostrador'}));await userEvent.type(screen.getByRole('spinbutton',{name:/Valor a cobrar/}),'5000');
    const texto=screen.getByText(/^Referencia: POS-/).textContent!;await userEvent.click(screen.getByRole('button',{name:'Generar QR del pedido'}));await screen.findByText('Retomemos tu cobro');
    expect(mocked.crear.mock.calls[0][0].referenciaPedido).toBe(texto.slice('Referencia: '.length));
    await userEvent.click(screen.getByRole('button',{name:'Consultar cobro pendiente'}));expect(mocked.crear).toHaveBeenCalledTimes(1);
  });
  it('nunca presenta una generación incierta como un pedido pagado o un QR utilizable', async () => {
    const sinQr={...cobro,estado:'GENERATION_UNCERTAIN',qrData:null};mocked.crear.mockResolvedValue(sinQr);mocked.consultar.mockResolvedValue(sinQr);
    abrir();await completar();await userEvent.click(screen.getByRole('button',{name:'Generar QR del pedido'}));await screen.findByText('Estamos preparando el QR de este pedido. Actualiza su estado sin crear otro cobro.');
    expect(screen.queryByRole('img',{name:/QR bancario/})).not.toBeInTheDocument();expect(screen.queryByText('Pago confirmado por el banco.')).not.toBeInTheDocument();
  });
  it('respuesta perdida conserva GUID y se recupera por GET incluso después de remontar', async () => {
    mocked.crear.mockRejectedValue(new HttpUncertainError('Se perdió la respuesta'));
    const vista = abrir(); await completar(); await userEvent.click(screen.getByRole('button', { name: 'Generar QR del pedido' }));
    await screen.findByText('Retomemos tu cobro');
    const pendiente = intencionPendiente(mocked.user, '/api/comercio/pasarela/cobros')!;
    expect(pendiente.importe).toBe(5000);
    expect(mocked.crear.mock.calls[0][1]['Idempotency-Key']).toBe(pendiente.key);
    vista.unmount(); abrir(); await screen.findByText('Retomemos tu cobro');
    await userEvent.click(screen.getByRole('button', { name: 'Consultar cobro pendiente' }));
    await screen.findByText('Detalle del cobro');
    expect(mocked.recuperar).toHaveBeenCalledWith(pendiente.key); expect(mocked.crear).toHaveBeenCalledTimes(1);
    expect(intencionPendiente(mocked.user, '/api/comercio/pasarela/cobros')).toBeNull();
  });
  it('503 no ofrece generación ni QR ficticio', async () => {
    mocked.resumen.mockRejectedValue(new ApiError('off', 503)); abrir();
    await screen.findByText('Cobros bancarios no habilitados.');
    expect(screen.queryByRole('button', { name: 'Generar QR del pedido' })).not.toBeInTheDocument(); expect(mocked.crear).not.toHaveBeenCalled();
  });
  it('un rechazo de permisos no se presenta como un cobro creado', async () => {
    mocked.resumen.mockRejectedValue(new ApiError('sin permiso', 403)); abrir();
    await screen.findByText('Tu perfil no tiene permiso para esta opción.'); expect(mocked.crear).not.toHaveBeenCalled();
  });
  it('factura existente definitiva conserva los campos y remite al cobro previo, sin otro intento',async()=>{
    mocked.crear.mockRejectedValue(new ApiError('La factura ya tiene un cobro.',409,'PEDIDO_YA_EXISTE'));
    abrir();await completar();await userEvent.click(screen.getByRole('button',{name:'Generar QR del pedido'}));
    const link=await screen.findByRole('link',{name:'Consultar factura existente'});expect(link).toHaveAttribute('href','/comercio/cobros?referenciaPedido=PEDIDO-1&idEstablecimiento=7');expect(screen.getByRole('textbox',{name:'Pedido o factura'})).toHaveValue('PEDIDO-1');expect(screen.getByRole('combobox',{name:'Sede'})).toHaveValue('7');
    expect(intencionPendiente(mocked.user,'/api/comercio/pasarela/cobros')).toBeNull();expect(screen.getByRole('button',{name:'Generar QR del pedido'})).toBeDisabled();expect(mocked.crear).toHaveBeenCalledTimes(1);
  });
  it('un409genérico conserva GUID y requiere consulta, sin fabricar otro pedido',async()=>{
    mocked.crear.mockRejectedValue(new ApiError('Conflicto incierto',409));abrir();await completar();await userEvent.click(screen.getByRole('button',{name:'Generar QR del pedido'}));await screen.findByText('Retomemos tu cobro');
    expect(intencionPendiente(mocked.user,'/api/comercio/pasarela/cobros')).not.toBeNull();expect(screen.queryByRole('link',{name:'Consultar factura existente'})).not.toBeInTheDocument();expect(mocked.crear).toHaveBeenCalledTimes(1);
  });
  it('la emisión fija está cerrada por defecto sin ocultar cobros dinámicos autorizados',async()=>{
    abrir();await completar();expect(screen.queryByRole('tab',{name:'QR fijo'})).not.toBeInTheDocument();expect(screen.queryByRole('tab',{name:'Consultar QR fijo'})).not.toBeInTheDocument();expect(mocked.crearFijo).not.toHaveBeenCalled();
  });
  it('permiso específico permite crear QR fijo sin depender del permiso dinámico',async()=>{
    mocked.resumen.mockResolvedValue({puedeCrearCobros:false,puedeCrearQrFijos:true});abrir();await userEvent.click(await screen.findByRole('tab',{name:'QR fijo'}));expect(await screen.findByRole('button',{name:'Crear QR fijo'})).toBeInTheDocument();expect(mocked.crearFijo).not.toHaveBeenCalled();
  });
  it('con emisión fija cerrada mantiene accesible la consulta de un journal previo',async()=>{
    await prepararQrFijo(mocked.user,'Mostrador sintético',7);abrir();await userEvent.click(await screen.findByRole('tab',{name:'Consultar QR fijo'}));
    expect(await screen.findByRole('button',{name:'Consultar QR pendiente'})).toBeInTheDocument();expect(screen.queryByRole('button',{name:'Crear QR fijo'})).not.toBeInTheDocument();expect(mocked.crearFijo).not.toHaveBeenCalled();
  });
  it('sin persistencia durable no emite un pedido', async () => {
    abrir(); await completar();
    const guardar = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new DOMException('lleno', 'QuotaExceededError'); });
    try { await userEvent.click(screen.getByRole('button', { name: 'Generar QR del pedido' })); await screen.findByText('No pudimos guardar la solicitud en este dispositivo. No se ha enviado el cobro.'); expect(mocked.crear).not.toHaveBeenCalled(); }
    finally { guardar.mockRestore(); }
  });
  it.each([false, undefined])('sin habilitación explícita (%s) conserva el historial y bloquea crear sin journal nuevo', async habilitada => {
    mocked.resumen.mockResolvedValue({ totalCobros: 5000, puedeCrearCobros: habilitada });
    mocked.fijos.mockResolvedValue([{idPublico:id,nombre:'QR ya emitido',estado:'ACTIVE',qrData:'QR-SINTETICO',idEstablecimiento:7,creadoUtc:'2026-12-04T10:00:00Z'}]);
    mocked.ingresos.mockResolvedValue([{ idPublico: id, idQrFijoPublico: id, estado: 'PAID', monto: 5000, moneda: 'COP', fecha: '2026-12-04T10:00:00Z' }]);
    abrir(); await screen.findByText('Los nuevos cobros requieren habilitación de XPAY.');
    expect(screen.getByRole('button', { name: 'Generar QR del pedido' })).toBeDisabled();
    expect(screen.queryByRole('spinbutton', { name: /Valor a cobrar/ })).not.toBeInTheDocument();
    await userEvent.click(await screen.findByRole('tab', { name: 'Consultar QR fijo' }));
    expect(await screen.findByText('$ 5.000 COP')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Crear QR fijo' })).not.toBeInTheDocument();
    expect(mocked.crear).not.toHaveBeenCalled(); expect(mocked.crearFijo).not.toHaveBeenCalled();
    expect(intencionPendiente(mocked.user, '/api/comercio/pasarela/cobros')).toBeNull();
  });
});
