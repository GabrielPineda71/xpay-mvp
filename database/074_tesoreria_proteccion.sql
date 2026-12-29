-- A persistent guard latch, never a balance or permission to spend.
-- Once enabled, configuration cannot silently remove pooled-account coverage.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
BEGIN TRY
 BEGIN TRANSACTION;
 DECLARE @locked INT;
 EXEC @locked=sys.sp_getapplock @Resource=N'XPAY:SCHEMA:TESORERIA:ENFORCEMENT',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000;
 IF @locked<0 THROW 51174,N'El control persistente de Tesorería está ocupado.',1;
 IF OBJECT_ID(N'dbo.tesoreria_enforcement') IS NOT NULL AND OBJECT_ID(N'dbo.tesoreria_enforcement',N'U') IS NULL
  THROW 51174,N'El control persistente no es una tabla compatible.',1;
 DECLARE @trigger NVARCHAR(MAX)=N'CREATE TRIGGER dbo.TR_tesoreria_enforcement_irreversible ON dbo.tesoreria_enforcement AFTER UPDATE,DELETE AS
BEGIN
 SET NOCOUNT ON;
 IF EXISTS(SELECT 1 FROM deleted d LEFT JOIN inserted i ON i.id_control=d.id_control WHERE i.id_control IS NULL OR (d.activada=1 AND(i.activada<>1 OR i.fecha_activacion<>d.fecha_activacion)))
 THROW 51174,N''La cobertura activa no puede retirarse mediante configuración.'',1;
END';
 IF OBJECT_ID(N'dbo.tesoreria_enforcement',N'U') IS NULL
 BEGIN
 CREATE TABLE dbo.tesoreria_enforcement(
  id_control tinyint NOT NULL CONSTRAINT PK_tesoreria_enforcement PRIMARY KEY,
  activada bit NOT NULL,
  fecha_activacion datetime2(7) NULL,
  CONSTRAINT CK_tesoreria_enforcement_unico CHECK(id_control=1),
  CONSTRAINT CK_tesoreria_enforcement_fecha CHECK((activada=0 AND fecha_activacion IS NULL) OR (activada=1 AND fecha_activacion IS NOT NULL))
 );
 INSERT dbo.tesoreria_enforcement VALUES(1,0,NULL);
 EXEC sys.sp_executesql @trigger;
 END;
 IF (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.tesoreria_enforcement'))<>3
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.tesoreria_enforcement') AND name='id_control' AND TYPE_NAME(user_type_id)='tinyint' AND is_nullable=0)
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.tesoreria_enforcement') AND name='activada' AND TYPE_NAME(user_type_id)='bit' AND is_nullable=0)
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.tesoreria_enforcement') AND name='fecha_activacion' AND TYPE_NAME(user_type_id)='datetime2' AND scale=7 AND is_nullable=1)
 OR (SELECT COUNT(*) FROM dbo.tesoreria_enforcement)<>1
 OR NOT EXISTS(SELECT 1 FROM dbo.tesoreria_enforcement WHERE id_control=1)
 OR EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.tesoreria_enforcement') AND(is_identity<>0 OR is_computed<>0 OR generated_always_type<>0 OR is_sparse<>0 OR is_hidden<>0))
 THROW 51174,N'El control persistente de Tesorería requiere revisión.',1;
 IF NOT EXISTS(SELECT 1 FROM sys.indexes i WHERE i.object_id=OBJECT_ID('dbo.tesoreria_enforcement') AND i.name='PK_tesoreria_enforcement' AND i.is_primary_key=1 AND i.is_unique=1 AND i.is_disabled=0 AND i.has_filter=0 AND i.ignore_dup_key=0
  AND (SELECT COUNT(*) FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id)=1
  AND EXISTS(SELECT 1 FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.key_ordinal=1 AND k.is_descending_key=0 AND c.name='id_control'))
 OR (SELECT COUNT(*) FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.tesoreria_enforcement') AND name IN('CK_tesoreria_enforcement_unico','CK_tesoreria_enforcement_fecha') AND is_disabled=0 AND is_not_trusted=0)<>2
 THROW 51174,N'Faltan garantías del control persistente.',1;
 DECLARE @checks TABLE(n SYSNAME,expr NVARCHAR(MAX));
 INSERT @checks VALUES('CK_tesoreria_enforcement_unico',N'id_control=1'),
 ('CK_tesoreria_enforcement_fecha',N'(activada=0 AND fecha_activacion IS NULL) OR (activada=1 AND fecha_activacion IS NOT NULL)');
 DECLARE @n SYSNAME,@expr NVARCHAR(MAX),@expected NVARCHAR(MAX),@ddl NVARCHAR(MAX);
 DECLARE checks_enforcement CURSOR LOCAL FAST_FORWARD FOR SELECT n,expr FROM @checks;
 OPEN checks_enforcement; FETCH NEXT FROM checks_enforcement INTO @n,@expr;
 WHILE @@FETCH_STATUS=0
 BEGIN
  SET @expected=NULL;
  SET @ddl=N'SELECT TOP(0) * INTO #tes_enforcement_expected FROM dbo.tesoreria_enforcement; ALTER TABLE #tes_enforcement_expected ADD CHECK('+@expr+N'); SELECT @out=definition FROM tempdb.sys.check_constraints WHERE parent_object_id=OBJECT_ID(''tempdb..#tes_enforcement_expected''); DROP TABLE #tes_enforcement_expected;';
  EXEC sys.sp_executesql @ddl,N'@out NVARCHAR(MAX) OUTPUT',@out=@expected OUTPUT;
  IF @expected IS NULL OR NOT EXISTS(SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id=OBJECT_ID('dbo.tesoreria_enforcement') AND c.name=@n AND c.is_disabled=0 AND c.is_not_trusted=0 AND c.is_not_for_replication=0 AND CONVERT(VARBINARY(MAX),c.definition)=CONVERT(VARBINARY(MAX),@expected))
   THROW 51174,N'Las garantías del control persistente son incompatibles.',1;
  FETCH NEXT FROM checks_enforcement INTO @n,@expr;
 END;
 CLOSE checks_enforcement; DEALLOCATE checks_enforcement;
 IF NOT EXISTS(SELECT 1 FROM sys.triggers t JOIN sys.sql_modules m ON m.object_id=t.object_id WHERE t.object_id=OBJECT_ID('dbo.TR_tesoreria_enforcement_irreversible')
  AND t.parent_id=OBJECT_ID('dbo.tesoreria_enforcement') AND t.is_disabled=0 AND t.is_instead_of_trigger=0 AND m.uses_ansi_nulls=1 AND m.uses_quoted_identifier=1
  AND CONVERT(VARBINARY(MAX),OBJECT_DEFINITION(t.object_id))=CONVERT(VARBINARY(MAX),@trigger))
 OR EXISTS(SELECT 1 FROM sys.triggers t WHERE t.parent_id=OBJECT_ID('dbo.tesoreria_enforcement') AND t.is_disabled=0 AND t.name<>'TR_tesoreria_enforcement_irreversible')
  THROW 51174,N'Falta la protección exacta del control persistente.',1;
 COMMIT TRANSACTION;
END TRY
BEGIN CATCH
 IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;
 THROW;
END CATCH;
