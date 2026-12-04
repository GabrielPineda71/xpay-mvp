# Checkout XPAY para cualquier frontend

La integración es HTTP entre servidores. React, Vue, Angular, aplicaciones móviles y HTML pueden abrir el mismo checkout alojado en XPAY. La API key y el secreto del webhook permanecen en el backend del comercio; nunca se incluyen en JavaScript del navegador, parámetros URL o variables `VITE_`/`NEXT_PUBLIC_`.

Este módulo de referencia para Node.js 20+ no requiere dependencias y no está publicado en npm. Puede copiarse al backend o consumirse desde el repositorio. Las otras tecnologías utilizan el mismo contrato REST descrito abajo.

## Preparar la tienda

1. El administrador del comercio registra su tienda HTTPS y la ruta del webhook en **Integraciones**. Obtiene una API key y un secreto de firma diferentes, mostrados una sola vez.
2. Guarda ambos en el gestor de secretos de su servidor. El webhook debe estar accesible por HTTPS público, puerto 443, sin redirecciones. XPAY bloquea destinos privados e IPs no públicas y verifica TLS.
3. Implementa el desafío firmado y pulsa **Verificar conexión**. La integración permanece `PENDING` hasta demostrar que el servidor conoce su secreto de webhook.

En QA se usa `https://api-qa.xpaycol.com`. La URL de producción es `https://xpay-api-prod.azurewebsites.net`; su publicación no implica habilitación comercial del nuevo servicio. Los interruptores del servicio y de notificaciones nacen apagados. No mezclar claves ni URLs de ambientes.

## Crear el cobro desde el servidor

El servidor del comercio debe leer el pedido de su base de datos y calcular el total allí, no aceptar como importe definitivo un valor enviado por el navegador. Antes de la llamada, guarda un UUID como intención de ese pedido.

La referencia debe ser canónica, sin espacios al inicio o al final. El servicio opera únicamente en COP; una moneda diferente se rechaza antes de crear el QR.

```js
import { XpayClient, newIdempotencyKey, XpayCreationUncertainError } from './xpay/index.js';

const xpay = new XpayClient({
  apiKey: process.env.XPAY_API_KEY,
  apiOrigin: 'https://api-qa.xpaycol.com',
});

// `orders` es el repositorio persistente de TU tienda, autenticado por su backend.
// getOrCreateIntent usa una transacción/índice único y guarda el UUID antes del HTTP.
const order = await orders.getOwnedOrder(session.userId, request.params.orderId);
const key = await orders.getOrCreateIntent(order.id, newIdempotencyKey);
let result;
try {
  result = await xpay.createPayment({
    monto: order.totalCop,
    referenciaPedido: order.reference,
    descripcion: order.description,
    compradorNombre: order.customerName, // Información de la tienda; no es identidad bancaria verificada.
    compradorEmail: order.customerEmail,
    retornoUrl: 'https://tienda.example/checkout/resultado',
  }, key);
} catch (error) {
  if (!(error instanceof XpayCreationUncertainError)) throw error;
  result = await xpay.recoverIntent(key); // GET del MISMO intento.
  // null o error de consulta no autorizan otro cobro ni otra transferencia.
}
if (result) {
  await orders.storeXpayMapping(order.id, result); // Integración, comercio, tienda e idPublico.
}
if (result && ['PENDING', 'PAID'].includes(result.cobro.estado)) {
  response.json({ checkoutUrl: result.cobro.checkoutUrl });
} else if (!result || ['CREATING', 'GENERATION_UNCERTAIN'].includes(result.cobro.estado)) {
  // Cola persistente de la tienda: recuperar con GET, incluso si el cliente cierra.
  // Un worker usa el mismo UUID, persiste el resultado y nunca vuelve a hacer POST.
  await orders.enqueueXpayRecovery(order.id, key);
  response.status(202).json({ status: 'payment_creation_pending' });
} else {
  response.status(409).json({ status: 'payment_requires_review' });
}
```

REST equivalente:

```http
POST /api/pasarela/v1/cobros
X-XPAY-Api-Key: <clave guardada en el servidor>
Idempotency-Key: <UUID previamente guardado en el pedido>
Content-Type: application/json

{"monto":5000,"referenciaPedido":"PEDIDO-123","retornoUrl":"https://tienda.example/checkout/resultado"}
```

La respuesta usa `success` y `data`, donde `data` contiene `idIntegracion`, `idComercio`, `tiendaOrigen` y `cobro`. El identificador público del cobro es `data.cobro.idPublico`.

