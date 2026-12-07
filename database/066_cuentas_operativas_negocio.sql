/* Email-verified business operators, separate from personal financial customers.
   Additive only: no accounts, invitations, assignments, wallets or business data
   are inserted. Existing identity/KYC/token tables and their purposes stay intact.
   Re-entry checks schema; incompatible objects are not repaired automatically. */
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
GO
BEGIN TRY
BEGIN TRANSACTION;
DECLARE @migration_lock INT;
EXEC @migration_lock=sys.sp_getapplock @Resource=N'XPAY:MIGRATION:066',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=15000;
IF @migration_lock<0 THROW 51066, 'Operational accounts: migration already running.', 1;
IF OBJECT_ID('dbo.usuarios','U') IS NULL OR OBJECT_ID('dbo.comercios_aliados','U') IS NULL
 OR OBJECT_ID('dbo.comercio_usuarios_solicitados','U') IS NULL OR OBJECT_ID('dbo.comercio_establecimientos','U') IS NULL
 OR OBJECT_ID('dbo.libranza_empresas_convenio','U') IS NULL OR OBJECT_ID('dbo.roles','U') IS NULL
    THROW 51066, 'Operational accounts: required schema is missing.', 1;
IF EXISTS(SELECT 1 FROM sys.triggers WHERE is_disabled=0 AND parent_id IN
 (OBJECT_ID('dbo.roles'),OBJECT_ID('dbo.cuentas_operativas_negocio'),OBJECT_ID('dbo.invitaciones_acceso_negocio')))
    THROW 51066, 'Operational accounts: active trigger requires review.', 1;

