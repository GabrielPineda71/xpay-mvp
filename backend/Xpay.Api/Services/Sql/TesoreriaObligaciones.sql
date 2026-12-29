WITH
u AS (SELECT id_unidad_negocio FROM dbo.unidades_negocio WHERE codigo='XPAY_COL'),
ws AS (
 SELECT s.id_wallet,COUNT_BIG(*) AS balance_rows,
 CASE WHEN COUNT_BIG(*)=1 THEN MAX(s.saldo_disponible) END AS saldo_disponible,
 CASE WHEN COUNT_BIG(*)=1 THEN MAX(s.saldo_retenido) END AS saldo_retenido,
 CASE WHEN COUNT_BIG(*)=1 THEN MAX(s.saldo_transito) END AS saldo_transito,
 CASE WHEN COUNT_BIG(*)=1 THEN MAX(s.saldo_contingencia) END AS saldo_contingencia
 FROM dbo.wallet_saldos s GROUP BY s.id_wallet
),
w AS (
 SELECT x.id_wallet,x.id_persona,x.id_comercio,x.id_unidad_negocio,
 CASE WHEN x.tipo_wallet='PERSONA' THEN 'PERSONA' WHEN x.tipo_wallet='COMERCIO' THEN 'COMERCIO'
      WHEN x.tipo_wallet='EMPRESA' THEN 'EMPRESA' ELSE 'UNKNOWN' END AS wallet_type,
 CASE WHEN x.estado='ACTIVA' THEN 'ACTIVA' WHEN x.estado='INACTIVA' THEN 'INACTIVA'
      WHEN x.estado='BLOQUEADA' THEN 'BLOQUEADA' WHEN x.estado='CERRADA' THEN 'CERRADA' ELSE 'UNKNOWN' END AS wallet_status,
 s.balance_rows,s.saldo_disponible,s.saldo_retenido,s.saldo_transito,s.saldo_contingencia
 FROM dbo.wallets x JOIN u ON u.id_unidad_negocio=x.id_unidad_negocio
 LEFT JOIN ws s ON s.id_wallet=x.id_wallet
),
br_all AS (
 SELECT r.id_wallet,r.estado,r.valor,r.moneda,
 CASE WHEN NULLIF(LTRIM(RTRIM(r.passport_payment_id)),'') IS NULL THEN 0 ELSE 1 END AS tiene_payment_id
 FROM dbo.passport_breb_retiros r JOIN w ON w.id_wallet=r.id_wallet
),
br AS (SELECT id_wallet,estado,valor,tiene_payment_id FROM br_all WHERE moneda='COP'),
brh AS (
 SELECT id_wallet,CAST(SUM(valor) AS decimal(28,2)) AS reservado
 FROM br WHERE estado IN('PENDIENTE_ENVIO_PASSPORT','ENVIADO_PASSPORT') GROUP BY id_wallet
),
mr AS (
 SELECT r.estado,r.valor FROM dbo.retiros_comercio r JOIN u ON u.id_unidad_negocio=r.id_unidad_negocio
),
qr AS (
 SELECT v.estado,v.valor_neto_comercio,v.id_transaccion_ledger,v.id_transaccion_liquidacion
 FROM dbo.ventas_qr v JOIN u ON u.id_unidad_negocio=v.id_unidad_negocio
),
bank_control AS (
 SELECT c.codigo,m.valor,m.naturaleza
 FROM dbo.ledger_movimientos m
 JOIN dbo.ledger_cuentas c ON c.id_cuenta=m.id_cuenta
 JOIN dbo.ledger_transacciones t ON t.id_transaccion_ledger=m.id_transaccion_ledger
 JOIN u ON u.id_unidad_negocio=c.id_unidad_negocio AND u.id_unidad_negocio=t.id_unidad_negocio
 WHERE c.codigo IN('110102','110103') AND t.estado='REGISTRADA'
),
base_metrics AS (
 SELECT CAST('UNIT_SCOPE' AS varchar(64)) AS bucket,CAST(NULL AS varchar(16)) AS wallet_type,
 CAST(NULL AS varchar(16)) AS wallet_status,COUNT_BIG(*) AS items,
 CAST(0 AS decimal(38,2)) AS available,CAST(0 AS decimal(38,2)) AS held,CAST(NULL AS decimal(38,2)) AS amount FROM u
 UNION ALL
 SELECT 'WALLETS',wallet_type,wallet_status,COUNT_BIG(*),
 CASE WHEN COUNT_BIG(*)=COUNT_BIG(saldo_disponible) THEN CAST(SUM(saldo_disponible) AS decimal(38,2)) END,
 CASE WHEN COUNT_BIG(*)=COUNT_BIG(saldo_retenido) THEN CAST(SUM(saldo_retenido) AS decimal(38,2)) END,
 CASE WHEN COUNT_BIG(*)=COUNT_BIG(saldo_disponible) AND COUNT_BIG(*)=COUNT_BIG(saldo_retenido)
  AND COUNT_BIG(*)=COUNT_BIG(saldo_transito) AND COUNT_BIG(*)=COUNT_BIG(saldo_contingencia)
 THEN CAST(SUM(saldo_disponible+saldo_retenido+saldo_transito+saldo_contingencia) AS decimal(38,2)) END
 FROM w GROUP BY wallet_type,wallet_status
 UNION ALL
 SELECT 'ALERT_WALLET_MISSING_BALANCE',NULL,NULL,COUNT_BIG(*),0,0,NULL FROM w WHERE balance_rows IS NULL
 UNION ALL
 SELECT 'ALERT_WALLET_DUPLICATE_BALANCE',NULL,NULL,COUNT_BIG(*),0,0,NULL FROM w WHERE balance_rows>1
 UNION ALL
 SELECT 'ALERT_WALLET_NEGATIVE_BALANCE',NULL,NULL,COUNT_BIG(*),0,0,NULL FROM w
 WHERE saldo_disponible<0 OR saldo_retenido<0 OR saldo_transito<0 OR saldo_contingencia<0
 UNION ALL
 SELECT 'ALERT_WALLET_NONSTANDARD_COMPONENTS',NULL,NULL,COUNT_BIG(*),0,0,
 CAST(SUM(saldo_transito+saldo_contingencia) AS decimal(38,2)) FROM w WHERE saldo_transito<>0 OR saldo_contingencia<>0
 UNION ALL
 SELECT 'ALERT_WALLET_UNKNOWN_CLASS',NULL,NULL,COUNT_BIG(*),0,0,NULL FROM w WHERE wallet_type='UNKNOWN' OR wallet_status='UNKNOWN'
 UNION ALL
 SELECT 'ALERT_PERSONA_MULTIPLE_WALLETS',NULL,NULL,COUNT_BIG(*),0,0,NULL
 FROM(SELECT id_persona FROM w WHERE wallet_type='PERSONA' AND id_persona IS NOT NULL GROUP BY id_persona HAVING COUNT_BIG(*)>1) q
 UNION ALL
 SELECT 'ALERT_COMERCIO_MULTIPLE_WALLETS',NULL,NULL,COUNT_BIG(*),0,0,NULL
 FROM(SELECT id_comercio FROM w WHERE wallet_type='COMERCIO' AND id_comercio IS NOT NULL GROUP BY id_comercio HAVING COUNT_BIG(*)>1) q
 UNION ALL
 SELECT 'BREB_HELD_PENDING_IN_WALLET',NULL,NULL,COUNT_BIG(*),0,0,CAST(COALESCE(SUM(valor),0) AS decimal(38,2))
 FROM br WHERE estado='PENDIENTE_ENVIO_PASSPORT'
 UNION ALL
 SELECT 'BREB_HELD_SENT_ID_IN_WALLET',NULL,NULL,COUNT_BIG(*),0,0,CAST(COALESCE(SUM(valor),0) AS decimal(38,2))
 FROM br WHERE estado='ENVIADO_PASSPORT' AND tiene_payment_id=1
 UNION ALL
 SELECT 'BREB_HELD_SENT_NOID_IN_WALLET',NULL,NULL,COUNT_BIG(*),0,0,CAST(COALESCE(SUM(valor),0) AS decimal(38,2))
 FROM br WHERE estado='ENVIADO_PASSPORT' AND tiene_payment_id=0
 UNION ALL
 SELECT 'ALERT_BREB_HELD_SHORTFALL',NULL,NULL,COUNT_BIG(*),0,0,
 CAST(SUM(h.reservado-w.saldo_retenido) AS decimal(38,2))
 FROM brh h JOIN w ON w.id_wallet=h.id_wallet WHERE w.saldo_retenido IS NOT NULL AND h.reservado>w.saldo_retenido
 UNION ALL
 SELECT 'ALERT_BREB_HELD_EXCESS',NULL,NULL,COUNT_BIG(*),0,0,
 CAST(SUM(w.saldo_retenido-COALESCE(h.reservado,0)) AS decimal(38,2))
 FROM w LEFT JOIN brh h ON h.id_wallet=w.id_wallet WHERE w.saldo_retenido>COALESCE(h.reservado,0)
 UNION ALL
 SELECT 'BREB_LEGACY_CONFIRMED_EXTRA',NULL,NULL,COUNT_BIG(*),0,0,CAST(COALESCE(SUM(valor),0) AS decimal(38,2))
 FROM br WHERE estado='CONFIRMADO'
 UNION ALL
 SELECT 'BREB_CREATED_NO_ADDITIONAL_HOLD',NULL,NULL,COUNT_BIG(*),0,0,CAST(COALESCE(SUM(valor),0) AS decimal(38,2))
 FROM br WHERE estado='CREADO'
 UNION ALL
 SELECT 'ALERT_BREB_UNKNOWN_STATE',NULL,NULL,COUNT_BIG(*),0,0,CAST(SUM(valor) AS decimal(38,2))
 FROM br WHERE estado NOT IN('CREADO','CONFIRMADO','PENDIENTE_ENVIO_PASSPORT','ENVIADO_PASSPORT','LIQUIDADO','RECHAZADO','ERROR','CANCELADO') OR estado IS NULL
 UNION ALL
 SELECT 'ALERT_BREB_NON_COP',NULL,NULL,COUNT_BIG(*),0,0,NULL FROM br_all WHERE moneda<>'COP' OR moneda IS NULL
 UNION ALL
 SELECT 'ALERT_BREB_DUPLICATE_PAYMENT',NULL,NULL,COUNT_BIG(*),0,0,NULL
 FROM(SELECT r.passport_payment_id FROM dbo.passport_breb_retiros r JOIN w ON w.id_wallet=r.id_wallet
 WHERE NULLIF(LTRIM(RTRIM(r.passport_payment_id)),'') IS NOT NULL
 GROUP BY r.passport_payment_id HAVING COUNT_BIG(*)>1) q
 UNION ALL
 SELECT 'ALERT_BREB_DUPLICATE_RESOLUTION',NULL,NULL,COUNT_BIG(*),0,0,NULL
 FROM(SELECT r.passport_resolution_id FROM dbo.passport_breb_retiros r JOIN w ON w.id_wallet=r.id_wallet
 WHERE NULLIF(LTRIM(RTRIM(r.passport_resolution_id)),'') IS NOT NULL
 GROUP BY r.passport_resolution_id HAVING COUNT_BIG(*)>1) q
 UNION ALL
 SELECT 'MERCHANT_WITHDRAWAL_PENDING_EXTRA',NULL,NULL,COUNT_BIG(*),0,0,CAST(COALESCE(SUM(valor),0) AS decimal(38,2))
 FROM mr WHERE estado='PENDIENTE'
 UNION ALL
 SELECT 'ALERT_MERCHANT_WITHDRAWAL_UNKNOWN_STATE',NULL,NULL,COUNT_BIG(*),0,0,CAST(SUM(valor) AS decimal(38,2))
 FROM mr WHERE estado NOT IN('PENDIENTE','PAGADO','RECHAZADO') OR estado IS NULL
 UNION ALL
 SELECT 'QR_CONTINGENCY_EXTRA',NULL,NULL,COUNT_BIG(*),0,0,CAST(COALESCE(SUM(valor_neto_comercio),0) AS decimal(38,2))
 FROM qr WHERE estado='CONTINGENCIA'
 UNION ALL
 SELECT 'ALERT_QR_INCONSISTENT',NULL,NULL,COUNT_BIG(*),0,0,NULL FROM qr
 WHERE estado NOT IN('CONTINGENCIA','LIQUIDADA') OR estado IS NULL OR id_transaccion_ledger IS NULL
 OR(estado='CONTINGENCIA' AND id_transaccion_liquidacion IS NOT NULL) OR(estado='LIQUIDADA' AND id_transaccion_liquidacion IS NULL)
 UNION ALL
 SELECT 'LEDGER_BANK_REAL_CONTROL',NULL,NULL,COUNT_BIG(*),0,0,
 CAST(COALESCE(SUM(CASE WHEN naturaleza='D' THEN valor WHEN naturaleza='C' THEN -valor ELSE 0 END),0) AS decimal(38,2)) FROM bank_control WHERE codigo='110103'
 UNION ALL
 SELECT 'LEDGER_BANK_LEGACY_CONTROL',NULL,NULL,COUNT_BIG(*),0,0,
 CAST(COALESCE(SUM(CASE WHEN naturaleza='D' THEN valor WHEN naturaleza='C' THEN -valor ELSE 0 END),0) AS decimal(38,2)) FROM bank_control WHERE codigo='110102'
 UNION ALL
 SELECT 'ALERT_LEDGER_BANK_UNKNOWN_NATURE',NULL,NULL,COUNT_BIG(*),0,0,NULL FROM bank_control WHERE naturaleza NOT IN('D','C') OR naturaleza IS NULL
)
, inbound_accounts AS (
    SELECT co.account_id_fingerprint, lc.id_unidad_negocio
    FROM dbo.cuentas_operativas AS co
    JOIN dbo.ledger_cuentas AS lc ON lc.id_cuenta = co.id_cuenta_ledger
    WHERE co.proveedor = N'PASSPORT' AND co.institucion = N'COOPCENTRAL'
      AND co.moneda = N'COP' AND co.ambiente = @Ambiente
      AND co.estado = N'ACTIVA'
), inbound_account_scope AS (
    SELECT a.account_id_fingerprint
    FROM inbound_accounts AS a
    WHERE EXISTS (SELECT 1 FROM u WHERE u.id_unidad_negocio = a.id_unidad_negocio)
), inbound_account_scope_count AS (
    SELECT COUNT_BIG(*) AS accounts FROM inbound_account_scope
), inbound_applied_rows AS (
    SELECT LOWER(CONVERT(varchar(36), TRY_CONVERT(uniqueidentifier, r.passport_payment_id))) AS payment_id,
           CAST('WALLET_PERSONA' AS varchar(32)) AS product, r.id_wallet AS resource_id,
           w0.id_unidad_negocio
    FROM dbo.wallet_recargas_breb AS r
    JOIN dbo.wallets AS w0 ON w0.id_wallet = r.id_wallet
    WHERE r.estado = 'APLICADA' AND r.id_transaccion_ledger IS NOT NULL
    UNION ALL
    SELECT LOWER(CONVERT(varchar(36), TRY_CONVERT(uniqueidentifier, p.passport_payment_id))),
           CASE WHEN p.id_cobro IS NOT NULL THEN 'PASARELA_COBRO' ELSE 'PASARELA_FIJO' END,
           COALESCE(p.id_cobro, p.id_qr_fijo), w0.id_unidad_negocio
    FROM dbo.comercio_pasarela_pagos AS p
    JOIN dbo.wallets AS w0 ON w0.id_wallet = p.id_wallet
    WHERE p.estado = 'PAID' AND p.id_transaccion_ledger IS NOT NULL
    UNION ALL
    SELECT LOWER(CONVERT(varchar(36), TRY_CONVERT(uniqueidentifier, l.passport_payment_id))),
           'LIBRANZA', l.id_lote, lt.id_unidad_negocio
    FROM dbo.libranza_lotes_recaudo AS l
    JOIN dbo.ledger_transacciones AS lt ON lt.id_transaccion_ledger = l.id_transaccion_ledger_aplicacion
    WHERE l.estado = 'APLICADO' AND l.id_transaccion_ledger_aplicacion IS NOT NULL
    UNION ALL
    SELECT LOWER(CONVERT(varchar(36),TRY_CONVERT(uniqueidentifier,a.passport_payment_id))),
           'TESORERIA_APORTE',a.id_inbox,t.id_unidad_negocio
    FROM dbo.tesoreria_aportes a
    JOIN dbo.ledger_transacciones t ON t.id_transaccion_ledger=a.id_transaccion_ledger
    WHERE a.estado='APLICADO' AND t.estado='REGISTRADA' AND t.tipo_transaccion='TESORERIA_APORTE'
), inbound_applied AS (
    SELECT a.payment_id, COUNT_BIG(*) AS receipts,
           MAX(CASE WHEN u0.id_unidad_negocio IS NULL THEN 1 ELSE 0 END) AS other_unit,
           MAX(CASE WHEN o.passport_payment_id IS NOT NULL
                      AND (o.producto <> a.product OR o.id_recurso <> a.resource_id)
                    THEN 1 ELSE 0 END) AS owner_mismatch
    FROM inbound_applied_rows AS a
    LEFT JOIN u AS u0 ON u0.id_unidad_negocio = a.id_unidad_negocio
    LEFT JOIN dbo.passport_inbound_asignaciones AS o ON o.passport_payment_id = a.payment_id
    WHERE a.payment_id IS NOT NULL
    GROUP BY a.payment_id
), inbound_raw AS (
    SELECT CONCAT('I:', CONVERT(varchar(30), i.id_inbox)) AS source_key,
           CAST(i.passport_payment_id AS nvarchar(100)) AS payment_id,
           CAST(i.passport_account_id AS nvarchar(100)) AS account_id,
           CONVERT(nvarchar(100), i.valor) AS amount_raw,
           CAST(i.moneda AS nvarchar(20)) AS currency, CAST(i.direccion AS nvarchar(20)) AS direction,
           CASE WHEN i.estado_passport = 'SETTLED'
                  AND ((i.fuente = 'CONSULTA_PASSPORT' AND i.fecha_ultima_consulta IS NOT NULL)
                    OR (i.fuente = 'WEBHOOK_FIRMADO' AND EXISTS (
                        SELECT 1 FROM dbo.passport_webhook_events AS ev
                        WHERE ev.id_event = i.id_evento_firmado AND ev.signature_valid = 1
                          AND ev.passport_payment_id = i.passport_payment_id
                          AND ev.event_type = 'payment.inbound.settled')))
                THEN 1 ELSE 0 END AS settled,
           CONVERT(int, i.conflicto) AS conflict,
           CASE WHEN i.estado_passport = 'REJECTED' THEN 1 ELSE 0 END AS rejected,
           0 AS funds_unproven, 1 AS has_case
    FROM dbo.wallet_recargas_breb_inbox AS i
    UNION ALL
    SELECT CONCAT('P:', CONVERT(varchar(30), p.id_pago)), p.passport_payment_id,
           p.passport_account_id, CONVERT(nvarchar(100), p.monto), p.moneda,
           CASE WHEN p.fondos_recibidos_cop = 1 THEN N'INBOUND' ELSE NULL END,
           CONVERT(int, p.fondos_recibidos_cop), 0, 0,
           CASE WHEN p.fondos_recibidos_cop = 0 THEN 1 ELSE 0 END, 1
    FROM dbo.comercio_pasarela_pagos AS p
    WHERE p.estado IN ('PAID', 'REVIEW')
    UNION ALL
    SELECT CONCAT('E:', CONVERT(varchar(30), e.id_event)), e.passport_payment_id,
           JSON_VALUE(j.payload, '$.account_id'), JSON_VALUE(j.payload, '$.amount_value'),
           JSON_VALUE(j.payload, '$.amount_currency'), N'INBOUND',
           CASE WHEN e.event_type = 'payment.inbound.settled' THEN 1 ELSE 0 END,
           CASE WHEN ISJSON(e.payload_sanitized_json) = 1 THEN 0 ELSE 1 END,
           CASE WHEN e.event_type = 'payment.inbound.rejected' THEN 1 ELSE 0 END, 0, 0
    FROM dbo.passport_webhook_events AS e
    CROSS APPLY (VALUES (CASE WHEN ISJSON(e.payload_sanitized_json) = 1
                             THEN e.payload_sanitized_json ELSE N'{}' END)) AS j(payload)
    WHERE e.provider = N'PASSPORT' AND e.signature_valid = 1
      AND e.event_type IN ('payment.inbound.received', 'payment.inbound.confirmed',
                           'payment.inbound.settled', 'payment.inbound.rejected')
), inbound_normalized AS (
    SELECT r.*,
           CASE WHEN LEN(r.payment_id) = 36 THEN
             LOWER(CONVERT(varchar(36), TRY_CONVERT(uniqueidentifier, r.payment_id))) END AS canonical_payment,
           CASE WHEN LEN(r.account_id) = 36 THEN
             LOWER(CONVERT(varchar(36), TRY_CONVERT(uniqueidentifier, r.account_id))) END AS canonical_account,
           TRY_CONVERT(decimal(38,8), r.amount_raw) AS amount_value,
           LEFT(CONVERT(varchar(64), HASHBYTES('SHA2_256', CONVERT(varchar(100), r.account_id)), 2), 12) AS account_fp
    FROM inbound_raw AS r
), inbound_evidence AS (
    SELECT n.*, COALESCE(n.canonical_payment, CONCAT('INVALID:', n.source_key)) AS payment_key,
           CASE WHEN n.canonical_payment IS NULL
                  OR (n.account_id IS NOT NULL AND n.canonical_account IS NULL)
                  OR (n.amount_raw IS NOT NULL AND
                     (n.amount_value IS NULL OR n.amount_value <= 0
                      OR n.amount_value > CONVERT(decimal(38,8), 9999999999999999.99)
                      OR n.amount_value <> ROUND(n.amount_value, 2)
                      OR (CHARINDEX(N'.', n.amount_raw) > 0 AND
                          SUBSTRING(n.amount_raw, CHARINDEX(N'.', n.amount_raw) + 3, LEN(n.amount_raw))
                            COLLATE Latin1_General_100_BIN2 LIKE N'%[1-9]%')))
                THEN 1 ELSE 0 END AS invalid_data,
           CASE WHEN EXISTS (SELECT 1 FROM inbound_account_scope AS ac
                             WHERE ac.account_id_fingerprint = n.account_fp)
                THEN 1 ELSE 0 END AS account_matched,
           CASE WHEN EXISTS (SELECT 1 FROM inbound_accounts AS ac
                             WHERE ac.account_id_fingerprint = n.account_fp
                               AND NOT EXISTS (SELECT 1 FROM u
                                 WHERE u.id_unidad_negocio = ac.id_unidad_negocio))
                THEN 1 ELSE 0 END AS account_elsewhere
    FROM inbound_normalized AS n
), inbound_by_payment AS (
    SELECT e.payment_key, MIN(e.canonical_payment) AS payment_id,
           MAX(e.settled) AS settled, MAX(e.rejected) AS rejected,
           MAX(e.conflict) AS conflict, MAX(e.invalid_data) AS invalid_data,
           MAX(e.funds_unproven) AS funds_unproven, MAX(e.has_case) AS has_case,
           MAX(e.account_matched) AS account_matched,
           MAX(e.account_elsewhere) AS account_elsewhere,
           COUNT(DISTINCT e.canonical_account) AS accounts,
           COUNT(DISTINCT e.amount_value) AS amounts, MIN(e.amount_value) AS amount_value,
           COUNT(DISTINCT e.currency) AS currencies, MIN(e.currency) AS currency,
           COUNT(DISTINCT e.direction) AS directions, MIN(e.direction) AS direction
    FROM inbound_evidence AS e
    GROUP BY e.payment_key
), inbound_classified AS (
    SELECT b.payment_key, b.amount_value,
           CASE
             WHEN COALESCE(a.receipts,0) > 0 THEN 'INBOUND_APPLIED_CONFLICT'
             WHEN sc.accounts <> 1 OR b.account_matched <> 1 OR b.accounts <> 1
               THEN 'INBOUND_ACCOUNT_UNRESOLVED'
             WHEN b.settled <> 1 THEN 'INBOUND_PENDING_EVIDENCE'
             WHEN b.conflict = 1 OR b.rejected = 1 OR b.invalid_data = 1
               OR b.funds_unproven = 1 OR b.amounts <> 1
               OR b.currencies <> 1 OR b.currency <> N'COP'
               OR b.directions <> 1 OR b.direction <> N'INBOUND'
               THEN 'INBOUND_SETTLED_UNAPPLIED_UNKNOWN'
             ELSE 'INBOUND_SETTLED_UNAPPLIED_KNOWN'
           END AS bucket
    FROM inbound_by_payment AS b
    CROSS JOIN inbound_account_scope_count AS sc
    LEFT JOIN inbound_applied AS a ON a.payment_id = b.payment_id
    WHERE (b.account_elsewhere = 0 OR b.account_matched = 1)
      AND ((COALESCE(a.receipts,0) = 0
           AND (b.settled = 1 OR (b.has_case = 1 AND b.rejected = 0)))
       OR (COALESCE(a.receipts,0) > 0
           AND (a.receipts > 1 OR a.other_unit = 1 OR a.owner_mismatch = 1
                OR b.conflict = 1 OR b.rejected = 1 OR b.invalid_data = 1
                OR b.accounts > 1 OR b.amounts > 1 OR b.currencies > 1
                OR b.directions > 1 OR b.funds_unproven = 1)))
)


