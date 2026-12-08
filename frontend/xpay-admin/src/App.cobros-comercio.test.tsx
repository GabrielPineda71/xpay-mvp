// Rutas reales con respuestas sintéticas. Nunca accede a bancos ni crea pagos.
import { beforeEach,afterEach,it,expect,vi } from 'vitest';
import { render,screen,waitFor,within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import App from './App.tsx';
const api=vi.hoisted(()=>({get:vi.fn(),post:vi.fn(),crear:vi.fn(),consultar:vi.fn(),resumen:vi.fn(),sedes:vi.fn()}));
vi.mock('./api/client.ts',async()=>({...await vi.importActual('./api/client.ts'),get:api.get,post:api.post}));
vi.mock('./api/pasarela.ts',async()=>({...await vi.importActual('./api/pasarela.ts'),crearCobro:api.crear,consultarCobro:api.consultar,resumenCobros:api.resumen,listarEstablecimientos:api.sedes}));
vi.mock('qrcode',()=>({default:{toDataURL:vi.fn().mockResolvedValue('data:image/png;base64,c3ludGhldGlj')}}));
let enabled=true;
const actor={idUsuario:71,idPersona:171,usuario:'operador-sintetico',roles:['COMERCIO'],token:'synthetic-only-token',estado:'ACTIVO',requiereCambioClave:false,requierePerfil:false};
const scope={idUsuario:71,rolComercio:'ADMIN_COMERCIO',idComercioAliado:21,idComercioExistente:31,puedeEnviarBreb:true,puedeVerTodoComercio:true,puedeDisponerRecursos:true};
const cobro={idPublico:'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',referenciaPedido:'FACTURA-27',monto:5000,moneda:'COP',estado:'PENDING',checkoutUrl:'https://app.example.test/pagar/synthetic',qrData:'qr-sintetico-bancario',creadoUtc:'2026-12-08T12:00:00Z',venceUtc:'2099-12-08T12:00:00Z',idEstablecimiento:42,nombreEstablecimiento:'Sede Norte'};
beforeEach(()=>{
 vi.stubEnv('VITE_XPAY_ENV','PROD');enabled=true;localStorage.clear();sessionStorage.clear();localStorage.setItem('xpay_user',JSON.stringify(actor));localStorage.setItem('xpay_token',actor.token);window.history.replaceState({},'','/mi-comercio');
 api.get.mockReset().mockImplementation((path:string)=>{
  if(path==='/api/comercio/pasarela/capacidades')return Promise.resolve({success:true,data:{fullGatewayAvailable:enabled}});
  if(path==='/api/comercio/mi-scope')return Promise.resolve({success:true,data:scope});
  if(path==='/api/comercio/dashboard')return Promise.resolve({success:true,data:{saldoDisponible:20000,totalVentas:0,valorTotalVentas:0,ventasContingencia:0,ventasLiquidadas:0}});
  if(path==='/api/breb/envios/config')return Promise.resolve({success:true,data:{habilitado:true}});
  if(path==='/api/pin/estado')return Promise.resolve({success:true,data:{configurado:true,bloqueado:false,restablecido:false,intentosRestantes:5,longitudRequerida:6,requiereActualizacion:false}});
  if(path==='/api/comercio/mi-qr')return Promise.resolve({success:true,data:[{idQr:51,codigoQr:'XPAY-SYNTHETIC-QR',idTienda:61,nombreTienda:'Tienda XPAY',estado:'ACTIVO'}]});
  if(path.includes('mi-llave'))return Promise.resolve({success:true,data:null});
  if(path.includes('ultimo-id'))return Promise.resolve({success:true,data:{idVentaQr:0}});
  if(path.includes('/resumen'))return Promise.resolve({success:true,data:{totalNoDisponibleBruto:0,totalDisponibleBruto:0,totalLiquidado:0,cantidadNoDisponible:0,valorEstimadoProximaLiberacion:0}});
  return Promise.resolve({success:true,data:[]});
 });
 api.post.mockReset();api.crear.mockReset().mockResolvedValue(cobro);api.consultar.mockReset().mockResolvedValue(cobro);api.resumen.mockReset().mockResolvedValue({puedeCrearCobros:true,totalCobros:0,totalQrFijo:0,cobrosPendientes:0});api.sedes.mockReset().mockResolvedValue([{idEstablecimiento:41,nombre:'Sede Centro'},{idEstablecimiento:42,nombre:'Sede Norte'}]);
});
afterEach(()=>vi.unstubAllEnvs());
it('administrador comercio encuentra el cobro bancario desde el menú y el encabezado, separado del QR XPAY',async()=>{
 render(<App/>);const resumen=await screen.findByRole('region',{name:'Resumen de cobros bancarios'});
 expect(within(resumen).getByRole('link',{name:'Cobrar con QR'})).toHaveAttribute('href','/comercio/cobrar');expect(screen.getAllByRole('link',{name:'Cobrar con QR'})).toHaveLength(2);
 expect(await screen.findByRole('heading',{name:'QR para pagar con XPAY'})).toBeInTheDocument();expect(screen.getByText('Para clientes que pagan desde su Wallet XPAY.')).toBeInTheDocument();
 expect(screen.queryByText('Copiar JSON')).not.toBeInTheDocument();expect(api.crear).not.toHaveBeenCalled();expect(api.post).not.toHaveBeenCalled();
});
it('recorre pedido+sede+monto hasta el QR bancario sin exigir Wallet personal o Veriff',async()=>{
 render(<App/>);const resumen=await screen.findByRole('region',{name:'Resumen de cobros bancarios'});await userEvent.click(within(resumen).getByRole('link',{name:'Cobrar con QR'}));
 await screen.findByRole('textbox',{name:'Pedido o factura'});await userEvent.type(screen.getByRole('textbox',{name:'Pedido o factura'}),'FACTURA-27');await userEvent.selectOptions(screen.getByRole('combobox',{name:'Sede'}),'42');await userEvent.type(screen.getByRole('spinbutton',{name:/Valor a cobrar/}),'5000');await userEvent.click(screen.getByRole('button',{name:'Generar QR del pedido'}));
 await screen.findByRole('img',{name:'QR bancario para pagar'});expect(window.location.pathname).toBe('/comercio/cobrar');expect(screen.getByText('Sede Norte')).toBeInTheDocument();expect(api.crear).toHaveBeenCalledTimes(1);expect(api.crear.mock.calls[0][0]).toMatchObject({referenciaPedido:'FACTURA-27',idEstablecimiento:42,monto:5000});
 expect(api.get.mock.calls.some(([path])=>/\/api\/(kyc|usuarios\/mi-perfil|wallets\/mi-wallet)/.test(path))).toBe(false);expect(api.post).not.toHaveBeenCalled();
});
it('capacidad apagada conserva la navegación anterior y no ofrece QR bancario inventado',async()=>{
 enabled=false;render(<App/>);await screen.findByRole('heading',{name:'QR para pagar con XPAY'});await waitFor(()=>expect(api.get).toHaveBeenCalledWith('/api/comercio/pasarela/capacidades'));
 expect(screen.queryByRole('link',{name:'Cobrar con QR'})).not.toBeInTheDocument();expect(api.crear).not.toHaveBeenCalled();expect(api.post).not.toHaveBeenCalled();
});