- Recuperación: `GET /api/pasarela/v1/cobros/intentos/{uuid}` con la misma API key.
- Consulta: `GET /api/pasarela/v1/cobros/{idPublico}` con la misma API key.
- No hay reintentos automáticos de POST en este SDK.
- Cambiar un total mientras existe un resultado incierto no debe crear otro intento. Primero debe esclarecerse el anterior.
- Cada referencia de pedido admite un cobro por integración. Otro UUID con la misma referencia devuelve `409`; no renueva ni duplica el QR. La renovación de un pedido vencido necesita un flujo explícito posterior, no un cambio automático de UUID.
- Una respuesta HTTP exitosa puede contener `CREATING` o `GENERATION_UNCERTAIN`. Estos estados también requieren recuperación con GET; no equivalen a un QR listo. XPAY ejecuta recuperación de QR en segundo plano y la tienda conserva su propia cola para recuperar respuestas perdidas y persistir su estado.

## Abrir desde React u otro frontend

El navegador recibe únicamente el enlace público devuelto por su propio backend:

```jsx
async function pagar(orderId, mostrarEstado) {
  const response = await fetch(`/api/orders/${encodeURIComponent(orderId)}/xpay`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': csrfToken },
    credentials: 'same-origin',
  });
  const data = await response.json();
  if (response.ok && data.checkoutUrl) window.location.assign(data.checkoutUrl);
  else if (response.status === 202) mostrarEstado('Estamos preparando tu cobro. No vuelvas a pagar.');
  else mostrarEstado('No pudimos abrir el cobro. Consulta el estado del pedido.');
}
// <button onClick={() => pagar(orderId, setMensaje)}>Pagar desde mi banco</button>
// <p role="status">{mensaje}</p>
```

Cuando devuelve `202`, el frontend consulta periódicamente el estado de ese pedido en **su propio backend**, sin crear otro intento. Su servidor devuelve el enlace cuando el QR está listo o un estado de revisión/vencimiento. La cola durable continúa trabajando aunque el navegador se cierre; un error de consulta no cambia el pedido a fallido ni autoriza un segundo cobro.

No se requiere React: cualquier frontend que abra un enlace HTTPS puede utilizarlo. En XPAY, el comprador ve comercio, pedido, importe y QR bancario; no necesita tener cuenta XPAY. La página permite descargar el QR para los bancos que admiten leer una imagen desde el mismo celular.

El retorno debe pertenecer al origen y ruta base registrados de la tienda. El checkout de XPAY sólo ofrece el retorno de un cobro `PAID`. **El retorno del navegador nunca acredita el pedido en la tienda**: al regresar, ésta consulta su propio servidor y muestra su estado persistente, confirmado por webhook y/o consulta autenticada.

## Recibir el webhook

Usa el cuerpo UTF-8 crudo, antes de un middleware que lo vuelva a serializar. El protocolo XPAY es distinto de la firma Passport:

```text
X-XPAY-Timestamp: segundos UTC
X-XPAY-Event-Id: UUID del evento
X-XPAY-Signature: HMAC-SHA256 hexadecimal

mensaje firmado = timestamp + "." + eventId + "." + cuerpo HTTP crudo
```

```js
import { verifyWebhook, challengeReply, assertConfirmedPayment } from './xpay/index.js';

const event = verifyWebhook({
  rawBody, // Buffer; límite 256 KiB. No usar JSON.stringify(request.body).
  headers: request.headers,
  secret: process.env.XPAY_WEBHOOK_SECRET,
});
if (event.type === 'integration.challenge') {
  return response.status(200).json(challengeReply(event, process.env.XPAY_WEBHOOK_SECRET));
}

const confirmed = await xpay.getPayment(event.data.idCobro);
if (!confirmed) return response.status(503).json({ received: false });

// Contrato del repositorio: transacción durable, bloqueo del pedido y restricciones
// UNIQUE sobre eventId y el idPago XPAY; no usar Map, memoria, cookie ni localStorage.
await orders.withLockedOrder(event.data.referenciaPedido, async transaction => {
  const order = await transaction.readCurrentOrder();
  const receipt = assertConfirmedPayment(event, confirmed, {
    idCobro: order.xpayPublicId,
    idIntegracion: order.xpayIntegrationId,
    idComercio: order.xpayMerchantId,
    tiendaOrigen: order.xpayStoreOrigin,
    referenciaPedido: order.reference,
    monto: order.currentTotalCop,
  });
  // Debe ser una operación atómica: si el mismo pago ya fue aplicado, no volver
  // a descontar inventario ni despachar. Si cambió el total o el pedido fue
  // cancelado, guardar revisión, no convertirlo silenciosamente a pagado.
  await transaction.applyPaymentAndRecordEventOnce(receipt, event.eventId);
});
// Responder sólo DESPUÉS del commit. Si falla o hay duda: no emitir este acuse.
return response.status(200).json({ received: true, eventId: event.eventId });
```

