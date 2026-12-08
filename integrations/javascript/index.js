// Server-side only. No API key or webhook secret belongs in a frontend bundle.
import { createHmac, randomUUID, timingSafeEqual } from 'node:crypto';

const API_ORIGINS = new Set([
  'https://xpay-api-prod.azurewebsites.net',
  'https://api-qa.xpaycol.com',
]);
const CHECKOUT_ORIGINS = new Set(['https://app.xpaycol.com', 'https://app-qa.xpaycol.com']);
const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const EMPTY_UUID = '00000000-0000-0000-0000-000000000000';
const MAX_BODY = 262144;

function uuid(value) {
  return typeof value === 'string' && UUID.test(value) && value.toLowerCase() !== EMPTY_UUID;
}

function requiredId(value, name) {
  if (!uuid(value)) throw new TypeError(`${name} must be a nonempty UUID.`);
  return value.toLowerCase();
}

export function amountInCents(value) {
  if (typeof value !== 'number' || !Number.isFinite(value) || value <= 0) {
    throw new TypeError('A positive COP amount is required.');
  }
  const cents = Math.round(value * 100);
  if (!Number.isSafeInteger(cents) || Math.abs(value * 100 - cents) > 0.00001) {
    throw new TypeError('The COP amount must have at most two decimal places.');
  }
  return cents;
}

function reference(value) {
  if (typeof value !== 'string' || !value.trim() || value !== value.trim()
      || value.length > 80 || /[\u0000-\u001f\u007f]/u.test(value)) {
    throw new TypeError('A valid store order reference is required.');
  }
  return value;
}

function header(headers, name) {
  const entries = typeof headers?.get === 'function' ? null
    : Object.entries(headers ?? {}).filter(([key]) => key.toLowerCase() === name.toLowerCase());
  if (entries && entries.length !== 1) throw new Error('Ambiguous XPAY webhook headers.');
  const value = entries ? entries[0][1] : headers.get(name);
  if (typeof value !== 'string' || !value || /[\r\n,]/u.test(value)) throw new Error('Invalid XPAY webhook headers.');
  return value;
}

export class XpayApiError extends Error {
  constructor(status, code = null) {
    super(`XPAY returned HTTP ${status}.`);
    this.name = 'XpayApiError';
    this.status = status;
    this.code = typeof code === 'string' && /^[A-Z0-9_]{1,80}$/u.test(code) ? code : null;
  }
}

export class XpayCreationUncertainError extends Error {
  constructor(idempotencyKey) {
    super('The payment creation result is unknown. Recover the same intent before taking another action.');
    this.name = 'XpayCreationUncertainError';
    this.idempotencyKey = idempotencyKey;
  }
}

async function boundedJson(response) {
  const reader = response.body?.getReader();
  if (!reader) throw new Error('Missing XPAY response.');
  const chunks = [];
  let size = 0;
  try {
    for (;;) {
      const next = await reader.read();
      if (next.done) break;
      size += next.value.byteLength;
      if (size > MAX_BODY) throw new Error('XPAY response exceeds the size limit.');
      chunks.push(Buffer.from(next.value));
    }
    return JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(Buffer.concat(chunks)));
  } finally {
    await reader.cancel().catch(() => {});
  }
}

export function validateCheckoutUrl(value, apiOrigin) {
  const url = new URL(value);
  const expected = apiOrigin === 'https://api-qa.xpaycol.com'
    ? 'https://app-qa.xpaycol.com' : 'https://app.xpaycol.com';
  if (!CHECKOUT_ORIGINS.has(url.origin) || url.origin !== expected || url.username || url.password
      || url.hash || !/^\/pagar\/[A-Za-z0-9_-]{43}$/u.test(url.pathname) || url.search) {
    throw new Error('Invalid XPAY checkout URL.');
  }
  return url.href;
}

/** Save newIdempotencyKey() on the store's order BEFORE calling createPayment(). */
export const newIdempotencyKey = () => randomUUID();

export class XpayClient {
  #apiKey;
  #origin;
  #fetch;
  #timeout;

