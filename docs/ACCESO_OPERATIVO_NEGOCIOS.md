# Acceso de operadores de comercios y empresas

## Regla de producto

Los usuarios que operan un comercio o una empresa confirman su correo para ingresar.
No deben completar Veriff, registrar un documento personal ni activar una Wallet
personal para obtener ese acceso. XPAY aprueba manualmente el negocio, el usuario y
sus permisos. Esta regla no modifica el registro ni el KYC del cliente financiero.

La cuenta operativa es distinta de la cuenta personal. Una misma persona puede
conservar su usuario personal y tener otro usuario para operar un negocio. La
invitación no adopta una cuenta personal por coincidencia de correo ni comparte su
registro de Persona, documento, identidad, Wallet o credenciales.

## Recorrido del administrador de XPAY

1. Registrar y revisar la ficha del negocio y su convenio vigente.
2. En comercio, habilitar su Wallet comercial con la acción manual existente y
   registrar una sede cuando corresponda. En empresa, seleccionar su convenio.
3. Revisar el correo, el nombre de usuario, el negocio y el permiso de la invitación.
4. Confirmar **Invitar administrador**. La cuenta queda pendiente de correo y el
   enlace se envía al correo revisado; la contraseña la elige su titular.
5. Consultar el estado de la invitación. La confirmación del correo habilita
   únicamente el vínculo aprobado. Registrar una solicitud por sí solo no da acceso.
6. Reenviar o retirar el acceso mediante las acciones explícitas del panel.

El titular abre el enlace, elige una contraseña y acepta los términos y el
tratamiento de datos aplicables. Ese enlace confirma el correo y solo puede
utilizarse una vez durante su vigencia. No contiene un QR ni inicia un pago.

## Seguridad y continuidad

- Las cuentas operativas tienen una clasificación persistida y un ámbito concreto.
  Las rutas personales de Wallet, préstamos, cupos y KYC permanecen fuera de su
  autorización. El tipo de acceso no procede de un campo del registro público.
- El servidor comprueba en cada acceso el usuario, el correo, la autorización,
  los roles, el negocio y el vínculo vigentes; no confía únicamente en los menús.
- La invitación tiene un token aleatorio con hash persistido, propósito aislado,
  caducidad y consumo atómico. No se registra el token ni se devuelve al panel.
- El enlace usa un fragmento del navegador; el token se entrega a la API en el
  cuerpo de la solicitud y se conserva únicamente en memoria en la pantalla.
- Las aprobaciones, activaciones y revocaciones tienen auditoría y revocan las
  sesiones anteriores cuando corresponde. Repetir una consulta no crea cuentas,
  permisos ni nuevos envíos. Un envío incierto se consulta antes de repetirlo.
- La contraseña, los permisos del negocio, el PIN cuando la operación lo exige,
  los controles del convenio, los límites y la prevención de duplicados de dinero
  mantienen sus validaciones propias. Verificar el correo no mueve dinero.
- La cuenta operativa no crea una Wallet personal, identidad verificada, saldo,
  movimiento, asiento contable ni cupo financiero.

## Publicación y validación

La migración aditiva 066 debe validarse con datos sintéticos en una base desechable
y aplicarse antes de publicar el código que consulta las nuevas tablas. No se
ejecutan migraciones automáticamente al iniciar la aplicación. Las claves del
proveedor de correo y los datos reales permanecen fuera del repositorio.

Esta entrega debe comprobar invitaciones caducadas, revocadas, repetidas y de otro
propósito; concurrencia y recuperación sin cuentas o permisos duplicados;
aislamiento entre negocios y frente a cuentas personales; correo pendiente;
permisos retirados; y conservación de identidades, Wallets, saldos y ledger.

El desarrollo local y sus pruebas no envían invitaciones reales. La instalación
no equivale a haber creado o activado el acceso de ninguna persona real ni a
haber efectuado un pago bancario.
