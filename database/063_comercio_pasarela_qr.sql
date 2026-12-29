/* Merchant bank QR checkout. Additive only: no historical money, users, credentials or
   automatic product activation. Reruns validate schema without rewriting data. */
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
SET XACT_ABORT ON;
GO
BEGIN TRANSACTION;
DECLARE @lock INT; EXEC @lock=sys.sp_getapplock @Resource=N'XPAY:MIGRACION:063',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000;
IF @lock<0 THROW 51063, 'Pasarela: migracion ocupada.', 1;
DECLARE @instalada BIT=CASE WHEN OBJECT_ID('dbo.comercio_pasarela_cobros','U') IS NOT NULL OR OBJECT_ID('dbo.comercio_pasarela_qrs_fijos','U') IS NOT NULL OR OBJECT_ID('dbo.comercio_pasarela_pagos','U') IS NOT NULL OR OBJECT_ID('dbo.passport_inbound_asignaciones','U') IS NOT NULL OR OBJECT_ID('dbo.comercio_pasarela_qr_recuperaciones','U') IS NOT NULL THEN 1 ELSE 0 END;
IF @instalada=1 AND (OBJECT_ID('dbo.comercio_pasarela_cobros','U') IS NULL OR OBJECT_ID('dbo.comercio_pasarela_qrs_fijos','U') IS NULL OR OBJECT_ID('dbo.comercio_pasarela_pagos','U') IS NULL OR OBJECT_ID('dbo.passport_inbound_asignaciones','U') IS NULL OR OBJECT_ID('dbo.comercio_pasarela_qr_recuperaciones','U') IS NULL) THROW 51063, 'Pasarela: instalacion parcial; requiere revision.', 1;
IF @instalada=0
BEGIN
CREATE TABLE dbo.comercio_pasarela_cobros (
    id_cobro BIGINT IDENTITY(1,1) NOT NULL,
    id_publico UNIQUEIDENTIFIER NOT NULL,
    id_comercio BIGINT NOT NULL,
    id_comercio_aliado BIGINT NOT NULL,
    id_establecimiento BIGINT NOT NULL,
    id_usuario_creador BIGINT NOT NULL,
    id_wallet BIGINT NOT NULL,
    id_integracion BIGINT NULL,
    idempotency_key UNIQUEIDENTIFIER NOT NULL,
    request_hash BINARY(32) NOT NULL,
    referencia_pedido NVARCHAR(80) COLLATE Latin1_General_100_BIN2 NOT NULL,
    referencia_qr VARCHAR(17) NOT NULL,
    descripcion NVARCHAR(200) NULL,
    monto DECIMAL(18,2) NOT NULL,
    moneda VARCHAR(3) NOT NULL,
    estado VARCHAR(32) NOT NULL,
    token_hash BINARY(32) NOT NULL,
    token_protegido NVARCHAR(1024) NOT NULL,
    comercio_nombre NVARCHAR(200) NOT NULL,
    comprador_nombre NVARCHAR(160) NULL,
    comprador_email NVARCHAR(254) NULL,
    retorno_url NVARCHAR(1000) NULL,
    passport_account_id VARCHAR(36) NOT NULL,
    passport_customer_id VARCHAR(36) NOT NULL,
    passport_key_id VARCHAR(36) NOT NULL,
    passport_qr_id VARCHAR(128) NULL,
    qr_data NVARCHAR(MAX) NULL,
    motivo VARCHAR(64) NULL,
    id_pago BIGINT NULL,
    creado_utc DATETIME2(7) NOT NULL,
    actualizado_utc DATETIME2(7) NOT NULL,
    vence_utc DATETIME2(7) NOT NULL,
    CONSTRAINT pk_comercio_pasarela_cobros PRIMARY KEY(id_cobro)
);
CREATE TABLE dbo.comercio_pasarela_qrs_fijos (
    id_qr_fijo BIGINT IDENTITY(1,1) NOT NULL,
    id_publico UNIQUEIDENTIFIER NOT NULL,
    id_comercio BIGINT NOT NULL,
    id_comercio_aliado BIGINT NOT NULL,
    id_establecimiento BIGINT NOT NULL,
    id_usuario_creador BIGINT NOT NULL,
    id_wallet BIGINT NOT NULL,
    idempotency_key UNIQUEIDENTIFIER NOT NULL,
    request_hash BINARY(32) NOT NULL,
    nombre NVARCHAR(120) NOT NULL,
    referencia_qr VARCHAR(17) NOT NULL,
    estado VARCHAR(32) NOT NULL,
    passport_account_id VARCHAR(36) NOT NULL,
    passport_customer_id VARCHAR(36) NOT NULL,
    passport_key_id VARCHAR(36) NOT NULL,
    passport_qr_id VARCHAR(128) NULL,
    qr_data NVARCHAR(MAX) NULL,
    motivo VARCHAR(64) NULL,
    creado_utc DATETIME2(7) NOT NULL,
    actualizado_utc DATETIME2(7) NOT NULL,
    CONSTRAINT pk_comercio_pasarela_qrs_fijos PRIMARY KEY(id_qr_fijo)
);
CREATE TABLE dbo.comercio_pasarela_pagos (
    id_pago BIGINT IDENTITY(1,1) NOT NULL,
    id_publico UNIQUEIDENTIFIER NOT NULL,
    passport_payment_id VARCHAR(36) NOT NULL,
    id_cobro BIGINT NULL,
    id_qr_fijo BIGINT NULL,
    id_comercio BIGINT NOT NULL,
    id_comercio_aliado BIGINT NOT NULL,
    id_establecimiento BIGINT NOT NULL,
    id_wallet BIGINT NOT NULL,
    referencia_qr VARCHAR(17) NOT NULL,
    passport_account_id VARCHAR(36) NOT NULL,
    monto DECIMAL(18,2) NOT NULL,
    moneda VARCHAR(3) NOT NULL,
    estado VARCHAR(32) NOT NULL,
    fuente VARCHAR(32) NOT NULL,
    fondos_recibidos_cop BIT NOT NULL,
    motivo VARCHAR(64) NULL,
    id_evento_firmado BIGINT NULL,
    id_transaccion_ledger BIGINT NULL,
    fecha DATETIME2(7) NOT NULL,
    creado_utc DATETIME2(7) NOT NULL,
    CONSTRAINT pk_comercio_pasarela_pagos PRIMARY KEY(id_pago)
);
CREATE TABLE dbo.passport_inbound_asignaciones (
    passport_payment_id VARCHAR(36) NOT NULL,
    producto VARCHAR(32) NOT NULL,
    id_recurso BIGINT NOT NULL,
    creado_utc DATETIME2(7) NOT NULL,
    CONSTRAINT pk_passport_inbound_asignaciones PRIMARY KEY(passport_payment_id)
);
ALTER TABLE dbo.comercio_pasarela_cobros WITH CHECK ADD CONSTRAINT fk_pasarela_00 FOREIGN KEY(id_comercio) REFERENCES dbo.comercios(id_comercio);
ALTER TABLE dbo.comercio_pasarela_cobros WITH CHECK ADD CONSTRAINT fk_pasarela_01 FOREIGN KEY(id_comercio_aliado) REFERENCES dbo.comercios_aliados(id_comercio_aliado);
ALTER TABLE dbo.comercio_pasarela_cobros WITH CHECK ADD CONSTRAINT fk_pasarela_02 FOREIGN KEY(id_establecimiento) REFERENCES dbo.comercio_establecimientos(id_establecimiento);
ALTER TABLE dbo.comercio_pasarela_cobros WITH CHECK ADD CONSTRAINT fk_pasarela_03 FOREIGN KEY(id_usuario_creador) REFERENCES dbo.usuarios(id_usuario);
ALTER TABLE dbo.comercio_pasarela_cobros WITH CHECK ADD CONSTRAINT fk_pasarela_04 FOREIGN KEY(id_wallet) REFERENCES dbo.wallets(id_wallet);
ALTER TABLE dbo.comercio_pasarela_qrs_fijos WITH CHECK ADD CONSTRAINT fk_pasarela_05 FOREIGN KEY(id_comercio) REFERENCES dbo.comercios(id_comercio);
ALTER TABLE dbo.comercio_pasarela_qrs_fijos WITH CHECK ADD CONSTRAINT fk_pasarela_06 FOREIGN KEY(id_comercio_aliado) REFERENCES dbo.comercios_aliados(id_comercio_aliado);
ALTER TABLE dbo.comercio_pasarela_qrs_fijos WITH CHECK ADD CONSTRAINT fk_pasarela_07 FOREIGN KEY(id_establecimiento) REFERENCES dbo.comercio_establecimientos(id_establecimiento);
ALTER TABLE dbo.comercio_pasarela_qrs_fijos WITH CHECK ADD CONSTRAINT fk_pasarela_08 FOREIGN KEY(id_wallet) REFERENCES dbo.wallets(id_wallet);
ALTER TABLE dbo.comercio_pasarela_pagos WITH CHECK ADD CONSTRAINT fk_pasarela_09 FOREIGN KEY(id_cobro) REFERENCES dbo.comercio_pasarela_cobros(id_cobro);
ALTER TABLE dbo.comercio_pasarela_pagos WITH CHECK ADD CONSTRAINT fk_pasarela_10 FOREIGN KEY(id_qr_fijo) REFERENCES dbo.comercio_pasarela_qrs_fijos(id_qr_fijo);
ALTER TABLE dbo.comercio_pasarela_pagos WITH CHECK ADD CONSTRAINT fk_pasarela_11 FOREIGN KEY(id_wallet) REFERENCES dbo.wallets(id_wallet);
ALTER TABLE dbo.comercio_pasarela_pagos WITH CHECK ADD CONSTRAINT fk_pasarela_12 FOREIGN KEY(id_transaccion_ledger) REFERENCES dbo.ledger_transacciones(id_transaccion_ledger);
ALTER TABLE dbo.comercio_pasarela_pagos WITH CHECK ADD CONSTRAINT fk_pasarela_13 FOREIGN KEY(id_evento_firmado) REFERENCES dbo.passport_webhook_events(id_event);
ALTER TABLE dbo.comercio_pasarela_cobros WITH CHECK ADD CONSTRAINT fk_pasarela_14 FOREIGN KEY(id_pago) REFERENCES dbo.comercio_pasarela_pagos(id_pago);
CREATE UNIQUE INDEX uq_pasarela_cobro_publico ON dbo.comercio_pasarela_cobros(id_publico);
CREATE UNIQUE INDEX uq_pasarela_cobro_referencia ON dbo.comercio_pasarela_cobros(referencia_qr);
CREATE UNIQUE INDEX uq_pasarela_cobro_token ON dbo.comercio_pasarela_cobros(token_hash);
CREATE UNIQUE INDEX uq_pasarela_cobro_intento ON dbo.comercio_pasarela_cobros(id_comercio,id_usuario_creador,id_integracion,idempotency_key);
CREATE UNIQUE INDEX uq_pasarela_cobro_pedido_api ON dbo.comercio_pasarela_cobros(id_integracion,referencia_pedido) WHERE id_integracion IS NOT NULL;
CREATE UNIQUE INDEX uq_pasarela_fijo_publico ON dbo.comercio_pasarela_qrs_fijos(id_publico);
CREATE UNIQUE INDEX uq_pasarela_fijo_referencia ON dbo.comercio_pasarela_qrs_fijos(referencia_qr);
CREATE UNIQUE INDEX uq_pasarela_fijo_intento ON dbo.comercio_pasarela_qrs_fijos(id_comercio,id_usuario_creador,idempotency_key);
CREATE UNIQUE INDEX uq_pasarela_pago_publico ON dbo.comercio_pasarela_pagos(id_publico);
CREATE UNIQUE INDEX uq_pasarela_pago_bank ON dbo.comercio_pasarela_pagos(passport_payment_id);
CREATE UNIQUE INDEX uq_pasarela_pago_cobro ON dbo.comercio_pasarela_pagos(id_cobro) WHERE id_cobro IS NOT NULL AND estado='PAID';
CREATE UNIQUE INDEX uq_pasarela_pago_ledger ON dbo.comercio_pasarela_pagos(id_transaccion_ledger) WHERE id_transaccion_ledger IS NOT NULL;
ALTER TABLE dbo.comercio_pasarela_cobros WITH CHECK ADD CONSTRAINT ck_pasarela_cobro_estado CHECK(estado IN ('CREATING','PENDING','PAID','EXPIRED','CANCELLED','REVIEW','GENERATION_UNCERTAIN'));
ALTER TABLE dbo.comercio_pasarela_cobros WITH CHECK ADD CONSTRAINT ck_pasarela_cobro_monto CHECK(monto>0 AND moneda='COP');
ALTER TABLE dbo.comercio_pasarela_cobros WITH CHECK ADD CONSTRAINT ck_pasarela_cobro_ref CHECK(DATALENGTH(referencia_qr)=17 AND LEFT(referencia_qr,1)='C' AND referencia_qr COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9A-OQ-Z]%');
ALTER TABLE dbo.comercio_pasarela_cobros WITH CHECK ADD CONSTRAINT ck_pasarela_cobro_pagado CHECK(estado<>'PAID' OR id_pago IS NOT NULL);
ALTER TABLE dbo.comercio_pasarela_qrs_fijos WITH CHECK ADD CONSTRAINT ck_pasarela_fijo_estado CHECK(estado IN ('CREATING','ACTIVE','CANCELLED','REVIEW','GENERATION_UNCERTAIN'));
ALTER TABLE dbo.comercio_pasarela_qrs_fijos WITH CHECK ADD CONSTRAINT ck_pasarela_fijo_ref CHECK(DATALENGTH(referencia_qr)=17 AND LEFT(referencia_qr,1)='F' AND referencia_qr COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9A-OQ-Z]%');
ALTER TABLE dbo.comercio_pasarela_pagos WITH CHECK ADD CONSTRAINT ck_pasarela_pago_owner CHECK((id_cobro IS NOT NULL AND id_qr_fijo IS NULL) OR (id_cobro IS NULL AND id_qr_fijo IS NOT NULL));
ALTER TABLE dbo.comercio_pasarela_pagos WITH CHECK ADD CONSTRAINT ck_pasarela_pago_estado CHECK(estado IN ('PAID','REVIEW') AND monto>0);
ALTER TABLE dbo.comercio_pasarela_pagos WITH CHECK ADD CONSTRAINT ck_pasarela_pago_proof CHECK(fuente IN ('CONSULTA_PASSPORT','WEBHOOK_FIRMADO') AND (fuente<>'WEBHOOK_FIRMADO' OR id_evento_firmado IS NOT NULL));
ALTER TABLE dbo.comercio_pasarela_pagos WITH CHECK ADD CONSTRAINT ck_pasarela_pago_ledger CHECK((estado='PAID' AND id_transaccion_ledger IS NOT NULL AND moneda='COP' AND fondos_recibidos_cop=1) OR (estado='REVIEW' AND id_transaccion_ledger IS NULL));
ALTER TABLE dbo.passport_inbound_asignaciones WITH CHECK ADD CONSTRAINT ck_passport_inbound_owner CHECK(producto IN ('WALLET_PERSONA','LIBRANZA','PASARELA_COBRO','PASARELA_FIJO') AND id_recurso>0);
ALTER TABLE dbo.comercio_pasarela_cobros WITH CHECK ADD CONSTRAINT ck_pasarela_cobro_qr_largo CHECK(qr_data IS NULL OR DATALENGTH(qr_data)<=16384);
ALTER TABLE dbo.comercio_pasarela_qrs_fijos WITH CHECK ADD CONSTRAINT ck_pasarela_fijo_qr_largo CHECK(qr_data IS NULL OR DATALENGTH(qr_data)<=16384);
CREATE TABLE dbo.comercio_pasarela_qr_recuperaciones(
 id_recuperacion BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_pasarela_qr_recuperaciones PRIMARY KEY,
 id_cobro BIGINT NULL,id_qr_fijo BIGINT NULL,pagina INT NOT NULL,snapshot VARCHAR(64) NULL,
 total_paginas INT NULL,total_elementos INT NULL,
 candidato_id VARCHAR(128) NULL,coincidencias INT NOT NULL,recorridos_vacios INT NOT NULL,estado VARCHAR(16) NOT NULL,
 lease_id UNIQUEIDENTIFIER NULL,lease_hasta_utc DATETIME2(7) NULL,proxima_consulta_utc DATETIME2(7) NULL,
 actualizado_utc DATETIME2(7) NOT NULL,
 CONSTRAINT fk_pasarela_recuperacion_cobro FOREIGN KEY(id_cobro) REFERENCES dbo.comercio_pasarela_cobros(id_cobro),
 CONSTRAINT fk_pasarela_recuperacion_fijo FOREIGN KEY(id_qr_fijo) REFERENCES dbo.comercio_pasarela_qrs_fijos(id_qr_fijo),
 CONSTRAINT ck_pasarela_recuperacion_owner CHECK((id_cobro IS NOT NULL AND id_qr_fijo IS NULL) OR(id_cobro IS NULL AND id_qr_fijo IS NOT NULL)),
 CONSTRAINT ck_pasarela_recuperacion_cursor CHECK(pagina BETWEEN 1 AND 50 AND coincidencias BETWEEN 0 AND 2 AND recorridos_vacios BETWEEN 0 AND 3 AND estado IN('PENDING','READY','COMPLETE','REVIEW'))
);
CREATE UNIQUE INDEX uq_pasarela_recuperacion_cobro ON dbo.comercio_pasarela_qr_recuperaciones(id_cobro) WHERE id_cobro IS NOT NULL;
CREATE UNIQUE INDEX uq_pasarela_recuperacion_fijo ON dbo.comercio_pasarela_qr_recuperaciones(id_qr_fijo) WHERE id_qr_fijo IS NOT NULL;
END;
IF COL_LENGTH('dbo.wallet_recargas_breb_inbox','fecha_liquidacion_passport') IS NULL
    ALTER TABLE dbo.wallet_recargas_breb_inbox ADD fecha_liquidacion_passport DATETIME2(7) NULL;
