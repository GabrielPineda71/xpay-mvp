# Tarifas de cobro bancario a comercios

XPAY descuenta su comisión y el IVA configurado de cada pago bancario confirmado. El comprador paga el importe completo del pedido; el comercio recibe el neto en su Wallet. La tarifa se resuelve en XPAY, por lo que se comparte entre QR bancario en mostrador, WooCommerce y la API universal para React y otros sistemas.

## Configuración

El administrador de XPAY dispone de **Tarifas de cobro**. Define una tarifa general y, cuando corresponda, una tarifa propia para un comercio. Volver a **Usar tarifa general** deja de aplicar la excepción a cobros nuevos; no modifica el historial.

No se precarga una tarifa comercial ni un porcentaje de IVA. Es necesario registrar una configuración explícita para crear cobros nuevos, incluso si se acuerda una comisión de cero. Sólo los perfiles administradores de XPAY pueden modificarla; Consulta contable y los usuarios de comercios no pueden hacerlo.

Modalidades:

| Modalidad | Comisión configurada |
| --- | --- |
| Valor fijo | Un importe COP por pago confirmado |
| Porcentaje | Porcentaje del importe bruto pagado |
| Porcentaje + fijo | Suma de ambos componentes |

IVA de la comisión:

- **Sin IVA**: no se genera IVA y su porcentaje debe ser cero.
- **IVA adicional**: se suma el impuesto a la comisión configurada.
- **IVA incluido**: la comisión configurada ya contiene el impuesto; XPAY separa base e IVA sin aumentar el descuento total.

El IVA se calcula sobre la comisión de XPAY, no sobre el importe de la venta. Esta configuración no modifica los impuestos que la tienda ya incluyó en su pedido.

Antes de guardar, la simulación presenta importe bruto, comisión sin IVA, IVA, descuento total y neto de Wallet. Los importes usan dos decimales y los porcentajes admiten hasta cuatro. Se redondea cada componente monetario a dos decimales, con mitades alejadas de cero. No se emite un cobro si el descuento agota o supera el importe: el neto debe ser positivo.

## Vigencia e historial

Cada edición crea una versión con autor y fecha. La actualización exige la versión leída, para impedir que dos administradores sobrescriban sus cambios. Si la respuesta al guardar se pierde, hay que consultar el estado antes de volver a guardar.

El QR dinámico conserva una copia de la tarifa al reservar su cobro, antes de contactar al proveedor bancario. Una edición posterior no cambia ese cobro ni sus reintentos. Los QR estáticos admiten muchos pagos: cada pago usa la tarifa vigente en su fecha de liquidación bancaria autenticada, conservando la versión y el cálculo en su recibo.

Si falta esa fecha bancaria o su zona horaria, el pago del QR estático permanece pendiente de completar su información; no se sustituye por la hora en que llegó el aviso ni se cobra una tarifa provisional. Cuando la consulta autenticada completa la fecha, se aplica la versión histórica correspondiente. Un pago estático cuyo importe no cubra la comisión y el IVA queda en revisión sin abono ni descuento de tarifa, para conciliación de XPAY; no se generan saldos negativos ni se recorta la comisión automáticamente.

Los cobros históricos sin tarifa conservan su tratamiento previo y no reciben comisiones retroactivas. No se modifican pagos, saldos ni recibos anteriores al instalar el esquema. Las condiciones de las compras financiadas con XPAY y de liquidación anticipada pertenecen a su circuito existente; esta comisión de procesamiento bancario no se suma a ellas.

## Aplicación contable

Después de validar el pago bancario y su pertenencia al cobro, una sola transacción guarda recibo, tarifa aplicada, asiento, saldo neto y aviso al comercio:

- Débito a banco `110103` por el bruto.
- Crédito a obligación con el comercio `210202` por el neto.
- Crédito a ingreso de comisión `410201`, si existe comisión.
- Crédito a IVA `240802`, si existe impuesto.

La suma de créditos es igual al bruto bancario. El pedido y el contrato de notificación siguen mostrando el bruto pagado; WooCommerce y otros sistemas no reciben un pago parcial por el hecho de descontar la comisión al comercio. Un evento repetido no vuelve a cobrar comisión ni a abonar la Wallet. Los pagos pendientes o en revisión no generan un cobro de tarifa ni un abono al comercio.

La instalación y activación en producción se realizan después de comprobar la migración y las pruebas con SQL Server sintético. Los precios reales se registran por el administrador de XPAY, no en el código de los conectores.