IF OBJECT_ID('dbo.cuentas_operativas_negocio','U') IS NULL
BEGIN
 CREATE TABLE dbo.cuentas_operativas_negocio(
  id_acceso BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_con PRIMARY KEY,
  id_usuario BIGINT NOT NULL,
  tipo VARCHAR(20) COLLATE Latin1_General_100_BIN2 NOT NULL,
  id_comercio_aliado BIGINT NULL,
  id_solicitud_usuario_comercio BIGINT NULL,
  id_establecimiento BIGINT NULL,
  id_convenio BIGINT NULL,
  estado VARCHAR(30) COLLATE Latin1_General_100_BIN2 NOT NULL,
  correo VARCHAR(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
  created_at DATETIME2 NOT NULL,
  updated_at DATETIME2 NULL,
  created_by_usuario BIGINT NOT NULL,
  updated_by_usuario BIGINT NULL,
  CONSTRAINT fk_con_usuario FOREIGN KEY(id_usuario) REFERENCES dbo.usuarios(id_usuario),
  CONSTRAINT fk_con_aliado FOREIGN KEY(id_comercio_aliado) REFERENCES dbo.comercios_aliados(id_comercio_aliado),
  CONSTRAINT fk_con_solicitud FOREIGN KEY(id_solicitud_usuario_comercio) REFERENCES dbo.comercio_usuarios_solicitados(id_usuario_solicitado),
  CONSTRAINT fk_con_sede FOREIGN KEY(id_establecimiento) REFERENCES dbo.comercio_establecimientos(id_establecimiento),
  CONSTRAINT fk_con_convenio FOREIGN KEY(id_convenio) REFERENCES dbo.libranza_empresas_convenio(id_convenio),
  CONSTRAINT fk_con_creador FOREIGN KEY(created_by_usuario) REFERENCES dbo.usuarios(id_usuario),
  CONSTRAINT fk_con_actualizador FOREIGN KEY(updated_by_usuario) REFERENCES dbo.usuarios(id_usuario),
  CONSTRAINT ck_con_tipo CHECK(tipo COLLATE Latin1_General_100_BIN2 IN ('COMERCIO','EMPRESA') AND DATALENGTH(tipo)=DATALENGTH(RTRIM(tipo))),
  CONSTRAINT ck_con_estado CHECK(estado COLLATE Latin1_General_100_BIN2 IN ('PENDIENTE_CORREO','ACTIVO','INACTIVO') AND DATALENGTH(estado)=DATALENGTH(RTRIM(estado))),
  CONSTRAINT ck_con_ambito CHECK(
   (tipo='COMERCIO' AND id_comercio_aliado IS NOT NULL AND id_solicitud_usuario_comercio IS NOT NULL AND id_convenio IS NULL)
   OR(tipo='EMPRESA' AND id_convenio IS NOT NULL AND id_comercio_aliado IS NULL AND id_solicitud_usuario_comercio IS NULL AND id_establecimiento IS NULL)),
  CONSTRAINT ck_con_correo CHECK(DATALENGTH(correo)>3 AND DATALENGTH(correo)=DATALENGTH(LTRIM(RTRIM(correo))) AND correo COLLATE Latin1_General_100_BIN2=LOWER(LTRIM(RTRIM(correo))) COLLATE Latin1_General_100_BIN2)
 );
 CREATE UNIQUE INDEX uq_con_usuario ON dbo.cuentas_operativas_negocio(id_usuario);
 CREATE UNIQUE INDEX uq_con_solicitud ON dbo.cuentas_operativas_negocio(id_solicitud_usuario_comercio) WHERE id_solicitud_usuario_comercio IS NOT NULL;
END;
IF OBJECT_ID('dbo.invitaciones_acceso_negocio','U') IS NULL
BEGIN
 CREATE TABLE dbo.invitaciones_acceso_negocio(
  id_invitacion BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT pk_ian PRIMARY KEY,
  id_acceso BIGINT NOT NULL,
  token_hash BINARY(32) NOT NULL,
  email_destino VARCHAR(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
  fecha_creacion DATETIME2 NOT NULL,
  fecha_expiracion DATETIME2 NOT NULL,
  fecha_uso DATETIME2 NULL,
  fecha_invalidacion DATETIME2 NULL,
  estado_envio VARCHAR(20) COLLATE Latin1_General_100_BIN2 NOT NULL,
  revision_scope VARCHAR(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
  id_usuario_solicitante BIGINT NOT NULL,
  CONSTRAINT fk_ian_acceso FOREIGN KEY(id_acceso) REFERENCES dbo.cuentas_operativas_negocio(id_acceso),
  CONSTRAINT fk_ian_solicitante FOREIGN KEY(id_usuario_solicitante) REFERENCES dbo.usuarios(id_usuario),
  CONSTRAINT ck_ian_expiracion CHECK(fecha_expiracion>fecha_creacion),
  CONSTRAINT ck_ian_estado CHECK(estado_envio COLLATE Latin1_General_100_BIN2 IN ('PENDIENTE','ENVIADO','ERROR','INCIERTO') AND DATALENGTH(estado_envio)=DATALENGTH(RTRIM(estado_envio))),
  CONSTRAINT ck_ian_revision CHECK(DATALENGTH(revision_scope)=64 AND revision_scope COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9a-f]%'),
  CONSTRAINT ck_ian_correo CHECK(DATALENGTH(email_destino)>3 AND DATALENGTH(email_destino)=DATALENGTH(LTRIM(RTRIM(email_destino))) AND email_destino COLLATE Latin1_General_100_BIN2=LOWER(LTRIM(RTRIM(email_destino))) COLLATE Latin1_General_100_BIN2)
 );
 CREATE UNIQUE INDEX uq_ian_hash ON dbo.invitaciones_acceso_negocio(token_hash);
 CREATE INDEX ix_ian_acceso_fecha ON dbo.invitaciones_acceso_negocio(id_acceso,fecha_creacion);
END;

DECLARE @expected TABLE(tabla SYSNAME,columna SYSNAME,tipo SYSNAME,longitud SMALLINT,nullable BIT,identidad BIT);
INSERT @expected VALUES
 ('cuentas_operativas_negocio','id_acceso','bigint',8,0,1),('cuentas_operativas_negocio','id_usuario','bigint',8,0,0),
 ('cuentas_operativas_negocio','tipo','varchar',20,0,0),('cuentas_operativas_negocio','id_comercio_aliado','bigint',8,1,0),
 ('cuentas_operativas_negocio','id_solicitud_usuario_comercio','bigint',8,1,0),('cuentas_operativas_negocio','id_establecimiento','bigint',8,1,0),
 ('cuentas_operativas_negocio','id_convenio','bigint',8,1,0),('cuentas_operativas_negocio','estado','varchar',30,0,0),
 ('cuentas_operativas_negocio','correo','varchar',200,0,0),('cuentas_operativas_negocio','created_at','datetime2',8,0,0),
 ('cuentas_operativas_negocio','updated_at','datetime2',8,1,0),('cuentas_operativas_negocio','created_by_usuario','bigint',8,0,0),
 ('cuentas_operativas_negocio','updated_by_usuario','bigint',8,1,0),
 ('invitaciones_acceso_negocio','id_invitacion','bigint',8,0,1),('invitaciones_acceso_negocio','id_acceso','bigint',8,0,0),
 ('invitaciones_acceso_negocio','token_hash','binary',32,0,0),('invitaciones_acceso_negocio','email_destino','varchar',200,0,0),
 ('invitaciones_acceso_negocio','fecha_creacion','datetime2',8,0,0),('invitaciones_acceso_negocio','fecha_expiracion','datetime2',8,0,0),
 ('invitaciones_acceso_negocio','fecha_uso','datetime2',8,1,0),('invitaciones_acceso_negocio','fecha_invalidacion','datetime2',8,1,0),
 ('invitaciones_acceso_negocio','estado_envio','varchar',20,0,0),('invitaciones_acceso_negocio','revision_scope','varchar',64,0,0),
 ('invitaciones_acceso_negocio','id_usuario_solicitante','bigint',8,0,0);
IF EXISTS(SELECT 1 FROM @expected x LEFT JOIN sys.columns c ON c.object_id=OBJECT_ID('dbo.'+x.tabla) AND c.name=x.columna
 LEFT JOIN sys.types t ON t.user_type_id=c.user_type_id
 WHERE c.column_id IS NULL OR t.name<>x.tipo OR c.max_length<>x.longitud OR c.is_nullable<>x.nullable OR c.is_identity<>x.identidad)
 OR EXISTS(SELECT 1 FROM sys.columns c WHERE c.object_id IN(OBJECT_ID('dbo.cuentas_operativas_negocio'),OBJECT_ID('dbo.invitaciones_acceso_negocio'))
 AND NOT EXISTS(SELECT 1 FROM @expected x WHERE OBJECT_ID('dbo.'+x.tabla)=c.object_id AND x.columna=c.name))
    THROW 51066, 'Operational accounts: incompatible column definition.', 1;
-- Validate all column storage/default/collation details, not only names.
IF EXISTS(SELECT 1 FROM @expected x JOIN sys.columns c ON c.object_id=OBJECT_ID('dbo.'+x.tabla) AND c.name=x.columna
 WHERE c.is_computed<>0 OR c.generated_always_type<>0 OR c.default_object_id<>0
 OR (x.tipo='varchar' AND c.collation_name COLLATE Latin1_General_100_BIN2<>'Latin1_General_100_BIN2')
 OR (x.tipo<>'varchar' AND c.collation_name IS NOT NULL)
 OR (x.tipo='datetime2' AND c.scale<>7)
 OR (x.tipo<>'datetime2' AND c.scale<>0))
    THROW 51066, 'Operational accounts: column storage or default drift.', 1;
IF EXISTS(SELECT 1 FROM sys.identity_columns c WHERE c.object_id IN(OBJECT_ID('dbo.cuentas_operativas_negocio'),OBJECT_ID('dbo.invitaciones_acceso_negocio'))
 AND (CONVERT(BIGINT,c.seed_value)<>1 OR CONVERT(BIGINT,c.increment_value)<>1 OR c.is_not_for_replication<>0))
    THROW 51066, 'Operational accounts: identity drift.', 1;

DECLARE @indexes TABLE(tabla SYSNAME,nombre SYSNAME,unico BIT,pk BIT,index_type TINYINT,filtro NVARCHAR(200));
INSERT @indexes VALUES
 ('cuentas_operativas_negocio','pk_con',1,1,1,NULL),('cuentas_operativas_negocio','uq_con_usuario',1,0,2,NULL),
 ('cuentas_operativas_negocio','uq_con_solicitud',1,0,2,N'[id_solicitud_usuario_comercio] IS NOT NULL'),
 ('invitaciones_acceso_negocio','pk_ian',1,1,1,NULL),('invitaciones_acceso_negocio','uq_ian_hash',1,0,2,NULL),
 ('invitaciones_acceso_negocio','ix_ian_acceso_fecha',0,0,2,NULL);
DECLARE @keys TABLE(tabla SYSNAME,nombre SYSNAME,columna SYSNAME,orden INT);
INSERT @keys VALUES
 ('cuentas_operativas_negocio','pk_con','id_acceso',1),('cuentas_operativas_negocio','uq_con_usuario','id_usuario',1),
 ('cuentas_operativas_negocio','uq_con_solicitud','id_solicitud_usuario_comercio',1),('invitaciones_acceso_negocio','pk_ian','id_invitacion',1),
 ('invitaciones_acceso_negocio','uq_ian_hash','token_hash',1),('invitaciones_acceso_negocio','ix_ian_acceso_fecha','id_acceso',1),
 ('invitaciones_acceso_negocio','ix_ian_acceso_fecha','fecha_creacion',2);
IF EXISTS(SELECT 1 FROM @indexes x LEFT JOIN sys.indexes i ON i.object_id=OBJECT_ID('dbo.'+x.tabla) AND i.name=x.nombre
 WHERE i.index_id IS NULL OR i.is_unique<>x.unico OR i.is_primary_key<>x.pk OR i.type<>x.index_type
 OR i.is_disabled<>0 OR i.is_hypothetical<>0 OR i.is_unique_constraint<>0
 OR (x.filtro IS NULL AND (i.has_filter<>0 OR i.filter_definition IS NOT NULL))
 OR (x.filtro IS NOT NULL AND (i.has_filter<>1 OR i.filter_definition IS NULL
 OR REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(i.filter_definition,'[',''),']',''),'(',''),')',''),' ',''),CHAR(9),'') COLLATE Latin1_General_100_BIN2
 <>REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(x.filtro,'[',''),']',''),'(',''),')',''),' ',''),CHAR(9),'') COLLATE Latin1_General_100_BIN2)))
 OR EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id IN(OBJECT_ID('dbo.cuentas_operativas_negocio'),OBJECT_ID('dbo.invitaciones_acceso_negocio')) AND i.index_id>0
 AND NOT EXISTS(SELECT 1 FROM @indexes x WHERE OBJECT_ID('dbo.'+x.tabla)=i.object_id AND x.nombre=i.name))
 OR EXISTS(SELECT 1 FROM @keys x JOIN sys.indexes i ON i.object_id=OBJECT_ID('dbo.'+x.tabla) AND i.name=x.nombre
 LEFT JOIN sys.index_columns k ON k.object_id=i.object_id AND k.index_id=i.index_id AND k.key_ordinal=x.orden
 LEFT JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id
 WHERE c.name IS NULL OR c.name<>x.columna OR k.is_included_column<>0 OR k.is_descending_key<>0)
 OR EXISTS(SELECT 1 FROM @indexes x JOIN sys.indexes i ON i.object_id=OBJECT_ID('dbo.'+x.tabla) AND i.name=x.nombre
 JOIN sys.index_columns k ON k.object_id=i.object_id AND k.index_id=i.index_id
 WHERE k.is_included_column=1 OR (k.key_ordinal>0 AND NOT EXISTS(SELECT 1 FROM @keys y WHERE y.tabla=x.tabla AND y.nombre=x.nombre AND y.orden=k.key_ordinal)))
    THROW 51066, 'Operational accounts: exact index keys or filter drift.', 1;

