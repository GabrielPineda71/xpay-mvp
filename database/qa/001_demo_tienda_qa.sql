-- QA ONLY. Independent demonstration merchant state; no ledger/Wallet/core writes.
-- The operator must pin the approved QA database and explicitly mark this session.
SET XACT_ABORT ON;
SET NOCOUNT ON;
IF SESSION_CONTEXT(N'XPAY_QA_DEMO_STORE_DDL') IS NULL
   OR CONVERT(nvarchar(128),SESSION_CONTEXT(N'XPAY_QA_DEMO_STORE_DDL')) COLLATE Latin1_General_100_BIN2 <> DB_NAME() COLLATE Latin1_General_100_BIN2
   OR DATALENGTH(CONVERT(nvarchar(128),SESSION_CONTEXT(N'XPAY_QA_DEMO_STORE_DDL')))<>DATALENGTH(DB_NAME())
   OR (DB_NAME() COLLATE Latin1_General_100_BIN2 NOT IN(N'sqldb-xpay-qa',N'XPAY_CONTINUIDAD_QA') AND DB_NAME() COLLATE Latin1_General_100_BIN2 NOT LIKE N'XPAY[_]CONTINUIDAD[_]QA[_]%')
    THROW 51000,N'QA demo DDL requires an explicitly pinned non-production database.',1;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.qa_demo_tienda_pedidos',N'U') IS NULL
BEGIN
 CREATE TABLE dbo.qa_demo_tienda_pedidos(
  Id uniqueidentifier NOT NULL CONSTRAINT PK_qa_demo_tienda_pedidos PRIMARY KEY,
  RunId uniqueidentifier NOT NULL, Intento uniqueidentifier NOT NULL,
  SessionHash varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
  TokenHash varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL, TokenProtegido nvarchar(2048) NOT NULL,
  Integracion uniqueidentifier NOT NULL, Comercio bigint NOT NULL, Referencia varchar(80) COLLATE Latin1_General_100_BIN2 NOT NULL,
  Monto decimal(18,2) NOT NULL, Estado varchar(24) COLLATE Latin1_General_100_BIN2 NOT NULL,
  IdCobro uniqueidentifier NULL, IdPago uniqueidentifier NULL, CheckoutProtegido nvarchar(2048) NULL,
  CreadoUtc datetime2 NOT NULL, PagadoUtc datetime2 NULL, CompletadoUtc datetime2 NULL, Version rowversion NOT NULL,
  CONSTRAINT CK_qa_demo_monto CHECK(Monto=5000),
  CONSTRAINT CK_qa_demo_estado CHECK(Estado IN('CREATING','PENDING','PAID','EXPIRED','CANCELLED','REVIEW')),
  CONSTRAINT CK_qa_demo_paid CHECK((Estado='PAID' AND IdPago IS NOT NULL AND IdCobro IS NOT NULL AND PagadoUtc IS NOT NULL) OR (Estado<>'PAID' AND IdPago IS NULL AND PagadoUtc IS NULL)),
  CONSTRAINT CK_qa_demo_completed CHECK(CompletadoUtc IS NULL OR Estado='PAID')
 );
 CREATE UNIQUE INDEX UX_qa_demo_run_session ON dbo.qa_demo_tienda_pedidos(RunId,SessionHash);
 CREATE UNIQUE INDEX UX_qa_demo_run_intent ON dbo.qa_demo_tienda_pedidos(RunId,Intento);
 CREATE UNIQUE INDEX UX_qa_demo_token ON dbo.qa_demo_tienda_pedidos(TokenHash);
 CREATE UNIQUE INDEX UX_qa_demo_reference ON dbo.qa_demo_tienda_pedidos(Referencia);
 CREATE UNIQUE INDEX UX_qa_demo_cobro ON dbo.qa_demo_tienda_pedidos(IdCobro) WHERE IdCobro IS NOT NULL;
 CREATE UNIQUE INDEX UX_qa_demo_pago ON dbo.qa_demo_tienda_pedidos(IdPago) WHERE IdPago IS NOT NULL;
END;
IF OBJECT_ID(N'dbo.qa_demo_tienda_recibos',N'U') IS NULL
BEGIN
 CREATE TABLE dbo.qa_demo_tienda_recibos(
  EventId uniqueidentifier NOT NULL CONSTRAINT PK_qa_demo_tienda_recibos PRIMARY KEY,
  PedidoId uniqueidentifier NOT NULL,IdPago uniqueidentifier NOT NULL,BodyHash varchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,CreadoUtc datetime2 NOT NULL,
  CONSTRAINT FK_qa_demo_recibo_pedido FOREIGN KEY(PedidoId) REFERENCES dbo.qa_demo_tienda_pedidos(Id)
 );
 CREATE UNIQUE INDEX UX_qa_demo_recibo_pago ON dbo.qa_demo_tienda_recibos(IdPago);
