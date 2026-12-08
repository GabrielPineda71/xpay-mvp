/* Additive merchant-server API credentials and transactional notification outbox.
   Contains no keys, merchant assignments, provider configuration or financial mutations. */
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
DECLARE @migration_lock INT;
EXEC @migration_lock=sys.sp_getapplock @Resource=N'XPAY:MIGRACION:064',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000;
IF @migration_lock<0 THROW 51064, 'Pasarela integraciones: migracion ocupada.', 1;
IF OBJECT_ID('dbo.comercio_pasarela_cobros','U') IS NULL OR COL_LENGTH('dbo.comercio_pasarela_cobros','id_integracion') IS NULL
    THROW 51064, 'Pasarela integraciones requiere migracion 063 compatible.', 1;
IF (OBJECT_ID('dbo.pasarela_integraciones','U') IS NULL AND OBJECT_ID('dbo.pasarela_notificaciones','U') IS NOT NULL)
    OR (OBJECT_ID('dbo.pasarela_integraciones','U') IS NOT NULL AND OBJECT_ID('dbo.pasarela_notificaciones','U') IS NULL)
    THROW 51064, 'Pasarela integraciones: esquema parcial; requiere revision manual.', 1;

IF OBJECT_ID('dbo.pasarela_integraciones','U') IS NULL
BEGIN
    CREATE TABLE dbo.pasarela_integraciones (
        id_integracion BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_pasarela_integraciones PRIMARY KEY,
        id_publico UNIQUEIDENTIFIER NOT NULL,
        id_comercio_aliado BIGINT NOT NULL,
        id_comercio BIGINT NOT NULL,
        id_establecimiento BIGINT NULL,
        id_actor_usuario BIGINT NOT NULL,
        nombre NVARCHAR(100) NOT NULL,
        tienda_origen NVARCHAR(500) NOT NULL,
        callback_path NVARCHAR(500) NOT NULL,
        api_key_hash VARCHAR(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        webhook_secret_protected NVARCHAR(2048) NOT NULL,
        estado VARCHAR(20) NOT NULL,
        fecha_creacion_utc DATETIME2 NOT NULL,
        fecha_verificacion_utc DATETIME2 NULL,
        fecha_revocacion_utc DATETIME2 NULL,
        CONSTRAINT UQ_pasarela_integraciones_publico UNIQUE(id_publico),
        CONSTRAINT UQ_pasarela_integraciones_key UNIQUE(api_key_hash),
        CONSTRAINT CK_pasarela_integraciones_estado CHECK (estado IN ('PENDING','ACTIVE','REVOKED')),
        CONSTRAINT FK_pasarela_integraciones_comercio FOREIGN KEY(id_comercio) REFERENCES dbo.comercios(id_comercio),
        CONSTRAINT FK_pasarela_integraciones_aliado FOREIGN KEY(id_comercio_aliado) REFERENCES dbo.comercios_aliados(id_comercio_aliado),
        CONSTRAINT FK_pasarela_integraciones_sede FOREIGN KEY(id_establecimiento) REFERENCES dbo.comercio_establecimientos(id_establecimiento),
        CONSTRAINT FK_pasarela_integraciones_actor FOREIGN KEY(id_actor_usuario) REFERENCES dbo.usuarios(id_usuario)
    );
    CREATE INDEX IX_pasarela_integraciones_comercio_estado ON dbo.pasarela_integraciones(id_comercio,estado);
    CREATE TABLE dbo.pasarela_notificaciones (
        id_notificacion BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_pasarela_notificaciones PRIMARY KEY,
        id_integracion BIGINT NOT NULL,
        id_cobro BIGINT NOT NULL,
        id_evento UNIQUEIDENTIFIER NOT NULL,
        tipo_evento VARCHAR(50) NOT NULL,
        cuerpo_json NVARCHAR(4000) NOT NULL,
        estado VARCHAR(20) NOT NULL,
        intentos INT NOT NULL,
        proximo_intento_utc DATETIME2 NOT NULL,
        lease_token UNIQUEIDENTIFIER NULL,
        lease_hasta_utc DATETIME2 NULL,
        ultimo_codigo VARCHAR(64) NULL,
        fecha_creacion_utc DATETIME2 NOT NULL,
        fecha_entrega_utc DATETIME2 NULL,
        CONSTRAINT UQ_pasarela_notificaciones_evento UNIQUE(id_evento),
        CONSTRAINT UQ_pasarela_notificaciones_cobro UNIQUE(id_integracion,id_cobro,tipo_evento),
        CONSTRAINT CK_pasarela_notificaciones_estado CHECK(estado IN ('PENDING','DELIVERED','BLOCKED')),
        CONSTRAINT CK_pasarela_notificaciones_intentos CHECK(intentos>=0),
        CONSTRAINT CK_pasarela_notificaciones_json CHECK(ISJSON(cuerpo_json)=1),
        CONSTRAINT FK_pasarela_notificaciones_integracion FOREIGN KEY(id_integracion) REFERENCES dbo.pasarela_integraciones(id_integracion),
        CONSTRAINT FK_pasarela_notificaciones_cobro FOREIGN KEY(id_cobro) REFERENCES dbo.comercio_pasarela_cobros(id_cobro)
    );
    CREATE INDEX IX_pasarela_notificaciones_pendientes ON dbo.pasarela_notificaciones(estado,proximo_intento_utc,lease_hasta_utc);
    ALTER TABLE dbo.comercio_pasarela_cobros ADD CONSTRAINT FK_pasarela_cobros_integracion FOREIGN KEY(id_integracion) REFERENCES dbo.pasarela_integraciones(id_integracion);
END;

DECLARE @expected_columns TABLE(tabla SYSNAME,columna SYSNAME,tipo SYSNAME,largo SMALLINT,nulo BIT,identidad BIT);
INSERT INTO @expected_columns VALUES
('pasarela_integraciones','id_integracion','bigint',8,0,1),
('pasarela_integraciones','id_publico','uniqueidentifier',16,0,0),
('pasarela_integraciones','id_comercio_aliado','bigint',8,0,0),
('pasarela_integraciones','id_comercio','bigint',8,0,0),
('pasarela_integraciones','id_establecimiento','bigint',8,1,0),
('pasarela_integraciones','id_actor_usuario','bigint',8,0,0),
('pasarela_integraciones','nombre','nvarchar',200,0,0),
('pasarela_integraciones','tienda_origen','nvarchar',1000,0,0),
('pasarela_integraciones','callback_path','nvarchar',1000,0,0),
('pasarela_integraciones','api_key_hash','varchar',64,0,0),
('pasarela_integraciones','webhook_secret_protected','nvarchar',4096,0,0),
('pasarela_integraciones','estado','varchar',20,0,0),
('pasarela_integraciones','fecha_creacion_utc','datetime2',8,0,0),
('pasarela_integraciones','fecha_verificacion_utc','datetime2',8,1,0),
('pasarela_integraciones','fecha_revocacion_utc','datetime2',8,1,0),
('pasarela_notificaciones','id_notificacion','bigint',8,0,1),
('pasarela_notificaciones','id_integracion','bigint',8,0,0),
('pasarela_notificaciones','id_cobro','bigint',8,0,0),
('pasarela_notificaciones','id_evento','uniqueidentifier',16,0,0),
('pasarela_notificaciones','tipo_evento','varchar',50,0,0),
('pasarela_notificaciones','cuerpo_json','nvarchar',8000,0,0),
('pasarela_notificaciones','estado','varchar',20,0,0),
('pasarela_notificaciones','intentos','int',4,0,0),
('pasarela_notificaciones','proximo_intento_utc','datetime2',8,0,0),
('pasarela_notificaciones','lease_token','uniqueidentifier',16,1,0),
('pasarela_notificaciones','lease_hasta_utc','datetime2',8,1,0),
('pasarela_notificaciones','ultimo_codigo','varchar',64,1,0),
('pasarela_notificaciones','fecha_creacion_utc','datetime2',8,0,0),
('pasarela_notificaciones','fecha_entrega_utc','datetime2',8,1,0);
IF EXISTS(SELECT tabla,columna,tipo,largo,nulo,identidad FROM @expected_columns EXCEPT
    SELECT OBJECT_NAME(c.object_id),c.name,TYPE_NAME(c.user_type_id),c.max_length,c.is_nullable,c.is_identity
    FROM sys.columns c WHERE c.object_id IN (OBJECT_ID('dbo.pasarela_integraciones'),OBJECT_ID('dbo.pasarela_notificaciones')))
    THROW 51064, 'Pasarela integraciones: columnas existentes incompatibles; no se repararon.', 1;

DECLARE @expected_indexes TABLE(tabla SYSNAME,nombre SYSNAME,columnas NVARCHAR(300),primaria BIT);
INSERT INTO @expected_indexes VALUES
('pasarela_integraciones','PK_pasarela_integraciones','id_integracion',1),
('pasarela_integraciones','UQ_pasarela_integraciones_publico','id_publico',0),
('pasarela_integraciones','UQ_pasarela_integraciones_key','api_key_hash',0),
('pasarela_notificaciones','PK_pasarela_notificaciones','id_notificacion',1),
('pasarela_notificaciones','UQ_pasarela_notificaciones_evento','id_evento',0),
('pasarela_notificaciones','UQ_pasarela_notificaciones_cobro','id_integracion,id_cobro,tipo_evento',0);
IF EXISTS(SELECT 1 FROM @expected_indexes e LEFT JOIN sys.indexes i ON i.object_id=OBJECT_ID('dbo.'+e.tabla) AND i.name=e.nombre
    OUTER APPLY(SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) AS columnas,
                      COUNT(*) AS cantidad,SUM(CONVERT(INT,k.is_included_column)) AS incluidas
        FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id
        WHERE k.object_id=i.object_id AND k.index_id=i.index_id) keys
    WHERE i.index_id IS NULL OR i.is_unique<>1 OR i.is_primary_key<>e.primaria OR i.is_disabled<>0
        OR i.ignore_dup_key<>0 OR i.has_filter<>0 OR keys.incluidas<>0 OR keys.columnas<>e.columnas)
    THROW 51064, 'Pasarela integraciones: garantia unica incompatible; no se reparo.', 1;

