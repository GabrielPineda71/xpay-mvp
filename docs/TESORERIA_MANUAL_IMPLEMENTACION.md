# Tesorería: presupuesto declarado y pagos administrativos

La modalidad manual registra una asignación de dinero de operación declarada por
el administrador. No convierte el saldo bancario en una Wallet personal, no
marca una conciliación automática como verificada y no incorpora entradas de
clientes al presupuesto. El tope solicitado y los fondos efectivamente asignados
son cantidades independientes. Ambos comienzan en cero.

## Contrato de aplicación

Se conserva la preparación de `api/admin/tesoreria`. La asignación de presupuesto
requiere preparación, cobertura e interruptor financiero habilitados y conserva
PIN, saldo bancario actual, cuenta y exclusión de obligaciones. Puede realizarse
mientras `XPAY_TESORERIA_PAGOS_HABILITADOS` sigue cerrado. La configuración expone
`asignacionHabilitada` de forma independiente de `pagosHabilitados`.

Confirmar un gasto, enviarlo y recuperarlo para envío requiere además
`XPAY_TESORERIA_PAGOS_HABILITADOS=true` exacto. Asignar fondos nunca abre ese
interruptor. Se requiere ADMIN_XPAY/SUPERUSUARIO actual, nunca Consulta contable,
y cuenta operativa de XPAY configurada en servidor.

- `GET presupuesto`: versión, tope planificado, fondos asignados, reservas
  brutas activas, neto pagado, retenciones pendientes y disponible del
  presupuesto. Incluye modo `DECLARACION_ADMINISTRADOR`, sin afirmar que la
  conciliación está completa.
- `POST presupuesto/planificar`: `idOperacion` UUID, `versionEsperada`,
  `topeSolicitado`, `origen`, `observacion`. Guarda un plan auditable sin abonar
  dinero. Orígenes: `PRESTAMO_SOCIOS`, `APORTE_CAPITAL`, `INGRESOS_OPERACION`,
  `OTRO_DOCUMENTADO`.
- `POST presupuesto/asignar`: los mismos datos y `fondosAsignados`, con PIN
  vigente. Asignación manual, versionada, con comprobación de liquidez en
  servidor. Nunca asigna automáticamente el sobrante del banco. Requiere un
  corte coherente y cobertura conocida; los importes desconocidos bloquean.
- `POST gastos`: `idGasto` UUID y `lineas[{concepto,base,impuestos,retenciones}]`.
  Calcula exclusivamente en servidor y crea líneas inmutables. Repetir el UUID
  con igual contenido recupera el mismo borrador; contenido diferente es 409.
- `GET gastos` y `GET gastos/{idGasto}`: consulta administrativa de estado,
  importes y recibo. No reenvían instrucciones bancarias.
- `POST gastos/{idGasto}/destino`: `llave`, importe y versión tomados del gasto.
  Devuelve preparación de destinatario con titular, banco, llave/cuenta
  enmascaradas y vencimiento máximo de cinco minutos. No reserva dinero.
- `POST gastos/{idGasto}/confirmar`: `idOperacion` UUID,
  `idPreparacion`, `versionEsperada`, PIN vigente y confirmación explícita del
  titular. Persiste intención, consumo del destino y reserva bruta antes del
  único POST a Passport. Un replay recupera el estado; no reenvía el pago.
- `POST gastos/{idGasto}/actualizar`: consulta un `payment_id` ya persistido.
  Una salida sin identificador permanece en revisión y conserva su reserva.

## Límite diario de pagos de empresa

`XPAY_TESORERIA_TOPE_DIARIO_COP` permite configurar un tope diario exclusivo
para Tesorería, como entero positivo en COP. Si no existe, se conserva
`XPAY_TOPE_RETIRO_DIARIO_COP`; si está presente pero vacía, inválida o no
positiva, el pago se bloquea. El límite global de usuarios no se modifica.

La confirmación, el primer envío y la recuperación aplican el mismo acumulado
diario bajo los bloqueos existentes. Se conservan el interruptor financiero y
el máximo de 1.000 UVB vigente por operación. Este tope no asigna presupuesto,
no aporta liquidez ni sustituye la cobertura, el PIN o la confirmación del
titular. Configurarlo requiere una acción separada del responsable del servidor.

## Persistencia y contabilidad

Las tablas nuevas son aditivas y no amplían las FK de Wallet de los retiros
existentes. Dominio: presupuesto, revisiones de presupuesto, gastos y líneas,
destinos, intentos bancarios, reservas brutas y retenciones pendientes.

Los compromisos se calculan una sola vez:

`disponible presupuesto = asignado - neto liquidado - reservas activas - retenciones pendientes`

`reserva bruta = base + impuestos = neto proveedor + retenciones`

Al liquidar se sustituye la reserva bruta por el neto efectivamente pagado y la
retención pendiente. El rechazo definitivo libera la reserva. Una respuesta
perdida, importe contradictorio o estado desconocido conserva el compromiso.
La retención no tiene liberación manual en esta primera entrega.

La aplicación registra el gasto bruto, la salida bancaria neta y el compromiso
de retención mediante un asiento balanceado. Los impuestos son importes
declarados; no se eligen tasas ni se determina su deducibilidad fiscal.

## Exclusión y cobertura

La confirmación debe ser atómica con el presupuesto y los demás cambios de
cobertura de la cuenta operativa. Las pruebas SQL deben demostrar gasto contra
gasto y gasto contra nueva obligación de usuario/comercio. No basta bloquear
dos administradores.

Se protege Wallet disponible/retenido/tránsito/contingencia, obligaciones fuera
de Wallet, ingresos recibidos sin aplicar, impuestos y reservas de gastos. Los
retiros ya incluidos en retenido no se suman nuevamente. Se usan el saldo
bancario actual y un corte/versionado coherente, no una captura del navegador.

La activación productiva depende del flujo durable, de esa exclusión compartida
y de las pruebas de continuidad y concurrencia. Esta especificación no activa
pagos ni asigna fondos.

## Estado y condiciones para habilitar

Esta entrega está en validación. No demuestra conciliación completa ni habilita
por sí sola los pagos. Las migraciones son 070 (dominio), 071 (generación técnica)
y 072 (cuentas contables sin saldos ni movimientos iniciales).

La barrera compartida usa `XPAY_TESORERIA_COBERTURA_HABILITADA=true` exacto;
los nuevos pagos requieren además `XPAY_TESORERIA_PAGOS_HABILITADOS=true`.
Ambas están cerradas por defecto. Para pausar nuevos pagos se cierra la segunda:
no se debe retirar la cobertura mientras haya compromisos de Tesorería.

Las pruebas SQL son optativas sólo en ejecución local sin base de datos y se
marcan expresamente como omitidas. CI exige `XPAY_QA_SQL_REQUIRED=true`, conexión
loopback efímera y veinte casos SQL de Tesorería. Un resultado local sin SQL
no sirve como autorización de despliegue. No se usan claves bancarias reales.

La recuperación permite el primer despacho de una intención pendiente sólo
mediante el mismo CAS duradero. Un estado ya enviado nunca vuelve a admitir POST.
Las cancelaciones por vencimiento, autorización revocada o límites actuales sólo
liberan una reserva si se demuestra que el marcador de envío no existió.

Antes de activar se deben ejecutar los escenarios SQL, probar los flujos completos
de recarga, crédito y pagos, y medir el bloqueo compartido. La consulta bancaria
adicional y la serialización pueden afectar latencia. Un caso desconocido que no
se resuelva bloquea escrituras monetarias; la evidencia se conserva para revisión.
Estas limitaciones no se resuelven con una declaración manual de fondos.
