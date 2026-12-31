# Actualización de ciudad y emisión de QR bancarios

Passport corrigió la ciudad de la ficha receptora de `PEREIRA (RS)` / `PEREIRA (RIS)` a `PEREIRA`. Ese cambio se incorpora en los QR que Passport emita después de la corrección. No modifica imágenes ni contenido de QR emitidos anteriormente.

XPAY conserva intacto el contenido que recibe del proveedor. No reemplaza texto dentro del QR ni recalcula su contenido firmado. La comprobación de ciudad se limita a reconocer el dato anterior para evitar mostrarlo como una nueva emisión utilizable.

Passport documenta que la ciudad se toma de la ficha del cliente/comercio y que el QR estático conserva sus datos originales. Véase la [guía oficial de códigos QR](https://docs.passportfintech.com/ES/guia-de-recursos-codigos-qr).

## Recargar desde mi banco

Cuando el QR guardado contiene la ciudad anterior, la aplicación oculta su imagen y muestra **Generar un QR nuevo**. El usuario pulsa ese botón para solicitar una emisión nueva a Passport. XPAY reserva un registro y una referencia nuevos antes de solicitar el QR, manteniendo la misma Wallet y su historial. Crear o sustituir la imagen no abona ni descuenta saldo.

Tras la renovación se utiliza y comparte la imagen nueva. El QR anterior y su referencia permanecen en el historial para que un pago bancario auténtico que llegue después siga vinculado a la misma Wallet y se aplique una sola vez por identificador bancario.

Una emisión en curso o de resultado incierto se consulta con **Consultar generación**. Se conserva su registro y referencia; la consulta no repite la creación en Passport ni genera otra referencia para sortear un resultado pendiente. Un error de consulta o una consulta sin resultado no habilita otra creación mientras siga sin confirmarse el intento. El reemplazo del QR estático anterior es una emisión nueva explícita, no una repetición del intento anterior.

## Empresas: pago de anticipos de nómina

Los lotes nuevos solicitan un QR dinámico que toma la ciudad actualizada de la ficha de Passport. El responsable conserva los conceptos y el valor exacto del lote.

Un lote pendiente que todavía tenga una imagen anterior requiere revisar su estado y su flujo específico antes de solicitar otra emisión. La aclaración de Passport y este reemplazo se refieren a QR estáticos: no confirman una reemisión dinámica con la misma referencia. No se sustituyen lotes pendientes en bloque ni se cancelan, recrean o cambian sus importes o referencias como solución automática.

Si el pago ya llegó, se consulta y concilia ese mismo lote. Un pago recibido durante la emisión o después de una respuesta perdida conserva el proceso normal de verificación; una respuesta tardía de generación no reabre un lote pagado ni sustituye el resultado de un intento posterior.

## Botón de pagos, React, plataformas universales y WooCommerce

- Un pedido nuevo solicita su QR dinámico a Passport desde el servidor de XPAY. La ciudad proviene de la ficha del proveedor: no se envía desde React, WordPress ni la aplicación del comercio.
- La tienda guarda un único UUID de intento antes de solicitar el cobro. El importe, la referencia del pedido y ese UUID se conservan ante errores o respuestas perdidas.
- Un reintento de creación con el mismo UUID devuelve el mismo cobro; no genera un QR de sustitución. Las recuperaciones de creación incierta consultan el recurso existente y nunca repiten el envío de creación automáticamente.
- Si un cobro pendiente aún contiene la ciudad anterior, XPAY deja de entregar `qrData` y añade `qrRequiereRenovacion: true`. Conserva el estado, el UUID, el importe, la referencia, la fecha de vencimiento y el enlace de checkout. El checkout muestra un aviso para consultar con el comercio, sin pedir que el comprador pague de nuevo.
- No se reabre ni se renueva automáticamente un pedido pagado, cancelado, vencido, en revisión o de resultado incierto. Antes de gestionar una compra nueva se debe consultar el intento original y revisar cualquier pago que pueda haber llegado.
- Ocultar una imagen anterior no cancela una transferencia bancaria. Un ingreso auténtico conserva su conciliación e idempotencia originales. El navegador, un comprobante subido por el comprador o el parámetro de retorno nunca bastan para marcar un pedido pagado.

El campo `qrRequiereRenovacion` es opcional y aditivo. Un frontend propio que utilice `qrData` directamente debe respetar esta señal y no reutilizar imágenes guardadas. Debe obtener el estado actual desde su servidor; no cambiar el UUID ni iniciar otro POST como respuesta al aviso. Las tiendas que redirigen al checkout alojado por XPAY reciben el aviso centralmente.

## Compatibilidad de los paquetes entregados

| Paquete vigente | Versión | ¿Requiere reinstalación por la ciudad? |
| --- | --- | --- |
| Kit universal | 1.0.2 | No |
| `@xpay/checkout-server` | 1.0.2 | No |
| `@xpay/checkout-browser` | 1.0.0 | No |
| Plugin WooCommerce XPAY | 1.0.0 | No |

Estos paquetes no generan el contenido bancario ni fijan la ciudad: crean o consultan el cobro en XPAY y utilizan su enlace de checkout. Se mantienen las claves, la URL de callback, los IDs del comercio y de integración, los estados y el formato de notificaciones. La actualización bancaria no requiere rotar credenciales ni cambiar el importe del pedido.

El adaptador de servidor que conecta `@xpay/checkout-browser` conserva su respuesta de cuatro campos: `state`, `paid`, `checkoutUrl` y `message`. No debe añadir el indicador interno `qrRequiereRenovacion` a esa respuesta del adaptador.

No debe confundirse el cliente privado antiguo `integrations/javascript` del repositorio con el kit universal de entrega 1.0.2. Para una instalación de comercio se utiliza el paquete publicado en Integraciones del comercio.

## QR fijo del mostrador

Un QR fijo permite ingresos independientes y no representa un pedido único. Cuando un QR fijo contiene la ciudad anterior, su imagen se oculta y se identifica que necesita una emisión nueva.

El administrador autorizado puede usar **Crear QR fijo**, conservando el nombre del punto de cobro y la sede. Esta acción genera un registro y referencia nuevos mediante Passport. Al terminar debe seleccionar y compartir el QR recién creado. La lista identifica los QR que todavía requieren reemplazar su imagen; el nombre del punto de cobro puede repetirse entre el registro nuevo y el histórico.

No hay sustitución automática masiva: el registro anterior y sus ingresos permanecen en el historial. No se elimina ni se cancela el QR anterior como parte del reemplazo visual. Un pago tardío al QR anterior conserva su referencia original y se concilia con ese registro, una sola vez por pago bancario. Si una emisión nueva queda pendiente, se consulta esa misma solicitud antes de crear otra.

Después de obtener el QR nuevo se reemplazan las imágenes impresas, enviadas por WhatsApp o guardadas en otros sistemas. Actualizar la ficha de Passport, recargar una página o volver a descargar una imagen anterior no convierte un QR viejo en uno nuevo.

## Comprobación de la actualización

1. Verificar un QR recién emitido por Passport con ciudad `PEREIRA`, conservando el importe y la referencia esperados.
2. Leerlo desde la aplicación bancaria y revisar destinatario e importe. La compatibilidad real de Bancolombia sólo queda comprobada mediante esa lectura; las pruebas sintéticas no la sustituyen.
3. Si se autoriza un pago real, confirmarlo una sola vez desde el banco y consultar el mismo pedido hasta obtener el comprobante definitivo de XPAY.
4. Comprobar una sola aplicación al pedido y a la Wallet, con la comisión e IVA correspondientes. Repetir consultas o notificaciones no debe duplicar el abono.

Las pruebas automáticas usan datos sintéticos y no generan QR pagables, no llaman al banco ni mueven saldos reales.