END;
IF OBJECT_ID(N'dbo.qa_demo_tienda_outbox',N'U') IS NULL
BEGIN
 CREATE TABLE dbo.qa_demo_tienda_outbox(
  Id uniqueidentifier NOT NULL CONSTRAINT PK_qa_demo_tienda_outbox PRIMARY KEY,PedidoId uniqueidentifier NOT NULL,
  Tipo varchar(24) COLLATE Latin1_General_100_BIN2 NOT NULL,Estado varchar(16) COLLATE Latin1_General_100_BIN2 NOT NULL,
  ProximoUtc datetime2 NOT NULL,Intentos int NOT NULL,LeaseToken uniqueidentifier NULL,LeaseHastaUtc datetime2 NULL,
  CONSTRAINT FK_qa_demo_job_pedido FOREIGN KEY(PedidoId) REFERENCES dbo.qa_demo_tienda_pedidos(Id),
  CONSTRAINT CK_qa_demo_job_tipo CHECK(Tipo IN('RECOVER','FULFILL')),
  CONSTRAINT CK_qa_demo_job_estado CHECK(Estado IN('PENDING','DONE')),
  CONSTRAINT CK_qa_demo_job_attempts CHECK(Intentos>=0)
 );
 CREATE UNIQUE INDEX UX_qa_demo_job_once ON dbo.qa_demo_tienda_outbox(PedidoId,Tipo);
 CREATE INDEX IX_qa_demo_job_due ON dbo.qa_demo_tienda_outbox(Estado,ProximoUtc);
END;
-- Existing objects must match the exact owned schema; compare columns/index keys and filters/FKs. A named but weakened
-- pre-existing object fails the transaction; this migration never repairs drift.
DECLARE @columns TABLE(tab sysname,col sysname,typ sysname,len smallint,nullable bit,collation_name sysname NULL);
INSERT @columns VALUES
('qa_demo_tienda_pedidos','Id','uniqueidentifier',16,0,NULL),
('qa_demo_tienda_pedidos','RunId','uniqueidentifier',16,0,NULL),
('qa_demo_tienda_pedidos','Intento','uniqueidentifier',16,0,NULL),
('qa_demo_tienda_pedidos','SessionHash','varchar',64,0,'Latin1_General_100_BIN2'),
('qa_demo_tienda_pedidos','TokenHash','varchar',64,0,'Latin1_General_100_BIN2'),
('qa_demo_tienda_pedidos','TokenProtegido','nvarchar',4096,0,NULL),
('qa_demo_tienda_pedidos','Integracion','uniqueidentifier',16,0,NULL),
('qa_demo_tienda_pedidos','Comercio','bigint',8,0,NULL),
('qa_demo_tienda_pedidos','Referencia','varchar',80,0,'Latin1_General_100_BIN2'),
('qa_demo_tienda_pedidos','Monto','decimal',9,0,NULL),
('qa_demo_tienda_pedidos','Estado','varchar',24,0,'Latin1_General_100_BIN2'),
('qa_demo_tienda_pedidos','IdCobro','uniqueidentifier',16,1,NULL),
('qa_demo_tienda_pedidos','IdPago','uniqueidentifier',16,1,NULL),
('qa_demo_tienda_pedidos','CheckoutProtegido','nvarchar',4096,1,NULL),
('qa_demo_tienda_pedidos','CreadoUtc','datetime2',8,0,NULL),
('qa_demo_tienda_pedidos','PagadoUtc','datetime2',8,1,NULL),
('qa_demo_tienda_pedidos','CompletadoUtc','datetime2',8,1,NULL),
('qa_demo_tienda_pedidos','Version','timestamp',8,0,NULL),
('qa_demo_tienda_recibos','EventId','uniqueidentifier',16,0,NULL),
('qa_demo_tienda_recibos','PedidoId','uniqueidentifier',16,0,NULL),
('qa_demo_tienda_recibos','IdPago','uniqueidentifier',16,0,NULL),
('qa_demo_tienda_recibos','BodyHash','varchar',64,0,'Latin1_General_100_BIN2'),
('qa_demo_tienda_recibos','CreadoUtc','datetime2',8,0,NULL),
('qa_demo_tienda_outbox','Id','uniqueidentifier',16,0,NULL),
('qa_demo_tienda_outbox','PedidoId','uniqueidentifier',16,0,NULL),
('qa_demo_tienda_outbox','Tipo','varchar',24,0,'Latin1_General_100_BIN2'),
('qa_demo_tienda_outbox','Estado','varchar',16,0,'Latin1_General_100_BIN2'),
('qa_demo_tienda_outbox','ProximoUtc','datetime2',8,0,NULL),
('qa_demo_tienda_outbox','Intentos','int',4,0,NULL),
('qa_demo_tienda_outbox','LeaseToken','uniqueidentifier',16,1,NULL),
('qa_demo_tienda_outbox','LeaseHastaUtc','datetime2',8,1,NULL);
DECLARE @actualColumns TABLE(tab sysname,col sysname,typ sysname,len smallint,nullable bit,collation_name sysname NULL);
INSERT @actualColumns
 SELECT t.name,c.name,TYPE_NAME(c.system_type_id),c.max_length,c.is_nullable,
 CASE WHEN c.system_type_id=167 THEN c.collation_name ELSE NULL END
 FROM sys.tables t JOIN sys.columns c ON c.object_id=t.object_id
 WHERE t.schema_id=SCHEMA_ID(N'dbo') AND t.name IN(N'qa_demo_tienda_pedidos',N'qa_demo_tienda_recibos',N'qa_demo_tienda_outbox');
