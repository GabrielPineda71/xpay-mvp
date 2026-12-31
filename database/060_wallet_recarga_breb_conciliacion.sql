-- Inbox durable de entradas bancarias. CONSULTA_PASSPORT nunca suplanta una firma webhook.
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
GO
IF OBJECT_ID('dbo.wallet_recargas_breb','U') IS NULL OR OBJECT_ID('dbo.passport_webhook_events','U') IS NULL
    THROW 59600,N'Migración060 requiere recargas052 y eventos Passport.',1;
DECLARE @Instalada BIT=CASE WHEN OBJECT_ID('dbo.wallet_recargas_breb_inbox','U') IS NOT NULL OR OBJECT_ID('dbo.wallet_recargas_breb_cursor','U') IS NOT NULL OR COL_LENGTH('dbo.wallet_recargas_breb','id_inbox') IS NOT NULL THEN 1 ELSE 0 END;
-- La migración 075 sólo admite la columna y el filtro conocidos; no
-- convierte un índice debilitado o una columna parcial en una versión válida.
IF COL_LENGTH('dbo.wallet_recarga_breb_qrs','es_vigente') IS NOT NULL AND (
 NOT EXISTS(SELECT 1 FROM sys.columns c JOIN sys.default_constraints d ON d.parent_object_id=c.object_id AND d.parent_column_id=c.column_id
  WHERE c.object_id=OBJECT_ID('dbo.wallet_recarga_breb_qrs') AND c.name='es_vigente' AND TYPE_NAME(c.user_type_id)='bit' AND c.is_nullable=0 AND c.is_computed=0 AND c.is_identity=0
   AND d.name='df_wrbq_es_vigente' AND REPLACE(REPLACE(REPLACE(d.definition,'(',''),')',''),' ','')='1')
 OR NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.wallet_recarga_breb_qrs') AND i.name='uq_wrbq_wallet'
  AND i.is_unique=1 AND i.is_unique_constraint=0 AND i.is_disabled=0 AND i.ignore_dup_key=0 AND i.has_filter=1
  AND INDEX_COL('dbo.wallet_recarga_breb_qrs',i.index_id,1)='id_wallet' AND INDEX_COL('dbo.wallet_recarga_breb_qrs',i.index_id,2) IS NULL
  AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(i.filter_definition),'[',''),']',''),'(',''),')',''),' ','')='ES_VIGENTE=1'))
 THROW 59601,N'La vigencia QR instalada no corresponde a la migración 075.',1;

DECLARE @QrVigente075 BIT=CASE WHEN COL_LENGTH('dbo.wallet_recarga_breb_qrs','es_vigente') IS NULL THEN 0 ELSE 1 END;
BEGIN TRANSACTION;
IF @Instalada=1
BEGIN

-- Exact metadata pre/postconditions; an installed060 with weakened guarantees is never silently repaired.
IF OBJECT_ID('dbo.wallet_recargas_breb_inbox','U') IS NULL OR OBJECT_ID('dbo.wallet_recargas_breb_cursor','U') IS NULL
 OR COL_LENGTH('dbo.wallet_recargas_breb_inbox','passport_payment_id')<>36
 OR COL_LENGTH('dbo.wallet_recargas_breb_inbox','fecha_ultimo_intento') IS NULL
 OR COL_LENGTH('dbo.wallet_recargas_breb','id_inbox') IS NULL
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.wallet_recargas_breb_inbox') AND name='valor' AND system_type_id=TYPE_ID('decimal') AND precision=18 AND scale=2 AND is_nullable=1)
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND name='id_inbox' AND system_type_id=TYPE_ID('bigint') AND is_nullable=1)
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND name='id_evento_settled' AND is_nullable=1)
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND name='id_recarga_qr' AND is_nullable=1)
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND name='valor' AND precision=18 AND scale=2 AND is_nullable=0)
    THROW 59601,N'Migración060 encontró columnas incompatibles.',1;