  constructor({ apiKey, apiOrigin = 'https://xpay-api-prod.azurewebsites.net', timeoutMs = 15000, fetch: fetchImpl = globalThis.fetch }) {
    if (!/^xpay_sk_[A-Za-z0-9_-]{43}$/u.test(apiKey ?? '')) throw new TypeError('A server-side XPAY integration key is required.');
    if (!API_ORIGINS.has(apiOrigin) || !Number.isInteger(timeoutMs) || timeoutMs < 1000 || timeoutMs > 30000
        || typeof fetchImpl !== 'function') throw new TypeError('Invalid XPAY client configuration.');
    this.#apiKey = apiKey;
    this.#origin = apiOrigin;
    this.#fetch = fetchImpl;
    this.#timeout = timeoutMs;
  }

  async #request(method, path, input, idempotencyKey) {
    const creating = method === 'POST';
    let response;
    let body;
    try {
      response = await this.#fetch(this.#origin + '/api/pasarela/v1' + path, {
        method,
        redirect: 'error',
        signal: AbortSignal.timeout(this.#timeout),
        headers: { 'X-XPAY-Api-Key': this.#apiKey, Accept: 'application/json',
          ...(creating ? { 'Content-Type': 'application/json', 'Idempotency-Key': idempotencyKey } : {}) },
        ...(creating ? { body: JSON.stringify(input) } : {}),
      });
      if (!response || response.status >= 500 || response.status === 408) throw new Error('Unknown remote result.');
      if (response.status === 404 && !creating) {
        if (response.body) await response.body.cancel().catch(() => {});
        return null;
      }
      body = await boundedJson(response);
    } catch {
      if (response && response.status >= 400 && response.status < 500 && response.status !== 408) {
        throw new XpayApiError(response.status);
      }
      if (creating) throw new XpayCreationUncertainError(idempotencyKey);
      throw new Error('XPAY lookup is unavailable. Keep the existing payment intent.');
    }
    if (response.status === 404 && !creating) return null;
    if (!response.ok || body?.success !== true) throw new XpayApiError(response.status, body?.codigo);
    if (!body.data || !uuid(body.data.idIntegracion) || !body.data.cobro
        || !uuid(body.data.cobro.idPublico)) {
      if (creating) throw new XpayCreationUncertainError(idempotencyKey);
      throw new Error('Invalid XPAY payment response.');
    }
    if (body.data.cobro.checkoutUrl) {
      try { validateCheckoutUrl(body.data.cobro.checkoutUrl, this.#origin); }
      catch {
        if (creating) throw new XpayCreationUncertainError(idempotencyKey);
        throw new Error('Invalid XPAY checkout URL.');
      }
    }
    return body.data;
  }

  createPayment(input, idempotencyKey) {
    requiredId(idempotencyKey, 'idempotencyKey');
    amountInCents(input?.monto);
    reference(input?.referenciaPedido);
    if (input?.moneda !== undefined && input.moneda !== 'COP') throw new TypeError('XPAY checkout only accepts COP.');
    if (input?.retornoUrl !== undefined && input.retornoUrl !== null) {
      if (typeof input.retornoUrl !== 'string' || input.retornoUrl.length > 1000
          || /[\u0000-\u0020\u007f]/u.test(input.retornoUrl)) throw new TypeError('Return URL is invalid.');
      const url = new URL(input.retornoUrl);
      if (url.protocol !== 'https:' || url.username || url.password || url.port && url.port !== '443') {
        throw new TypeError('Return URL must be HTTPS.');
      }
    }
    return this.#request('POST', '/cobros', input, idempotencyKey);
  }

  recoverIntent(idempotencyKey) {
    return this.#request('GET', '/cobros/intentos/' + requiredId(idempotencyKey, 'idempotencyKey'));
  }

  getPayment(idPublico) {
    return this.#request('GET', '/cobros/' + requiredId(idPublico, 'idPublico'));
  }
}

