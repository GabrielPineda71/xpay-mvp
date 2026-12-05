# Registro y parámetros de comercios

## Alcance de este cambio

El administrador de XPAY registra la ficha comercial en **Comercios Aliados**.
La habilitación de la Wallet es una acción manual independiente y explícita.
Los parámetros muestran los comercios obtenidos del API del ambiente actual;
no seleccionan un identificador de demostración de QA.

Rutas de administración, accesibles con una sesión ADMIN_XPAY o SUPERUSUARIO:

- `/admin/comercios-aliados`: registrar ficha, convenio, sedes y usuarios operativos.
- `/admin/parametros-liquidacion-comercio`: registrar y editar reglas de liquidación anticipada.
- `/comercios/listado`: consultar comercios operativos; incluye accesos a las dos pantallas anteriores.

CONSULTA_CONTABLE_XPAY conserva su restricción incluso combinado con otro rol.
OPERADOR_XPAY no obtiene permiso para habilitar comercios ni registrar estas reglas.

## Pasos del administrador

1. En **Comercios Aliados**, pulsar **Nuevo comercio aliado** y registrar los datos reales.
2. Revisar el convenio, las fechas y el estado del comercio. Para habilitar debe estar
   ACTIVO, con inicio y fin de convenio vigentes en la fecha de Colombia.
3. Abrir la ficha y revisar **Wallet del comercio → Habilitar comercio**. La confirmación
   muestra nombre y NIT antes de enviar la solicitud.
4. El servidor crea un comercio operativo y su Wallet con los cuatro saldos en cero,
   guarda el vínculo con la ficha y registra la auditoría en una sola transacción.
5. Administrar las sedes y los usuarios por los flujos existentes. Esta acción no crea
   usuarios, asigna roles, aprueba identidades ni cambia condiciones financieras.

Si se corta la conexión, **Consultar habilitación** obtiene el resultado persistido.
La repetición de una habilitación válida devuelve la misma Wallet y conserva sus
saldos. Un vínculo inconsistente o un NIT ya existente sin vínculo requiere revisión;
el sistema no adopta una Wallet ajena ni restablece saldos.

El vínculo operativo se guarda únicamente mediante las acciones dedicadas.
Crear o editar la ficha comercial no permite indicar un vínculo nuevo en el cuerpo
de la solicitud. Un vínculo existente no puede sustituirse desde la edición ni
desde la vinculación antigua; la actualización condicional evita que una solicitud
anterior sobrescriba una habilitación que ya fue confirmada.

## Dónde se parametriza

- **Ficha del aliado → Condiciones:** condiciones de disponibilidad y descuento del convenio.
- **Parámetros Liquidación:** reglas de descuento por liquidación anticipada, de 0 a 60
  días faltantes, con descuento e IVA separados. Se elige un comercio explícitamente,
  o **Global XPAY** para las reglas generales. También se conserva la carga por CSV.
- **Cartera Ordinaria → Parámetros:** condiciones del crédito del cliente; son distintas
  de las reglas de liquidación del comercio.

Las reglas existentes y las ventas ya liquidadas se conservan. La creación de la Wallet
no produce movimientos ni asientos contables, y no inicia pagos bancarios. La prueba
privada de la pasarela QR tiene su propia preparación y aprobación de destinatario e
importe; este cambio no la publica ni habilita cobros de forma general.

## Validación y publicación

La entrega debe probar rechazo de permisos revocados y contabilidad, convenio inválido,
propiedad cruzada, NIT normalizado duplicado, doble solicitud concurrente, interrupción
antes del compromiso y recuperación posterior. Las pruebas SQL usan exclusivamente
datos sintéticos y una base desechable de CI. No se requiere migración de esquema.

El respaldo de la versión instalada y su configuración se conserva privado. No se
incluyen credenciales, archivos de clientes ni respaldos en el repositorio o artefactos
de CI. Registrar el commit y los resultados exactos antes de instalar la versión.