DECLARE @expected_fks TABLE(tabla SYSNAME,nombre SYSNAME,columna SYSNAME,referida SYSNAME,columna_referida SYSNAME);
INSERT INTO @expected_fks VALUES
('pasarela_integraciones','FK_pasarela_integraciones_comercio','id_comercio','comercios','id_comercio'),
('pasarela_integraciones','FK_pasarela_integraciones_aliado','id_comercio_aliado','comercios_aliados','id_comercio_aliado'),
('pasarela_integraciones','FK_pasarela_integraciones_sede','id_establecimiento','comercio_establecimientos','id_establecimiento'),
('pasarela_integraciones','FK_pasarela_integraciones_actor','id_actor_usuario','usuarios','id_usuario'),
('pasarela_notificaciones','FK_pasarela_notificaciones_integracion','id_integracion','pasarela_integraciones','id_integracion'),
('pasarela_notificaciones','FK_pasarela_notificaciones_cobro','id_cobro','comercio_pasarela_cobros','id_cobro'),
('comercio_pasarela_cobros','FK_pasarela_cobros_integracion','id_integracion','pasarela_integraciones','id_integracion');
IF EXISTS(SELECT 1 FROM @expected_fks e LEFT JOIN sys.foreign_keys f ON f.parent_object_id=OBJECT_ID('dbo.'+e.tabla) AND f.name=e.nombre
    WHERE f.object_id IS NULL OR f.referenced_object_id<>OBJECT_ID('dbo.'+e.referida) OR f.is_disabled<>0 OR f.is_not_trusted<>0
        OR f.delete_referential_action<>0 OR f.update_referential_action<>0
        OR (SELECT COUNT(*) FROM sys.foreign_key_columns k WHERE k.constraint_object_id=f.object_id)<>1
        OR NOT EXISTS(SELECT 1 FROM sys.foreign_key_columns k WHERE k.constraint_object_id=f.object_id
            AND COL_NAME(k.parent_object_id,k.parent_column_id)=e.columna
            AND COL_NAME(k.referenced_object_id,k.referenced_column_id)=e.columna_referida))
    THROW 51064, 'Pasarela integraciones: relacion existente incompatible; no se reparo.', 1;