DECLARE @fks TABLE(tabla SYSNAME,nombre SYSNAME,columna SYSNAME,referencia SYSNAME,refcol SYSNAME);
INSERT @fks VALUES
 ('cuentas_operativas_negocio','fk_con_usuario','id_usuario','usuarios','id_usuario'),
 ('cuentas_operativas_negocio','fk_con_aliado','id_comercio_aliado','comercios_aliados','id_comercio_aliado'),
 ('cuentas_operativas_negocio','fk_con_solicitud','id_solicitud_usuario_comercio','comercio_usuarios_solicitados','id_usuario_solicitado'),
 ('cuentas_operativas_negocio','fk_con_sede','id_establecimiento','comercio_establecimientos','id_establecimiento'),
 ('cuentas_operativas_negocio','fk_con_convenio','id_convenio','libranza_empresas_convenio','id_convenio'),
 ('cuentas_operativas_negocio','fk_con_creador','created_by_usuario','usuarios','id_usuario'),
 ('cuentas_operativas_negocio','fk_con_actualizador','updated_by_usuario','usuarios','id_usuario'),
 ('invitaciones_acceso_negocio','fk_ian_acceso','id_acceso','cuentas_operativas_negocio','id_acceso'),
 ('invitaciones_acceso_negocio','fk_ian_solicitante','id_usuario_solicitante','usuarios','id_usuario');
