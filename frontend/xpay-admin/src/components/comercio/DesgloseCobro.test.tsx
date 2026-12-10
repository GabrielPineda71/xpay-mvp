import { render, screen } from '@testing-library/react';
import { describe, expect, it } from 'vitest';
import { DesgloseCobro } from './DesgloseCobro.tsx';

const liquidacion = { comision: 300, iva: 57, totalDescuento: 357, neto: 4643, origen: 'COMERCIO', idVersion: 7 };
describe('Desglose privado de cobros', () => {
  it('muestra la captura del servidor sin recalcular una tarifa vigente', () => {
    render(<DesgloseCobro liquidacion={liquidacion} estado="PAID" />);
    expect(screen.getByText('Abono a tu Wallet')).toBeInTheDocument(); expect(screen.getByText('$ 4.643')).toBeInTheDocument();
    expect(screen.getByText('$ 57')).toBeInTheDocument(); expect(screen.getByText('$ 357')).toBeInTheDocument();
  });
  it('distingue el neto previsto de un pago ya abonado', () => {
    render(<DesgloseCobro liquidacion={liquidacion} estado="PENDING" />);
    expect(screen.getByText('Neto previsto al confirmar el pago')).toBeInTheDocument(); expect(screen.queryByText('Abono a tu Wallet')).not.toBeInTheDocument();
  });
  it.each(['REVIEW', 'CANCELLED', 'EXPIRED'])('no presenta cargos de un ingreso %s como cobrados', estado => {
    render(<DesgloseCobro liquidacion={liquidacion} estado={estado} />); expect(screen.queryByLabelText('Desglose del cobro')).not.toBeInTheDocument();
  });
  it('no inventa un cargo para un registro sin captura histórica', () => {
    render(<DesgloseCobro estado="PAID" />); expect(screen.queryByLabelText('Desglose del cobro')).not.toBeInTheDocument();
  });
});