IF (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.comercio_pasarela_cobros'))<>32 OR EXISTS(SELECT 1 FROM (VALUES
('id_cobro','bigint',8,0,1),
('id_publico','uniqueidentifier',16,0,0),
('id_comercio','bigint',8,0,0),
('id_comercio_aliado','bigint',8,0,0),
('id_establecimiento','bigint',8,0,0),
('id_usuario_creador','bigint',8,0,0),
('id_wallet','bigint',8,0,0),
('id_integracion','bigint',8,1,0),
('idempotency_key','uniqueidentifier',16,0,0),
('request_hash','binary',32,0,0),
('referencia_pedido','nvarchar',160,0,0),
('referencia_qr','varchar',17,0,0),
('descripcion','nvarchar',400,1,0),
('monto','decimal',9,0,0),
('moneda','varchar',3,0,0),
('estado','varchar',32,0,0),
('token_hash','binary',32,0,0),
('token_protegido','nvarchar',2048,0,0),
('comercio_nombre','nvarchar',400,0,0),
('comprador_nombre','nvarchar',320,1,0),
('comprador_email','nvarchar',508,1,0),
('retorno_url','nvarchar',2000,1,0),
('passport_account_id','varchar',36,0,0),
('passport_customer_id','varchar',36,0,0),
('passport_key_id','varchar',36,0,0),
('passport_qr_id','varchar',128,1,0),
('qr_data','nvarchar',-1,1,0),
('motivo','varchar',64,1,0),
('id_pago','bigint',8,1,0),
('creado_utc','datetime2',8,0,0),
('actualizado_utc','datetime2',8,0,0),
('vence_utc','datetime2',8,0,0)
)e(nombre,tipo,largo,nulo,identidad) LEFT JOIN sys.columns c ON c.object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND c.name=e.nombre WHERE c.column_id IS NULL OR TYPE_NAME(c.user_type_id)<>e.tipo OR c.max_length<>e.largo OR c.is_nullable<>e.nulo OR c.is_identity<>e.identidad OR c.is_computed<>0 OR c.generated_always_type<>0 OR c.is_sparse<>0 OR c.is_hidden<>0) THROW 51063, 'Pasarela: forma incompatible en comercio_pasarela_cobros.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND name='pk_comercio_pasarela_cobros' AND is_primary_key=1 AND is_unique=1 AND is_disabled=0 AND has_filter=0) THROW 51063, 'Pasarela: falta clave primaria.', 1;
IF (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos'))<>20 OR EXISTS(SELECT 1 FROM (VALUES
('id_qr_fijo','bigint',8,0,1),
('id_publico','uniqueidentifier',16,0,0),
('id_comercio','bigint',8,0,0),
('id_comercio_aliado','bigint',8,0,0),
('id_establecimiento','bigint',8,0,0),
('id_usuario_creador','bigint',8,0,0),
('id_wallet','bigint',8,0,0),
('idempotency_key','uniqueidentifier',16,0,0),
('request_hash','binary',32,0,0),
('nombre','nvarchar',240,0,0),
('referencia_qr','varchar',17,0,0),
('estado','varchar',32,0,0),
('passport_account_id','varchar',36,0,0),
('passport_customer_id','varchar',36,0,0),
('passport_key_id','varchar',36,0,0),
('passport_qr_id','varchar',128,1,0),
('qr_data','nvarchar',-1,1,0),
('motivo','varchar',64,1,0),
('creado_utc','datetime2',8,0,0),
('actualizado_utc','datetime2',8,0,0)
)e(nombre,tipo,largo,nulo,identidad) LEFT JOIN sys.columns c ON c.object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND c.name=e.nombre WHERE c.column_id IS NULL OR TYPE_NAME(c.user_type_id)<>e.tipo OR c.max_length<>e.largo OR c.is_nullable<>e.nulo OR c.is_identity<>e.identidad OR c.is_computed<>0 OR c.generated_always_type<>0 OR c.is_sparse<>0 OR c.is_hidden<>0) THROW 51063, 'Pasarela: forma incompatible en comercio_pasarela_qrs_fijos.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND name='pk_comercio_pasarela_qrs_fijos' AND is_primary_key=1 AND is_unique=1 AND is_disabled=0 AND has_filter=0) THROW 51063, 'Pasarela: falta clave primaria.', 1;
IF (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.comercio_pasarela_pagos'))<>21 OR EXISTS(SELECT 1 FROM (VALUES
('id_pago','bigint',8,0,1),
('id_publico','uniqueidentifier',16,0,0),
('passport_payment_id','varchar',36,0,0),
('id_cobro','bigint',8,1,0),
('id_qr_fijo','bigint',8,1,0),
('id_comercio','bigint',8,0,0),
('id_comercio_aliado','bigint',8,0,0),
('id_establecimiento','bigint',8,0,0),
('id_wallet','bigint',8,0,0),
('referencia_qr','varchar',17,0,0),
('passport_account_id','varchar',36,0,0),
('monto','decimal',9,0,0),
('moneda','varchar',3,0,0),
('estado','varchar',32,0,0),
('fuente','varchar',32,0,0),
('fondos_recibidos_cop','bit',1,0,0),
('motivo','varchar',64,1,0),
('id_evento_firmado','bigint',8,1,0),
('id_transaccion_ledger','bigint',8,1,0),
('fecha','datetime2',8,0,0),
('creado_utc','datetime2',8,0,0)
)e(nombre,tipo,largo,nulo,identidad) LEFT JOIN sys.columns c ON c.object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND c.name=e.nombre WHERE c.column_id IS NULL OR TYPE_NAME(c.user_type_id)<>e.tipo OR c.max_length<>e.largo OR c.is_nullable<>e.nulo OR c.is_identity<>e.identidad OR c.is_computed<>0 OR c.generated_always_type<>0 OR c.is_sparse<>0 OR c.is_hidden<>0) THROW 51063, 'Pasarela: forma incompatible en comercio_pasarela_pagos.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND name='pk_comercio_pasarela_pagos' AND is_primary_key=1 AND is_unique=1 AND is_disabled=0 AND has_filter=0) THROW 51063, 'Pasarela: falta clave primaria.', 1;
IF (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.passport_inbound_asignaciones'))<>4 OR EXISTS(SELECT 1 FROM (VALUES
('passport_payment_id','varchar',36,0,0),
('producto','varchar',32,0,0),
('id_recurso','bigint',8,0,0),
('creado_utc','datetime2',8,0,0)
)e(nombre,tipo,largo,nulo,identidad) LEFT JOIN sys.columns c ON c.object_id=OBJECT_ID('dbo.passport_inbound_asignaciones') AND c.name=e.nombre WHERE c.column_id IS NULL OR TYPE_NAME(c.user_type_id)<>e.tipo OR c.max_length<>e.largo OR c.is_nullable<>e.nulo OR c.is_identity<>e.identidad OR c.is_computed<>0 OR c.generated_always_type<>0 OR c.is_sparse<>0 OR c.is_hidden<>0) THROW 51063, 'Pasarela: forma incompatible en passport_inbound_asignaciones.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.passport_inbound_asignaciones') AND name='pk_passport_inbound_asignaciones' AND is_primary_key=1 AND is_unique=1 AND is_disabled=0 AND has_filter=0) THROW 51063, 'Pasarela: falta clave primaria.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND i.name='uq_pasarela_cobro_publico' AND i.is_unique=1 AND i.is_disabled=0 AND i.ignore_dup_key=0 AND i.has_filter=0 AND (SELECT COUNT(*) FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id)=1) THROW 51063, 'Pasarela: falta garantia uq_pasarela_cobro_publico.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND i.name='uq_pasarela_cobro_referencia' AND i.is_unique=1 AND i.is_disabled=0 AND i.ignore_dup_key=0 AND i.has_filter=0 AND (SELECT COUNT(*) FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id)=1) THROW 51063, 'Pasarela: falta garantia uq_pasarela_cobro_referencia.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND i.name='uq_pasarela_cobro_token' AND i.is_unique=1 AND i.is_disabled=0 AND i.ignore_dup_key=0 AND i.has_filter=0 AND (SELECT COUNT(*) FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id)=1) THROW 51063, 'Pasarela: falta garantia uq_pasarela_cobro_token.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND i.name='uq_pasarela_cobro_intento' AND i.is_unique=1 AND i.is_disabled=0 AND i.ignore_dup_key=0 AND i.has_filter=0 AND (SELECT COUNT(*) FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id)=4) THROW 51063, 'Pasarela: falta garantia uq_pasarela_cobro_intento.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND i.name='uq_pasarela_fijo_publico' AND i.is_unique=1 AND i.is_disabled=0 AND i.ignore_dup_key=0 AND i.has_filter=0 AND (SELECT COUNT(*) FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id)=1) THROW 51063, 'Pasarela: falta garantia uq_pasarela_fijo_publico.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND i.name='uq_pasarela_fijo_referencia' AND i.is_unique=1 AND i.is_disabled=0 AND i.ignore_dup_key=0 AND i.has_filter=0 AND (SELECT COUNT(*) FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id)=1) THROW 51063, 'Pasarela: falta garantia uq_pasarela_fijo_referencia.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND i.name='uq_pasarela_fijo_intento' AND i.is_unique=1 AND i.is_disabled=0 AND i.ignore_dup_key=0 AND i.has_filter=0 AND (SELECT COUNT(*) FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id)=3) THROW 51063, 'Pasarela: falta garantia uq_pasarela_fijo_intento.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND i.name='uq_pasarela_pago_publico' AND i.is_unique=1 AND i.is_disabled=0 AND i.ignore_dup_key=0 AND i.has_filter=0 AND (SELECT COUNT(*) FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id)=1) THROW 51063, 'Pasarela: falta garantia uq_pasarela_pago_publico.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND i.name='uq_pasarela_pago_bank' AND i.is_unique=1 AND i.is_disabled=0 AND i.ignore_dup_key=0 AND i.has_filter=0 AND (SELECT COUNT(*) FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id)=1) THROW 51063, 'Pasarela: falta garantia uq_pasarela_pago_bank.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND i.name='uq_pasarela_pago_cobro' AND i.is_unique=1 AND i.is_disabled=0 AND i.ignore_dup_key=0 AND i.has_filter=1 AND (SELECT COUNT(*) FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id)=1) THROW 51063, 'Pasarela: falta garantia uq_pasarela_pago_cobro.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND i.name='uq_pasarela_pago_ledger' AND i.is_unique=1 AND i.is_disabled=0 AND i.ignore_dup_key=0 AND i.has_filter=1 AND (SELECT COUNT(*) FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id)=1) THROW 51063, 'Pasarela: falta garantia uq_pasarela_pago_ledger.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND referenced_object_id=OBJECT_ID('dbo.comercios') AND name='fk_pasarela_00' AND is_disabled=0 AND is_not_trusted=0 AND delete_referential_action=0) THROW 51063, 'Pasarela: falta relacion protegida.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND referenced_object_id=OBJECT_ID('dbo.comercios_aliados') AND name='fk_pasarela_01' AND is_disabled=0 AND is_not_trusted=0 AND delete_referential_action=0) THROW 51063, 'Pasarela: falta relacion protegida.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND referenced_object_id=OBJECT_ID('dbo.comercio_establecimientos') AND name='fk_pasarela_02' AND is_disabled=0 AND is_not_trusted=0 AND delete_referential_action=0) THROW 51063, 'Pasarela: falta relacion protegida.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND referenced_object_id=OBJECT_ID('dbo.usuarios') AND name='fk_pasarela_03' AND is_disabled=0 AND is_not_trusted=0 AND delete_referential_action=0) THROW 51063, 'Pasarela: falta relacion protegida.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND referenced_object_id=OBJECT_ID('dbo.wallets') AND name='fk_pasarela_04' AND is_disabled=0 AND is_not_trusted=0 AND delete_referential_action=0) THROW 51063, 'Pasarela: falta relacion protegida.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND referenced_object_id=OBJECT_ID('dbo.comercios') AND name='fk_pasarela_05' AND is_disabled=0 AND is_not_trusted=0 AND delete_referential_action=0) THROW 51063, 'Pasarela: falta relacion protegida.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND referenced_object_id=OBJECT_ID('dbo.comercios_aliados') AND name='fk_pasarela_06' AND is_disabled=0 AND is_not_trusted=0 AND delete_referential_action=0) THROW 51063, 'Pasarela: falta relacion protegida.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND referenced_object_id=OBJECT_ID('dbo.comercio_establecimientos') AND name='fk_pasarela_07' AND is_disabled=0 AND is_not_trusted=0 AND delete_referential_action=0) THROW 51063, 'Pasarela: falta relacion protegida.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND referenced_object_id=OBJECT_ID('dbo.wallets') AND name='fk_pasarela_08' AND is_disabled=0 AND is_not_trusted=0 AND delete_referential_action=0) THROW 51063, 'Pasarela: falta relacion protegida.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND referenced_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND name='fk_pasarela_09' AND is_disabled=0 AND is_not_trusted=0 AND delete_referential_action=0) THROW 51063, 'Pasarela: falta relacion protegida.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND referenced_object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND name='fk_pasarela_10' AND is_disabled=0 AND is_not_trusted=0 AND delete_referential_action=0) THROW 51063, 'Pasarela: falta relacion protegida.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND referenced_object_id=OBJECT_ID('dbo.wallets') AND name='fk_pasarela_11' AND is_disabled=0 AND is_not_trusted=0 AND delete_referential_action=0) THROW 51063, 'Pasarela: falta relacion protegida.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND referenced_object_id=OBJECT_ID('dbo.ledger_transacciones') AND name='fk_pasarela_12' AND is_disabled=0 AND is_not_trusted=0 AND delete_referential_action=0) THROW 51063, 'Pasarela: falta relacion protegida.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND referenced_object_id=OBJECT_ID('dbo.passport_webhook_events') AND name='fk_pasarela_13' AND is_disabled=0 AND is_not_trusted=0 AND delete_referential_action=0) THROW 51063, 'Pasarela: falta relacion protegida.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND referenced_object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND name='fk_pasarela_14' AND is_disabled=0 AND is_not_trusted=0 AND delete_referential_action=0) THROW 51063, 'Pasarela: falta relacion protegida.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND name='ck_pasarela_cobro_estado' AND is_disabled=0 AND is_not_trusted=0) THROW 51063, 'Pasarela: falta restriccion ck_pasarela_cobro_estado.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND name='ck_pasarela_cobro_monto' AND is_disabled=0 AND is_not_trusted=0) THROW 51063, 'Pasarela: falta restriccion ck_pasarela_cobro_monto.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND name='ck_pasarela_cobro_ref' AND is_disabled=0 AND is_not_trusted=0) THROW 51063, 'Pasarela: falta restriccion ck_pasarela_cobro_ref.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND name='ck_pasarela_cobro_pagado' AND is_disabled=0 AND is_not_trusted=0) THROW 51063, 'Pasarela: falta restriccion ck_pasarela_cobro_pagado.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND name='ck_pasarela_fijo_estado' AND is_disabled=0 AND is_not_trusted=0) THROW 51063, 'Pasarela: falta restriccion ck_pasarela_fijo_estado.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND name='ck_pasarela_fijo_ref' AND is_disabled=0 AND is_not_trusted=0) THROW 51063, 'Pasarela: falta restriccion ck_pasarela_fijo_ref.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND name='ck_pasarela_pago_owner' AND is_disabled=0 AND is_not_trusted=0) THROW 51063, 'Pasarela: falta restriccion ck_pasarela_pago_owner.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND name='ck_pasarela_pago_estado' AND is_disabled=0 AND is_not_trusted=0) THROW 51063, 'Pasarela: falta restriccion ck_pasarela_pago_estado.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND name='ck_pasarela_pago_proof' AND is_disabled=0 AND is_not_trusted=0) THROW 51063, 'Pasarela: falta restriccion ck_pasarela_pago_proof.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND name='ck_pasarela_pago_ledger' AND is_disabled=0 AND is_not_trusted=0) THROW 51063, 'Pasarela: falta restriccion ck_pasarela_pago_ledger.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.passport_inbound_asignaciones') AND name='ck_passport_inbound_owner' AND is_disabled=0 AND is_not_trusted=0) THROW 51063, 'Pasarela: falta restriccion ck_passport_inbound_owner.', 1;
IF EXISTS(SELECT 1 FROM sys.columns WHERE object_id IN (OBJECT_ID('dbo.comercio_pasarela_cobros'),OBJECT_ID('dbo.comercio_pasarela_pagos')) AND name='monto' AND (precision<>18 OR scale<>2)) THROW 51063, 'Pasarela: escala monetaria incompatible.', 1;