`orders` representa la integración con la base de datos real de cada comercio, no una implementación en memoria incluida en este SDK. La actualización del pedido, la deduplicación y la programación del despacho deben compartir su transacción; los efectos externos posteriores necesitan su propia cola durable. El SDK verifica firma y coincidencias; no sustituye estas garantías de la tienda.

XPAY guarda notificaciones en una outbox y reintenta las entregas pendientes. Si la tienda está caída, el dinero confirmado permanece en la Wallet y se conserva la notificación: el comprador no debe pagar otra vez. El comercio también puede recuperar su estado por GET.

## Qué significa cada estado

Sólo `cobro.estado === "PAID"` y su recibo `pago.estado === "PAID"` permiten confirmar, comparando además integración, comercio, tienda, pedido, importe, COP e identificador del pago. `CREATING`, `GENERATION_UNCERTAIN`, `PENDING`, `REVIEW`, `EXPIRED` y `CANCELLED` no son pagos confirmados.

Un segundo pago bancario, un pago tardío o un importe diferente se conserva para revisión. El vencimiento local no revoca por sí mismo un QR que ya existe en la red bancaria. El QR fijo recibe importes independientes; no cierra un pedido por coincidencia de monto u hora.

Passport advierte que algunos bancos pueden omitir la referencia. Esos ingresos requieren conciliación y no se atribuyen automáticamente a un pedido. Tampoco se inventa el nombre bancario del pagador: el nombre/correo enviados por el comercio se identifican como datos del comprador reportados por la tienda.

## Siguientes conectores

- WooCommerce puede reutilizar esta API; el plugin debe integrar Gateway y Checkout Blocks, verificar entre servidores y llamar a `payment_complete()` después de su transacción e idempotencia. No está instalado ni certificado en una tienda real en esta fase.
- Shopify requiere aprobación de Payments Partner y de su aplicación, además del contrato de Payments Apps API y mTLS. No se implementa una redirección que evada su proceso de aprobación.

Fuentes: [Passport QR](https://docs.passportfintech.com/EN/create-qr-codes), [recepción de pagos](https://docs.passportfintech.com/EN/receiving-a-breb-payment), [WooCommerce](https://developer.woocommerce.com/docs/features/payments/payment-gateway-api/), [Shopify](https://shopify.dev/docs/apps/build/payments/payments-extension-review).

Pruebas del módulo: `node --test test/*.test.js`. Las pruebas sintéticas de XPAY y del SDK no certifican interoperabilidad de todos los bancos ni reemplazan la prueba acordada con Passport antes de habilitar dinero real.

## Habilitación y operación

Antes de habilitar un comercio con dinero real deben estar confirmados el modelo de recaudo y la cuenta autorizados por Passport y su banco patrocinador. La cuenta usada para recargas personales no demuestra por sí sola autorización para recaudar para terceros. Deben comprobarse un pago bancario real con referencia, la conciliación del ingreso, el abono único a la Wallet del comercio y la confirmación durable del pedido en su tienda.

Las migraciones `063` y `064` se aplican y validan antes de desplegar la API: las rutas de recaudo existentes también consultan la asignación global de pagos. La activación exige una lista explícita de comercios, URL HTTPS del checkout y los interruptores de emisión y notificaciones. Pausar la emisión no impide consultar comprobantes ya creados ni revocar una integración.

El almacén de claves de protección de datos debe persistir entre reinicios y ser compartido por todas las instancias de la API; protege los secretos de notificación y la recuperación del checkout. Los tokens de checkout son enlaces privados de lectura: no deben registrarse en analítica, trazas, registros de acceso ni sistemas externos. La API oculta esa ruta en sus registros de aplicación y el frontend evita enviarla como referencia; también debe revisarse la configuración de los registros de la infraestructura.

La primera activación debe hacerse en QA con credenciales y datos de prueba. WooCommerce y Shopify son conectores posteriores a esta base, no requisitos para integrar una tienda propia.
