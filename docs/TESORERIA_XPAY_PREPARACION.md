# Preparación de gastos de Tesorería XPAY

Esta entrega permite preparar y revisar un gasto. No implementa el envío
bancario de gastos ni lo habilita mediante configuración. Los retiros de usuarios
y comercios conservan su flujo existente. El módulo no crea una Wallet personal
del administrador ni copia el saldo de la cuenta bancaria a `wallet_saldos`.

## Alcance implementado

- Ruta `/admin/tesoreria`, visible sólo con
  `XPAY_TESORERIA_PREPARACION_HABILITADA=true` exacto.
- Sólo ADMIN_XPAY/SUPERUSUARIO activo, de XPAY_COL, contraseña vigente;
  CONSULTA_CONTABLE_XPAY queda excluido aunque se combine con otro rol.
- Consulta informativa de la cuenta operativa existente en Passport, con cuenta
  fijada en servidor. No acepta identificadores bancarios del navegador.
- Disponible para gastos desconocido (`null`), estado
  `CONCILIACION_PENDIENTE`, pagos siempre deshabilitados.
- Hasta cien líneas de concepto y montos explícitos de base, impuestos y
  retenciones. La respuesta autoritativa la calcula el servidor en decimal.
- Neto proveedor = base + impuestos - retenciones. Reserva bruta = neto
  proveedor + retenciones; las retenciones no se convierten en dinero libre.
- Importes no negativos con dos decimales, base positiva, concepto obligatorio,
  límites de longitud, suma y precisión; no se aplican tasas tributarias
  automáticas. Cambiar el formulario invalida el cálculo anterior.

Por ejemplo, una base de $1.000.000, impuestos de $190.000 y retenciones de
$40.000 produce un pago neto de $1.150.000 y un compromiso total de $1.190.000.
Los $40.000 siguen pendientes de su tratamiento y pago fiscal. Estos valores
son sólo un ejemplo aritmético, no una recomendación de tarifas tributarias.

## Contrato HTTP

Los tres endpoints están bajo `api/admin/tesoreria`, no almacenan gastos ni
reservan dinero y devuelven `Cache-Control: no-store`:

- `GET config`: preparación habilitada o cerrada y `pagosHabilitados=false`.
- `GET cuenta`: `cuenta` saneada, `disponibleParaGastos=null` y estado pendiente.
- `POST calcular`: `lineas[{concepto,base,impuestos,retenciones}]` y totales,
  sin cuenta de origen/destino, PIN, GUID de pago ni snapshot bancario.

Cuando la preparación está cerrada, cuenta/calcular responden 404 sin consultar
al banco. Antes de acceder a los datos o calcular se releen usuario, persona,
roles, cuenta limitada y unidad de negocio. Los errores de proveedor no exponen
credenciales ni la respuesta bancaria cruda.

## Política monetaria preparada, todavía sin integración de pagos

`TesoreriaDisponibilidadPolitica` es una función pura: no puede demostrar que
un snapshot sea verdadero, conciliar una cuenta ni excluir escrituras
concurrentes. Sólo admite una evidencia conciliada reciente, COP y todos sus
importes conocidos, con cobertura y fondos propios autorizados verificados.
El navegador nunca suministra esa evidencia a los endpoints de preparación.

El disponible es el menor entre el presupuesto propio libre y la liquidez
conciliada después de las obligaciones protegidas y compromisos de gastos.
No deriva propiedad del simple sobrante bancario. El plan de reserva indica
versión esperada/siguiente: no es una reserva SQL ni garantiza concurrencia.

## Condiciones concretas antes del envío de gastos

1. Conciliación inicial de banco, obligaciones de usuarios y comercios en todos
   sus estados, cobros sin asignar, capital propio y compromisos fiscales.
   Identificar fondos propios con soporte, no únicamente saldo disponible.
2. Resolver el mapeo bancario del ledger: las entradas reales revisadas debitan
   110103, mientras la liquidación de retiros reales acredita 110102. No
   derivar el saldo propio de una sola cuenta ni reescribir movimientos
   históricos para hacerlos coincidir.
3. Persistir gastos, revisiones y compromisos con auditoría, asiento contable
   propio y un bloqueo de cuenta operativa compartido con todos los flujos que
   alteren su cobertura. Registrar también movimientos bancarios externos.
4. Preparar destino Bre-B con titular confirmado y vigencia, ligado al actor,
   gasto, importe y revisión. Confirmar con PIN actual y reserva atómica; un
   cambio de conceptos debe invalidar la preparación.
5. Intención durable previa al único POST bancario; timeout conserva reserva;
   consulta, webhook y recuperación deben liquidar o rechazar una sola vez.
   Las retenciones permanecen comprometidas después del pago neto.
6. Validación SQL de dos gastos concurrentes y de gastos contra retiros,
   recargas y obligaciones concurrentes, además de roles revocados, cambio de
   PIN, estados inciertos y reinicio. Después, revisión del responsable contable.

La falta de estas condiciones bloquea la nueva capacidad de gastos; no implica
que una comprobación de código haya demostrado una pérdida bancaria.

La apertura de participantes se controla independientemente por
`XPAY_USUARIOS_SIN_LIMITE`, documentada en `APERTURA_USUARIOS_SIN_LIMITE.md`.
La apertura no requiere habilitar Tesorería ni cambiar saldos.