IF (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.comercio_pasarela_qr_recuperaciones'))<>15
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.comercio_pasarela_qr_recuperaciones') AND name='total_paginas' AND TYPE_NAME(user_type_id)='int' AND is_nullable=1 AND is_computed=0)
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.comercio_pasarela_qr_recuperaciones') AND name='total_elementos' AND TYPE_NAME(user_type_id)='int' AND is_nullable=1 AND is_computed=0)
 OR COL_LENGTH('dbo.comercio_pasarela_qr_recuperaciones','snapshot')<>64
 OR COL_LENGTH('dbo.comercio_pasarela_qr_recuperaciones','candidato_id')<>128
 OR NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.comercio_pasarela_qr_recuperaciones') AND name='uq_pasarela_recuperacion_cobro' AND is_unique=1 AND has_filter=1 AND is_disabled=0)
 OR NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.comercio_pasarela_qr_recuperaciones') AND name='uq_pasarela_recuperacion_fijo' AND is_unique=1 AND has_filter=1 AND is_disabled=0)
 THROW 51063,'Pasarela: recuperacion incompatible.',1;
IF NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.wallet_recargas_breb_inbox') AND name='fecha_liquidacion_passport' AND TYPE_NAME(user_type_id)='datetime2' AND scale=7 AND is_nullable=1)
 THROW 51063,'Pasarela: fecha de liquidacion incompatible.',1;

-- Exact enabled key-column order/filter, FK and CHECK guards. Never repair drift.
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND i.name='uq_pasarela_cobro_publico' AND i.is_unique=1 AND i.is_primary_key=0 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.type=2 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))='' AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='id_publico' AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1)) THROW 51063,'Pasarela: indice incompatible uq_pasarela_cobro_publico.',1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND i.name='uq_pasarela_cobro_referencia' AND i.is_unique=1 AND i.is_primary_key=0 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.type=2 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))='' AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='referencia_qr' AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1)) THROW 51063,'Pasarela: indice incompatible uq_pasarela_cobro_referencia.',1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND i.name='uq_pasarela_cobro_token' AND i.is_unique=1 AND i.is_primary_key=0 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.type=2 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))='' AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='token_hash' AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1)) THROW 51063,'Pasarela: indice incompatible uq_pasarela_cobro_token.',1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND i.name='uq_pasarela_cobro_intento' AND i.is_unique=1 AND i.is_primary_key=0 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.type=2 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))='' AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='id_comercio,id_usuario_creador,id_integracion,idempotency_key' AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1)) THROW 51063,'Pasarela: indice incompatible uq_pasarela_cobro_intento.',1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND i.name='uq_pasarela_fijo_publico' AND i.is_unique=1 AND i.is_primary_key=0 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.type=2 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))='' AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='id_publico' AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1)) THROW 51063,'Pasarela: indice incompatible uq_pasarela_fijo_publico.',1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND i.name='uq_pasarela_fijo_referencia' AND i.is_unique=1 AND i.is_primary_key=0 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.type=2 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))='' AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='referencia_qr' AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1)) THROW 51063,'Pasarela: indice incompatible uq_pasarela_fijo_referencia.',1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND i.name='uq_pasarela_fijo_intento' AND i.is_unique=1 AND i.is_primary_key=0 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.type=2 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))='' AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='id_comercio,id_usuario_creador,idempotency_key' AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1)) THROW 51063,'Pasarela: indice incompatible uq_pasarela_fijo_intento.',1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND i.name='uq_pasarela_pago_publico' AND i.is_unique=1 AND i.is_primary_key=0 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.type=2 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))='' AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='id_publico' AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1)) THROW 51063,'Pasarela: indice incompatible uq_pasarela_pago_publico.',1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND i.name='uq_pasarela_pago_bank' AND i.is_unique=1 AND i.is_primary_key=0 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.type=2 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))='' AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='passport_payment_id' AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1)) THROW 51063,'Pasarela: indice incompatible uq_pasarela_pago_bank.',1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND i.name='uq_pasarela_pago_cobro' AND i.is_unique=1 AND i.is_primary_key=0 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.type=2 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))='ID_COBROISNOTNULLANDESTADO=''PAID''' AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='id_cobro' AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1)) THROW 51063,'Pasarela: indice incompatible uq_pasarela_pago_cobro.',1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND i.name='uq_pasarela_pago_ledger' AND i.is_unique=1 AND i.is_primary_key=0 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.type=2 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))='ID_TRANSACCION_LEDGERISNOTNULL' AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='id_transaccion_ledger' AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1)) THROW 51063,'Pasarela: indice incompatible uq_pasarela_pago_ledger.',1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_qr_recuperaciones') AND i.name='uq_pasarela_recuperacion_cobro' AND i.is_unique=1 AND i.is_primary_key=0 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.type=2 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))='ID_COBROISNOTNULL' AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='id_cobro' AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1)) THROW 51063,'Pasarela: indice incompatible uq_pasarela_recuperacion_cobro.',1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_qr_recuperaciones') AND i.name='uq_pasarela_recuperacion_fijo' AND i.is_unique=1 AND i.is_primary_key=0 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.type=2 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))='ID_QR_FIJOISNOTNULL' AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='id_qr_fijo' AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1)) THROW 51063,'Pasarela: indice incompatible uq_pasarela_recuperacion_fijo.',1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND i.name='pk_comercio_pasarela_cobros' AND i.is_unique=1 AND i.is_primary_key=1 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.type=1 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))='' AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='id_cobro' AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1)) THROW 51063,'Pasarela: indice incompatible pk_comercio_pasarela_cobros.',1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND i.name='pk_comercio_pasarela_qrs_fijos' AND i.is_unique=1 AND i.is_primary_key=1 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.type=1 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))='' AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='id_qr_fijo' AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1)) THROW 51063,'Pasarela: indice incompatible pk_comercio_pasarela_qrs_fijos.',1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND i.name='pk_comercio_pasarela_pagos' AND i.is_unique=1 AND i.is_primary_key=1 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.type=1 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))='' AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='id_pago' AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1)) THROW 51063,'Pasarela: indice incompatible pk_comercio_pasarela_pagos.',1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.passport_inbound_asignaciones') AND i.name='pk_passport_inbound_asignaciones' AND i.is_unique=1 AND i.is_primary_key=1 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.type=1 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))='' AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='passport_payment_id' AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1)) THROW 51063,'Pasarela: indice incompatible pk_passport_inbound_asignaciones.',1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_qr_recuperaciones') AND i.name='pk_pasarela_qr_recuperaciones' AND i.is_unique=1 AND i.is_primary_key=1 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.type=1 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))='' AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='id_recuperacion' AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1)) THROW 51063,'Pasarela: indice incompatible pk_pasarela_qr_recuperaciones.',1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id JOIN sys.columns c ON c.object_id=k.parent_object_id AND c.column_id=k.parent_column_id JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id WHERE f.parent_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND f.referenced_object_id=OBJECT_ID('dbo.comercios') AND f.name='fk_pasarela_00' AND c.name='id_comercio' AND r.name='id_comercio' AND f.is_disabled=0 AND f.is_not_trusted=0 AND f.is_not_for_replication=0 AND f.delete_referential_action=0 AND f.update_referential_action=0 AND (SELECT COUNT(*) FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)=1) THROW 51063,'Pasarela: relacion incompatible fk_pasarela_00.',1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id JOIN sys.columns c ON c.object_id=k.parent_object_id AND c.column_id=k.parent_column_id JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id WHERE f.parent_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND f.referenced_object_id=OBJECT_ID('dbo.comercios_aliados') AND f.name='fk_pasarela_01' AND c.name='id_comercio_aliado' AND r.name='id_comercio_aliado' AND f.is_disabled=0 AND f.is_not_trusted=0 AND f.is_not_for_replication=0 AND f.delete_referential_action=0 AND f.update_referential_action=0 AND (SELECT COUNT(*) FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)=1) THROW 51063,'Pasarela: relacion incompatible fk_pasarela_01.',1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id JOIN sys.columns c ON c.object_id=k.parent_object_id AND c.column_id=k.parent_column_id JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id WHERE f.parent_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND f.referenced_object_id=OBJECT_ID('dbo.comercio_establecimientos') AND f.name='fk_pasarela_02' AND c.name='id_establecimiento' AND r.name='id_establecimiento' AND f.is_disabled=0 AND f.is_not_trusted=0 AND f.is_not_for_replication=0 AND f.delete_referential_action=0 AND f.update_referential_action=0 AND (SELECT COUNT(*) FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)=1) THROW 51063,'Pasarela: relacion incompatible fk_pasarela_02.',1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id JOIN sys.columns c ON c.object_id=k.parent_object_id AND c.column_id=k.parent_column_id JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id WHERE f.parent_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND f.referenced_object_id=OBJECT_ID('dbo.usuarios') AND f.name='fk_pasarela_03' AND c.name='id_usuario_creador' AND r.name='id_usuario' AND f.is_disabled=0 AND f.is_not_trusted=0 AND f.is_not_for_replication=0 AND f.delete_referential_action=0 AND f.update_referential_action=0 AND (SELECT COUNT(*) FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)=1) THROW 51063,'Pasarela: relacion incompatible fk_pasarela_03.',1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id JOIN sys.columns c ON c.object_id=k.parent_object_id AND c.column_id=k.parent_column_id JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id WHERE f.parent_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND f.referenced_object_id=OBJECT_ID('dbo.wallets') AND f.name='fk_pasarela_04' AND c.name='id_wallet' AND r.name='id_wallet' AND f.is_disabled=0 AND f.is_not_trusted=0 AND f.is_not_for_replication=0 AND f.delete_referential_action=0 AND f.update_referential_action=0 AND (SELECT COUNT(*) FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)=1) THROW 51063,'Pasarela: relacion incompatible fk_pasarela_04.',1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id JOIN sys.columns c ON c.object_id=k.parent_object_id AND c.column_id=k.parent_column_id JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id WHERE f.parent_object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND f.referenced_object_id=OBJECT_ID('dbo.comercios') AND f.name='fk_pasarela_05' AND c.name='id_comercio' AND r.name='id_comercio' AND f.is_disabled=0 AND f.is_not_trusted=0 AND f.is_not_for_replication=0 AND f.delete_referential_action=0 AND f.update_referential_action=0 AND (SELECT COUNT(*) FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)=1) THROW 51063,'Pasarela: relacion incompatible fk_pasarela_05.',1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id JOIN sys.columns c ON c.object_id=k.parent_object_id AND c.column_id=k.parent_column_id JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id WHERE f.parent_object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND f.referenced_object_id=OBJECT_ID('dbo.comercios_aliados') AND f.name='fk_pasarela_06' AND c.name='id_comercio_aliado' AND r.name='id_comercio_aliado' AND f.is_disabled=0 AND f.is_not_trusted=0 AND f.is_not_for_replication=0 AND f.delete_referential_action=0 AND f.update_referential_action=0 AND (SELECT COUNT(*) FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)=1) THROW 51063,'Pasarela: relacion incompatible fk_pasarela_06.',1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id JOIN sys.columns c ON c.object_id=k.parent_object_id AND c.column_id=k.parent_column_id JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id WHERE f.parent_object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND f.referenced_object_id=OBJECT_ID('dbo.comercio_establecimientos') AND f.name='fk_pasarela_07' AND c.name='id_establecimiento' AND r.name='id_establecimiento' AND f.is_disabled=0 AND f.is_not_trusted=0 AND f.is_not_for_replication=0 AND f.delete_referential_action=0 AND f.update_referential_action=0 AND (SELECT COUNT(*) FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)=1) THROW 51063,'Pasarela: relacion incompatible fk_pasarela_07.',1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id JOIN sys.columns c ON c.object_id=k.parent_object_id AND c.column_id=k.parent_column_id JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id WHERE f.parent_object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND f.referenced_object_id=OBJECT_ID('dbo.wallets') AND f.name='fk_pasarela_08' AND c.name='id_wallet' AND r.name='id_wallet' AND f.is_disabled=0 AND f.is_not_trusted=0 AND f.is_not_for_replication=0 AND f.delete_referential_action=0 AND f.update_referential_action=0 AND (SELECT COUNT(*) FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)=1) THROW 51063,'Pasarela: relacion incompatible fk_pasarela_08.',1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id JOIN sys.columns c ON c.object_id=k.parent_object_id AND c.column_id=k.parent_column_id JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id WHERE f.parent_object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND f.referenced_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND f.name='fk_pasarela_09' AND c.name='id_cobro' AND r.name='id_cobro' AND f.is_disabled=0 AND f.is_not_trusted=0 AND f.is_not_for_replication=0 AND f.delete_referential_action=0 AND f.update_referential_action=0 AND (SELECT COUNT(*) FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)=1) THROW 51063,'Pasarela: relacion incompatible fk_pasarela_09.',1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id JOIN sys.columns c ON c.object_id=k.parent_object_id AND c.column_id=k.parent_column_id JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id WHERE f.parent_object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND f.referenced_object_id=OBJECT_ID('dbo.comercio_pasarela_qrs_fijos') AND f.name='fk_pasarela_10' AND c.name='id_qr_fijo' AND r.name='id_qr_fijo' AND f.is_disabled=0 AND f.is_not_trusted=0 AND f.is_not_for_replication=0 AND f.delete_referential_action=0 AND f.update_referential_action=0 AND (SELECT COUNT(*) FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)=1) THROW 51063,'Pasarela: relacion incompatible fk_pasarela_10.',1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id JOIN sys.columns c ON c.object_id=k.parent_object_id AND c.column_id=k.parent_column_id JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id WHERE f.parent_object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND f.referenced_object_id=OBJECT_ID('dbo.wallets') AND f.name='fk_pasarela_11' AND c.name='id_wallet' AND r.name='id_wallet' AND f.is_disabled=0 AND f.is_not_trusted=0 AND f.is_not_for_replication=0 AND f.delete_referential_action=0 AND f.update_referential_action=0 AND (SELECT COUNT(*) FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)=1) THROW 51063,'Pasarela: relacion incompatible fk_pasarela_11.',1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id JOIN sys.columns c ON c.object_id=k.parent_object_id AND c.column_id=k.parent_column_id JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id WHERE f.parent_object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND f.referenced_object_id=OBJECT_ID('dbo.ledger_transacciones') AND f.name='fk_pasarela_12' AND c.name='id_transaccion_ledger' AND r.name='id_transaccion_ledger' AND f.is_disabled=0 AND f.is_not_trusted=0 AND f.is_not_for_replication=0 AND f.delete_referential_action=0 AND f.update_referential_action=0 AND (SELECT COUNT(*) FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)=1) THROW 51063,'Pasarela: relacion incompatible fk_pasarela_12.',1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id JOIN sys.columns c ON c.object_id=k.parent_object_id AND c.column_id=k.parent_column_id JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id WHERE f.parent_object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND f.referenced_object_id=OBJECT_ID('dbo.passport_webhook_events') AND f.name='fk_pasarela_13' AND c.name='id_evento_firmado' AND r.name='id_event' AND f.is_disabled=0 AND f.is_not_trusted=0 AND f.is_not_for_replication=0 AND f.delete_referential_action=0 AND f.update_referential_action=0 AND (SELECT COUNT(*) FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)=1) THROW 51063,'Pasarela: relacion incompatible fk_pasarela_13.',1;
IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id JOIN sys.columns c ON c.object_id=k.parent_object_id AND c.column_id=k.parent_column_id JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id WHERE f.parent_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND f.referenced_object_id=OBJECT_ID('dbo.comercio_pasarela_pagos') AND f.name='fk_pasarela_14' AND c.name='id_pago' AND r.name='id_pago' AND f.is_disabled=0 AND f.is_not_trusted=0 AND f.is_not_for_replication=0 AND f.delete_referential_action=0 AND f.update_referential_action=0 AND (SELECT COUNT(*) FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)=1) THROW 51063,'Pasarela: relacion incompatible fk_pasarela_14.',1;

