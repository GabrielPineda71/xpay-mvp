-- Independent production private-pilot merchant state. Never creates financial movements,
-- users, roles, KYC or memberships. Apply only with an approved pinned operator plan.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
SET XACT_ABORT ON;
SET NOCOUNT ON;
IF SESSION_CONTEXT(N'XPAY_PRIVATE_PILOT_DDL') IS NULL
 OR CONVERT(nvarchar(128),SESSION_CONTEXT(N'XPAY_PRIVATE_PILOT_DDL')) COLLATE Latin1_General_100_BIN2 <> DB_NAME() COLLATE Latin1_General_100_BIN2
 OR DATALENGTH(CONVERT(nvarchar(128),SESSION_CONTEXT(N'XPAY_PRIVATE_PILOT_DDL')))<>DATALENGTH(DB_NAME())
 OR (DB_NAME() COLLATE Latin1_General_100_BIN2 NOT IN(N'sqldb-xpay-prod',N'XPAY_CONTINUIDAD_QA',N'XPAY_MVP') AND DB_NAME() COLLATE Latin1_General_100_BIN2 NOT LIKE N'XPAY[_]CONTINUIDAD[_]QA[_]PILOT[_]%')
 THROW 51065,N'Private pilot DDL requires an explicitly pinned catalog.',1;
BEGIN TRANSACTION;
DECLARE @lock int;EXEC @lock=sys.sp_getapplock @Resource=N'XPAY:MIGRACION:065_PRIVATE_PILOT',@LockMode=N'Exclusive',@LockOwner=N'Transaction',@LockTimeout=5000;
IF @lock<0 THROW 51065,N'Private pilot schema is busy.',1;
DECLARE @existing int=(SELECT COUNT(*) FROM sys.tables WHERE schema_id=SCHEMA_ID(N'dbo') AND name IN(N'pasarela_piloto_pedidos',N'pasarela_piloto_recibos',N'pasarela_piloto_outbox'));
IF @existing NOT IN(0,3) THROW 51065,N'Partial private pilot schema requires review.',1;
IF @existing=0
BEGIN
 CREATE TABLE dbo.pasarela_piloto_pedidos(
  Id uniqueidentifier NOT NULL CONSTRAINT PK_private_pilot_pedidos PRIMARY KEY,
  RunId uniqueidentifier NOT NULL,Intento uniqueidentifier NOT NULL,IdUsuario bigint NOT NULL,
  Integracion uniqueidentifier NOT NULL,Comercio bigint NOT NULL,ComercioNombre nvarchar(200) NOT NULL,
  Monto decimal(18,2) NOT NULL,Referencia varchar(80) COLLATE Latin1_General_100_BIN2 NOT NULL,
  Estado varchar(24) COLLATE Latin1_General_100_BIN2 NOT NULL,CheckoutProtegido nvarchar(2048) NULL,QrProtegido nvarchar(max) NULL,VenceUtc datetime2 NULL,
  IdCobro uniqueidentifier NULL,IdPago uniqueidentifier NULL,CreadoUtc datetime2 NOT NULL,PagadoUtc datetime2 NULL,CompletadoUtc datetime2 NULL,Version rowversion NOT NULL,
  CONSTRAINT CK_private_pilot_monto CHECK(Monto>0 AND Monto<=5000),
  CONSTRAINT CK_private_pilot_owner CHECK(IdUsuario>0 AND Comercio>0),
  CONSTRAINT CK_private_pilot_estado CHECK(Estado IN('CREATING','PENDING','PAID','EXPIRED','CANCELLED','REVIEW')),
  CONSTRAINT CK_private_pilot_paid CHECK((Estado='PAID' AND IdPago IS NOT NULL AND IdCobro IS NOT NULL AND PagadoUtc IS NOT NULL) OR (Estado<>'PAID' AND IdPago IS NULL AND PagadoUtc IS NULL)),
  CONSTRAINT CK_private_pilot_completed CHECK(CompletadoUtc IS NULL OR Estado='PAID'));
 CREATE UNIQUE INDEX UX_private_pilot_intent ON dbo.pasarela_piloto_pedidos(Integracion,Intento);
 CREATE UNIQUE INDEX UX_private_pilot_reference ON dbo.pasarela_piloto_pedidos(Referencia);
 CREATE UNIQUE INDEX UX_private_pilot_cobro ON dbo.pasarela_piloto_pedidos(IdCobro) WHERE IdCobro IS NOT NULL;
 CREATE UNIQUE INDEX UX_private_pilot_pago ON dbo.pasarela_piloto_pedidos(IdPago) WHERE IdPago IS NOT NULL;
 CREATE INDEX IX_private_pilot_owner ON dbo.pasarela_piloto_pedidos(Integracion,IdUsuario,CreadoUtc);
 CREATE TABLE dbo.pasarela_piloto_recibos(
  EventId uniqueidentifier NOT NULL CONSTRAINT PK_private_pilot_recibos PRIMARY KEY,
  PedidoId uniqueidentifier NOT NULL,IdPago uniqueidentifier NOT NULL,BodyHash varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,CreadoUtc datetime2 NOT NULL,
  CONSTRAINT FK_private_pilot_recibo_pedido FOREIGN KEY(PedidoId) REFERENCES dbo.pasarela_piloto_pedidos(Id));
 CREATE UNIQUE INDEX UX_private_pilot_recibo_pago ON dbo.pasarela_piloto_recibos(IdPago);
 CREATE TABLE dbo.pasarela_piloto_outbox(
  Id uniqueidentifier NOT NULL CONSTRAINT PK_private_pilot_outbox PRIMARY KEY,PedidoId uniqueidentifier NOT NULL,
  Tipo varchar(24) COLLATE Latin1_General_100_BIN2 NOT NULL,Estado varchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
  ProximoUtc datetime2 NOT NULL,Intentos int NOT NULL,LeaseToken uniqueidentifier NULL,LeaseHastaUtc datetime2 NULL,
  CONSTRAINT FK_private_pilot_job_pedido FOREIGN KEY(PedidoId) REFERENCES dbo.pasarela_piloto_pedidos(Id),
  CONSTRAINT CK_private_pilot_job_tipo CHECK(Tipo IN('RECOVER','FULFILL')),
  CONSTRAINT CK_private_pilot_job_estado CHECK(Estado IN('PENDING','DONE')),
  CONSTRAINT CK_private_pilot_job_attempts CHECK(Intentos>=0));
 CREATE UNIQUE INDEX UX_private_pilot_job_once ON dbo.pasarela_piloto_outbox(PedidoId,Tipo);
 CREATE INDEX IX_private_pilot_job_due ON dbo.pasarela_piloto_outbox(Estado,ProximoUtc);
