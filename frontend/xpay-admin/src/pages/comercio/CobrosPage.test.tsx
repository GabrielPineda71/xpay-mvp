import { beforeEach,it,expect,vi } from 'vitest';
import { render,screen,waitFor } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { CobrosPage } from './CobrosPage.tsx';
const api=vi.hoisted(()=>({lista:vi.fn(),sedes:vi.fn()}));
vi.mock('../../auth/AuthContext.tsx',()=>({useAuth:()=>({user:{idUsuario:71,idPersona:171,token:'synthetic-token',roles:['COMERCIO']}})}));
vi.mock('../../api/pasarela.ts',async()=>({...await vi.importActual('../../api/pasarela.ts'),listarCobros:api.lista,listarEstablecimientos:api.sedes}));
vi.mock('../../hooks/usePasarelaCompleta.ts',()=>({usePasarelaCompleta:()=>false}));
beforeEach(()=>{api.lista.mockReset().mockResolvedValue({items:[],pagina:1,tamano:12,total:0});api.sedes.mockReset().mockResolvedValue([{idEstablecimiento:42,nombre:'Sede sintética'}]);});
it('busca la factura existente con su sede sin limitarla al día de hoy',async()=>{
 render(<MemoryRouter initialEntries={['/comercio/cobros?referenciaPedido=FACTURA-27&idEstablecimiento=42']}><CobrosPage/></MemoryRouter>);
 await screen.findByText('No hay cobros con estos filtros.');expect(api.lista).toHaveBeenCalledWith({pagina:1,tamano:12,desde:'',hasta:'',referenciaPedido:'FACTURA-27',idEstablecimiento:42});expect(screen.getByRole('textbox',{name:'Pedido'})).toHaveValue('FACTURA-27');
 await waitFor(()=>expect(screen.getByRole('combobox',{name:'Sede'})).toHaveValue('42'));
});
