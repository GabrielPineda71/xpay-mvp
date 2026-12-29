-- Technical concurrency generation only: no customer data or monetary opening.
-- Install after 070; activation remains a separate, default-closed setting.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
BEGIN TRY
 BEGIN TRANSACTION;
 IF OBJECT_ID(N'dbo.tesoreria_control_cuenta') IS NOT NULL AND OBJECT_ID(N'dbo.tesoreria_control_cuenta',N'U') IS NULL
    THROW 51171,N'El control de cobertura no es una tabla compatible.',1;
 IF OBJECT_ID(N'dbo.tesoreria_control_cuenta',N'U') IS NULL
 BEGIN
  CREATE TABLE dbo.tesoreria_control_cuenta (
   id_control TINYINT NOT NULL CONSTRAINT PK_tesoreria_control_cuenta PRIMARY KEY,
   version BIGINT NOT NULL,
   fecha_actualizacion DATETIME2(7) NOT NULL,
   CONSTRAINT CK_tesoreria_control_unico CHECK(id_control=1),
   CONSTRAINT CK_tesoreria_control_version CHECK(version>=0)
  );
  INSERT dbo.tesoreria_control_cuenta(id_control,version,fecha_actualizacion)
  VALUES(1,0,SYSUTCDATETIME());
 END;
 DECLARE @columns TABLE(n SYSNAME,t SYSNAME,l SMALLINT,p TINYINT,s TINYINT);
 INSERT @columns VALUES('id_control','tinyint',1,3,0),('version','bigint',8,19,0),('fecha_actualizacion','datetime2',8,27,7);
 IF (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.tesoreria_control_cuenta'))<>3
 OR EXISTS(SELECT 1 FROM @columns x LEFT JOIN sys.columns c
   ON c.object_id=OBJECT_ID('dbo.tesoreria_control_cuenta') AND c.name=x.n
   WHERE c.column_id IS NULL OR TYPE_NAME(c.user_type_id)<>x.t OR c.max_length<>x.l OR c.precision<>x.p OR c.scale<>x.s
      OR c.is_nullable=1 OR c.is_identity=1 OR c.is_computed=1)
    THROW 51171,N'Las columnas del control de cobertura son incompatibles.',1;
 IF NOT EXISTS(SELECT 1 FROM sys.indexes i
   WHERE i.object_id=OBJECT_ID('dbo.tesoreria_control_cuenta') AND i.name='PK_tesoreria_control_cuenta'
     AND i.is_primary_key=1 AND i.is_unique=1 AND i.is_disabled=0 AND i.is_hypothetical=0 AND i.type=1
     AND (SELECT COUNT(*) FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id)=1
     AND EXISTS(SELECT 1 FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id
       WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.key_ordinal=1 AND k.is_descending_key=0 AND c.name='id_control'))
    THROW 51171,N'La clave del control de cobertura es incompatible.',1;
 IF EXISTS(SELECT 1 FROM sys.triggers WHERE parent_id=OBJECT_ID('dbo.tesoreria_control_cuenta') AND is_disabled=0)
    THROW 51171,N'El control de cobertura tiene un trigger no previsto.',1;
 -- Canonicalize reviewed expressions, preserving parentheses and grouping.
 DECLARE @checks TABLE(n SYSNAME,expected NVARCHAR(MAX));
 INSERT @checks VALUES('CK_tesoreria_control_unico',N'id_control=1'),('CK_tesoreria_control_version',N'version>=0');
 DECLARE @name SYSNAME,@expression NVARCHAR(MAX),@canonical NVARCHAR(MAX),@compile NVARCHAR(MAX);
 DECLARE reviewed_control_checks CURSOR LOCAL FAST_FORWARD FOR SELECT n,expected FROM @checks;
 OPEN reviewed_control_checks;FETCH NEXT FROM reviewed_control_checks INTO @name,@expression;
 WHILE @@FETCH_STATUS=0
 BEGIN
  SET @canonical=NULL;
  SET @compile=N'CREATE TABLE #tes_control_reviewed(id_control TINYINT NULL,version BIGINT NULL,CHECK('+@expression+N'));
    SELECT @out=definition FROM tempdb.sys.check_constraints WHERE parent_object_id=OBJECT_ID(''tempdb..#tes_control_reviewed'');DROP TABLE #tes_control_reviewed;';
  EXEC sys.sp_executesql @compile,N'@out NVARCHAR(MAX) OUTPUT',@out=@canonical OUTPUT;
  IF @canonical IS NULL THROW 51171,N'No se pudo comprobar el control de cobertura.',1;
  UPDATE @checks SET expected=@canonical WHERE n=@name;
  FETCH NEXT FROM reviewed_control_checks INTO @name,@expression;
 END;
 CLOSE reviewed_control_checks;DEALLOCATE reviewed_control_checks;
 IF EXISTS(SELECT 1 FROM @checks x LEFT JOIN sys.check_constraints c
   ON c.parent_object_id=OBJECT_ID('dbo.tesoreria_control_cuenta') AND c.name=x.n
   WHERE c.object_id IS NULL OR c.is_disabled=1 OR c.is_not_trusted=1 OR CONVERT(VARBINARY(MAX),c.definition)<>CONVERT(VARBINARY(MAX),x.expected))
    THROW 51171,N'Los controles de cobertura son incompatibles.',1;
 IF (SELECT COUNT(*) FROM dbo.tesoreria_control_cuenta)<>1
    OR NOT EXISTS(SELECT 1 FROM dbo.tesoreria_control_cuenta WHERE id_control=1 AND version>=0)
    THROW 51171,N'Control de cobertura incompleto.',1;
 COMMIT TRANSACTION;
END TRY
BEGIN CATCH
 IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;
 THROW;
END CATCH;