IF NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND name='referencia_pedido' AND collation_name='Latin1_General_100_BIN2')
 THROW 51063,'Pasarela: identidad de pedido incompatible.',1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND i.name='uq_pasarela_cobro_pedido_api' AND i.is_unique=1 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.has_filter=1 AND i.type=2
 AND UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(COALESCE(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''))='ID_INTEGRACIONISNOTNULL'
 AND(SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)='id_integracion,referencia_pedido'
 AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=1))
 THROW 51063,'Pasarela: falta identidad unica de pedido API.',1;

-- Compile filters without stripping whitespace, grouping or SQL literals.
-- A weakened filter such as estado='P AID' must never masquerade as PAID.
DECLARE @filter_table SYSNAME,@filter_name SYSNAME,@filter_expression NVARCHAR(MAX),
 @filter_expected NVARCHAR(MAX),@filter_actual NVARCHAR(MAX),@filter_ddl NVARCHAR(MAX);
DECLARE pasarela_filters CURSOR LOCAL FAST_FORWARD FOR
 SELECT tabla,nombre,expresion FROM(VALUES
 (N'comercio_pasarela_cobros',N'uq_pasarela_cobro_pedido_api',N'id_integracion IS NOT NULL'),
 (N'comercio_pasarela_pagos',N'uq_pasarela_pago_cobro',N'id_cobro IS NOT NULL AND estado=''PAID'''),
 (N'comercio_pasarela_pagos',N'uq_pasarela_pago_ledger',N'id_transaccion_ledger IS NOT NULL'),
 (N'comercio_pasarela_qr_recuperaciones',N'uq_pasarela_recuperacion_cobro',N'id_cobro IS NOT NULL'),
 (N'comercio_pasarela_qr_recuperaciones',N'uq_pasarela_recuperacion_fijo',N'id_qr_fijo IS NOT NULL')
 )expected(tabla,nombre,expresion);