SELECT bucket,wallet_type,wallet_status,items,available,held,amount,CAST(NULL AS datetime2) AS first_utc,CAST(NULL AS datetime2) AS last_utc FROM base_metrics
UNION ALL
SELECT b.bucket, CAST(NULL AS varchar(20)) AS wallet_type,
       CAST(NULL AS varchar(30)) AS wallet_status, COUNT_BIG(c.payment_key) AS items,
       CONVERT(decimal(38,2),0) AS available, CONVERT(decimal(38,2),0) AS held,
       CASE WHEN COUNT_BIG(c.payment_key) = 0 THEN CONVERT(decimal(38,2),0)
            WHEN b.bucket = 'INBOUND_SETTLED_UNAPPLIED_KNOWN'
              THEN SUM(TRY_CONVERT(decimal(38,2),c.amount_value))
            ELSE CONVERT(decimal(38,2),NULL) END AS amount,
       CONVERT(datetime2(7),NULL) AS first_utc, CONVERT(datetime2(7),NULL) AS last_utc
FROM (VALUES ('INBOUND_SETTLED_UNAPPLIED_KNOWN'), ('INBOUND_SETTLED_UNAPPLIED_UNKNOWN'),
             ('INBOUND_PENDING_EVIDENCE'), ('INBOUND_ACCOUNT_UNRESOLVED'),
             ('INBOUND_APPLIED_CONFLICT')) AS b(bucket)
