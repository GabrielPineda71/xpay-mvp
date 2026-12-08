import test from 'node:test';
import assert from 'node:assert/strict';
import { createHmac } from 'node:crypto';
import { XpayClient, XpayApiError, XpayCreationUncertainError, verifyWebhook, challengeReply,
  assertConfirmedPayment, amountInCents } from '../index.js';

const secret = 'test_synthetic_256_bit_shared_secret_not_a_real_key';
const key = 'xpay_sk_' + 'a'.repeat(43);
const eventId = '8d8fa242-7ee4-4e50-9d50-ce8164f47a4c';
const integration = '7066bd6e-7943-4632-9caf-444f222dcadc';
const cobroId = '6f687ec2-2bce-4945-89d5-a4665cff017e';
const paymentId = '775938be-4efc-4b44-9fb8-5f5038c3c2a2';
const now = 1796400000000;
const expected = { idCobro: cobroId, idIntegracion: integration, idComercio: 10,
  tiendaOrigen: 'https://shop.example', referenciaPedido: 'ORDER-123', monto: 5000 };
const event = { type: 'payment.paid', eventId, createdAt: new Date(now).toISOString(),
  data: { ...expected, moneda: 'COP', estado: 'PAID', idPago: paymentId } };
const snapshot = { idIntegracion: integration, idComercio: 10, tiendaOrigen: expected.tiendaOrigen,
  cobro: { idPublico: cobroId, referenciaPedido: expected.referenciaPedido, monto: 5000, moneda: 'COP',
    estado: 'PAID', checkoutUrl: 'https://app-qa.xpaycol.com/pagar/' + 'b'.repeat(43),
    pago: { idPublico: paymentId, estado: 'PAID', monto: 5000, moneda: 'COP' } } };
function signed(value, timestamp = String(now / 1000)) {
  const rawBody = Buffer.from(JSON.stringify(value));
  return { rawBody, secret, now, headers: { 'X-XPAY-Timestamp': timestamp,
    'X-XPAY-Event-Id': eventId,
    'X-XPAY-Signature': createHmac('sha256', secret).update(timestamp + '.' + eventId + '.').update(rawBody).digest('hex') } };
}
function client(fetch) { return new XpayClient({ apiKey: key, apiOrigin: 'https://api-qa.xpaycol.com', fetch }); }
function response(data = snapshot, status = 200) { return new Response(JSON.stringify({ success: status === 200, data }), { status }); }

test('a matching signed paid event and authenticated result produce one receipt description', () => {
  const verified = verifyWebhook(signed(event));
  assert.deepEqual(assertConfirmedPayment(verified, snapshot, expected),
    { idCobro: cobroId, idPago: paymentId, monto: 5000, moneda: 'COP' });
});

