# Enviar a una llave Bre-B

Estado: desarrollo y validación. Este documento no acredita instalación ni pagos
reales en producción.

## Comportamiento solicitado

El usuario y el operador autorizado de un comercio pueden ingresar cualquier
llave Bre-B válida al enviar. No necesitan registrar previamente una llave propia
en Perfil ni en la ficha del comercio. La consulta muestra el titular y la cuenta
receptora enmascarados que devuelve Passport, la entidad, el importe y la llave.
El titular confirma el envío con su PIN transaccional de seis dígitos.

La consulta de una llave no reserva dinero ni realiza un pago. Cambiar la llave,
el importe, la sesión o el comercio descarta la preparación anterior y el PIN.

## Preparación y confirmación

La preparación queda vinculada en el servidor al usuario que la solicitó, la
Wallet de origen, el comercio cuando corresponda, el importe en COP y una
resolución vigente de Passport. Caduca como máximo en cinco minutos y antes si
vence la resolución del proveedor. Es un registro independiente de las llaves
propias anteriores. No guarda la llave ni los datos bancarios completos.

La confirmación recibe únicamente el identificador de esa preparación y el PIN,
con la clave de idempotencia del intento. El servidor revalida el acceso y usa el
destino y el importe inmutables. No acepta del navegador un identificador de
cuenta bancaria, de resolución ni un importe nuevo en esa confirmación.

Cada preparación admite una sola reserva. El intento, el consumo de la
preparación, el saldo retenido y los asientos se confirman juntos. La reserva y
el envío continúan usando el motor de pagos y su conciliación. Un resultado
incierto se consulta; no se interpreta como rechazo ni autoriza otro pago.

## Recuperación

El navegador conserva sólo la referencia de preparación, el importe, el ámbito y
la clave del intento; nunca la llave, el titular, la cuenta ni el PIN. Al volver,
consulta primero ese intento. Si no llegó a crearse, recupera la misma preparación
propia para mostrar nuevamente el destinatario antes de solicitar una
confirmación explícita. No genera otro pago al cargar ni al reconectar.

Los intentos pendientes del flujo anterior conservan su recuperación. Desactivar
la función nueva no impide consultar o conciliar dinero ya reservado. El
interruptor financiero general conserva su comportamiento anterior: bloquea la
confirmación por POST y pausa la conciliación automática hasta reabrirlo. La
consulta autorizada del intento sigue disponible; no crea otro pago.

## Controles que se conservan

- Cliente: cuenta y Wallet habilitadas, correo y KYC aplicables, PIN vigente,
  saldo, límites por operación y diarios, e interruptor financiero.
- Comercio: acceso operativo y correo confirmados, permiso de enviar Bre-B,
  negocio, convenio, sede y Wallet comercial vigentes. No exige Veriff ni una
  Wallet personal al operador. El límite se comparte entre los administradores
  del mismo comercio.
- Resolución: formato y eco de la llave correctos, destinatario confirmable y
  resolución vigente. Las consultas tienen límites de frecuencia en el servidor.
- Contabilidad: las obligaciones personales y comerciales usan sus cuentas
  respectivas tanto en la reserva como en la liquidación, el rechazo y la
  recuperación por fallo local.

## Instalación y reversión

La migración 067 debe validarse en SQL desechable y aplicarse antes del código
que consulta las nuevas columnas. Conserva los retiros históricos con su llave
anterior; un retiro nuevo referencia exactamente una preparación de operación.
No modifica saldos, movimientos, usuarios ni permisos. La función nueva inicia
deshabilitada mediante `XPAY_BREB_DESTINOS_OPERACION_HABILITADO`.

Una vez existan retiros con preparación nueva, no es seguro restaurar una API
antigua que exige una llave propia no nula o desconoce sus permisos. Se debe
preferir una corrección hacia delante; detener nuevas operaciones manteniendo
la consulta y conciliación de las anteriores. No restaurar datos financieros ni
eliminar la migración para deshacer una pantalla.

Las pruebas deben cubrir aislamiento entre usuarios y comercios, caducidad,
cambios de destinatario, concurrencia, repetición de confirmaciones, respuesta
perdida, bloqueos de permisos y conservación del saldo y ledger. El éxito de
pruebas con proveedores sintéticos no acredita un pago bancario real.