OPEN pasarela_filters;
FETCH NEXT FROM pasarela_filters INTO @filter_table,@filter_name,@filter_expression;
WHILE @@FETCH_STATUS=0
BEGIN
 SET @filter_ddl=N'SELECT TOP(0) * INTO #xpay_pasarela_filter_063 FROM dbo.'+QUOTENAME(@filter_table)+N';'
  +N'CREATE INDEX expected_filter ON #xpay_pasarela_filter_063(id_cobro) WHERE '+@filter_expression+N';'
  +N'SELECT @definition_out=filter_definition FROM tempdb.sys.indexes WHERE object_id=OBJECT_ID(''tempdb..#xpay_pasarela_filter_063'') AND name=''expected_filter'';'
  +N'DROP TABLE #xpay_pasarela_filter_063;';
 SET @filter_expected=NULL;SET @filter_actual=NULL;
 EXEC sys.sp_executesql @filter_ddl,N'@definition_out NVARCHAR(MAX) OUTPUT',@definition_out=@filter_expected OUTPUT;
 SELECT @filter_actual=filter_definition FROM sys.indexes
  WHERE object_id=OBJECT_ID(N'dbo.'+QUOTENAME(@filter_table)) AND name=@filter_name AND has_filter=1;
 IF @filter_expected IS NULL OR @filter_actual IS NULL OR
  CONVERT(VARBINARY(MAX),@filter_expected)<>CONVERT(VARBINARY(MAX),@filter_actual)
  THROW 51063,N'Pasarela: predicado de unicidad incompatible; no se reparo.',1;
 FETCH NEXT FROM pasarela_filters INTO @filter_table,@filter_name,@filter_expression;
