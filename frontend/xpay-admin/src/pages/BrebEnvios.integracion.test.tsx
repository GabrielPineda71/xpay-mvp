import { beforeEach, afterEach, describe, it, expect, vi } from 'vitest';
import { act, render, screen, waitFor, cleanup } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { UserWalletPage } from './UserWalletPage.tsx';
import { MiComercioPage } from './MiComercioPage.tsx';
import { ProfilePage } from './ProfilePage.tsx';
import { WalletLlaveBrebAviso } from '../components/wallet/WalletLlaveBrebAviso.tsx';
import { UserPrimaryActions } from '../components/wallet/UserPrimaryActions.tsx';
import { prepararIntencion } from '../utils/intencionFinanciera.ts';
import { ApiError } from '../api/client.ts';
const api = vi.hoisted(() => ({ get: vi.fn(), post: vi.fn() }));
const auth = vi.hoisted(() => ({ user: { idUsuario: 36, idPersona: 46, usuario: 'synthetic_operator', roles: ['USUARIO_FINAL'], token: 'synthetic-token-only', estado:'ACTIVO',requiereCambioClave:false } }));
vi.mock('../auth/AuthContext.tsx', async () => ({ ...await vi.importActual('../auth/AuthContext.tsx'), useAuth: () => ({ user: auth.user }) }));
vi.mock('../api/client.ts', async () => ({ ...await vi.importActual('../api/client.ts'), get: (...args: unknown[]) => api.get(...args), post: (...args: unknown[]) => api.post(...args), patch: vi.fn() }));
vi.mock('qrcode', () => ({ default: { toDataURL: vi.fn().mockResolvedValue('data:image/png;base64,c3ludGhldGlj') } }));
vi.mock('html5-qrcode', () => ({ Html5Qrcode: class { start() { return Promise.resolve(); } stop() { return Promise.resolve(); } clear() {} } }));
let enabled = true; let permitted = true;
const pin = { configurado: true,bloqueado:false,restablecido:false,intentosRestantes:5,longitudRequerida:6,requiereActualizacion:false };
function routed(path: string) {
  if (path === '/api/breb/envios/config') return Promise.resolve({success:true,data:{habilitado:enabled}});
  if (path === '/api/pin/estado') return Promise.resolve({success:true,data:pin});
  if (path === '/api/wallets/mi-wallet') return Promise.resolve({success:true,data:{idWallet:52,idPersona:46,nombreWallet:'Synthetic Wallet',estado:'ACTIVA'}});
  if (path === '/api/reportes/mi-estado-cuenta') return Promise.resolve({success:true,data:{idWallet:52,nombreWallet:'Synthetic Wallet',estado:'ACTIVA',saldoDisponible:20000,saldoRetenido:0,movimientos:[]}});
  if (path === '/api/kyc/mi-estado') return Promise.resolve({success:true,data:{estadoKyc:'APROBADO'}});
  if (path === '/api/breb/mi-llave' || path.startsWith('/api/breb/mi-llave/comercio')) return Promise.resolve({success:true,data:null});
  if (path === '/api/comercio/mi-scope') return Promise.resolve({success:true,data:{idUsuario:36,rolComercio:'ADMIN_COMERCIO',idComercioAliado:6,idComercioExistente:7,puedeEnviarBreb:permitted,puedeDisponerRecursos:true,puedeVerTodoComercio:true}});
  if (path === '/api/comercio/dashboard') return Promise.resolve({success:true,data:{saldoDisponible:20000,totalVentas:0,valorTotalVentas:0,ventasContingencia:0,ventasLiquidadas:0}});
  if (path.startsWith('/api/comercio/ventas?') || path.startsWith('/api/comercios/retiros')) return Promise.resolve({success:true,data:{items:[]}});
  if (path.startsWith('/api/comercio/ventas-disponibilidad/resumen')) return Promise.resolve({success:true,data:{totalNoDisponibleBruto:0,totalDisponibleBruto:0,totalLiquidado:0,cantidadNoDisponible:0,valorEstimadoProximaLiberacion:0}});
  if (path === '/api/usuarios/mi-perfil') return Promise.resolve({success:true,data:{usuario:auth.user.usuario,primerNombre:'SYNTHETIC',primerApellido:'OPERATOR',email:'synthetic@example.test',emailVerificado:true,celularVerificado:false,identidadVerificada:true}});
  return Promise.resolve({success:true,data:[]});
}
function renderWallet() { return render(<MemoryRouter initialEntries={['/mi-wallet?tab=retirar-breb']}><UserWalletPage /></MemoryRouter>); }
beforeEach(() => { localStorage.clear();localStorage.setItem('xpay_user',JSON.stringify(auth.user));localStorage.setItem('xpay_token',auth.user.token);enabled=true;permitted=true;api.get.mockReset();api.get.mockImplementation(routed);api.post.mockReset(); });
afterEach(cleanup);
describe('Integración del envío Bre-B habilitado por servidor', () => {
  it('Wallet abre desde el alias antiguo sin llave propia registrada', async () => {
    renderWallet(); await screen.findByRole('heading',{name:'Enviar a llave Bre-B'});
    expect(screen.getByLabelText('Llave del destinatario')).toBeInTheDocument();expect(screen.queryByRole('button',{name:'Registrar mi llave en Perfil'})).not.toBeInTheDocument();expect(api.post).not.toHaveBeenCalled();
  });
  it.each(['USUARIO', 'COMERCIO'])('el formulario de %s consulta una llave numérica sin selector y conserva titular y PIN', async tipo => {
    const target = tipo === 'COMERCIO' ? '/api/breb/envios/comercios/7' : '/api/breb/envios/usuarios';
    const preparation = { idPreparacion: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa', monto: 5000, moneda: 'COP',
      keyType: tipo === 'COMERCIO' ? 'BCODE' : 'ID', keyValueMasked: '***5678', titularNombreMasked: 'DESTINO ***',
      entidadFinanciera: 'Banco de prueba', cuentaMasked: '***4321', vigenteHasta: new Date(Date.now()+300000).toISOString() };
    api.post.mockResolvedValue({ success: true, data: preparation });
    if(tipo === 'COMERCIO') render(<MiComercioPage />); else renderWallet();
    const user=userEvent.setup();
    await user.type(await screen.findByLabelText('Llave del destinatario'), '0012345678');
    expect(screen.queryByLabelText('Tipo de llave')).not.toBeInTheDocument();
    await user.type(screen.getByLabelText('Valor a enviar (COP)'), '5000');
    await user.click(screen.getByRole('button',{name:'Validar destinatario'}));
    await screen.findByText('DESTINO ***');
    expect(screen.getByText('Banco de prueba')).toBeInTheDocument();
    expect(api.post).toHaveBeenCalledExactlyOnceWith(target+'/preparar',{keyValue:'0012345678',monto:5000});
    expect(await screen.findByLabelText('PIN transaccional de 6 dígitos')).toBeInTheDocument();
    expect(screen.getByRole('button',{name:/Confirmar envío de/})).toBeDisabled();
  });
  it('flag apagado conserva el carril anterior, sin hacer envíos nuevos', async () => {
    enabled=false;renderWallet();await screen.findByRole('button',{name:'Registrar mi llave en Perfil'});expect(screen.queryByRole('heading',{name:'Enviar a llave Bre-B'})).not.toBeInTheDocument();expect(api.post).not.toHaveBeenCalled();
  });
  it.each([404,503])('un fallo HTTP %s de configuración no se confunde con OFF ni pide llave propia', async status => {
    let falla = true;
    api.get.mockImplementation((path:string)=>path==='/api/breb/envios/config' && falla ? Promise.reject(new ApiError('Indisponible',status)) : routed(path));
    renderWallet(); await screen.findByRole('button',{name:'Consultar disponibilidad'});
    expect(screen.queryByRole('button',{name:'Registrar mi llave en Perfil'})).not.toBeInTheDocument();expect(screen.queryByRole('button',{name:'Validar destinatario'})).not.toBeInTheDocument();expect(api.post).not.toHaveBeenCalled();
    falla=false;await userEvent.click(screen.getByRole('button',{name:'Consultar disponibilidad'}));await screen.findByLabelText('Llave del destinatario');expect(api.post).not.toHaveBeenCalled();
  });
  it('durante la consulta inicial no muestra registro de llave ni otro carril', async () => {
    let resolver!:(value:unknown)=>void;const esperando=new Promise(done=>{resolver=done;});
    api.get.mockImplementation((path:string)=>path==='/api/breb/envios/config'?esperando:routed(path));
    renderWallet();await screen.findByText('Consultando disponibilidad de envíos Bre-B…');expect(screen.queryByRole('button',{name:'Registrar mi llave en Perfil'})).not.toBeInTheDocument();expect(api.post).not.toHaveBeenCalled();
    await act(async()=>{resolver({success:true,data:{habilitado:true}});});await screen.findByLabelText('Llave del destinatario');
  });
  it('con configuración indisponible sigue visible la recuperación del retiro antiguo', async () => {
    await prepararIntencion(auth.user,'/api/breb/retiros/real',{Monto:5000});
    api.get.mockImplementation((path:string)=>path==='/api/breb/envios/config'?Promise.reject(new ApiError('Indisponible',503)):routed(path));
    renderWallet();await screen.findByRole('button',{name:'Consultar disponibilidad'});await screen.findByText('Revisa tu retiro anterior');expect(screen.getByRole('button',{name:'Consultar resultado'})).toBeInTheDocument();expect(screen.queryByRole('button',{name:'Registrar mi llave en Perfil'})).not.toBeInTheDocument();expect(api.post).not.toHaveBeenCalled();
  });
  it('tras recuperar el carril histórico vuelve al envío nuevo, sin perpetuar preregistro', async () => {
    await prepararIntencion(auth.user,'/api/breb/retiros/real',{Monto:5000});
    api.get.mockImplementation((path:string)=>path==='/api/breb/mi-llave'?Promise.resolve({success:true,data:{idBrebLlave:8,tipoSujeto:'USUARIO',keyType:'ID',keyValueMasked:'***4321',estado:'VALIDADA',resolucionVerificadaPassport:true}}):path.startsWith('/api/breb/retiros/real/intentos/')?Promise.resolve({success:true,data:{idBrebRetiro:57,valor:5000,moneda:'COP',estado:'LIQUIDADO',fechaSolicitud:'2026-12-01T12:00:00Z'}}):routed(path));
    renderWallet();await userEvent.click(await screen.findByRole('button',{name:'Continuar el retiro anterior'}));await userEvent.click(await screen.findByRole('button',{name:'Ver mis retiros'}));await screen.findByText('Retiro completado.');
    await userEvent.click(screen.getByRole('button',{name:'Hacer otro retiro'}));await screen.findByLabelText('Llave del destinatario');expect(screen.queryByRole('button',{name:'Registrar mi llave en Perfil'})).not.toBeInTheDocument();expect(api.post).not.toHaveBeenCalled();
  });
  it('el error de configuración del comercio no ofrece preregistro ni simulación', async () => {
    api.get.mockImplementation((path:string)=>path==='/api/breb/envios/config'?Promise.reject(new ApiError('Indisponible',503)):routed(path));
    render(<MiComercioPage />);await screen.findByRole('button',{name:'Consultar disponibilidad'});expect(screen.queryByText('Registrar llave Bre-B')).not.toBeInTheDocument();expect(screen.queryByText('Solicitar retiro simulado')).not.toBeInTheDocument();expect(api.post).not.toHaveBeenCalled();
  });
  it('el error de configuración en Perfil mantiene información visible sin solicitar llave propia', async () => {
    api.get.mockImplementation((path:string)=>path==='/api/breb/envios/config'?Promise.reject(new ApiError('Indisponible',503)):routed(path));
    render(<MemoryRouter><ProfilePage /></MemoryRouter>);await screen.findByRole('button',{name:'Consultar disponibilidad'});expect(screen.getByRole('heading',{name:'Mi información'})).toBeInTheDocument();expect(screen.queryByRole('heading',{name:'Mi llave Bre-B'})).not.toBeInTheDocument();expect(api.post).not.toHaveBeenCalled();
  });
  it('flag apagado mantiene visible una intención del carril nuevo para recuperarla', async () => {
    enabled=false;await prepararIntencion(auth.user,'/api/breb/envios/usuarios/confirmar',{Monto:5000,idPreparacion:'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa'});renderWallet();await screen.findByRole('button',{name:'Consultar resultado'});
    expect(screen.queryByRole('button',{name:'Registrar mi llave en Perfil'})).not.toBeInTheDocument();expect(screen.queryByLabelText('Llave del destinatario')).not.toBeInTheDocument();expect(api.post).not.toHaveBeenCalled();
  });
  it('comercio muestra el nuevo carril con su saldo y oculta registro/simulación', async () => {
    render(<MiComercioPage />);await screen.findByRole('heading',{name:'Enviar a llave Bre-B'});expect(screen.queryByText('Registrar llave Bre-B')).not.toBeInTheDocument();expect(screen.queryByText('Solicitar retiro simulado')).not.toBeInTheDocument();expect(screen.getByText(/Desde Wallet del comercio/)).toBeInTheDocument();expect(api.post).not.toHaveBeenCalled();
  });
  it('el permiso de envío del comercio sigue siendo obligatorio', async () => {
    permitted=false;render(<MiComercioPage />);await screen.findByText('Saldo disponible');await waitFor(()=>expect(api.get).toHaveBeenCalledWith('/api/breb/envios/config'));expect(screen.queryByRole('heading',{name:'Enviar a llave Bre-B'})).not.toBeInTheDocument();expect(api.post).not.toHaveBeenCalled();
  });
  it('Perfil y aviso dejan de pedir llave propia con el nuevo carril habilitado', async () => {
    render(<MemoryRouter><ProfilePage /><WalletLlaveBrebAviso /></MemoryRouter>);await waitFor(()=>expect(api.get).toHaveBeenCalledWith('/api/breb/envios/config'));await waitFor(()=>expect(screen.queryByRole('heading',{name:'Mi llave Bre-B'})).not.toBeInTheDocument());expect(screen.queryByRole('complementary',{name:'Llave Bre-B para retiros'})).not.toBeInTheDocument();expect(api.post).not.toHaveBeenCalled();
  });
  it('la acción nueva conserva navegación compatible sin exponer texto de llave propia', () => {
    const action=vi.fn();render(<UserPrimaryActions onAction={action} brebEnviosHabilitado />);screen.getByLabelText('Enviar a llave Bre-B').click();expect(action).toHaveBeenCalledWith('withdraw-breb-real');expect(screen.queryByText('Retirar a mi llave Bre-B')).not.toBeInTheDocument();
  });
});
