import { act, renderHook } from '@testing-library/react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { useConsultaPasarela } from './useConsultaPasarela.ts';
import { ApiError } from '../api/client.ts';

afterEach(() => { vi.useRealTimers(); vi.restoreAllMocks(); });
describe('Polling de lectura de pasarela', () => {
  it('una respuesta tardía no mezcla datos de otro comercio', async () => {
    let resolverA!: (dato: string) => void;
    let resolverB!: (dato: string) => void;
    const promesaA = new Promise<string>(resolve => { resolverA = resolve; });
    const promesaB = new Promise<string>(resolve => { resolverB = resolve; });
    const consulta = renderHook(({ id }) => useConsultaPasarela(id, () => id === 'A' ? promesaA : promesaB), { initialProps: { id: 'A' } });
    consulta.rerender({ id: 'B' }); expect(consulta.result.current.data).toBeNull();
    await act(async () => { resolverB('COMERCIO-B'); }); expect(consulta.result.current.data).toBe('COMERCIO-B');
    await act(async () => { resolverA('PRIVADO-COMERCIO-A'); }); expect(consulta.result.current.data).toBe('COMERCIO-B');
  });
  it('no solapa consultas lentas ni continúa después de desmontar', async () => {
    vi.useFakeTimers();
    let resolver!: (dato: string) => void;
    const cargar = vi.fn().mockImplementationOnce(() => new Promise<string>(resolve => { resolver = resolve; })).mockResolvedValue('PENDING');
    const consulta = renderHook(() => useConsultaPasarela('pedido', cargar, { poll: true }));
    await act(async () => { await vi.advanceTimersByTimeAsync(30_000); }); expect(cargar).toHaveBeenCalledTimes(1);
    await act(async () => { resolver('PENDING'); });
    await act(async () => { await vi.advanceTimersByTimeAsync(7_000); }); expect(cargar).toHaveBeenCalledTimes(2);
    consulta.unmount(); await act(async () => { await vi.advanceTimersByTimeAsync(60_000); }); expect(cargar).toHaveBeenCalledTimes(2);
  });
  it('503 suspende el polling y sólo una acción explícita vuelve a consultar', async () => {
    vi.useFakeTimers(); const cargar = vi.fn().mockRejectedValue(new ApiError('apagado', 503));
    const consulta = renderHook(() => useConsultaPasarela('pedido', cargar, { poll: true }));
    await act(async () => { await Promise.resolve(); });
    await act(async () => { await vi.advanceTimersByTimeAsync(60_000); }); expect(cargar).toHaveBeenCalledTimes(1);
    await act(async () => { consulta.result.current.refresh(); await Promise.resolve(); }); expect(cargar).toHaveBeenCalledTimes(2);
  });
  it('la pestaña oculta no consulta y se recupera al volver a estar visible', async () => {
    const visible = vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('hidden');
    const cargar = vi.fn().mockResolvedValue('PENDING'); const consulta = renderHook(() => useConsultaPasarela('pedido', cargar, { poll: true }));
    expect(cargar).not.toHaveBeenCalled();
    await act(async () => { visible.mockReturnValue('visible'); document.dispatchEvent(new Event('visibilitychange')); });
    expect(cargar).toHaveBeenCalledTimes(1); consulta.unmount();
  });
});