END;
CLOSE pasarela_filters;DEALLOCATE pasarela_filters;

-- Compile each expected CHECK on an EMPTY local copy of its exact table.
-- The same engine expands IN/BETWEEN and preserves identical types/collation.
-- Compare exact binary definitions: never alter brackets, grouping or literals.
DECLARE @expected_table SYSNAME,@expected_name SYSNAME,@expected_expression NVARCHAR(MAX),
 @compiled_expected NVARCHAR(MAX),@actual_definition NVARCHAR(MAX),
 @check_ddl NVARCHAR(MAX),@check_error NVARCHAR(2048);
DECLARE pasarela_checks CURSOR LOCAL FAST_FORWARD FOR
 SELECT tabla,nombre,expresion FROM(VALUES
(N'comercio_pasarela_cobros',N'ck_pasarela_cobro_estado',N'estado IN (''CREATING'',''PENDING'',''PAID'',''EXPIRED'',''CANCELLED'',''REVIEW'',''GENERATION_UNCERTAIN'')'),
(N'comercio_pasarela_cobros',N'ck_pasarela_cobro_monto',N'monto>0 AND moneda=''COP'''),
(N'comercio_pasarela_cobros',N'ck_pasarela_cobro_ref',N'DATALENGTH(referencia_qr)=17 AND LEFT(referencia_qr,1)=''C'' AND referencia_qr COLLATE Latin1_General_100_BIN2 NOT LIKE ''%[^0-9A-OQ-Z]%'''),
(N'comercio_pasarela_cobros',N'ck_pasarela_cobro_pagado',N'estado<>''PAID'' OR id_pago IS NOT NULL'),
(N'comercio_pasarela_qrs_fijos',N'ck_pasarela_fijo_estado',N'estado IN (''CREATING'',''ACTIVE'',''CANCELLED'',''REVIEW'',''GENERATION_UNCERTAIN'')'),
(N'comercio_pasarela_qrs_fijos',N'ck_pasarela_fijo_ref',N'DATALENGTH(referencia_qr)=17 AND LEFT(referencia_qr,1)=''F'' AND referencia_qr COLLATE Latin1_General_100_BIN2 NOT LIKE ''%[^0-9A-OQ-Z]%'''),
(N'comercio_pasarela_pagos',N'ck_pasarela_pago_owner',N'(id_cobro IS NOT NULL AND id_qr_fijo IS NULL) OR (id_cobro IS NULL AND id_qr_fijo IS NOT NULL)'),
(N'comercio_pasarela_pagos',N'ck_pasarela_pago_estado',N'estado IN (''PAID'',''REVIEW'') AND monto>0'),
(N'comercio_pasarela_pagos',N'ck_pasarela_pago_proof',N'fuente IN (''CONSULTA_PASSPORT'',''WEBHOOK_FIRMADO'') AND (fuente<>''WEBHOOK_FIRMADO'' OR id_evento_firmado IS NOT NULL)'),
(N'comercio_pasarela_pagos',N'ck_pasarela_pago_ledger',N'(estado=''PAID'' AND id_transaccion_ledger IS NOT NULL AND moneda=''COP'' AND fondos_recibidos_cop=1) OR (estado=''REVIEW'' AND id_transaccion_ledger IS NULL)'),
(N'passport_inbound_asignaciones',N'ck_passport_inbound_owner',N'producto IN (''WALLET_PERSONA'',''LIBRANZA'',''PASARELA_COBRO'',''PASARELA_FIJO'') AND id_recurso>0'),
(N'comercio_pasarela_cobros',N'ck_pasarela_cobro_qr_largo',N'qr_data IS NULL OR DATALENGTH(qr_data)<=16384'),
(N'comercio_pasarela_qrs_fijos',N'ck_pasarela_fijo_qr_largo',N'qr_data IS NULL OR DATALENGTH(qr_data)<=16384'),
(N'comercio_pasarela_qr_recuperaciones',N'ck_pasarela_recuperacion_owner',N'(id_cobro IS NOT NULL AND id_qr_fijo IS NULL) OR(id_cobro IS NULL AND id_qr_fijo IS NOT NULL)'),
(N'comercio_pasarela_qr_recuperaciones',N'ck_pasarela_recuperacion_cursor',N'pagina BETWEEN 1 AND 50 AND coincidencias BETWEEN 0 AND 2 AND recorridos_vacios BETWEEN 0 AND 3 AND estado IN(''PENDING'',''READY'',''COMPLETE'',''REVIEW'')')
 )expected(tabla,nombre,expresion);
