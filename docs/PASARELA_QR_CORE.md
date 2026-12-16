# Cobros bancarios QR: contrato del núcleo

La pasarela recibe pagos desde el banco del comprador. El comprador no necesita
cuenta XPAY. Este flujo es independiente de `VentaQr`, del crédito y de su
liquidación diferida. Los datos opcionales de comprador son declarados por la
tienda; no prueban la identidad del titular bancario que realizó el pago.

## Habilitación y alcance

Crear un nuevo cobro o QR exige `XPAY_PASARELA_QR_ENABLED=true`. La lista
`XPAY_PASARELA_COMERCIOS_HABILITADOS` conserva sus IDs internos autorizados (CSV
de enteros positivos; ausente, vacío o malformado cierra el acceso).

Con `XPAY_PASARELA_ADMINISTRADORES_APROBADOS_ENABLED=true`, los administradores
`ADMIN_COMERCIO` de comercios aprobados pueden administrar integraciones y emitir
cobros aunque su ID no figure en esa lista. El valor debe ser exactamente `true`;
ausente, `false` o inválido no amplía el acceso. La lista numérica debe seguir
siendo válida. La política se aplica a administradores actuales y futuros sin
asignar roles ni aprobar usuarios o comercios automáticamente. Se conservan correo
confirmado, aprobación de cuenta de negocio, vínculo único activo, convenio
vigente, comercio y Wallet propios activos, interruptor financiero y restricciones
de pruebas privadas. `ADMIN_SEDE_COMERCIO` y `CAJERO` conservan la autorización
explícita por ID y no reciben esta ampliación. No modifica `PuedeGenerarQr` del
producto QR interno anterior.

La misma política permite entregar notificaciones de pago a integraciones
`ACTIVE` cuyo callback ya fue verificado y cuyo creador conserva un vínculo
`ADMIN_COMERCIO` activo con ese mismo comercio y aliado. Se revalidan cuenta,
correo, convenio, Wallet, sede y pago confirmado antes del envío firmado. No se
crean credenciales ni se verifican callbacks automáticamente. La selección manual
`XPAY_PASARELA_NOTIFICACIONES_INTEGRACIONES_HABILITADAS` conserva los GUID
aprobados previamente; una lista no vacía malformada cierra toda entrega. Una
lista vacía o ausente no selecciona destinos por sí sola: con el modo nuevo sólo
entran las integraciones verificadas y administradores vigentes. Los interruptores
de pasarela y notificaciones siguen siendo obligatorios. Reintentos conservan el
mismo evento, cuerpo, firma, lease y acuse exacto; no vuelven a abonar dinero.

Consultar cobros, comprobantes o QR ya emitidos sigue disponible con el alcance
válido o token correcto aunque se cierre la emisión; cerrar el servicio no hace
que un pago confirmado desaparezca ni que el cliente deba pagar otra vez.

En cada solicitud se vuelve a comprobar usuario, rol COMERCIO activo, asociación
comercial única, convenio vigente, comercio y Wallet propios activos. El rol
CONSULTA_CONTABLE_XPAY deniega la pasarela aun combinado con otros roles y aun
cuando se presente una clave API emitida anteriormente. ADMIN_COMERCIO elige una
sede activa propia; ADMIN_SEDE_COMERCIO y CAJERO operan exclusivamente su sede.
CAJERO consulta solamente sus cobros y QR fijos. Una clave externa fija comercio,
sede, usuario e integración desde la base; no acepta estos destinos del cliente.

## Creación y continuidad

Cada POST conserva un GUID `Idempotency-Key`, su huella SHA256 y la intención
durable antes de llamar al proveedor. Reutilizar GUID con datos distintos da
conflicto. Una respuesta perdida no origina un segundo POST bancario. El GET de
intento autenticado permite recuperar la misma intención.

En API externa, una referencia de pedido corresponde a un único cobro por
integración, también cuando se presenta otro GUID. La referencia distingue
mayúsculas y minúsculas y se conserva completa después de quitar espacios
exteriores. Un GUID distinto para ese pedido produce 409; no se cambia el
mapeo original ni se emite otro QR tras caducidad o creación incierta. Una
futura renovación tendrá que ser una operación explícita que conserve un solo
pago por pedido. En mostrador, una factura corresponde a un único cobro por
comercio y sede, con referencia completa y sensible a mayúsculas. Un GUID nuevo
para esa factura devuelve `409 PEDIDO_YA_EXISTE` antes de reservar o emitir otro
QR; el mismo GUID conserva su resultado original. Para una venta nueva sin
factura se puede generar una referencia de mostrador nueva.

El QR dinámico congela pedido y monto COP de dos decimales; declarar otra moneda
se rechaza antes de crear un QR. El propósito bancario es compra (`00`), con
canal ECOMM en integración externa y MPOS en mostrador y QR fijo. Su vigencia local es
30 minutos. No se afirma que expire o se cancele en el banco: un pago fuera de
vigencia se conserva para revisión. El QR fijo es EMV bancario STATIC, sin monto
ni pedido; cada `payment_id` entrante es un ingreso independiente. No se busca
un pedido por monto, hora, correo o nombre.