IF EXISTS(SELECT * FROM @columns EXCEPT SELECT * FROM @actualColumns)
 OR EXISTS(SELECT * FROM @actualColumns EXCEPT SELECT * FROM @columns)
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.qa_demo_tienda_pedidos') AND name=N'Monto' AND precision=18 AND scale=2)
 OR EXISTS(SELECT 1 FROM sys.columns WHERE object_id IN(OBJECT_ID(N'dbo.qa_demo_tienda_pedidos'),OBJECT_ID(N'dbo.qa_demo_tienda_recibos'),OBJECT_ID(N'dbo.qa_demo_tienda_outbox')) AND (is_identity=1 OR is_computed=1 OR default_object_id<>0))
 THROW 51001,N'Existing QA demo columns require review.',1;
DECLARE @indexes TABLE(tab sysname,name sysname,uq bit,pk bit,keys nvarchar(256),filter nvarchar(256));
INSERT @indexes VALUES
('qa_demo_tienda_pedidos','PK_qa_demo_tienda_pedidos',1,1,'Id',''),
('qa_demo_tienda_pedidos','UX_qa_demo_run_session',1,0,'RunId,SessionHash',''),
('qa_demo_tienda_pedidos','UX_qa_demo_run_intent',1,0,'RunId,Intento',''),
('qa_demo_tienda_pedidos','UX_qa_demo_token',1,0,'TokenHash',''),
('qa_demo_tienda_pedidos','UX_qa_demo_reference',1,0,'Referencia',''),
('qa_demo_tienda_pedidos','UX_qa_demo_cobro',1,0,'IdCobro','IdCobroISNOTNULL'),
('qa_demo_tienda_pedidos','UX_qa_demo_pago',1,0,'IdPago','IdPagoISNOTNULL'),
('qa_demo_tienda_recibos','PK_qa_demo_tienda_recibos',1,1,'EventId',''),
('qa_demo_tienda_recibos','UX_qa_demo_recibo_pago',1,0,'IdPago',''),
('qa_demo_tienda_outbox','PK_qa_demo_tienda_outbox',1,1,'Id',''),
('qa_demo_tienda_outbox','UX_qa_demo_job_once',1,0,'PedidoId,Tipo',''),
('qa_demo_tienda_outbox','IX_qa_demo_job_due',0,0,'Estado,ProximoUtc','');
DECLARE @actualIndexes TABLE(tab sysname,name sysname,uq bit,pk bit,keys nvarchar(256),filter nvarchar(256));
INSERT @actualIndexes
 SELECT t.name,i.name,i.is_unique,i.is_primary_key,k.keys,
 REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(i.filter_definition,N''),N'[',N''),N']',N''),N' ',N''),N'(',N''),N')',N'')
 FROM sys.tables t JOIN sys.indexes i ON i.object_id=t.object_id
 CROSS APPLY(SELECT STRING_AGG(CONVERT(nvarchar(128),c.name),N',') WITHIN GROUP(ORDER BY ic.key_ordinal) AS keys
  FROM sys.index_columns ic JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
  WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.key_ordinal>0) k
 WHERE t.schema_id=SCHEMA_ID(N'dbo') AND t.name IN(N'qa_demo_tienda_pedidos',N'qa_demo_tienda_recibos',N'qa_demo_tienda_outbox')
 AND i.index_id>0 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0
 AND NOT EXISTS(SELECT 1 FROM sys.index_columns ic WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id AND (ic.is_included_column=1 OR ic.is_descending_key=1));