IF EXISTS(SELECT 1 FROM @fks x LEFT JOIN sys.foreign_keys f ON f.parent_object_id=OBJECT_ID('dbo.'+x.tabla) AND f.name=x.nombre
 LEFT JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id AND k.constraint_column_id=1
 LEFT JOIN sys.columns p ON p.object_id=k.parent_object_id AND p.column_id=k.parent_column_id
 LEFT JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id
 WHERE f.object_id IS NULL OR f.is_disabled<>0 OR f.is_not_trusted<>0 OR f.is_not_for_replication<>0
 OR f.delete_referential_action<>0 OR f.update_referential_action<>0
 OR f.referenced_object_id<>OBJECT_ID('dbo.'+x.referencia) OR p.name<>x.columna OR r.name<>x.refcol
 OR (SELECT COUNT(*) FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)<>1)
 OR EXISTS(SELECT 1 FROM sys.foreign_keys f WHERE f.parent_object_id IN(OBJECT_ID('dbo.cuentas_operativas_negocio'),OBJECT_ID('dbo.invitaciones_acceso_negocio'))
 AND NOT EXISTS(SELECT 1 FROM @fks x WHERE OBJECT_ID('dbo.'+x.tabla)=f.parent_object_id AND x.nombre=f.name))
    THROW 51066, 'Operational accounts: exact foreign key mapping drift.', 1;