IF EXISTS (
 SELECT 1 FROM (VALUES
 ('dbo.wallet_recargas_breb_inbox','uq_wrbi_pago','passport_payment_id',0,''),
 ('dbo.wallet_recargas_breb','uq_wrb_pago','passport_payment_id',0,''),
 ('dbo.wallet_recargas_breb','uq_wrb_ledger','id_transaccion_ledger',0,''),
 ('dbo.wallet_recargas_breb','uq_wrb_evento','id_evento_settled',1,'ID_EVENTO_SETTLEDISNOTNULL'),
 ('dbo.wallet_recargas_breb','uq_wrb_inbox','id_inbox',1,'ID_INBOXISNOTNULL'),
 ('dbo.wallet_recarga_breb_qrs','uq_wrbq_wallet','id_wallet',@QrVigente075,CASE WHEN @QrVigente075=1 THEN 'ES_VIGENTE=1' ELSE '' END),
 ('dbo.wallet_recarga_breb_qrs','uq_wrbq_referencia','referencia',0,'')
 ) e(tabla,nombre,columna,filtrado,filtro)
 LEFT JOIN sys.indexes i ON i.object_id=OBJECT_ID(e.tabla) AND i.name=e.nombre
 WHERE i.index_id IS NULL OR i.is_unique<>1 OR i.is_disabled<>0 OR i.has_filter<>e.filtrado
 OR ISNULL(INDEX_COL(e.tabla,i.index_id,1),'')<>e.columna OR INDEX_COL(e.tabla,i.index_id,2) IS NOT NULL
 OR(e.filtrado=1 AND ISNULL(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(i.filter_definition),'[',''),']',''),'(',''),')',''),' ',''),'')<>e.filtro)
) THROW 59601,N'Migración060 requiere unicidad exacta de pago, referencia, evidencia y asiento.',1;
IF EXISTS(
 SELECT 1 FROM(VALUES('dbo.wallet_recargas_breb_inbox','id_inbox'),('dbo.wallet_recargas_breb_cursor','passport_account_id'))e(tabla,columna)
 LEFT JOIN sys.indexes i ON i.object_id=OBJECT_ID(e.tabla) AND i.is_primary_key=1
 WHERE i.index_id IS NULL OR i.is_disabled<>0 OR ISNULL(INDEX_COL(e.tabla,i.index_id,1),'')<>e.columna OR INDEX_COL(e.tabla,i.index_id,2) IS NOT NULL
) THROW 59601,N'Migración060 requiere claves primarias exactas.',1;
IF EXISTS(
 SELECT 1 FROM(VALUES
 ('dbo.wallet_recargas_breb','fk_wrb_inbox','dbo.wallet_recargas_breb_inbox','id_inbox','id_inbox',1,1),
 ('dbo.wallet_recargas_breb','fk_wrb_evento','dbo.passport_webhook_events','id_evento_settled','id_event',1,1),
 ('dbo.wallet_recargas_breb_inbox','fk_wrbi_evento','dbo.passport_webhook_events','id_evento_firmado','id_event',1,1),
 ('dbo.wallet_recargas_breb','fk_wrb_wallet','dbo.wallets','id_wallet','id_wallet',1,1),
 ('dbo.wallet_recargas_breb','fk_wrb_qr_wallet','dbo.wallet_recarga_breb_qrs','id_recarga_qr','id_recarga_qr',1,2),
 ('dbo.wallet_recargas_breb','fk_wrb_qr_wallet','dbo.wallet_recarga_breb_qrs','id_wallet','id_wallet',2,2)
 )e(tabla,nombre,padre,columna,columna_padre,ordinal,total)
 LEFT JOIN sys.foreign_keys f ON f.parent_object_id=OBJECT_ID(e.tabla) AND f.name=e.nombre
 LEFT JOIN sys.foreign_key_columns c ON c.constraint_object_id=f.object_id AND c.constraint_column_id=e.ordinal
 WHERE f.object_id IS NULL OR f.is_disabled<>0 OR f.is_not_trusted<>0 OR f.referenced_object_id<>OBJECT_ID(e.padre)
 OR ISNULL(COL_NAME(c.parent_object_id,c.parent_column_id),'')<>e.columna
 OR ISNULL(COL_NAME(c.referenced_object_id,c.referenced_column_id),'')<>e.columna_padre
 OR(SELECT COUNT(*) FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)<>e.total
) THROW 59601,N'Migración060 requiere relaciones exactas y verificadas.',1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND c.name='ck_wrb_evidencia' AND c.is_disabled=0 AND c.is_not_trusted=0
 AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.definition),'[',''),']',''),'(',''),')',''),' ','') IN('ID_EVENTO_SETTLEDISNOTNULLORID_INBOXISNOTNULL','ID_INBOXISNOTNULLORID_EVENTO_SETTLEDISNOTNULL'))
 THROW 59601,N'Migración060 requiere la regla ck_wrb_evidencia exacta y verificada.',1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND c.name='ck_wrb_valor' AND c.is_disabled=0 AND c.is_not_trusted=0
 AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.definition),'[',''),']',''),'(',''),')',''),' ','') IN('VALOR>0'))
 THROW 59601,N'Migración060 requiere la regla ck_wrb_valor exacta y verificada.',1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND c.name='ck_wrb_moneda' AND c.is_disabled=0 AND c.is_not_trusted=0
 AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.definition),'[',''),']',''),'(',''),')',''),' ','') IN('MONEDA=''COP'''))
 THROW 59601,N'Migración060 requiere la regla ck_wrb_moneda exacta y verificada.',1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND c.name='ck_wrb_estado' AND c.is_disabled=0 AND c.is_not_trusted=0
 AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.definition),'[',''),']',''),'(',''),')',''),' ','') IN('ESTADO=''APLICADA'''))
 THROW 59601,N'Migración060 requiere la regla ck_wrb_estado exacta y verificada.',1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb_cursor') AND c.name='ck_wrbc_pagina' AND c.is_disabled=0 AND c.is_not_trusted=0
 AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.definition),'[',''),']',''),'(',''),')',''),' ','') IN('PAGINA>0'))
 THROW 59601,N'Migración060 requiere la regla ck_wrbc_pagina exacta y verificada.',1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb_inbox') AND c.name='ck_wrbi_fuente' AND c.is_disabled=0 AND c.is_not_trusted=0
 AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.definition),'[',''),']',''),'(',''),')',''),' ','') IN('FUENTEIN''CONSULTA_PASSPORT'',''WEBHOOK_FIRMADO''','FUENTE=''CONSULTA_PASSPORT''ORFUENTE=''WEBHOOK_FIRMADO''','FUENTE=''WEBHOOK_FIRMADO''ORFUENTE=''CONSULTA_PASSPORT'''))
 THROW 59601,N'Migración060 requiere la regla ck_wrbi_fuente exacta y verificada.',1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb_inbox') AND c.name='ck_wrbi_estado' AND c.is_disabled=0 AND c.is_not_trusted=0
 AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.definition),'[',''),']',''),'(',''),')',''),' ','') IN('ESTADOIN''PENDIENTE'',''REQUIERE_REVISION'',''APLICADA''','ESTADO=''PENDIENTE''ORESTADO=''REQUIERE_REVISION''ORESTADO=''APLICADA''','ESTADO=''PENDIENTE''ORESTADO=''APLICADA''ORESTADO=''REQUIERE_REVISION''','ESTADO=''REQUIERE_REVISION''ORESTADO=''PENDIENTE''ORESTADO=''APLICADA''','ESTADO=''REQUIERE_REVISION''ORESTADO=''APLICADA''ORESTADO=''PENDIENTE''','ESTADO=''APLICADA''ORESTADO=''PENDIENTE''ORESTADO=''REQUIERE_REVISION''','ESTADO=''APLICADA''ORESTADO=''REQUIERE_REVISION''ORESTADO=''PENDIENTE'''))
 THROW 59601,N'Migración060 requiere la regla ck_wrbi_estado exacta y verificada.',1;
