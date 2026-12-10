import { describe, expect, it } from 'vitest';
import { cupoVigente } from './cupoVigente.ts';
const UTC_NOON = Date.parse('2026-12-10T12:00:00Z');
describe('Vigencia de cupo con la hora UTC del contrato', () => {
  it('fecha SQL sin zona equivale a UTC, no al huso del navegador', () => {
    expect(cupoVigente('ACTIVO', '2026-12-10T11:59:59', UTC_NOON)).toBe(false);
    expect(cupoVigente('ACTIVO', '2026-12-10T12:00:00', UTC_NOON)).toBe(true);
    expect(cupoVigente('ACTIVO', '2026-12-10T12:00:01', UTC_NOON)).toBe(true);
  });
  it('conserva Z, offsets explícitos y precisión DateTime2', () => {
    expect(cupoVigente('ACTIVO', '2026-12-10T12:00:00Z', UTC_NOON)).toBe(true);
    expect(cupoVigente('ACTIVO', '2026-12-10T07:00:00-05:00', UTC_NOON)).toBe(true);
    expect(cupoVigente('ACTIVO', '2026-12-10T13:59:59+02:00', UTC_NOON)).toBe(false);
    expect(cupoVigente('ACTIVO', '2026-12-10T11:59:59.9999999', UTC_NOON)).toBe(false);
  });
  it.each(['no-fecha', '', '2026-02-30T12:00:00', '2026-13-01T00:00:00', '2026-12-10T24:00:00', '2026-12-10T12:00:00+99:00', 123])('fecha inválida %s no habilita una operación', fecha => {
    expect(cupoVigente('ACTIVO', fecha, UTC_NOON)).toBe(false);
  });
  it('sin vencimiento sólo un cupo ACTIVO permite continuar', () => {
    expect(cupoVigente('ACTIVO', null, UTC_NOON)).toBe(true);
    expect(cupoVigente('SUSPENDIDO', null, UTC_NOON)).toBe(false);
    expect(cupoVigente('CANCELADO', '2027-12-10T12:00:00', UTC_NOON)).toBe(false);
  });
});