END;
-- Existing objects must match the exact owned schema; compare columns/index keys and filters/FKs. A named but weakened
-- pre-existing object fails the transaction; this migration never repairs drift.
DECLARE @columns TABLE(tab sysname,col sysname,typ sysname,len smallint,nullable bit,collation_name sysname NULL);
INSERT @columns VALUES
('pasarela_piloto_pedidos','Id','uniqueidentifier',16,0,NULL),
('pasarela_piloto_pedidos','RunId','uniqueidentifier',16,0,NULL),
('pasarela_piloto_pedidos','Intento','uniqueidentifier',16,0,NULL),
('pasarela_piloto_pedidos','IdUsuario','bigint',8,0,NULL),
('pasarela_piloto_pedidos','Integracion','uniqueidentifier',16,0,NULL),
('pasarela_piloto_pedidos','Comercio','bigint',8,0,NULL),
('pasarela_piloto_pedidos','ComercioNombre','nvarchar',400,0,NULL),
('pasarela_piloto_pedidos','Monto','decimal',9,0,NULL),
('pasarela_piloto_pedidos','Referencia','varchar',80,0,'Latin1_General_100_BIN2'),
('pasarela_piloto_pedidos','Estado','varchar',24,0,'Latin1_General_100_BIN2'),
('pasarela_piloto_pedidos','CheckoutProtegido','nvarchar',4096,1,NULL),
('pasarela_piloto_pedidos','QrProtegido','nvarchar',-1,1,NULL),
('pasarela_piloto_pedidos','VenceUtc','datetime2',8,1,NULL),
('pasarela_piloto_pedidos','IdCobro','uniqueidentifier',16,1,NULL),
('pasarela_piloto_pedidos','IdPago','uniqueidentifier',16,1,NULL),
('pasarela_piloto_pedidos','CreadoUtc','datetime2',8,0,NULL),
('pasarela_piloto_pedidos','PagadoUtc','datetime2',8,1,NULL),
('pasarela_piloto_pedidos','CompletadoUtc','datetime2',8,1,NULL),
('pasarela_piloto_pedidos','Version','timestamp',8,0,NULL),
('pasarela_piloto_recibos','EventId','uniqueidentifier',16,0,NULL),
('pasarela_piloto_recibos','PedidoId','uniqueidentifier',16,0,NULL),
('pasarela_piloto_recibos','IdPago','uniqueidentifier',16,0,NULL),
('pasarela_piloto_recibos','BodyHash','varchar',64,0,'Latin1_General_100_BIN2'),
('pasarela_piloto_recibos','CreadoUtc','datetime2',8,0,NULL),
('pasarela_piloto_outbox','Id','uniqueidentifier',16,0,NULL),
('pasarela_piloto_outbox','PedidoId','uniqueidentifier',16,0,NULL),
('pasarela_piloto_outbox','Tipo','varchar',24,0,'Latin1_General_100_BIN2'),
('pasarela_piloto_outbox','Estado','varchar',16,0,'Latin1_General_100_BIN2'),
('pasarela_piloto_outbox','ProximoUtc','datetime2',8,0,NULL),
('pasarela_piloto_outbox','Intentos','int',4,0,NULL),
('pasarela_piloto_outbox','LeaseToken','uniqueidentifier',16,1,NULL),
('pasarela_piloto_outbox','LeaseHastaUtc','datetime2',8,1,NULL);
DECLARE @actualColumns TABLE(tab sysname,col sysname,typ sysname,len smallint,nullable bit,collation_name sysname NULL);
INSERT @actualColumns
 SELECT t.name,c.name,TYPE_NAME(c.system_type_id),c.max_length,c.is_nullable,
 CASE WHEN c.system_type_id=167 THEN c.collation_name ELSE NULL END
 FROM sys.tables t JOIN sys.columns c ON c.object_id=t.object_id
 WHERE t.schema_id=SCHEMA_ID(N'dbo') AND t.name IN(N'pasarela_piloto_pedidos',N'pasarela_piloto_recibos',N'pasarela_piloto_outbox');