END;
IF OBJECT_ID('dbo.wallet_recargas_breb_inbox','U') IS NULL
CREATE TABLE dbo.wallet_recargas_breb_inbox (
 id_inbox BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_wrbi PRIMARY KEY,
 passport_payment_id VARCHAR(36) NOT NULL CONSTRAINT uq_wrbi_pago UNIQUE,
 passport_account_id VARCHAR(36) NULL,referencia_qr NVARCHAR(100) NULL,valor DECIMAL(18,2) NULL,moneda VARCHAR(3) NULL,
 direccion VARCHAR(16) NULL,estado_passport VARCHAR(24) NULL,fuente VARCHAR(24) NOT NULL,
 estado VARCHAR(24) NOT NULL,motivo VARCHAR(80) NULL,conflicto BIT NOT NULL,
 id_wallet BIGINT NULL,id_recarga BIGINT NULL,id_evento_firmado BIGINT NULL,
 fecha_creacion DATETIME2 NOT NULL,fecha_ultima_consulta DATETIME2 NULL,fecha_ultimo_intento DATETIME2 NULL,fecha_actualizacion DATETIME2 NOT NULL,
 id_usuario_asignado BIGINT NULL,asignado_por BIGINT NULL,referencia_soporte NVARCHAR(200) NULL,
 CONSTRAINT ck_wrbi_fuente CHECK(fuente IN('CONSULTA_PASSPORT','WEBHOOK_FIRMADO')),
 CONSTRAINT ck_wrbi_estado CHECK(estado IN('PENDIENTE','REQUIERE_REVISION','APLICADA')),
 CONSTRAINT fk_wrbi_evento FOREIGN KEY(id_evento_firmado) REFERENCES dbo.passport_webhook_events(id_event)
);
IF COL_LENGTH('dbo.wallet_recargas_breb_inbox','fecha_ultimo_intento') IS NULL
    ALTER TABLE dbo.wallet_recargas_breb_inbox ADD fecha_ultimo_intento DATETIME2 NULL;
