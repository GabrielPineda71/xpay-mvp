-- Conserva cada emisión de QR estático y permite una sola vigente por Wallet.
-- Orden: 052 y 060 -> 075 (sólo esquema) -> API con selección EsVigente.
-- Ningún saldo, asiento, pago, referencia o payload existente se reescribe.
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
BEGIN TRY
 BEGIN TRANSACTION;
 DECLARE @lock INT;
 EXEC @lock=sys.sp_getapplock @Resource=N'XPAY:SCHEMA:WALLET_QR:VIGENCIA',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000;
 IF @lock<0 THROW 59750,N'El esquema de QR de Wallet está ocupado.',1;
 DECLARE @qr INT=OBJECT_ID(N'dbo.wallet_recarga_breb_qrs',N'U'),@recarga INT=OBJECT_ID(N'dbo.wallet_recargas_breb',N'U');
 IF @qr IS NULL OR @recarga IS NULL OR OBJECT_ID(N'dbo.wallets',N'U') IS NULL OR OBJECT_ID(N'dbo.usuarios',N'U') IS NULL
  OR OBJECT_ID(N'dbo.wallet_recargas_breb_inbox',N'U') IS NULL
  THROW 59750,N'Migración 075 requiere el esquema de recargas 052 y 060.',1;
 DECLARE @instalada BIT=CASE WHEN COL_LENGTH('dbo.wallet_recarga_breb_qrs','es_vigente') IS NULL THEN 0 ELSE 1 END;
 IF (SELECT COUNT(*) FROM sys.columns WHERE object_id=@qr)<>13+CONVERT(INT,@instalada)
  OR EXISTS(SELECT 1 FROM sys.columns WHERE object_id=@qr AND(is_computed<>0 OR generated_always_type<>0 OR is_sparse<>0 OR is_hidden<>0))
  THROW 59750,N'La forma del QR de Wallet requiere revisión.',1;
 IF EXISTS(
  SELECT 1 FROM(VALUES
   ('id_recarga_qr','bigint',8,0,1),('id_wallet','bigint',8,0,0),('id_usuario','bigint',8,0,0),
   ('referencia','varchar',17,0,0),('estado','varchar',20,0,0),('passport_account_id','varchar',36,0,0),
   ('passport_customer_id','varchar',36,0,0),('passport_key_id','varchar',36,0,0),('passport_qr_id','nvarchar',200,1,0),
   ('qr_code_data','nvarchar',8000,1,0),('fecha_creacion','datetime2',8,0,0),('fecha_intento','datetime2',8,1,0),('fecha_generacion','datetime2',8,1,0)
  )e(nombre,tipo,longitud,nulo,identidad)
  LEFT JOIN sys.columns c ON c.object_id=@qr AND c.name=e.nombre
  WHERE c.column_id IS NULL OR TYPE_NAME(c.user_type_id)<>e.tipo OR c.max_length<>e.longitud OR c.is_nullable<>e.nulo OR c.is_identity<>e.identidad
   OR(e.tipo='datetime2' AND c.scale<>7)
 ) THROW 59750,N'Las columnas originales del QR de Wallet son incompatibles.',1;
 -- Claves inmutables de identidad, referencia y relación histórica QR/Wallet.
 IF EXISTS(
  SELECT 1 FROM(VALUES('pk_wrbq','id_recarga_qr',1,1),('uq_wrbq_referencia','referencia',0,1),
   ('uq_wrbq_qr_wallet','id_recarga_qr',0,2))e(nombre,primera,primaria,total)
  LEFT JOIN sys.indexes i ON i.object_id=@qr AND i.name=e.nombre
  WHERE i.index_id IS NULL OR i.is_unique<>1 OR i.is_disabled<>0 OR i.has_filter<>0 OR i.ignore_dup_key<>0
   OR i.is_primary_key<>e.primaria OR i.is_hypothetical<>0
   OR ISNULL(INDEX_COL('dbo.wallet_recarga_breb_qrs',i.index_id,1),'')<>e.primera
   OR(SELECT COUNT(*)FROM sys.index_columns c WHERE c.object_id=@qr AND c.index_id=i.index_id)<>e.total
   OR EXISTS(SELECT 1 FROM sys.index_columns c WHERE c.object_id=@qr AND c.index_id=i.index_id AND(c.is_included_column<>0 OR c.is_descending_key<>0))
   OR(e.nombre='uq_wrbq_qr_wallet' AND ISNULL(INDEX_COL('dbo.wallet_recarga_breb_qrs',i.index_id,2),'')<>'id_wallet')
 ) THROW 59750,N'Faltan las claves originales del historial QR.',1;
 IF EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=@qr AND is_unique=1 AND name NOT IN('pk_wrbq','uq_wrbq_referencia','uq_wrbq_qr_wallet','uq_wrbq_wallet'))
  THROW 59750,N'Hay una garantía de unicidad QR no reconocida.',1;
 DECLARE @walletIndex INT=(SELECT index_id FROM sys.indexes WHERE object_id=@qr AND name='uq_wrbq_wallet');
 IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=@qr AND i.index_id=@walletIndex AND i.is_unique=1 AND i.is_disabled=0
   AND i.is_hypothetical=0 AND i.ignore_dup_key=0 AND i.is_primary_key=0
   AND i.is_unique_constraint=CASE WHEN @instalada=0 THEN 1 ELSE 0 END AND i.has_filter=@instalada
   AND INDEX_COL('dbo.wallet_recarga_breb_qrs',i.index_id,1)='id_wallet'
   AND(SELECT COUNT(*)FROM sys.index_columns c WHERE c.object_id=@qr AND c.index_id=i.index_id)=1
   AND NOT EXISTS(SELECT 1 FROM sys.index_columns c WHERE c.object_id=@qr AND c.index_id=i.index_id AND(c.is_included_column<>0 OR c.is_descending_key<>0))
   AND(@instalada=0 OR REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(i.filter_definition),'[',''),']',''),'(',''),')',''),' ',''),CHAR(9),''),CHAR(10),''),CHAR(13),'')='ES_VIGENTE=1'))
  THROW 59750,N'La unicidad QR por Wallet no corresponde a una versión conocida.',1;
 IF @instalada=1 AND NOT EXISTS(
  SELECT 1 FROM sys.columns c JOIN sys.default_constraints d ON d.parent_object_id=c.object_id AND d.parent_column_id=c.column_id
  WHERE c.object_id=@qr AND c.name='es_vigente' AND TYPE_NAME(c.user_type_id)='bit' AND c.is_nullable=0 AND c.is_identity=0
   AND d.name='df_wrbq_es_vigente' AND REPLACE(REPLACE(REPLACE(d.definition,'(',''),')',''),' ','')='1'
 ) THROW 59750,N'La columna de vigencia requiere BIT NOT NULL y el default original.',1;
 -- Las FK se conservan; no se permite que una dependencia desconocida utilice
 -- la antigua unicidad global de Wallet que se va a sustituir.
 IF EXISTS(
  SELECT 1 FROM(VALUES
   ('dbo.wallet_recarga_breb_qrs','fk_wrbq_wallet','dbo.wallets','id_wallet','id_wallet',1,1),
   ('dbo.wallet_recarga_breb_qrs','fk_wrbq_usuario','dbo.usuarios','id_usuario','id_usuario',1,1),
   ('dbo.wallet_recargas_breb','fk_wrb_qr_wallet','dbo.wallet_recarga_breb_qrs','id_recarga_qr','id_recarga_qr',1,2),
   ('dbo.wallet_recargas_breb','fk_wrb_qr_wallet','dbo.wallet_recarga_breb_qrs','id_wallet','id_wallet',2,2)
  )e(tabla,nombre,padre,columna,columna_padre,ordinal,total)
  LEFT JOIN sys.foreign_keys f ON f.parent_object_id=OBJECT_ID(e.tabla) AND f.name=e.nombre
  LEFT JOIN sys.foreign_key_columns c ON c.constraint_object_id=f.object_id AND c.constraint_column_id=e.ordinal
  WHERE f.object_id IS NULL OR f.is_disabled<>0 OR f.is_not_trusted<>0 OR f.is_not_for_replication<>0
   OR f.delete_referential_action<>0 OR f.update_referential_action<>0 OR f.referenced_object_id<>OBJECT_ID(e.padre)
   OR ISNULL(COL_NAME(c.parent_object_id,c.parent_column_id),'')<>e.columna
   OR ISNULL(COL_NAME(c.referenced_object_id,c.referenced_column_id),'')<>e.columna_padre
   OR(SELECT COUNT(*)FROM sys.foreign_key_columns z WHERE z.constraint_object_id=f.object_id)<>e.total
 ) THROW 59750,N'Las relaciones del historial QR requieren revisión.',1;
 IF EXISTS(SELECT 1 FROM sys.foreign_keys f WHERE(f.parent_object_id=@qr AND f.name NOT IN('fk_wrbq_wallet','fk_wrbq_usuario'))
    OR(f.referenced_object_id=@qr AND(f.parent_object_id<>@recarga OR f.name<>'fk_wrb_qr_wallet')))
  THROW 59750,N'Existe una dependencia QR no reconocida; no se altera el esquema.',1;
 IF EXISTS(SELECT 1 FROM sys.triggers WHERE parent_id=@qr AND is_disabled=0)
  THROW 59750,N'Existe un disparador QR no reconocido.',1;
 IF (SELECT COUNT(*)FROM sys.check_constraints WHERE parent_object_id=@qr)<>3
  THROW 59750,N'Las reglas del QR de Wallet requieren revisión.',1;
 DECLARE @checks TABLE(nombre SYSNAME,expr NVARCHAR(MAX));
 INSERT @checks VALUES('ck_wrbq_referencia',N'LEN(referencia)=17 AND LEFT(referencia,1)=''W'' AND referencia NOT LIKE ''%[^0-9A-Z]%'' AND referencia NOT LIKE ''%P%'''),
  ('ck_wrbq_estado',N'estado IN(''PENDIENTE'',''GENERANDO'',''ACTIVO'')'),
  ('ck_wrbq_activo',N'estado<>''ACTIVO'' OR(passport_qr_id IS NOT NULL AND qr_code_data IS NOT NULL AND fecha_generacion IS NOT NULL)');
 DECLARE @name SYSNAME,@expr NVARCHAR(MAX),@expected NVARCHAR(MAX),@ddl NVARCHAR(MAX);
 DECLARE check_qr_vigencia CURSOR LOCAL FAST_FORWARD FOR SELECT nombre,expr FROM @checks;
 OPEN check_qr_vigencia;FETCH NEXT FROM check_qr_vigencia INTO @name,@expr;
 WHILE @@FETCH_STATUS=0
 BEGIN
  SET @expected=NULL;
  SET @ddl=N'SELECT TOP(0)*INTO #wrbq_expected FROM dbo.wallet_recarga_breb_qrs;ALTER TABLE #wrbq_expected ADD CHECK('+@expr+N');SELECT @out=definition FROM tempdb.sys.check_constraints WHERE parent_object_id=OBJECT_ID(''tempdb..#wrbq_expected'');DROP TABLE #wrbq_expected;';
  EXEC sys.sp_executesql @ddl,N'@out NVARCHAR(MAX) OUTPUT',@out=@expected OUTPUT;
  IF @expected IS NULL OR NOT EXISTS(SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id=@qr AND c.name=@name AND c.is_disabled=0 AND c.is_not_trusted=0 AND c.is_not_for_replication=0 AND CONVERT(VARBINARY(MAX),UPPER(REPLACE(REPLACE(REPLACE(REPLACE(c.definition,' ',''),CHAR(9),''),CHAR(10),''),CHAR(13),'')))=CONVERT(VARBINARY(MAX),UPPER(REPLACE(REPLACE(REPLACE(REPLACE(@expected,' ',''),CHAR(9),''),CHAR(10),''),CHAR(13),''))))
   THROW 59750,N'Una regla del QR existente es incompatible; no se repara en silencio.',1;
  FETCH NEXT FROM check_qr_vigencia INTO @name,@expr;
 END;
 CLOSE check_qr_vigencia;DEALLOCATE check_qr_vigencia;
 IF @instalada=0
 BEGIN
  IF EXISTS(SELECT id_wallet FROM dbo.wallet_recarga_breb_qrs GROUP BY id_wallet HAVING COUNT_BIG(*)>1)
   THROW 59750,N'Existen varias emisiones sin vigencia; se requiere revisión previa.',1;
  ALTER TABLE dbo.wallet_recarga_breb_qrs ADD es_vigente BIT NOT NULL CONSTRAINT df_wrbq_es_vigente DEFAULT(1) WITH VALUES;
  ALTER TABLE dbo.wallet_recarga_breb_qrs DROP CONSTRAINT uq_wrbq_wallet;
  EXEC sys.sp_executesql N'CREATE UNIQUE INDEX uq_wrbq_wallet ON dbo.wallet_recarga_breb_qrs(id_wallet) WHERE es_vigente=1;';
 END;
 -- El nuevo filtro debe proteger exactamente una fila vigente por Wallet.
 IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=@qr AND name='uq_wrbq_wallet' AND is_unique=1 AND is_unique_constraint=0
  AND is_disabled=0 AND ignore_dup_key=0 AND has_filter=1 AND INDEX_COL('dbo.wallet_recarga_breb_qrs',index_id,1)='id_wallet'
  AND INDEX_COL('dbo.wallet_recarga_breb_qrs',index_id,2) IS NULL
  AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(UPPER(filter_definition),'[',''),']',''),'(',''),')',''),' ','')='ES_VIGENTE=1')
  THROW 59750,N'No quedó instalada la unicidad del QR vigente.',1;
 EXEC sys.sp_executesql N'IF EXISTS(SELECT id_wallet FROM dbo.wallet_recarga_breb_qrs WHERE es_vigente=1 GROUP BY id_wallet HAVING COUNT_BIG(*)>1) THROW 59750,N''Existen varios QR vigentes para la misma Wallet.'',1;';
 COMMIT TRANSACTION;
END TRY
BEGIN CATCH
 IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;
 THROW;
END CATCH;