IF EXISTS(SELECT * FROM @indexes EXCEPT SELECT * FROM @actualIndexes)
 OR EXISTS(SELECT * FROM @actualIndexes EXCEPT SELECT * FROM @indexes)
 THROW 51002,N'Existing QA demo index boundaries require review.',1;
-- Ask the same SQL engine to serialize the expected expressions: no brittle
-- hand-written normalization of IN expansions or precedence, no persistent objects.
CREATE TABLE #qa_demo_expected_order_checks(
 Monto decimal(18,2),Estado varchar(24),IdPago uniqueidentifier,IdCobro uniqueidentifier,PagadoUtc datetime2,CompletadoUtc datetime2,
 CHECK(Monto=5000),
 CHECK(Estado IN('CREATING','PENDING','PAID','EXPIRED','CANCELLED','REVIEW')),
 CHECK((Estado='PAID' AND IdPago IS NOT NULL AND IdCobro IS NOT NULL AND PagadoUtc IS NOT NULL) OR (Estado<>'PAID' AND IdPago IS NULL AND PagadoUtc IS NULL)),
 CHECK(CompletadoUtc IS NULL OR Estado='PAID'));
CREATE TABLE #qa_demo_expected_job_checks(Tipo varchar(24),Estado varchar(16),Intentos int,
 CHECK(Tipo IN('RECOVER','FULFILL')),CHECK(Estado IN('PENDING','DONE')),CHECK(Intentos>=0));
DECLARE @expectedChecks TABLE(tab sysname,definition nvarchar(max));
INSERT @expectedChecks
 SELECT 'qa_demo_tienda_pedidos',definition FROM tempdb.sys.check_constraints WHERE parent_object_id=OBJECT_ID(N'tempdb..#qa_demo_expected_order_checks')
 UNION ALL SELECT 'qa_demo_tienda_outbox',definition FROM tempdb.sys.check_constraints WHERE parent_object_id=OBJECT_ID(N'tempdb..#qa_demo_expected_job_checks');
DECLARE @actualChecks TABLE(tab sysname,definition nvarchar(max));
INSERT @actualChecks SELECT OBJECT_NAME(parent_object_id),definition FROM sys.check_constraints
 WHERE parent_object_id IN(OBJECT_ID(N'dbo.qa_demo_tienda_pedidos'),OBJECT_ID(N'dbo.qa_demo_tienda_recibos'),OBJECT_ID(N'dbo.qa_demo_tienda_outbox'))
 AND is_disabled=0 AND is_not_trusted=0;
IF (SELECT COUNT(*) FROM @actualChecks)<>7
 OR EXISTS(SELECT * FROM @expectedChecks EXCEPT SELECT * FROM @actualChecks)
 OR EXISTS(SELECT * FROM @actualChecks EXCEPT SELECT * FROM @expectedChecks)
 OR EXISTS(SELECT 1 FROM sys.triggers WHERE parent_id IN(OBJECT_ID(N'dbo.qa_demo_tienda_pedidos'),OBJECT_ID(N'dbo.qa_demo_tienda_recibos'),OBJECT_ID(N'dbo.qa_demo_tienda_outbox')))
 THROW 51003,N'Existing QA demo check boundaries require review.',1;
IF (SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id IN(OBJECT_ID(N'dbo.qa_demo_tienda_pedidos'),OBJECT_ID(N'dbo.qa_demo_tienda_recibos'),OBJECT_ID(N'dbo.qa_demo_tienda_outbox')))<>2
 OR (SELECT COUNT(*) FROM sys.foreign_keys f JOIN sys.foreign_key_columns k ON k.constraint_object_id=f.object_id
 JOIN sys.columns p ON p.object_id=k.parent_object_id AND p.column_id=k.parent_column_id
 JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id
 WHERE f.parent_object_id IN(OBJECT_ID(N'dbo.qa_demo_tienda_recibos'),OBJECT_ID(N'dbo.qa_demo_tienda_outbox'))
 AND f.referenced_object_id=OBJECT_ID(N'dbo.qa_demo_tienda_pedidos') AND p.name=N'PedidoId' AND r.name=N'Id'
 AND k.constraint_column_id=1 AND (SELECT COUNT(*) FROM sys.foreign_key_columns onecol WHERE onecol.constraint_object_id=f.object_id)=1 AND f.is_disabled=0 AND f.is_not_trusted=0 AND f.delete_referential_action=0 AND f.update_referential_action=0)<>2
 THROW 51004,N'Existing QA demo foreign-key boundaries require review.',1;
DROP TABLE #qa_demo_expected_order_checks;
DROP TABLE #qa_demo_expected_job_checks;
COMMIT TRANSACTION;