IF OBJECT_ID('dbo.wallet_recargas_breb_cursor','U') IS NULL
CREATE TABLE dbo.wallet_recargas_breb_cursor (
 passport_account_id VARCHAR(36) NOT NULL CONSTRAINT pk_wrbc PRIMARY KEY,
 desde_utc DATETIME2 NOT NULL,ventana_hasta_utc DATETIME2 NULL,pagina INT NOT NULL,primer_timestamp VARCHAR(60) NULL,
 lease_hasta_utc DATETIME2 NULL,lease_id UNIQUEIDENTIFIER NULL,proxima_consulta_utc DATETIME2 NULL,
 ultimo_error VARCHAR(80) NULL,fecha_actualizacion DATETIME2 NOT NULL,
 CONSTRAINT ck_wrbc_pagina CHECK(pagina>0)
);
IF @Instalada=0 AND EXISTS(SELECT 1 FROM sys.key_constraints WHERE parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND name='uq_wrb_evento')
    ALTER TABLE dbo.wallet_recargas_breb DROP CONSTRAINT uq_wrb_evento;
IF @Instalada=0 AND EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND name='fk_wrb_qr_wallet')
    ALTER TABLE dbo.wallet_recargas_breb DROP CONSTRAINT fk_wrb_qr_wallet;
IF @Instalada=0 AND EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND name='fk_wrb_evento')
    ALTER TABLE dbo.wallet_recargas_breb DROP CONSTRAINT fk_wrb_evento;
IF EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND name='id_recarga_qr' AND is_nullable=0)
    ALTER TABLE dbo.wallet_recargas_breb ALTER COLUMN id_recarga_qr BIGINT NULL;
IF EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND name='id_evento_settled' AND is_nullable=0)
    ALTER TABLE dbo.wallet_recargas_breb ALTER COLUMN id_evento_settled BIGINT NULL;
