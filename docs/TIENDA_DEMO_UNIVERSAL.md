# Tienda de demostración: conexión universal

La demo permite comprobar el recorrido pedido → QR bancario → abono al comercio →
confirmación del pedido. Consume la misma API HTTP que una tienda externa; no
escribe saldos, pagos ni ledger desde la aplicación de la tienda.

La interfaz React está en `/comercio/tienda-demo`. Usa la sesión vigente del
administrador del comercio seleccionado, sin otra contraseña ni credenciales de
integración en el navegador. El comprador puede pagar el QR desde su banco sin
crear una cuenta XPAY. No se presenta la demo como un conector WooCommerce o Shopify.

## Controles de la demostración

- Desactivada por defecto. Sólo producción real, con host API exacto, operador,
  comercio e integración seleccionados y una sede activa que pertenece a ese comercio.
- Un pedido de COP 5.000 por integración. La cuota también se aplica a llamadas
  directas con esa API key. Pausar la demo no convierte su clave en acceso general.
- Se conservan el convenio, el correo confirmado, la membresía y la versión de
  seguridad del acceso de negocios. No se exige Veriff personal al operador comercial.
- La demo y sus avisos no habilitan otros comercios ni modifican el cobro POS normal.
- La referencia, el monto, la moneda y la sede proceden del servidor. El cliente
  sólo envía un identificador de intento que conserva antes de enviar la solicitud.

## Confirmación y recuperación

La tienda guarda el pedido y su intento antes del POST a XPAY. Si se pierde la
respuesta, recupera el mismo intento mediante GET y conserva el pedido, incluso
al cerrar la página. No reenvía automáticamente la creación del cobro.

El banco debe confirmar una transacción válida para el QR. El núcleo de XPAY
registra el pago, el ledger balanceado, el movimiento de Wallet y el aviso pendiente
de entrega en la misma transacción. La propiedad única de la transacción bancaria
impide aplicarla otra vez o a otro producto.

El receptor de la tienda valida la firma sobre los bytes originales y consulta
la API autenticada. Compara integración, comercio, pedido, COP, valor e identificador
de pago. Sólo entonces confirma `PAID` y guarda, en una transacción, el recibo único
y el trabajo de continuación del pedido. Los reintentos conservan el mismo evento;
el recibo y la continuación son únicos. Una URL de retorno o una captura bancaria
no confirma el pago. Un GET `PAID` por sí solo tampoco sustituye este callback.

En esta demo, continuar significa dejar el pedido completado en su estado durable
y mostrarlo en la interfaz. No emite una factura fiscal ni modifica el inventario
de un software comercial externo.

## Activación operativa

Reutiliza las tablas `pasarela_piloto_pedidos`, `pasarela_piloto_recibos` y
`pasarela_piloto_outbox` ya definidas por la migración 065. No requiere otra
migración ni datos QA en producción.

1. Publicar código y pruebas verificadas, con la nueva demo aún cerrada.
2. Crear una integración `PENDING` del comercio y la sede aprobados. Conservar
   las credenciales de una sola entrega en configuración privada del servidor.
3. Configurar `XPAY_PROD_PILOT_STORE_INLINE_ENABLED=true`, el origen exacto y los
   identificadores del operador/comercio/integración, con creación desactivada.
4. Verificar el desafío firmado del callback hasta obtener `ACTIVE`.
5. Seleccionar exclusivamente el GUID público de esa integración en
   `XPAY_PASARELA_NOTIFICACIONES_INTEGRACIONES_HABILITADAS`. En producción, una
   selección vacía, ausente o inválida no entrega avisos, aunque el worker esté activo.
6. Abrir la creación por un plazo definido y conservar la cuota de un pedido.
7. El usuario confirma el pago en su banco. Revisar el pedido, el recibo y el
   movimiento asociado: un pago, un abono y una continuación.

Mantener `XPAY_PASARELA_PRIVATE_PILOT_ONLY=false` para que los cobros habituales
continúen. No reutilizar instaladores iniciales que exigen tablas vacías, borrar
reservas, repetir un envío incierto ni fabricar un webhook bancario para esta prueba.

## Validación

Las pruebas SQL se ejecutan en una base desechable de CI con datos sintéticos.
Incluyen concurrencia, respuesta perdida, reversión de una transacción incompleta,
recuperación, firma/alcance y avisos repetidos. Las pruebas locales sin SQL no
acreditan ejecución de esas pruebas de base de datos.
