-- Delta-only journal view. It is NOT an absolute bank-coverage certificate.
-- Executed before and after monetary DML under the same exclusive account lock.
-- Unknown inbox cases are deliberately absent; they still block strict Treasury.
WITH u AS (SELECT id_unidad_negocio FROM dbo.unidades_negocio WHERE codigo='XPAY_COL'),
tax AS (
 SELECT c.id_cuenta,SUM(CASE WHEN m.naturaleza='C' THEN m.valor WHEN m.naturaleza='D' THEN -m.valor END) AS balance
 FROM dbo.ledger_cuentas c JOIN u ON u.id_unidad_negocio=c.id_unidad_negocio
 JOIN dbo.ledger_movimientos m ON m.id_cuenta=c.id_cuenta
 JOIN dbo.ledger_transacciones t ON t.id_transaccion_ledger=m.id_transaccion_ledger AND t.estado='REGISTRADA'
 WHERE c.codigo IN('230101','230102','230103','240802','240803') GROUP BY c.id_cuenta
), commitments AS (
 SELECT p.id_cuenta_operativa,
  p.fondos_asignados-COALESCE((SELECT SUM(i.neto_proveedor) FROM dbo.tesoreria_intentos_pago i WHERE i.id_cuenta_operativa=p.id_cuenta_operativa AND i.estado='LIQUIDADO'),0)
  -COALESCE((SELECT SUM(r.bruto) FROM dbo.tesoreria_reservas r WHERE r.id_cuenta_operativa=p.id_cuenta_operativa AND r.estado='ACTIVA'),0)
  -COALESCE((SELECT SUM(h.valor) FROM dbo.tesoreria_retenciones h WHERE h.id_cuenta_operativa=p.id_cuenta_operativa AND h.estado='PENDIENTE'),0) AS unspent
 FROM dbo.tesoreria_presupuestos p
), exposure AS (
 SELECT COALESCE(SUM(s.saldo_disponible+s.saldo_retenido+s.saldo_transito+s.saldo_contingencia),0) AS amount
 FROM dbo.wallet_saldos s JOIN dbo.wallets w ON w.id_wallet=s.id_wallet JOIN u ON u.id_unidad_negocio=w.id_unidad_negocio
 UNION ALL SELECT COALESCE(SUM(r.valor),0) FROM dbo.passport_breb_retiros r JOIN dbo.wallets w ON w.id_wallet=r.id_wallet JOIN u ON u.id_unidad_negocio=w.id_unidad_negocio WHERE r.estado='CONFIRMADO' AND r.moneda='COP'
 UNION ALL SELECT COALESCE(SUM(r.valor),0) FROM dbo.retiros_comercio r JOIN u ON u.id_unidad_negocio=r.id_unidad_negocio WHERE r.estado='PENDIENTE'
 UNION ALL SELECT COALESCE(SUM(v.valor_neto_comercio),0) FROM dbo.ventas_qr v JOIN u ON u.id_unidad_negocio=v.id_unidad_negocio WHERE v.estado='CONTINGENCIA'
 UNION ALL SELECT COALESCE(SUM(CASE WHEN balance>0 THEN balance ELSE 0 END),0) FROM tax
 UNION ALL SELECT COALESCE(SUM(bruto),0) FROM dbo.tesoreria_reservas WHERE estado='ACTIVA'
 UNION ALL SELECT COALESCE(SUM(valor),0) FROM dbo.tesoreria_retenciones WHERE estado='PENDIENTE'
 UNION ALL SELECT COALESCE(SUM(unspent),0) FROM commitments
), authenticated_inbox AS (
 SELECT i.* FROM dbo.wallet_recargas_breb_inbox i
 WHERE i.estado_passport='SETTLED' AND i.moneda='COP' AND i.direccion='INBOUND' AND i.conflicto=0
 AND TRY_CONVERT(uniqueidentifier,i.passport_account_id)=@AccountId
 AND i.valor>0 AND (
  (i.fuente='CONSULTA_PASSPORT' AND i.fecha_ultima_consulta IS NOT NULL)
  OR(i.fuente='WEBHOOK_FIRMADO' AND EXISTS(SELECT 1 FROM dbo.passport_webhook_events ev
   WHERE ev.id_event=i.id_evento_firmado AND ev.signature_valid=1 AND ev.passport_payment_id=i.passport_payment_id
    AND ev.event_type='payment.inbound.settled')))
), receipt_rows AS (
 SELECT r.passport_payment_id AS payment_id,r.valor AS gross
 FROM dbo.wallet_recargas_breb r
 JOIN dbo.wallets w ON w.id_wallet=r.id_wallet JOIN u ON u.id_unidad_negocio=w.id_unidad_negocio
 JOIN dbo.ledger_transacciones t ON t.id_transaccion_ledger=r.id_transaccion_ledger AND t.id_unidad_negocio=w.id_unidad_negocio AND t.estado='REGISTRADA'
 JOIN authenticated_inbox i ON i.id_inbox=r.id_inbox AND i.passport_payment_id=r.passport_payment_id AND i.valor=r.valor
 JOIN dbo.passport_inbound_asignaciones o ON o.passport_payment_id=r.passport_payment_id AND o.producto='WALLET_PERSONA' AND o.id_recurso=r.id_wallet
 WHERE r.estado='APLICADA' AND r.moneda='COP' AND r.valor>0
 UNION ALL
 SELECT p.passport_payment_id,p.monto
 FROM dbo.comercio_pasarela_pagos p
 JOIN dbo.wallets w ON w.id_wallet=p.id_wallet JOIN u ON u.id_unidad_negocio=w.id_unidad_negocio
 JOIN dbo.ledger_transacciones t ON t.id_transaccion_ledger=p.id_transaccion_ledger AND t.id_unidad_negocio=w.id_unidad_negocio AND t.estado='REGISTRADA'
 JOIN authenticated_inbox i ON i.passport_payment_id=p.passport_payment_id AND i.valor=p.monto
 JOIN dbo.passport_inbound_asignaciones o ON o.passport_payment_id=p.passport_payment_id
  AND o.producto=CASE WHEN p.id_cobro IS NULL THEN 'PASARELA_FIJO' ELSE 'PASARELA_COBRO' END AND o.id_recurso=COALESCE(p.id_cobro,p.id_qr_fijo)
 WHERE p.estado='PAID' AND p.fondos_recibidos_cop=1 AND p.moneda='COP' AND p.monto>0
  AND TRY_CONVERT(uniqueidentifier,p.passport_account_id)=@AccountId
 UNION ALL
 SELECT l.passport_payment_id,l.monto_total
 FROM dbo.libranza_lotes_recaudo l
 JOIN dbo.ledger_transacciones t ON t.id_transaccion_ledger=l.id_transaccion_ledger_aplicacion AND t.estado='REGISTRADA'
 JOIN u ON u.id_unidad_negocio=t.id_unidad_negocio
 JOIN dbo.passport_inbound_asignaciones o ON o.passport_payment_id=l.passport_payment_id AND o.producto='LIBRANZA' AND o.id_recurso=l.id_lote
 WHERE l.estado='APLICADO' AND l.moneda='COP' AND l.monto_total>0 AND l.fecha_fondos_confirmados IS NOT NULL
 AND (
  EXISTS(SELECT 1 FROM dbo.passport_webhook_events ev WHERE ev.id_event=l.id_evento_settled AND ev.signature_valid=1
   AND ev.passport_payment_id=l.passport_payment_id AND ev.event_type='payment.inbound.settled'
   AND ISJSON(ev.payload_sanitized_json)=1
   AND TRY_CONVERT(uniqueidentifier,JSON_VALUE(ev.payload_sanitized_json,'$.account_id'))=@AccountId
   AND TRY_CONVERT(decimal(18,2),JSON_VALUE(ev.payload_sanitized_json,'$.amount_value'))=l.monto_total
   AND JSON_VALUE(ev.payload_sanitized_json,'$.amount_currency')='COP')
  OR EXISTS(SELECT 1 FROM dbo.auditorias a WHERE a.modulo='LIBRANZA' AND a.accion='LIBRANZA_RECAUDO_CONCILIAR_PASSPORT'
   AND a.entidad='libranza_lotes_recaudo' AND a.id_entidad=CONVERT(nvarchar(30),l.id_lote) AND ISJSON(a.valor_nuevo)=1
   AND JSON_VALUE(a.valor_nuevo,'$.origen')='CONSULTA_PASSPORT'
   AND JSON_VALUE(a.valor_nuevo,'$.paymentId')=l.passport_payment_id
   AND TRY_CONVERT(decimal(18,2),JSON_VALUE(a.valor_nuevo,'$.monto'))=l.monto_total
   AND JSON_VALUE(a.valor_nuevo,'$.moneda')='COP'
   AND TRY_CONVERT(bigint,JSON_VALUE(a.valor_nuevo,'$.idLedger'))=l.id_transaccion_ledger_aplicacion))
), receipts AS (
 SELECT payment_id,MAX(gross) AS gross,COUNT_BIG(*) AS entries FROM receipt_rows GROUP BY payment_id
)
SELECT CAST((SELECT COUNT(*) FROM u) AS int) AS scope_count,
 CAST((SELECT COALESCE(SUM(amount),0) FROM exposure) AS decimal(38,2)) AS exposure,
 CAST((SELECT COALESCE(SUM(gross),0) FROM receipts WHERE entries=1) AS decimal(38,2)) AS authenticated_applied,
 CAST((SELECT COUNT(*) FROM receipts WHERE entries<>1) AS bigint) AS duplicate_receipts,
 CAST((SELECT COUNT(*) FROM commitments WHERE unspent<0) AS bigint) AS invalid_budget;
