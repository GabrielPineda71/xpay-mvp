import { act, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { qrPngFile, ShareQrButton } from './ShareQrButton.tsx';

const PNG = 'data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aL9sAAAAASUVORK5CYII=';
// A distinct, valid local PNG data URL is sufficient to model a replaced QR.
const SECOND_PNG = `${PNG.slice(0, -4)}AAAA`;
const nativeShare = vi.fn();
const canShare = vi.fn();
const originalShare = Object.getOwnPropertyDescriptor(navigator, 'share');
const originalCanShare = Object.getOwnPropertyDescriptor(navigator, 'canShare');

function installSharing(share: unknown, can: unknown) {
  Object.defineProperty(navigator, 'share', { configurable: true, value: share });
  Object.defineProperty(navigator, 'canShare', { configurable: true, value: can });
}
function bytes(file: File) {
  return new Promise<Uint8Array>((resolve, reject) => {
    const reader = new FileReader();
    reader.onload = () => resolve(new Uint8Array(reader.result as ArrayBuffer));
    reader.onerror = reject;
    reader.readAsArrayBuffer(file);
  });
}

beforeEach(() => {
  nativeShare.mockReset().mockResolvedValue(undefined);
  canShare.mockReset().mockReturnValue(true);
  installSharing(nativeShare, canShare);
});
afterEach(() => {
  if (originalShare) Object.defineProperty(navigator, 'share', originalShare);
  else Reflect.deleteProperty(navigator, 'share');
  if (originalCanShare) Object.defineProperty(navigator, 'canShare', originalCanShare);
  else Reflect.deleteProperty(navigator, 'canShare');
});

describe('PNG local del QR', () => {
  it('conserva los bytes PNG y genera un archivo de imagen, no un enlace', async () => {
    const file = qrPngFile(PNG, 'xpay-recibir.png');
    expect(file.type).toBe('image/png');
    expect(file.name).toBe('xpay-recibir.png');
    expect(Array.from((await bytes(file)).slice(0, 8))).toEqual([137, 80, 78, 71, 13, 10, 26, 10]);
  });

  it.each([
    'https://example.invalid/qr.png',
    'data:image/svg+xml;base64,PHN2Zz48L3N2Zz4=',
    'data:image/png;base64,cXItcHJ1ZWJh',
    'data:image/png;base64,???=',
    'data:image/png;base64,',
  ])('rechaza una imagen que no sea el PNG local esperado: %s', value => {
    expect(() => qrPngFile(value, 'qr.png')).toThrow('INVALID_QR_IMAGE');
  });

  it('limita el tamaño y limpia el nombre de archivo', () => {
    expect(() => qrPngFile(`data:image/png;base64,${'A'.repeat(6_000_000)}`, 'qr.png')).toThrow();
    expect(qrPngFile(PNG, '../QR del usuario').name).toBe('..-QR-del-usuario.png');
  });
});

describe('Compartir QR por WhatsApp', () => {
  it('abre el selector nativo con el archivo ya preparado en la acción de click', async () => {
    render(<ShareQrButton imageSrc={PNG} fileName="xpay-recarga-breb.png" title="Mi QR XPAY" />);
    fireEvent.click(screen.getByRole('button', { name: 'Enviar a WhatsApp' }));
    // Synchronous assertion: no conversion/fetch awaits consume the user click.
    expect(nativeShare).toHaveBeenCalledTimes(1);
    const payload = nativeShare.mock.calls[0][0] as ShareData;
    expect(payload).toEqual({ title: 'Mi QR XPAY', files: [expect.any(File)] });
    expect(payload.files?.[0].name).toBe('xpay-recarga-breb.png');
    expect(canShare).toHaveBeenCalledWith({ files: payload.files });
    expect(payload.url).toBeUndefined();
    expect(await bytes(payload.files![0])).toEqual(await bytes(qrPngFile(PNG, 'compare.png')));
    await waitFor(() => expect(screen.getByRole('button', { name: 'Enviar a WhatsApp' })).toBeEnabled());
    expect(screen.getByText(/Elige WhatsApp y el contacto/)).toBeInTheDocument();
    expect(screen.queryByText(/enviado|entregado/i)).not.toBeInTheDocument();
  });

  it.each(['missing', 'unsupported'] as const)('ofrece guardar manualmente sin enviar ni descargar automáticamente: %s', mode => {
    if (mode === 'missing') installSharing(undefined, undefined);
    else canShare.mockReturnValue(false);
    render(<ShareQrButton imageSrc={PNG} fileName="qr.png" />);
    expect(screen.queryByRole('link')).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Enviar a WhatsApp' }));
    expect(nativeShare).not.toHaveBeenCalled();
    expect(screen.getByRole('status')).toHaveTextContent(/no permite compartir imágenes/);
    expect(screen.getByRole('link', { name: 'Guardar imagen del QR' })).toHaveAttribute('href', PNG);
    expect(screen.getByRole('link')).toHaveAttribute('download', 'qr.png');
  });

  it('cancelar el selector no informa éxito ni descarga una imagen', async () => {
    nativeShare.mockRejectedValueOnce(new DOMException('Cancelled', 'AbortError'));
    render(<ShareQrButton imageSrc={PNG} fileName="qr.png" />);
    fireEvent.click(screen.getByRole('button', { name: 'Enviar a WhatsApp' }));
    await waitFor(() => expect(screen.getByRole('button', { name: 'Enviar a WhatsApp' })).toBeEnabled());
    expect(screen.queryByRole('status')).not.toBeInTheDocument();
    expect(screen.queryByRole('alert')).not.toBeInTheDocument();
    expect(screen.queryByRole('link')).not.toBeInTheDocument();
  });

  it('una denegación conserva el QR y ofrece una alternativa manual', async () => {
    nativeShare.mockRejectedValueOnce(new DOMException('Denied', 'NotAllowedError'));
    render(<ShareQrButton imageSrc={PNG} fileName="qr.png" />);
    fireEvent.click(screen.getByRole('button', { name: 'Enviar a WhatsApp' }));
    expect(await screen.findByRole('status')).toHaveTextContent(/No pudimos abrir/);
    expect(screen.getByRole('link', { name: 'Guardar imagen del QR' })).toHaveAttribute('href', PNG);
  });

  it('el doble click sólo abre un selector nativo', async () => {
    let finish: () => void = () => {};
    nativeShare.mockImplementationOnce(() => new Promise<void>(resolve => { finish = resolve; }));
    render(<ShareQrButton imageSrc={PNG} fileName="qr.png" />);
    const button = screen.getByRole('button', { name: 'Enviar a WhatsApp' });
    fireEvent.click(button);
    fireEvent.click(button);
    expect(nativeShare).toHaveBeenCalledTimes(1);
    expect(screen.getByRole('button', { name: 'Abriendo para compartir…' })).toBeDisabled();
    await act(async () => { finish(); });
    expect(screen.getByRole('button', { name: 'Enviar a WhatsApp' })).toBeEnabled();
  });

  it('un resultado anterior no muestra errores ni permite compartir el QR antiguo al cambiar la imagen', async () => {
    let reject: (reason: Error) => void = () => {};
    nativeShare.mockImplementationOnce(() => new Promise<void>((_resolve, failure) => { reject = failure; }));
    const view = render(<ShareQrButton imageSrc={PNG} fileName="qr.png" />);
    fireEvent.click(screen.getByRole('button', { name: 'Enviar a WhatsApp' }));
    const oldFile = nativeShare.mock.calls[0][0].files[0];
    view.rerender(<ShareQrButton imageSrc={SECOND_PNG} fileName="qr.png" />);
    expect(screen.getByRole('button', { name: 'Abriendo para compartir…' })).toBeDisabled();
    await act(async () => { reject(new Error('Old request')); });
    expect(screen.queryByRole('status')).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole('button', { name: 'Enviar a WhatsApp' }));
    expect(nativeShare.mock.calls[1][0].files[0]).not.toBe(oldFile);
    await act(async () => {});
  });

  it('un QR eliminado o inválido no se comparte y no habilita una descarga anterior', () => {
    const view = render(<ShareQrButton imageSrc={PNG} fileName="qr.png" />);
    canShare.mockReturnValue(false);
    fireEvent.click(screen.getByRole('button', { name: 'Enviar a WhatsApp' }));
    expect(screen.getByRole('link')).toBeInTheDocument();
    view.rerender(<ShareQrButton imageSrc={null} fileName="qr.png" />);
    expect(screen.getByRole('button')).toBeDisabled();
    expect(screen.queryByRole('link')).not.toBeInTheDocument();
    view.rerender(<ShareQrButton imageSrc="data:image/png;base64,cXItcHJ1ZWJh" fileName="qr.png" />);
    expect(screen.getByRole('alert')).toHaveTextContent(/No se pudo preparar/);
    fireEvent.click(screen.getByRole('button'));
    expect(nativeShare).not.toHaveBeenCalled();
  });

  it('no comparte mientras el QR se está actualizando', () => {
    render(<ShareQrButton imageSrc={PNG} fileName="qr.png" disabled />);
    fireEvent.click(screen.getByRole('button'));
    expect(nativeShare).not.toHaveBeenCalled();
    expect(screen.getByRole('button')).toBeDisabled();
  });
});