LEFT JOIN inbound_classified AS c ON c.bucket = b.bucket
GROUP BY b.bucket
UNION ALL
SELECT 'INBOUND_ACCOUNT_SCOPE_INVALID', CAST(NULL AS varchar(20)), CAST(NULL AS varchar(30)),
       CONVERT(bigint,CASE WHEN sc.accounts = 1 THEN 0 ELSE 1 END),
       CONVERT(decimal(38,2),0), CONVERT(decimal(38,2),0),
       CASE WHEN sc.accounts = 1 THEN CONVERT(decimal(38,2),0)
            ELSE CONVERT(decimal(38,2),NULL) END,
       CONVERT(datetime2(7),NULL), CONVERT(datetime2(7),NULL)
FROM inbound_account_scope_count AS sc
UNION ALL
SELECT 'TAX_PENDING',NULL,NULL,COUNT_BIG(*),0,0,
 CASE WHEN COUNT_BIG(*)=COUNT_BIG(balance) AND COALESCE(MAX(invalid),0)=0
 THEN CAST(COALESCE(SUM(CASE WHEN balance>0 THEN balance ELSE 0 END),0) AS decimal(38,2)) END,NULL,NULL
FROM (
 SELECT c.id_cuenta,
  SUM(CASE WHEN m.naturaleza='C' THEN m.valor WHEN m.naturaleza='D' THEN -m.valor END) AS balance,
  MAX(CASE WHEN m.naturaleza NOT IN('C','D') OR m.naturaleza IS NULL OR m.valor IS NULL
       OR m.valor<0 OR t.id_unidad_negocio<>c.id_unidad_negocio THEN 1 ELSE 0 END) AS invalid
 FROM dbo.ledger_cuentas c
 JOIN u ON u.id_unidad_negocio=c.id_unidad_negocio
 JOIN dbo.ledger_movimientos m ON m.id_cuenta=c.id_cuenta
 JOIN dbo.ledger_transacciones t ON t.id_transaccion_ledger=m.id_transaccion_ledger AND t.estado='REGISTRADA'
 WHERE c.codigo IN('230101','230102','230103','240802','240803')
 GROUP BY c.id_cuenta
) tax
UNION ALL
SELECT 'TESORERIA_ACTIVE_GROSS',NULL,NULL,COUNT_BIG(*),0,0,
 CASE WHEN COUNT_BIG(*)=COUNT_BIG(r.bruto) AND COALESCE(MIN(r.bruto),0)>=0
 THEN CAST(COALESCE(SUM(r.bruto),0) AS decimal(38,2)) END,NULL,NULL
FROM dbo.tesoreria_reservas r WHERE r.estado='ACTIVA'
UNION ALL
SELECT 'TESORERIA_WITHHOLDING',NULL,NULL,COUNT_BIG(*),0,0,
 CASE WHEN COUNT_BIG(*)=COUNT_BIG(r.valor) AND COALESCE(MIN(r.valor),0)>=0
 THEN CAST(COALESCE(SUM(r.valor),0) AS decimal(38,2)) END,NULL,NULL
FROM dbo.tesoreria_retenciones r WHERE r.estado='PENDIENTE';