IF EXISTS(SELECT 1 FROM (VALUES
    ('pasarela_integraciones','CK_pasarela_integraciones_estado'),
    ('pasarela_notificaciones','CK_pasarela_notificaciones_estado'),
    ('pasarela_notificaciones','CK_pasarela_notificaciones_intentos'),
    ('pasarela_notificaciones','CK_pasarela_notificaciones_json')) e(tabla,nombre)
    LEFT JOIN sys.check_constraints c ON c.parent_object_id=OBJECT_ID('dbo.'+e.tabla) AND c.name=e.nombre
    WHERE c.object_id IS NULL OR c.is_disabled<>0 OR c.is_not_trusted<>0)
    THROW 51064, 'Pasarela integraciones: restricciones inexistentes o deshabilitadas.', 1;

IF (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.pasarela_integraciones'))<>15
    OR COL_LENGTH('dbo.pasarela_integraciones','api_key_hash')<>64
    OR COL_LENGTH('dbo.pasarela_integraciones','webhook_secret_protected')<>4096
    OR COL_LENGTH('dbo.pasarela_integraciones','tienda_origen')<>1000
    OR (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.pasarela_notificaciones'))<>14
    OR COL_LENGTH('dbo.pasarela_notificaciones','cuerpo_json')<>8000
    OR NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.pasarela_notificaciones') AND name='UQ_pasarela_notificaciones_evento' AND is_unique=1)
    OR NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.pasarela_notificaciones') AND name='UQ_pasarela_notificaciones_cobro' AND is_unique=1)
    OR NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.pasarela_integraciones') AND name='UQ_pasarela_integraciones_key' AND is_unique=1)
    OR EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id IN (OBJECT_ID('dbo.pasarela_integraciones'),OBJECT_ID('dbo.pasarela_notificaciones')) AND (is_disabled=1 OR is_not_trusted=1 OR delete_referential_action<>0))
    OR (SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.pasarela_integraciones'))<>4
    OR (SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.pasarela_notificaciones'))<>2
    OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.pasarela_integraciones') AND name='api_key_hash' AND collation_name='Latin1_General_100_BIN2')
    OR NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.comercio_pasarela_cobros') AND name='FK_pasarela_cobros_integracion' AND is_disabled=0 AND is_not_trusted=0)
    THROW 51064, 'Pasarela integraciones: esquema existente incompatible; no se reparo.', 1;
-- Do not accept a named CHECK(1=1), modified literals or changed grouping.
-- Compile the expected predicate using the same engine and exact empty table.
DECLARE @check_table SYSNAME,@check_name SYSNAME,@check_expression NVARCHAR(MAX),
 @check_expected NVARCHAR(MAX),@check_actual NVARCHAR(MAX),@check_ddl NVARCHAR(MAX);
DECLARE integration_checks CURSOR LOCAL FAST_FORWARD FOR
 SELECT tabla,nombre,expresion FROM(VALUES
 (N'pasarela_integraciones',N'CK_pasarela_integraciones_estado',N'estado IN (''PENDING'',''ACTIVE'',''REVOKED'')'),
 (N'pasarela_notificaciones',N'CK_pasarela_notificaciones_estado',N'estado IN (''PENDING'',''DELIVERED'',''BLOCKED'')'),
 (N'pasarela_notificaciones',N'CK_pasarela_notificaciones_intentos',N'intentos>=0'),
 (N'pasarela_notificaciones',N'CK_pasarela_notificaciones_json',N'ISJSON(cuerpo_json)=1')
 )expected(tabla,nombre,expresion);
OPEN integration_checks;
FETCH NEXT FROM integration_checks INTO @check_table,@check_name,@check_expression;
WHILE @@FETCH_STATUS=0
BEGIN
 SET @check_ddl=N'SELECT TOP(0) * INTO #xpay_pasarela_check_064 FROM dbo.'+QUOTENAME(@check_table)+N';'
  +N'ALTER TABLE #xpay_pasarela_check_064 ADD CHECK('+@check_expression+N');'
  +N'SELECT @definition_out=definition FROM tempdb.sys.check_constraints WHERE parent_object_id=OBJECT_ID(''tempdb..#xpay_pasarela_check_064'');'
  +N'DROP TABLE #xpay_pasarela_check_064;';
 SET @check_expected=NULL;SET @check_actual=NULL;
 EXEC sys.sp_executesql @check_ddl,N'@definition_out NVARCHAR(MAX) OUTPUT',@definition_out=@check_expected OUTPUT;
 SELECT @check_actual=definition FROM sys.check_constraints
 WHERE parent_object_id=OBJECT_ID(N'dbo.'+QUOTENAME(@check_table)) AND name=@check_name
  AND is_disabled=0 AND is_not_trusted=0 AND is_not_for_replication=0;
 IF @check_expected IS NULL OR @check_actual IS NULL OR
  CONVERT(VARBINARY(MAX),@check_expected)<>CONVERT(VARBINARY(MAX),@check_actual)
  THROW 51064,N'Pasarela integraciones: predicado incompatible; no se reparo.',1;
 FETCH NEXT FROM integration_checks INTO @check_table,@check_name,@check_expression;
END;
CLOSE integration_checks;DEALLOCATE integration_checks;
IF (SELECT COUNT(*) FROM sys.check_constraints WHERE parent_object_id IN(OBJECT_ID(N'dbo.pasarela_integraciones'),OBJECT_ID(N'dbo.pasarela_notificaciones')))<>4
 OR EXISTS(SELECT 1 FROM sys.triggers WHERE parent_id IN(OBJECT_ID(N'dbo.pasarela_integraciones'),OBJECT_ID(N'dbo.pasarela_notificaciones')))
 OR EXISTS(SELECT 1 FROM sys.columns WHERE object_id IN(OBJECT_ID(N'dbo.pasarela_integraciones'),OBJECT_ID(N'dbo.pasarela_notificaciones'))
  AND (is_computed=1 OR is_sparse=1 OR is_hidden=1 OR generated_always_type<>0 OR default_object_id<>0 OR (system_type_id=42 AND scale<>7)))
 THROW 51064,N'Pasarela integraciones: metadatos inesperados; no se repararon.',1;
COMMIT TRANSACTION;
GO