-- Let SQL Server parse reference CHECK expressions itself. Compare its exact
-- canonical definitions, preserving grouping and case-sensitive string literals.
-- Connection-local reference CHECK objects use tempdb catalog views supported
-- by Azure SQL Database; they contain no rows and are dropped below.
-- https://learn.microsoft.com/sql/relational-databases/databases/tempdb-database
CREATE TABLE #con_tipo(tipo VARCHAR(20) COLLATE Latin1_General_100_BIN2, CHECK(tipo COLLATE Latin1_General_100_BIN2 IN ('COMERCIO','EMPRESA') AND DATALENGTH(tipo)=DATALENGTH(RTRIM(tipo))));
CREATE TABLE #con_estado(estado VARCHAR(30) COLLATE Latin1_General_100_BIN2, CHECK(estado COLLATE Latin1_General_100_BIN2 IN ('PENDIENTE_CORREO','ACTIVO','INACTIVO') AND DATALENGTH(estado)=DATALENGTH(RTRIM(estado))));
CREATE TABLE #con_ambito(tipo VARCHAR(20) COLLATE Latin1_General_100_BIN2,id_comercio_aliado BIGINT,id_solicitud_usuario_comercio BIGINT,id_establecimiento BIGINT,id_convenio BIGINT,
 CHECK((tipo='COMERCIO' AND id_comercio_aliado IS NOT NULL AND id_solicitud_usuario_comercio IS NOT NULL AND id_convenio IS NULL)
   OR(tipo='EMPRESA' AND id_convenio IS NOT NULL AND id_comercio_aliado IS NULL AND id_solicitud_usuario_comercio IS NULL AND id_establecimiento IS NULL)));
