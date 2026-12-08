/* One POS invoice per merchant/location. Additive metadata only: never deletes,
   rewrites or merges existing orders, accounts, authorizations or money. */
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
SET XACT_ABORT ON;
BEGIN TRANSACTION;
DECLARE @migration_lock INT;
EXEC @migration_lock=sys.sp_getapplock @Resource=N'XPAY:MIGRACION:068',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000;
IF @migration_lock<0 THROW 51068,N'Pasarela POS: migracion ocupada.',1;
IF OBJECT_ID(N'dbo.comercio_pasarela_cobros',N'U') IS NULL
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.comercio_pasarela_cobros')
  AND name=N'referencia_pedido' AND TYPE_NAME(user_type_id)=N'nvarchar' AND max_length=160
  AND is_nullable=0 AND is_computed=0 AND collation_name=N'Latin1_General_100_BIN2')
 OR (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.comercio_pasarela_cobros')
  AND name IN(N'id_comercio',N'id_establecimiento',N'id_integracion') AND TYPE_NAME(user_type_id)=N'bigint' AND is_computed=0)<>3
 THROW 51068,N'Pasarela POS: requiere esquema 063 compatible; no se reparo.',1;

IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.comercio_pasarela_cobros') AND name=N'uq_pasarela_cobro_pedido_pos')
BEGIN
 IF EXISTS(SELECT 1 FROM dbo.comercio_pasarela_cobros WITH(UPDLOCK,HOLDLOCK)
  WHERE id_integracion IS NULL GROUP BY id_comercio,id_establecimiento,referencia_pedido HAVING COUNT_BIG(*)>1)
  THROW 51068,N'Pasarela POS: existen facturas duplicadas; requiere revision sin modificar pedidos.',1;
 CREATE UNIQUE INDEX uq_pasarela_cobro_pedido_pos
  ON dbo.comercio_pasarela_cobros(id_comercio,id_establecimiento,referencia_pedido)
  WHERE id_integracion IS NULL;
END;

-- SQL Server serializes the expected filter; compare its full binary text so
-- grouping, literal whitespace or a broadened predicate cannot pass reentry.
CREATE TABLE #pasarela_pos_filter_068(id_integracion BIGINT NULL,id_comercio BIGINT NOT NULL);
CREATE INDEX expected_filter ON #pasarela_pos_filter_068(id_comercio) WHERE id_integracion IS NULL;
DECLARE @expected_filter NVARCHAR(MAX)=(SELECT filter_definition FROM tempdb.sys.indexes
 WHERE object_id=OBJECT_ID(N'tempdb..#pasarela_pos_filter_068') AND name=N'expected_filter');
IF NOT EXISTS(SELECT 1 FROM sys.indexes i
 WHERE i.object_id=OBJECT_ID(N'dbo.comercio_pasarela_cobros') AND i.name=N'uq_pasarela_cobro_pedido_pos'
  AND i.is_unique=1 AND i.is_primary_key=0 AND i.is_unique_constraint=0 AND i.type=2
  AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.has_filter=1
  AND CONVERT(VARBINARY(MAX),i.filter_definition)=CONVERT(VARBINARY(MAX),@expected_filter)
  AND (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),N',') WITHIN GROUP(ORDER BY k.key_ordinal)
   FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id
   WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.key_ordinal>0)=N'id_comercio,id_establecimiento,referencia_pedido'
  AND (SELECT COUNT(*) FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id)=3
  AND NOT EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id
   AND (k.is_included_column=1 OR k.is_descending_key=1)))
 THROW 51068,N'Pasarela POS: identidad unica incompatible; no se reparo.',1;
DROP TABLE #pasarela_pos_filter_068;
COMMIT TRANSACTION;
