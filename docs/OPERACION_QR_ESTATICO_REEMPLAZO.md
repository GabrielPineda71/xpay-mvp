# Reemplazo de QR estático de recarga

Passport genera un QR nuevo para la nueva referencia. XPAY conserva la emisión anterior, sin modificar su contenido ni su firma, para reconocer pagos tardíos de cualquier banco. Cada Wallet tiene como máximo una emisión vigente; puede conservar varias emisiones históricas.

La migración `075_wallet_qr_vigencia.sql` agrega `es_vigente BIT NOT NULL DEFAULT(1)` y sustituye la unicidad global de `id_wallet` por el índice único `uq_wrbq_wallet WHERE es_vigente=1`. Conserva la clave primaria, la referencia única global y la clave compuesta `(id_recarga_qr,id_wallet)` utilizada por los abonos. No modifica saldos, pagos, asientos, referencias ni payloads.

## Despliegue por etapas

1. Inventariar las tablas e índices existentes y respaldar de forma privada el esquema y la versión instalada. El estado admitido antes de 075 es el original de 052/060, sin columnas ni dependencias desconocidas. Un duplicado o una garantía debilitada requiere revisión; el script no elige ganadores ni repara datos automáticamente.
2. Aplicar únicamente 075 en una transacción. Todas las filas existentes quedan vigentes por el default; la unicidad anterior garantiza que son como máximo una por Wallet. El script valida tipos, claves, filtro, default, relaciones y reglas antes de modificar el esquema. Si una comprobación falla, se revierte toda la transacción.
3. Comprobar que la consulta por referencia y la FK histórica de abonos conservan los mismos IDs. No crear emisiones nuevas durante esta validación de esquema.
4. Instalar la API que selecciona explícitamente `EsVigente` en el flujo de emisión. La API anterior sigue siendo compatible después del paso 2 mientras no se hayan creado varias filas por Wallet. No agregar un filtro global de EF: la conciliación debe buscar también referencias históricas.
5. Desde la opción de recarga, reemplazar el QR anterior mediante una nueva fila y referencia. La fila anterior se conserva. Un intento incierto no vuelve a enviar una creación; primero se recupera por su referencia. Sólo un pago liquidado y validado genera el abono, una sola vez por `payment_id`.
6. Leer el QR nuevo con Bancolombia y comprobar el destinatario y la ciudad antes de confirmar un pago real. La verificación de lectura no mueve dinero. Una prueba de pago requiere la confirmación del usuario y su posterior conciliación.

Los validadores de 052 y 060 reconocen la variante exacta de 075 para comprobar una instalación nueva o una reentrada de QA. No se reescribe un historial de migraciones de producción ni se cambia un checksum de una migración ya registrada. La instalación de producción de este cambio ejecuta 075; no necesita volver a ejecutar 052 o 060.

## Reversión segura

La migración no proporciona un borrado de historia ni un rollback automático de datos. Si falla antes de confirmar su transacción, SQL Server revierte el cambio de esquema completo.

Antes de reemplazar un QR, una vuelta a la API anterior es posible únicamente si todas las Wallets conservan una sola fila; debe comprobarse explícitamente. Después de crear historia, la API anterior puede fallar al buscar una sola fila por Wallet y no debe reinstalarse. En ese punto debe mantenerse una versión compatible con `EsVigente` y aplicar una corrección hacia delante. Nunca borrar QR históricos, referencias, pagos o asientos para permitir una versión antigua.

El `DEFAULT(1)` mantiene compatibles las inserciones de una API anterior durante la primera etapa; no asigna presupuestos, no acredita una Wallet y no convierte una emisión de QR en un pago.

## Otros QR

Los QR fijos de comercio ya mantienen emisiones separadas y referencias nuevas. Los QR dinámicos de nómina conservan el lote y sus datos de conciliación; su ciclo de renovación es independiente. Esta migración sólo cambia las emisiones de QR estático para recargas de Wallet y no modifica nómina, tarifas, integraciones, roles ni registros financieros.