OPEN pasarela_checks;
FETCH NEXT FROM pasarela_checks INTO @expected_table,@expected_name,@expected_expression;
WHILE @@FETCH_STATUS=0
BEGIN
 -- Migration 073 adds one explicitly owned company-inflow product. Its
 -- receipt table and immutable trigger must exist before accepting the
 -- upgraded, exact expression on re-entry; arbitrary products remain invalid.
 IF @expected_table=N'passport_inbound_asignaciones' AND @expected_name=N'ck_passport_inbound_owner'
   AND OBJECT_ID('dbo.tesoreria_aportes','U') IS NOT NULL
   AND EXISTS(SELECT 1 FROM sys.triggers WHERE object_id=OBJECT_ID('dbo.TR_tes_aporte_inmutable') AND parent_id=OBJECT_ID('dbo.tesoreria_aportes') AND is_disabled=0)
   SET @expected_expression=N'producto IN (''WALLET_PERSONA'',''LIBRANZA'',''PASARELA_COBRO'',''PASARELA_FIJO'',''TESORERIA_APORTE'') AND id_recurso>0';
 -- The temp table is created, inspected and dropped in the SAME dynamic scope.
 -- No constraint name is supplied: concurrent sessions cannot collide in tempdb.
 SET @check_ddl=N'SELECT TOP(0) * INTO #xpay_pasarela_check_063 FROM dbo.'+QUOTENAME(@expected_table)+N';'
  +N'ALTER TABLE #xpay_pasarela_check_063 ADD CHECK('+@expected_expression+N');'
  +N'SELECT @definition_out=definition FROM tempdb.sys.check_constraints WHERE parent_object_id=OBJECT_ID(''tempdb..#xpay_pasarela_check_063'');'
  +N'DROP TABLE #xpay_pasarela_check_063;';
 SET @compiled_expected=NULL;SET @actual_definition=NULL;
 EXEC sys.sp_executesql @check_ddl,N'@definition_out NVARCHAR(MAX) OUTPUT',@definition_out=@compiled_expected OUTPUT;
 SELECT @actual_definition=c.definition FROM sys.check_constraints c
 WHERE c.parent_object_id=OBJECT_ID(N'dbo.'+QUOTENAME(@expected_table)) AND c.name=@expected_name
  AND c.is_disabled=0 AND c.is_not_trusted=0 AND c.is_not_for_replication=0;
 IF @compiled_expected IS NULL OR @actual_definition IS NULL OR
  CONVERT(VARBINARY(MAX),@compiled_expected)<>CONVERT(VARBINARY(MAX),@actual_definition)
 BEGIN
  SET @check_error=N'Pasarela: restriccion incompatible '+@expected_name+N'.';
  THROW 51063,@check_error,1;
 END;
 FETCH NEXT FROM pasarela_checks INTO @expected_table,@expected_name,@expected_expression;
END;
CLOSE pasarela_checks;DEALLOCATE pasarela_checks;
COMMIT TRANSACTION;
GO