IF EXISTS(SELECT * FROM @columns EXCEPT SELECT * FROM @actualColumns)
 OR EXISTS(SELECT * FROM @actualColumns EXCEPT SELECT * FROM @columns)
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.pasarela_piloto_pedidos') AND name=N'Monto' AND precision=18 AND scale=2)
 OR EXISTS(SELECT 1 FROM sys.columns WHERE object_id IN(OBJECT_ID(N'dbo.pasarela_piloto_pedidos'),OBJECT_ID(N'dbo.pasarela_piloto_recibos'),OBJECT_ID(N'dbo.pasarela_piloto_outbox')) AND (is_identity=1 OR is_computed=1 OR default_object_id<>0))
 THROW 51001,N'Existing QA demo columns require review.',1;
DECLARE @indexes TABLE(tab sysname,name sysname,uq bit,pk bit,keys nvarchar(256),filter nvarchar(256));
INSERT @indexes VALUES
('pasarela_piloto_pedidos','PK_private_pilot_pedidos',1,1,'Id',''),
('pasarela_piloto_pedidos','UX_private_pilot_intent',1,0,'Integracion,Intento',''),
('pasarela_piloto_pedidos','UX_private_pilot_reference',1,0,'Referencia',''),
('pasarela_piloto_pedidos','UX_private_pilot_cobro',1,0,'IdCobro','IdCobroISNOTNULL'),
('pasarela_piloto_pedidos','UX_private_pilot_pago',1,0,'IdPago','IdPagoISNOTNULL'),
('pasarela_piloto_pedidos','IX_private_pilot_owner',0,0,'Integracion,IdUsuario,CreadoUtc',''),
('pasarela_piloto_recibos','PK_private_pilot_recibos',1,1,'EventId',''),
('pasarela_piloto_recibos','UX_private_pilot_recibo_pago',1,0,'IdPago',''),
('pasarela_piloto_outbox','PK_private_pilot_outbox',1,1,'Id',''),
('pasarela_piloto_outbox','UX_private_pilot_job_once',1,0,'PedidoId,Tipo',''),
('pasarela_piloto_outbox','IX_private_pilot_job_due',0,0,'Estado,ProximoUtc','');
DECLARE @actualIndexes TABLE(tab sysname,name sysname,uq bit,pk bit,keys nvarchar(256),filter nvarchar(256));
INSERT @actualIndexes
 SELECT t.name,i.name,i.is_unique,i.is_primary_key,k.keys,
 REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(i.filter_definition,N''),N'[',N''),N']',N''),N' ',N''),N'(',N''),N')',N'')
 FROM sys.tables t JOIN sys.indexes i ON i.object_id=t.object_id
 CROSS APPLY(SELECT STRING_AGG(CONVERT(nvarchar(128),c.name),N',') WITHIN GROUP(ORDER BY ic.key_ordinal) AS keys
  FROM sys.index_columns ic JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
  WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.key_ordinal>0) k
 WHERE t.schema_id=SCHEMA_ID(N'dbo') AND t.name IN(N'pasarela_piloto_pedidos',N'pasarela_piloto_recibos',N'pasarela_piloto_outbox')
 AND i.index_id>0 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0
 AND NOT EXISTS(SELECT 1 FROM sys.index_columns ic WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id AND (ic.is_included_column=1 OR ic.is_descending_key=1));