for (const [label, value] of [['order', { referenciaPedido: 'OTHER' }], ['amount', { monto: 5001 }],
  ['merchant', { idComercio: 11 }], ['integration', { idIntegracion: paymentId }], ['store', { tiendaOrigen: 'https://other.example' }],
  ['payment', { idPago: cobroId }], ['currency', { moneda: 'USD' }]]) {
  test(`rejects a paid notification with a different ${label}`, () => {
    assert.throws(() => assertConfirmedPayment({ ...event, data: { ...event.data, ...value } }, snapshot, expected));
  });
}
for (const status of ['PENDING', 'CREATING', 'REVIEW', 'EXPIRED', 'GENERATION_UNCERTAIN']) {
  test(`never confirms ${status} as a payment`, () => {
    assert.throws(() => assertConfirmedPayment(event, { ...snapshot, cobro: { ...snapshot.cobro, estado: status } }, expected));
  });
}
test('requires the credited receipt to be PAID too', () => {
  assert.throws(() => assertConfirmedPayment(event, { ...snapshot,
    cobro: { ...snapshot.cobro, pago: { ...snapshot.cobro.pago, estado: 'REVIEW' } } }, expected));
});
test('verifies raw bytes, not reparsed JSON', () => {
  const input = signed(event);
  input.rawBody = Buffer.from(JSON.stringify(event, null, 2));
  assert.throws(() => verifyWebhook(input), /signature/);
});
test('rejects signatures with stale or future timestamps', () => {
  for (const offset of [-301, 301]) assert.throws(() => verifyWebhook(signed(event, String(now / 1000 + offset))));
});
test('rejects duplicate, array, forged and mismatched event headers', () => {
  const input = signed(event);
  for (const headers of [
    { ...input.headers, 'x-xpay-event-id': eventId },
    { ...input.headers, 'X-XPAY-Event-Id': [eventId, eventId] },
    { ...input.headers, 'X-XPAY-Signature': '0'.repeat(64) },
    { ...input.headers, 'X-XPAY-Event-Id': paymentId },
  ]) assert.throws(() => verifyWebhook({ ...input, headers }));
});
test('signed challenge proves possession of the separate webhook secret', () => {
  const challenge = { type: 'integration.challenge', eventId, challenge: 'c'.repeat(43), createdAt: new Date(now).toISOString() };
  const reply = challengeReply(verifyWebhook(signed(challenge)), secret);
  assert.equal(reply.signature, createHmac('sha256', secret).update('XPAY-CHALLENGE\n' + challenge.challenge).digest('hex'));
});
test('the documented C# cross-language signature vector is stable', () => {
  assert.equal(createHmac('sha256', secret).update('1796400000.' + eventId + '.{"type":"payment.paid","monto":5000}').digest('hex'),
    '7a3b392b5734721efbd00128def0adccee6253c40a0dc14c27ccb23652744268');
});
test('requires the store to persist an idempotency key before creating', () => {
  let calls = 0;
  assert.throws(() => client(async () => { calls++; }).createPayment({ monto: 5000, referenciaPedido: 'ORDER-123' }));
  assert.equal(calls, 0);
});
test('noncanonical order references and non-COP currency never start a remote payment', () => {
  let calls = 0;
  const api = client(async () => { calls++; return response(); });
  for (const input of [{ monto: 5000, referenciaPedido: ' ORDER-123 ' },
    { monto: 5000, referenciaPedido: 'ORDER-123', moneda: 'USD' }]) {
    assert.throws(() => api.createPayment(input, eventId), TypeError);
  }
  assert.equal(calls, 0);
});
test('return URLs can use the registered store SPA query and hash routes', async () => {
  let request;
  const api = client(async (_, options) => { request = JSON.parse(options.body); return response(); });
  const retornoUrl = 'https://shop.example/checkout?order=123#done';
  await api.createPayment({ monto: 5000, referenciaPedido: 'ORDER-123', retornoUrl }, eventId);
  assert.equal(request.retornoUrl, retornoUrl);
});
test('a lost POST response is uncertain and is never retried', async () => {
  const calls = [];
  const api = client(async (url, options) => { calls.push({ url, options }); throw new Error('synthetic transport failure'); });
  await assert.rejects(api.createPayment({ monto: 5000, referenciaPedido: 'ORDER-123' }, eventId),
    error => error instanceof XpayCreationUncertainError && error.idempotencyKey === eventId);
  assert.equal(calls.length, 1);
});
test('recovery uses GET and does not send another creation', async () => {
  const calls = [];
  const api = client(async (url, options) => { calls.push({ url, options }); return response(); });
  assert.deepEqual(await api.recoverIntent(eventId), snapshot);
  assert.equal(calls[0].options.method, 'GET');
  assert.ok(calls[0].url.endsWith('/cobros/intentos/' + eventId));
});
test('404 recovery with no body means no visible receipt yet, not a new creation', async () => {
  let calls = 0;
  assert.equal(await client(async () => { calls++; return new Response(null, { status: 404 }); }).recoverIntent(eventId), null);
  assert.equal(calls, 1);
});
test('definitive auth rejection does not expose a server body or credentials', async () => {
  await assert.rejects(client(async () => new Response('synthetic private server text', { status: 401 }))
    .createPayment({ monto: 5000, referenciaPedido: 'ORDER-123' }, eventId),
    error => error instanceof XpayApiError && error.status === 401 && !error.message.includes('private'));
});
test('invalid successful JSON and HTTP500 remain uncertain after creation', async () => {
  for (const result of [new Response('not json'), new Response('{}', { status: 500 })]) {
    await assert.rejects(client(async () => result).createPayment({ monto: 5000, referenciaPedido: 'ORDER-123' }, eventId), XpayCreationUncertainError);
  }
});
test('bounds response bytes and never exposes the integration key when serialized', async () => {
  const api = client(async () => new Response('x'.repeat(262145)));
  assert.equal(JSON.stringify(api), '{}');
  await assert.rejects(api.createPayment({ monto: 5000, referenciaPedido: 'ORDER-123' }, eventId), XpayCreationUncertainError);
});
test('rejects checkout redirects to arbitrary or opposite-environment websites', async () => {
  for (const url of ['https://evil.example/pagar/' + 'b'.repeat(43), 'javascript:alert(1)',
    'https://app.xpaycol.com/pagar/' + 'b'.repeat(43)]) {
    await assert.rejects(client(async () => response({ ...snapshot, cobro: { ...snapshot.cobro, checkoutUrl: url } }))
      .createPayment({ monto: 5000, referenciaPedido: 'ORDER-123' }, eventId), XpayCreationUncertainError);
  }
});
test('rejects floating fractions, zero, nonfinite and unsafe money values', () => {
  for (const v of [0, -1, NaN, Infinity, 1.001, 1e20, '5000']) assert.throws(() => amountInCents(v));
  assert.equal(amountInCents(5000.25), 500025);
  assert.equal(amountInCents(0.29), 29);
});