CREATE TABLE #con_correo(correo VARCHAR(200) COLLATE Latin1_General_100_BIN2,CHECK(DATALENGTH(correo)>3 AND DATALENGTH(correo)=DATALENGTH(LTRIM(RTRIM(correo))) AND correo COLLATE Latin1_General_100_BIN2=LOWER(LTRIM(RTRIM(correo))) COLLATE Latin1_General_100_BIN2));
CREATE TABLE #ian_expiracion(fecha_expiracion DATETIME2,fecha_creacion DATETIME2,CHECK(fecha_expiracion>fecha_creacion));
CREATE TABLE #ian_estado(estado_envio VARCHAR(20) COLLATE Latin1_General_100_BIN2,CHECK(estado_envio COLLATE Latin1_General_100_BIN2 IN ('PENDIENTE','ENVIADO','ERROR','INCIERTO') AND DATALENGTH(estado_envio)=DATALENGTH(RTRIM(estado_envio))));
CREATE TABLE #ian_revision(revision_scope VARCHAR(64) COLLATE Latin1_General_100_BIN2,CHECK(DATALENGTH(revision_scope)=64 AND revision_scope COLLATE Latin1_General_100_BIN2 NOT LIKE '%[^0-9a-f]%'));
CREATE TABLE #ian_correo(email_destino VARCHAR(200) COLLATE Latin1_General_100_BIN2,CHECK(DATALENGTH(email_destino)>3 AND DATALENGTH(email_destino)=DATALENGTH(LTRIM(RTRIM(email_destino))) AND email_destino COLLATE Latin1_General_100_BIN2=LOWER(LTRIM(RTRIM(email_destino))) COLLATE Latin1_General_100_BIN2));
DECLARE @checks TABLE(tabla SYSNAME,nombre SYSNAME,expected_id INT);
INSERT @checks VALUES ('cuentas_operativas_negocio','ck_con_tipo',OBJECT_ID('tempdb..#con_tipo')),
 ('cuentas_operativas_negocio','ck_con_estado',OBJECT_ID('tempdb..#con_estado')),('cuentas_operativas_negocio','ck_con_ambito',OBJECT_ID('tempdb..#con_ambito')),
 ('cuentas_operativas_negocio','ck_con_correo',OBJECT_ID('tempdb..#con_correo')),('invitaciones_acceso_negocio','ck_ian_expiracion',OBJECT_ID('tempdb..#ian_expiracion')),
 ('invitaciones_acceso_negocio','ck_ian_estado',OBJECT_ID('tempdb..#ian_estado')),('invitaciones_acceso_negocio','ck_ian_revision',OBJECT_ID('tempdb..#ian_revision')),
 ('invitaciones_acceso_negocio','ck_ian_correo',OBJECT_ID('tempdb..#ian_correo'));
IF EXISTS(SELECT 1 FROM @checks x LEFT JOIN sys.check_constraints c ON c.parent_object_id=OBJECT_ID('dbo.'+x.tabla) AND c.name=x.nombre
 LEFT JOIN tempdb.sys.check_constraints e ON e.parent_object_id=x.expected_id
 WHERE c.object_id IS NULL OR e.object_id IS NULL OR c.is_disabled<>0 OR c.is_not_trusted<>0 OR c.is_not_for_replication<>0)
 OR EXISTS(SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id IN(OBJECT_ID('dbo.cuentas_operativas_negocio'),OBJECT_ID('dbo.invitaciones_acceso_negocio'))
 AND NOT EXISTS(SELECT 1 FROM @checks x WHERE OBJECT_ID('dbo.'+x.tabla)=c.parent_object_id AND x.nombre=c.name))
    THROW 51066, 'Operational accounts: exact CHECK definition drift.', 1;
-- Formatting whitespace outside SQL literals is insignificant. Whitespace and
-- escaped quotes INSIDE a literal must remain exact (ACT IVO is not ACTIVO).
-- Use only transaction-local variables; no persistent helper/function is made.
DECLARE @definitions TABLE(id INT IDENTITY(1,1),tabla SYSNAME,nombre SYSNAME,lado CHAR(1),definicion NVARCHAR(MAX),normalizada NVARCHAR(MAX));
INSERT @definitions(tabla,nombre,lado,definicion)
 SELECT x.tabla,x.nombre,'A',c.definition FROM @checks x JOIN sys.check_constraints c ON c.parent_object_id=OBJECT_ID('dbo.'+x.tabla) AND c.name=x.nombre
 UNION ALL
 SELECT x.tabla,x.nombre,'E',e.definition FROM @checks x JOIN tempdb.sys.check_constraints e ON e.parent_object_id=x.expected_id;