IF COL_LENGTH('dbo.wallet_recargas_breb','id_inbox') IS NULL ALTER TABLE dbo.wallet_recargas_breb ADD id_inbox BIGINT NULL;
IF @Instalada=0 ALTER TABLE dbo.wallet_recargas_breb WITH CHECK ADD CONSTRAINT fk_wrb_qr_wallet FOREIGN KEY(id_recarga_qr,id_wallet) REFERENCES dbo.wallet_recarga_breb_qrs(id_recarga_qr,id_wallet);
IF @Instalada=0 ALTER TABLE dbo.wallet_recargas_breb WITH CHECK ADD CONSTRAINT fk_wrb_evento FOREIGN KEY(id_evento_settled) REFERENCES dbo.passport_webhook_events(id_event);
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND name='uq_wrb_evento')
    CREATE UNIQUE INDEX uq_wrb_evento ON dbo.wallet_recargas_breb(id_evento_settled) WHERE id_evento_settled IS NOT NULL;
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND name='uq_wrb_inbox')
    EXEC sys.sp_executesql N'CREATE UNIQUE INDEX uq_wrb_inbox ON dbo.wallet_recargas_breb(id_inbox) WHERE id_inbox IS NOT NULL;';
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND name='fk_wrb_inbox')
    EXEC sys.sp_executesql N'ALTER TABLE dbo.wallet_recargas_breb WITH CHECK ADD CONSTRAINT fk_wrb_inbox FOREIGN KEY(id_inbox) REFERENCES dbo.wallet_recargas_breb_inbox(id_inbox);';
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND name='fk_wrb_wallet')
    ALTER TABLE dbo.wallet_recargas_breb WITH CHECK ADD CONSTRAINT fk_wrb_wallet FOREIGN KEY(id_wallet) REFERENCES dbo.wallets(id_wallet);
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND name='ck_wrb_evidencia')
    EXEC sys.sp_executesql N'ALTER TABLE dbo.wallet_recargas_breb WITH CHECK ADD CONSTRAINT ck_wrb_evidencia CHECK(id_evento_settled IS NOT NULL OR id_inbox IS NOT NULL);';
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.wallet_recargas_breb_inbox') AND name='ix_wrbi_pendiente')
    CREATE INDEX ix_wrbi_pendiente ON dbo.wallet_recargas_breb_inbox(estado,fecha_ultimo_intento,id_inbox);

-- Exact metadata pre/postconditions; an installed060 with weakened guarantees is never silently repaired.
IF OBJECT_ID('dbo.wallet_recargas_breb_inbox','U') IS NULL OR OBJECT_ID('dbo.wallet_recargas_breb_cursor','U') IS NULL
 OR COL_LENGTH('dbo.wallet_recargas_breb_inbox','passport_payment_id')<>36
 OR COL_LENGTH('dbo.wallet_recargas_breb_inbox','fecha_ultimo_intento') IS NULL
 OR COL_LENGTH('dbo.wallet_recargas_breb','id_inbox') IS NULL
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.wallet_recargas_breb_inbox') AND name='valor' AND system_type_id=TYPE_ID('decimal') AND precision=18 AND scale=2 AND is_nullable=1)
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND name='id_inbox' AND system_type_id=TYPE_ID('bigint') AND is_nullable=1)
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND name='id_evento_settled' AND is_nullable=1)
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND name='id_recarga_qr' AND is_nullable=1)
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND name='valor' AND precision=18 AND scale=2 AND is_nullable=0)
    THROW 59601,N'Migración060 encontró columnas incompatibles.',1;