La referencia bancaria es aleatoria, alfanumérica de 17 caracteres sin P:
prefijo C para pedido y F para QR fijo. El prefijo es una ayuda de enrutamiento,
nunca prueba de pago. La referencia, cuenta, moneda, monto y evidencia deben
coincidir con la intención persistida.

Ante creación incierta se consulta el listado bancario por customer/key/type,
sin inventar un filtro por referencia. La recuperación conserva página,
snapshot, candidato y lease; procesa una página de 25 por intento, hasta 50
páginas. Sólo un recorrido completo con un único ID candidato permite consultar
y validar ese QR. Un resultado vacío inicia un nuevo snapshot tras 60 segundos,
hasta tres recorridos o el vencimiento: después pasa a revisión explícita sin
crear otro QR. Resultados múltiples o un listado truncado requieren revisión.
El checkout público nunca consulta el banco. Antes de exponer el QR creado o
recuperado se decodifica su contenido real mediante Passport y se comparan
referencia, importe, moneda, tipo, estado y llave con el destino verificado.
La llave sólo vive en memoria y nunca se registra en logs ni en el comprobante.
La recuperación no depende de que el cliente mantenga el navegador abierto:
un proceso del servidor revisa cada 30 segundos hasta diez intenciones de
cobro/QR fijo inciertas o abandonadas. Exige emisión y comercio habilitados,
interruptor financiero abierto y actor/alcance vigentes, y comparte los leases,
cursores y enfriamientos anteriores. Sólo hace lecturas autenticadas; no emite
otro QR ni modifica dinero. Si se cierra la emisión, el estado local existente
sigue pudiendo consultarse mientras la recuperación automática queda pausada.
La política de administradores aprobados incluye la recuperación de sus cobros
en comercios fuera de la lista. El proceso conserva el vínculo histórico del
creador y vuelve a comprobar su autorización actual; una revocación o cambio de
rol envía la intención a revisión sin repetir su creación ni consultar el banco
con un alcance revocado. Un vínculo eliminado no se reconstruye ni se sustituye
por otro usuario.

## Checkout y estado final

El token de checkout tiene 256 bits aleatorios, codificados base64url sin relleno
(43 caracteres). La base almacena SHA256 del token y una copia protegida con
ASP.NET Data Protection para recuperar la misma URL privada. Antes de habilitar
el servicio deben configurarse y verificarse claves Data Protection persistentes
y compartidas entre instancias/reinicios; el keyring predeterminado efímero no
es una configuración de producción aceptable. No se incluyen claves ni secretos
en el repositorio.

El endpoint público sólo GET devuelve comercio, pedido, descripción, importe,
QR y estado local; no expone nombre/correo del comprador, Wallet, ledger ni ID
bancario. `Cache-Control: no-store` y `Referrer-Policy: no-referrer` protegen el
checkout. La URL de retorno sólo se entrega después de PAID y se vuelve a
validar contra el origen y ruta registrados de la tienda. El retorno y cualquier
mensaje del navegador no constituyen prueba de pago.

PAID significa que ya se confirmó en una sola transacción: prueba bancaria
SETTLED autenticada, propiedad global del payment_id, asiento equilibrado,
movimiento, saldo de Wallet, comprobante y notificación durable a la tienda.
El asiento es DR110103/CR210202; no pasa por la contingencia 210201 ni por la
liquidación de ventas de crédito. La versión inicial no inventa ni descuenta
una comisión no acordada; cualquier comisión requiere una política comercial
explícita y su tratamiento contable y tributario correspondiente.

## Entrada bancaria y revisión

Se reutilizan webhook firmado, inbox y escáner autenticado existentes. La firma
válida o GET autenticado de Passport es la procedencia admitida; RECEIVED,
CONFIRMED, una redirección o una respuesta de la tienda no abonan dinero.
Cada payment_id adquiere un único propietario global entre libranza, recarga
personal y pasarela bajo el mismo lock, antes de los locks de lote y Wallet.
También se consultan comprobantes históricos de los otros productos.

Reentregar el mismo payment_id recupera su comprobante. Un segundo payment_id
real para el mismo pedido se conserva como REVIEW y no crea otro abono; se
consulta en ingresos y resumen del comercio. El pago de monto distinto, tardío,
con datos contradictorios, destino no disponible o conflicto entre productos
queda visible para revisión. No se devuelve dinero automáticamente ni se
ocultan fondos porque el checkout haya caducado.
El contador de casos incluye discrepancias de cuenta o moneda, pero los fondos
pendientes en COP sólo suman pagos autenticados INBOUND SETTLED de la cuenta
esperada, sin contradicciones monetarias y pertenecientes a la pasarela. Un
importe USD o de otra cuenta no se muestra como dinero COP recibido por XPAY.

Cerrar los gates de creación no abandona pagos correspondientes a referencias
ya emitidas: la conciliación conserva su propietario y sigue los controles
financieros globales vigentes. El interruptor general financiero sigue pudiendo
impedir cualquier asiento y mantener la entrega pendiente para reintento.