DECLARE @definition_id INT,@definition NVARCHAR(MAX),@normalized NVARCHAR(MAX),@position INT,@length INT,@literal BIT,@character NCHAR(1);
DECLARE definition_cursor CURSOR LOCAL FAST_FORWARD FOR SELECT id,definicion FROM @definitions;
OPEN definition_cursor;
FETCH NEXT FROM definition_cursor INTO @definition_id,@definition;
WHILE @@FETCH_STATUS=0
BEGIN
 SET @normalized=N''; SET @position=1; SET @length=DATALENGTH(@definition)/2; SET @literal=0;
 WHILE @position<=@length
 BEGIN
  SET @character=SUBSTRING(@definition,@position,1);
  IF @character=NCHAR(39)
  BEGIN
   SET @normalized+=@character;
   IF @literal=1 AND @position<@length AND SUBSTRING(@definition,@position+1,1)=NCHAR(39)
   BEGIN SET @normalized+=NCHAR(39); SET @position+=1; END
   ELSE SET @literal=CASE WHEN @literal=1 THEN 0 ELSE 1 END;
  END
  ELSE IF @literal=1 OR UNICODE(@character) NOT IN(9,10,13,32) SET @normalized+=@character;
  SET @position+=1;
 END
 IF @literal<>0 THROW 51066, 'Operational accounts: unbalanced CHECK literal.', 1;
 UPDATE @definitions SET normalizada=@normalized WHERE id=@definition_id;
 FETCH NEXT FROM definition_cursor INTO @definition_id,@definition;
END
CLOSE definition_cursor; DEALLOCATE definition_cursor;
IF EXISTS(SELECT 1 FROM @definitions a JOIN @definitions e ON e.tabla=a.tabla AND e.nombre=a.nombre AND e.lado='E'
 WHERE a.lado='A' AND (DATALENGTH(a.normalizada)<>DATALENGTH(e.normalizada)
 OR a.normalizada COLLATE Latin1_General_100_BIN2<>e.normalizada COLLATE Latin1_General_100_BIN2))
    THROW 51066, 'Operational accounts: exact CHECK definition drift.', 1;
DROP TABLE #con_tipo,#con_estado,#con_ambito,#con_correo,#ian_expiracion,#ian_estado,#ian_revision,#ian_correo;
IF (SELECT COUNT(*) FROM dbo.roles WHERE codigo COLLATE Latin1_General_100_BIN2='COMERCIO' AND DATALENGTH(codigo)=8 AND estado COLLATE Latin1_General_100_BIN2='ACTIVO' AND DATALENGTH(estado)=6)<>1
    THROW 51066, 'Operational accounts: COMERCIO role unavailable; no automatic repair.', 1;
DECLARE @empresaCount INT=(SELECT COUNT(*) FROM dbo.roles WITH(UPDLOCK,HOLDLOCK) WHERE codigo COLLATE Latin1_General_100_CI_AS='EMPRESA');
IF @empresaCount>1 THROW 51066, 'Operational accounts: duplicate EMPRESA catalog role.', 1;
IF @empresaCount=1 AND EXISTS(SELECT 1 FROM dbo.roles WHERE codigo COLLATE Latin1_General_100_CI_AS='EMPRESA' AND
 (codigo COLLATE Latin1_General_100_BIN2<>'EMPRESA' OR DATALENGTH(codigo)<>7
 OR nombre COLLATE Latin1_General_100_BIN2<>'Acceso de empresa' OR DATALENGTH(nombre)<>17
 OR tipo_rol COLLATE Latin1_General_100_BIN2<>'EMPRESA' OR DATALENGTH(tipo_rol)<>7
 OR estado COLLATE Latin1_General_100_BIN2<>'ACTIVO' OR DATALENGTH(estado)<>6
 OR descripcion IS NULL OR descripcion COLLATE Latin1_General_100_BIN2<>'Acceso operativo restringido a la empresa aprobada por XPAY.'
 OR DATALENGTH(descripcion)<>DATALENGTH('Acceso operativo restringido a la empresa aprobada por XPAY.')))
    THROW 51066, 'Operational accounts: existing EMPRESA role incompatible; no automatic repair.', 1;
IF @empresaCount=0 INSERT dbo.roles(codigo,nombre,descripcion,tipo_rol,estado)
 VALUES('EMPRESA','Acceso de empresa','Acceso operativo restringido a la empresa aprobada por XPAY.','EMPRESA','ACTIVO');
COMMIT TRANSACTION;
END TRY
BEGIN CATCH
 IF XACT_STATE()<>0 ROLLBACK TRANSACTION;
 THROW;
END CATCH;
GO