IF EXISTS(SELECT * FROM @indexes EXCEPT SELECT * FROM @actualIndexes)
 OR EXISTS(SELECT * FROM @actualIndexes EXCEPT SELECT * FROM @indexes)
 THROW 51002,N'Existing QA demo index boundaries require review.',1;
-- Ask the same SQL engine to serialize the expected expressions: no brittle
-- hand-written normalization of IN expansions or precedence, no persistent objects.
CREATE TABLE #private_pilot_expected_order_checks(
 Monto decimal(18,2),IdUsuario bigint,Comercio bigint,Estado varchar(24),IdPago uniqueidentifier,IdCobro uniqueidentifier,PagadoUtc datetime2,CompletadoUtc datetime2,
 CHECK(Monto>0 AND Monto<=5000),CHECK(IdUsuario>0 AND Comercio>0),
 CHECK(Estado IN('CREATING','PENDING','PAID','EXPIRED','CANCELLED','REVIEW')),
 CHECK((Estado='PAID' AND IdPago IS NOT NULL AND IdCobro IS NOT NULL AND PagadoUtc IS NOT NULL) OR (Estado<>'PAID' AND IdPago IS NULL AND PagadoUtc IS NULL)),
 CHECK(CompletadoUtc IS NULL OR Estado='PAID'));
CREATE TABLE #private_pilot_expected_job_checks(Tipo varchar(24),Estado varchar(16),Intentos int,
 CHECK(Tipo IN('RECOVER','FULFILL')),CHECK(Estado IN('PENDING','DONE')),CHECK(Intentos>=0));
DECLARE @expectedChecks TABLE(tab sysname,definition varbinary(max));
INSERT @expectedChecks
 SELECT 'pasarela_piloto_pedidos',CONVERT(varbinary(max),definition) FROM tempdb.sys.check_constraints WHERE parent_object_id=OBJECT_ID(N'tempdb..#private_pilot_expected_order_checks')
 UNION ALL SELECT 'pasarela_piloto_outbox',CONVERT(varbinary(max),definition) FROM tempdb.sys.check_constraints WHERE parent_object_id=OBJECT_ID(N'tempdb..#private_pilot_expected_job_checks');
DECLARE @actualChecks TABLE(tab sysname,definition varbinary(max));
INSERT @actualChecks SELECT OBJECT_NAME(parent_object_id),CONVERT(varbinary(max),definition) FROM sys.check_constraints
 WHERE parent_object_id IN(OBJECT_ID(N'dbo.pasarela_piloto_pedidos'),OBJECT_ID(N'dbo.pasarela_piloto_recibos'),OBJECT_ID(N'dbo.pasarela_piloto_outbox'))
 AND is_disabled=0 AND is_not_trusted=0;
IF (SELECT COUNT(*) FROM @actualChecks)<>8
 OR EXISTS(SELECT * FROM @expectedChecks EXCEPT SELECT * FROM @actualChecks)
 OR EXISTS(SELECT * FROM @actualChecks EXCEPT SELECT * FROM @expectedChecks)
 OR EXISTS(SELECT 1 FROM sys.triggers WHERE parent_id IN(OBJECT_ID(N'dbo.pasarela_piloto_pedidos'),OBJECT_ID(N'dbo.pasarela_piloto_recibos'),OBJECT_ID(N'dbo.pasarela_piloto_outbox')))
 THROW 51003,N'Existing QA demo check boundaries require review.',1;
IF (SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id IN(OBJECT_ID(N'dbo.pasarela_piloto_pedidos'),OBJECT_ID(N'dbo.pasarela_piloto_recibos'),OBJECT_ID(N'dbo.pasarela_piloto_outbox')))<>2
 OR (SELECT COUNT(*) FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id
 JOIN sys.columns p ON p.object_id=k.parent_object_id AND p.column_id=k.parent_column_id
 JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id
 WHERE f.parent_object_id IN(OBJECT_ID(N'dbo.pasarela_piloto_recibos'),OBJECT_ID(N'dbo.pasarela_piloto_outbox'))
 AND f.referenced_object_id=OBJECT_ID(N'dbo.pasarela_piloto_pedidos') AND p.name=N'PedidoId' AND r.name=N'Id'
 AND k.constraint_column_id=1 AND (SELECT COUNT(*) FROM sys.foreign_key_columns onecol WHERE onecol.constraint_object_id=f.object_id)=1 AND f.is_disabled=0 AND f.is_not_trusted=0 AND f.delete_referential_action=0 AND f.update_referential_action=0)<>2
 THROW 51004,N'Existing QA demo foreign-key boundaries require review.',1;
DROP TABLE #private_pilot_expected_order_checks;
DROP TABLE #private_pilot_expected_job_checks;
COMMIT TRANSACTION;