IF EXISTS (
 SELECT 1 FROM (VALUES
 ('dbo.wallet_recargas_breb_inbox','uq_wrbi_pago','passport_payment_id',0,''),
 ('dbo.wallet_recargas_breb','uq_wrb_pago','passport_payment_id',0,''),
 ('dbo.wallet_recargas_breb','uq_wrb_ledger','id_transaccion_ledger',0,''),
 ('dbo.wallet_recargas_breb','uq_wrb_evento','id_evento_settled',1,'ID_EVENTO_SETTLEDISNOTNULL'),
 ('dbo.wallet_recargas_breb','uq_wrb_inbox','id_inbox',1,'ID_INBOXISNOTNULL'),
 ('dbo.wallet_recarga_breb_qrs','uq_wrbq_wallet','id_wallet',@QrVigente075,CASE WHEN @QrVigente075=1 THEN 'ES_VIGENTE=1' ELSE '' END),
 ('dbo.wallet_recarga_breb_qrs','uq_wrbq_referencia','referencia',0,'')
 ) e(tabla,nombre,columna,filtrado,filtro)
 LEFT JOIN sys.indexes i ON i.object_id=OBJECT_ID(e.tabla) AND i.name=e.nombre
 WHERE i.index_id IS NULL OR i.is_unique<>1 OR i.is_disabled<>0 OR i.has_filter<>e.filtrado
 OR ISNULL(INDEX_COL(e.tabla,i.index_id,1),'')<>e.columna OR INDEX_COL(e.tabla,i.index_id,2) IS NOT NULL
 OR(e.filtrado=1 AND ISNULL(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(i.filter_definition),'[',''),']',''),'(',''),')',''),' ',''),'')<>e.filtro)
) THROW 59601,N'Migración060 requiere unicidad exacta de pago, referencia, evidencia y asiento.',1;
IF EXISTS(
 SELECT 1 FROM(VALUES('dbo.wallet_recargas_breb_inbox','id_inbox'),('dbo.wallet_recargas_breb_cursor','passport_account_id'))e(tabla,columna)
 LEFT JOIN sys.indexes i ON i.object_id=OBJECT_ID(e.tabla) AND i.is_primary_key=1
 WHERE i.index_id IS NULL OR i.is_disabled<>0 OR ISNULL(INDEX_COL(e.tabla,i.index_id,1),'')<>e.columna OR INDEX_COL(e.tabla,i.index_id,2) IS NOT NULL
) THROW 59601,N'Migración060 requiere claves primarias exactas.',1;
IF EXISTS(
 SELECT 1 FROM(VALUES
 ('dbo.wallet_recargas_breb','fk_wrb_inbox','dbo.wallet_recargas_breb_inbox','id_inbox','id_inbox',1,1),
 ('dbo.wallet_recargas_breb','fk_wrb_evento','dbo.passport_webhook_events','id_evento_settled','id_event',1,1),
 ('dbo.wallet_recargas_breb_inbox','fk_wrbi_evento','dbo.passport_webhook_events','id_evento_firmado','id_event',1,1),
 ('dbo.wallet_recargas_breb','fk_wrb_wallet','dbo.wallets','id_wallet','id_wallet',1,1),
 ('dbo.wallet_recargas_breb','fk_wrb_qr_wallet','dbo.wallet_recarga_breb_qrs','id_recarga_qr','id_recarga_qr',1,2),
 ('dbo.wallet_recargas_breb','fk_wrb_qr_wallet','dbo.wallet_recarga_breb_qrs','id_wallet','id_wallet',2,2)
 )e(tabla,nombre,padre,columna,columna_padre,ordinal,total)
 LEFT JOIN sys.foreign_keys f ON f.parent_object_id=OBJECT_ID(e.tabla) AND f.name=e.nombre
 LEFT JOIN sys.foreign_key_columns c ON c.constraint_object_id=f.object_id AND c.constraint_column_id=e.ordinal
 WHERE f.object_id IS NULL OR f.is_disabled<>0 OR f.is_not_trusted<>0 OR f.referenced_object_id<>OBJECT_ID(e.padre)
 OR ISNULL(COL_NAME(c.parent_object_id,c.parent_column_id),'')<>e.columna
 OR ISNULL(COL_NAME(c.referenced_object_id,c.referenced_column_id),'')<>e.columna_padre
 OR(SELECT COUNT(*) FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)<>e.total
) THROW 59601,N'Migración060 requiere relaciones exactas y verificadas.',1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND c.name='ck_wrb_evidencia' AND c.is_disabled=0 AND c.is_not_trusted=0
 AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.definition),'[',''),']',''),'(',''),')',''),' ','') IN('ID_EVENTO_SETTLEDISNOTNULLORID_INBOXISNOTNULL','ID_INBOXISNOTNULLORID_EVENTO_SETTLEDISNOTNULL'))
 THROW 59601,N'Migración060 requiere la regla ck_wrb_evidencia exacta y verificada.',1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND c.name='ck_wrb_valor' AND c.is_disabled=0 AND c.is_not_trusted=0
 AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.definition),'[',''),']',''),'(',''),')',''),' ','') IN('VALOR>0'))
 THROW 59601,N'Migración060 requiere la regla ck_wrb_valor exacta y verificada.',1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND c.name='ck_wrb_moneda' AND c.is_disabled=0 AND c.is_not_trusted=0
 AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.definition),'[',''),']',''),'(',''),')',''),' ','') IN('MONEDA=''COP'''))
 THROW 59601,N'Migración060 requiere la regla ck_wrb_moneda exacta y verificada.',1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb') AND c.name='ck_wrb_estado' AND c.is_disabled=0 AND c.is_not_trusted=0
 AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.definition),'[',''),']',''),'(',''),')',''),' ','') IN('ESTADO=''APLICADA'''))
 THROW 59601,N'Migración060 requiere la regla ck_wrb_estado exacta y verificada.',1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb_cursor') AND c.name='ck_wrbc_pagina' AND c.is_disabled=0 AND c.is_not_trusted=0
 AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.definition),'[',''),']',''),'(',''),')',''),' ','') IN('PAGINA>0'))
 THROW 59601,N'Migración060 requiere la regla ck_wrbc_pagina exacta y verificada.',1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb_inbox') AND c.name='ck_wrbi_fuente' AND c.is_disabled=0 AND c.is_not_trusted=0
 AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.definition),'[',''),']',''),'(',''),')',''),' ','') IN('FUENTEIN''CONSULTA_PASSPORT'',''WEBHOOK_FIRMADO''','FUENTE=''CONSULTA_PASSPORT''ORFUENTE=''WEBHOOK_FIRMADO''','FUENTE=''WEBHOOK_FIRMADO''ORFUENTE=''CONSULTA_PASSPORT'''))
 THROW 59601,N'Migración060 requiere la regla ck_wrbi_fuente exacta y verificada.',1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id=OBJECT_ID('dbo.wallet_recargas_breb_inbox') AND c.name='ck_wrbi_estado' AND c.is_disabled=0 AND c.is_not_trusted=0
 AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(c.definition),'[',''),']',''),'(',''),')',''),' ','') IN('ESTADOIN''PENDIENTE'',''REQUIERE_REVISION'',''APLICADA''','ESTADO=''PENDIENTE''ORESTADO=''REQUIERE_REVISION''ORESTADO=''APLICADA''','ESTADO=''PENDIENTE''ORESTADO=''APLICADA''ORESTADO=''REQUIERE_REVISION''','ESTADO=''REQUIERE_REVISION''ORESTADO=''PENDIENTE''ORESTADO=''APLICADA''','ESTADO=''REQUIERE_REVISION''ORESTADO=''APLICADA''ORESTADO=''PENDIENTE''','ESTADO=''APLICADA''ORESTADO=''PENDIENTE''ORESTADO=''REQUIERE_REVISION''','ESTADO=''APLICADA''ORESTADO=''REQUIERE_REVISION''ORESTADO=''PENDIENTE'''))
 THROW 59601,N'Migración060 requiere la regla ck_wrbi_estado exacta y verificada.',1;
COMMIT TRANSACTION;
GO