/** Verify raw bytes BEFORE JSON parsing. This is XPAY's protocol, not Passport V2. */
export function verifyWebhook({ rawBody, headers, secret, now = Date.now(), toleranceSeconds = 300 }) {
  if (!(rawBody instanceof Uint8Array) || rawBody.byteLength === 0 || rawBody.byteLength > MAX_BODY
      || typeof secret !== 'string' || secret.length < 32 || !Number.isFinite(now)
      || !Number.isInteger(toleranceSeconds) || toleranceSeconds < 1 || toleranceSeconds > 300) {
    throw new Error('Invalid XPAY webhook input.');
  }
  const timestamp = header(headers, 'X-XPAY-Timestamp');
  const eventId = header(headers, 'X-XPAY-Event-Id');
  const signature = header(headers, 'X-XPAY-Signature');
  if (!/^\d{10}$/u.test(timestamp) || !uuid(eventId) || !/^[a-f0-9]{64}$/iu.test(signature)
      || Math.abs(Math.floor(now / 1000) - Number(timestamp)) > toleranceSeconds) {
    throw new Error('Invalid or expired XPAY webhook.');
  }
  const expected = createHmac('sha256', secret).update(timestamp + '.' + eventId.toLowerCase() + '.').update(rawBody).digest();
  if (!timingSafeEqual(expected, Buffer.from(signature, 'hex'))) throw new Error('Invalid XPAY webhook signature.');
  const event = JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(rawBody));
  if (!event || typeof event.eventId !== 'string' || event.eventId.toLowerCase() !== eventId.toLowerCase()
      || !['integration.challenge', 'payment.paid'].includes(event.type)) throw new Error('Invalid XPAY event.');
  if (event.type === 'integration.challenge') {
    if (typeof event.challenge !== 'string' || !/^[A-Za-z0-9_-]{43}$/u.test(event.challenge)) throw new Error('Invalid XPAY challenge.');
  } else {
    const d = event.data;
    if (!d || d.estado !== 'PAID' || d.moneda !== 'COP' || !uuid(d.idCobro)
        || !uuid(d.idIntegracion) || !uuid(d.idPago)) throw new Error('Invalid XPAY paid event.');
    amountInCents(d.monto);
    reference(d.referenciaPedido);
  }
  return event;
}

export function challengeReply(event, secret) {
  if (event?.type !== 'integration.challenge' || !/^[A-Za-z0-9_-]{43}$/u.test(event.challenge ?? '')
      || typeof secret !== 'string' || secret.length < 32) throw new Error('Invalid XPAY challenge.');
  return { challenge: event.challenge,
    signature: createHmac('sha256', secret).update('XPAY-CHALLENGE\n' + event.challenge).digest('hex') };
}

/** Run after an authenticated GET. The caller must still lock the store's order in its own database. */
export function assertConfirmedPayment(event, snapshot, expectedOrder) {
  const d = event?.data;
  const p = snapshot?.cobro;
  if (event?.type !== 'payment.paid' || !d || !p || !expectedOrder
      || !Number.isSafeInteger(snapshot.idComercio) || snapshot.idComercio <= 0
      || p.estado !== 'PAID' || p.pago?.estado !== 'PAID'
      || snapshot.idIntegracion !== expectedOrder.idIntegracion || d.idIntegracion !== expectedOrder.idIntegracion
      || snapshot.idComercio !== expectedOrder.idComercio || d.idComercio !== expectedOrder.idComercio
      || snapshot.tiendaOrigen !== expectedOrder.tiendaOrigen || d.tiendaOrigen !== expectedOrder.tiendaOrigen
      || p.idPublico !== expectedOrder.idCobro || d.idCobro !== expectedOrder.idCobro
      || !uuid(p.pago.idPublico) || p.pago.idPublico !== d.idPago
      || p.referenciaPedido !== expectedOrder.referenciaPedido || d.referenciaPedido !== expectedOrder.referenciaPedido
      || p.moneda !== 'COP' || p.pago.moneda !== 'COP' || d.moneda !== 'COP'
      || amountInCents(p.monto) !== amountInCents(expectedOrder.monto)
      || amountInCents(p.pago.monto) !== amountInCents(expectedOrder.monto)
      || amountInCents(d.monto) !== amountInCents(expectedOrder.monto)) {
    throw new Error('XPAY payment does not match the store order. Keep it for review.');
  }
  return { idCobro: p.idPublico, idPago: p.pago.idPublico, monto: p.monto, moneda: 'COP' };
}
