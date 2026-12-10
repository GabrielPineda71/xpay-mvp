// SQL DateTime2 se serializa a veces sin zona. El backend compara ese valor
// con UtcNow; interpretarlo en la zona del celular extendería la vigencia.
export function cupoVigente(estado: string | undefined, fecha: unknown, ahora = Date.now()): boolean {
  if (estado !== 'ACTIVO' || !Number.isFinite(ahora)) return false;
  if (fecha === null || fecha === undefined) return true;
  if (typeof fecha !== 'string') return false;
  const m = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2}):(\d{2})(?:\.(\d{1,7}))?(Z|[+-]\d{2}:\d{2})?$/.exec(fecha);
  if (!m) return false;
  const [year, month, day, hour, minute, second] = m.slice(1, 7).map(Number);
  const millis = (m[7] ?? '').padEnd(3, '0').slice(0, 3);
  const calendar = new Date(0);
  calendar.setUTCFullYear(year, month - 1, day); calendar.setUTCHours(hour, minute, second, Number(millis));
  if (calendar.getUTCFullYear() !== year || calendar.getUTCMonth() !== month - 1 || calendar.getUTCDate() !== day
    || calendar.getUTCHours() !== hour || calendar.getUTCMinutes() !== minute || calendar.getUTCSeconds() !== second) return false;
  const zone = m[8] ?? 'Z';
  const vencimiento = Date.parse(`${m[1]}-${m[2]}-${m[3]}T${m[4]}:${m[5]}:${m[6]}.${millis}${zone}`);
  return Number.isFinite(vencimiento) && vencimiento >= ahora;
}
