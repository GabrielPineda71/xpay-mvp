-- Operation-bound Bre-B destinations. No registration, role, balance or payment
-- is created by this migration. Old key-bound withdrawals remain unchanged.
-- Required session settings for filtered-index DDL/DML; no database-wide change.
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
SET XACT_ABORT ON;
BEGIN TRY
 BEGIN TRANSACTION;
 IF OBJECT_ID('dbo.passport_breb_retiros','U') IS NULL OR OBJECT_ID('dbo.usuarios','U') IS NULL
    OR OBJECT_ID('dbo.wallets','U') IS NULL OR OBJECT_ID('dbo.comercios','U') IS NULL
    THROW 59670, N'Faltan tablas requeridas para destinos Bre-B.', 1;
 DECLARE @existing BIT=CASE WHEN OBJECT_ID('dbo.passport_breb_destinos_operacion','U') IS NULL THEN 0 ELSE 1 END;
 IF @existing=0 AND COL_LENGTH('dbo.passport_breb_retiros','id_destino_operacion') IS NOT NULL
    THROW 59671,N'Esquema parcial de destinos Bre-B; no se repara automáticamente.',1;
 IF @existing=1 AND (COL_LENGTH('dbo.passport_breb_retiros','id_destino_operacion') IS NULL
    OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.passport_breb_retiros') AND name='id_breb_llave' AND is_nullable=1)
    OR NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.passport_breb_retiros') AND name='CK_breb_retiro_destino_unico')
    OR NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.passport_breb_retiros') AND name='FK_breb_retiro_destino_scope')
    OR NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.passport_breb_retiros') AND name='UX_breb_retiro_destino'))
    THROW 59671,N'Esquema parcial de destinos Bre-B; no se repara automáticamente.',1;
 IF OBJECT_ID('dbo.passport_breb_destinos_operacion','U') IS NULL
 BEGIN
  CREATE TABLE dbo.passport_breb_destinos_operacion(
   id_destino_operacion UNIQUEIDENTIFIER NOT NULL,
   id_usuario_actor BIGINT NOT NULL,
   id_wallet BIGINT NOT NULL,
   tipo_sujeto NVARCHAR(10) NOT NULL,
   id_comercio BIGINT NULL,
   monto DECIMAL(18,2) NOT NULL,
   moneda NVARCHAR(3) NOT NULL,
   key_type NVARCHAR(10) NOT NULL,
   key_value_hash NVARCHAR(64) NOT NULL,
   key_value_masked NVARCHAR(100) NOT NULL,
   titular_nombre_masked NVARCHAR(100) NOT NULL,
   entidad_financiera NVARCHAR(150) NOT NULL,
   cuenta_masked NVARCHAR(50) NOT NULL,
   passport_resolution_id NVARCHAR(100) NOT NULL,
   fecha_creacion DATETIME2 NOT NULL,
   fecha_expiracion DATETIME2 NOT NULL,
   fecha_consumo DATETIME2 NULL,
   CONSTRAINT PK_breb_destino_operacion PRIMARY KEY(id_destino_operacion),
   CONSTRAINT UQ_breb_destino_scope UNIQUE(id_destino_operacion,id_wallet,tipo_sujeto,id_usuario_actor),
   CONSTRAINT UQ_breb_destino_resolution UNIQUE(passport_resolution_id),
   CONSTRAINT FK_breb_destino_usuario FOREIGN KEY(id_usuario_actor) REFERENCES dbo.usuarios(id_usuario),
   CONSTRAINT FK_breb_destino_wallet FOREIGN KEY(id_wallet) REFERENCES dbo.wallets(id_wallet),
   CONSTRAINT FK_breb_destino_comercio FOREIGN KEY(id_comercio) REFERENCES dbo.comercios(id_comercio),
   CONSTRAINT CK_breb_destino_sujeto CHECK((tipo_sujeto='USUARIO' AND id_comercio IS NULL) OR (tipo_sujeto='COMERCIO' AND id_comercio IS NOT NULL)),
   CONSTRAINT CK_breb_destino_monto CHECK(monto>0 AND moneda='COP'),
   CONSTRAINT CK_breb_destino_key CHECK((key_type='ID' OR key_type='PHONE' OR key_type='EMAIL' OR key_type='ALPHA' OR key_type='BCODE') AND LEN(key_value_hash)=64),
   CONSTRAINT CK_breb_destino_vigencia CHECK(fecha_expiracion>fecha_creacion AND fecha_expiracion<=DATEADD(MINUTE,5,fecha_creacion) AND (fecha_consumo IS NULL OR fecha_consumo>=fecha_creacion))
  );
  CREATE INDEX IX_breb_destino_actor_fecha ON dbo.passport_breb_destinos_operacion(id_usuario_actor,fecha_creacion);
 END;
 IF COL_LENGTH('dbo.passport_breb_retiros','id_destino_operacion') IS NULL
    ALTER TABLE dbo.passport_breb_retiros ADD id_destino_operacion UNIQUEIDENTIFIER NULL;
 IF EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.passport_breb_retiros') AND name='id_breb_llave' AND is_nullable=0)
    ALTER TABLE dbo.passport_breb_retiros ALTER COLUMN id_breb_llave BIGINT NULL;
 IF NOT EXISTS(SELECT 1 FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.passport_breb_retiros') AND name='FK_breb_retiro_destino_scope')
    EXEC sys.sp_executesql N'ALTER TABLE dbo.passport_breb_retiros WITH CHECK ADD CONSTRAINT FK_breb_retiro_destino_scope
      FOREIGN KEY(id_destino_operacion,id_wallet,tipo_sujeto,created_by_usuario) REFERENCES dbo.passport_breb_destinos_operacion(id_destino_operacion,id_wallet,tipo_sujeto,id_usuario_actor);';
 IF NOT EXISTS(SELECT 1 FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.passport_breb_retiros') AND name='CK_breb_retiro_destino_unico')
    EXEC sys.sp_executesql N'ALTER TABLE dbo.passport_breb_retiros WITH CHECK ADD CONSTRAINT CK_breb_retiro_destino_unico CHECK(
      (id_breb_llave IS NOT NULL AND id_destino_operacion IS NULL) OR
      (id_breb_llave IS NULL AND id_destino_operacion IS NOT NULL AND created_by_usuario IS NOT NULL AND
       ((tipo_sujeto=''USUARIO'' AND id_usuario=created_by_usuario AND id_usuario IS NOT NULL AND id_comercio IS NULL) OR
        (tipo_sujeto=''COMERCIO'' AND id_usuario IS NULL AND id_comercio IS NOT NULL))));';
 IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.passport_breb_retiros') AND name='UX_breb_retiro_destino')
    EXEC sys.sp_executesql N'CREATE UNIQUE INDEX UX_breb_retiro_destino ON dbo.passport_breb_retiros(id_destino_operacion) WHERE id_destino_operacion IS NOT NULL;';

 -- Validate exact column metadata. Pre-existing hostile/partial objects stop;
 -- there are no data repairs, seed writes, reseeds or disabled constraints.
 DECLARE @columns TABLE(n SYSNAME,t SYSNAME,l SMALLINT,p TINYINT,s TINYINT,nullable BIT);
 INSERT @columns VALUES
 ('id_destino_operacion','uniqueidentifier',16,0,0,0),('id_usuario_actor','bigint',8,19,0,0),('id_wallet','bigint',8,19,0,0),
 ('tipo_sujeto','nvarchar',20,0,0,0),('id_comercio','bigint',8,19,0,1),('monto','decimal',9,18,2,0),('moneda','nvarchar',6,0,0,0),
 ('key_type','nvarchar',20,0,0,0),('key_value_hash','nvarchar',128,0,0,0),('key_value_masked','nvarchar',200,0,0,0),
 ('titular_nombre_masked','nvarchar',200,0,0,0),('entidad_financiera','nvarchar',300,0,0,0),('cuenta_masked','nvarchar',100,0,0,0),
 ('passport_resolution_id','nvarchar',200,0,0,0),('fecha_creacion','datetime2',8,27,7,0),('fecha_expiracion','datetime2',8,27,7,0),('fecha_consumo','datetime2',8,27,7,1);
 IF (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.passport_breb_destinos_operacion'))<>(SELECT COUNT(*) FROM @columns)
 OR EXISTS(SELECT 1 FROM @columns x LEFT JOIN sys.columns c ON c.object_id=OBJECT_ID('dbo.passport_breb_destinos_operacion') AND c.name=x.n
 WHERE c.column_id IS NULL OR TYPE_NAME(c.user_type_id)<>x.t OR c.max_length<>x.l OR c.precision<>x.p OR c.scale<>x.s OR c.is_nullable<>x.nullable OR c.is_identity=1 OR c.is_computed=1)
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.passport_breb_retiros') AND name='id_destino_operacion' AND TYPE_NAME(user_type_id)='uniqueidentifier' AND is_nullable=1)
 OR NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID('dbo.passport_breb_retiros') AND name='id_breb_llave' AND TYPE_NAME(user_type_id)='bigint' AND is_nullable=1)
 THROW 59671,N'Las columnas de destinos Bre-B requieren revisión.',1;
 DECLARE @checks TABLE(tab SYSNAME,n SYSNAME,expected NVARCHAR(MAX));
 INSERT @checks VALUES
 ('passport_breb_destinos_operacion','CK_breb_destino_sujeto',N'(tipo_sujeto=''USUARIO'' AND id_comercio IS NULL) OR (tipo_sujeto=''COMERCIO'' AND id_comercio IS NOT NULL)'),
 ('passport_breb_destinos_operacion','CK_breb_destino_monto',N'monto>0 AND moneda=''COP'''),
 ('passport_breb_destinos_operacion','CK_breb_destino_key',N'key_type IN(''ID'',''PHONE'',''EMAIL'',''ALPHA'',''BCODE'') AND LEN(key_value_hash)=64'),
 ('passport_breb_destinos_operacion','CK_breb_destino_vigencia',N'fecha_expiracion>fecha_creacion AND fecha_expiracion<=DATEADD(MINUTE,5,fecha_creacion) AND (fecha_consumo IS NULL OR fecha_consumo>=fecha_creacion)'),
 ('passport_breb_retiros','CK_breb_retiro_destino_unico',N'(id_breb_llave IS NOT NULL AND id_destino_operacion IS NULL) OR (id_breb_llave IS NULL AND id_destino_operacion IS NOT NULL AND created_by_usuario IS NOT NULL AND ((tipo_sujeto=''USUARIO'' AND id_usuario=created_by_usuario AND id_usuario IS NOT NULL AND id_comercio IS NULL) OR (tipo_sujeto=''COMERCIO'' AND id_usuario IS NULL AND id_comercio IS NOT NULL)))');
 -- SQL Server expands IN to OR in catalog definitions; compare against its
 -- canonical expression by avoiding IN in the authored check above.
 UPDATE @checks SET expected=N'(key_type=''ID'' OR key_type=''PHONE'' OR key_type=''EMAIL'' OR key_type=''ALPHA'' OR key_type=''BCODE'') AND LEN(key_value_hash)=64' WHERE n='CK_breb_destino_key';
 -- Ask SQL Server to canonicalize the reviewed expressions; preserve every
 -- parenthesis so AND/OR regrouping can never pass the metadata check.
 DECLARE @checkName SYSNAME,@expression NVARCHAR(MAX),@canonical NVARCHAR(MAX),@compile NVARCHAR(MAX);
 DECLARE check_shapes CURSOR LOCAL FAST_FORWARD FOR SELECT n,expected FROM @checks;
 OPEN check_shapes;FETCH NEXT FROM check_shapes INTO @checkName,@expression;
 WHILE @@FETCH_STATUS=0
 BEGIN
  SET @canonical=NULL;
  SET @compile=N'CREATE TABLE #breb_reviewed_check(tipo_sujeto NVARCHAR(10) NULL,id_comercio BIGINT NULL,monto DECIMAL(18,2) NULL,moneda NVARCHAR(3) NULL,key_type NVARCHAR(10) NULL,key_value_hash NVARCHAR(64) NULL,fecha_creacion DATETIME2 NULL,fecha_expiracion DATETIME2 NULL,fecha_consumo DATETIME2 NULL,id_breb_llave BIGINT NULL,id_destino_operacion UNIQUEIDENTIFIER NULL,created_by_usuario BIGINT NULL,id_usuario BIGINT NULL,CHECK('+@expression+N'));
   SELECT @out=definition FROM tempdb.sys.check_constraints WHERE parent_object_id=OBJECT_ID(''tempdb..#breb_reviewed_check'');DROP TABLE #breb_reviewed_check;';
  EXEC sys.sp_executesql @compile,N'@out NVARCHAR(MAX) OUTPUT',@out=@canonical OUTPUT;
  IF @canonical IS NULL THROW 59671,N'No se pudo comprobar el control de destinos.',1;
  UPDATE @checks SET expected=@canonical WHERE n=@checkName;
  FETCH NEXT FROM check_shapes INTO @checkName,@expression;
 END;
 CLOSE check_shapes;DEALLOCATE check_shapes;
 IF EXISTS(SELECT 1 FROM @checks x LEFT JOIN sys.check_constraints c ON c.parent_object_id=OBJECT_ID('dbo.'+x.tab) AND c.name=x.n
 WHERE c.object_id IS NULL OR c.is_disabled=1 OR c.is_not_trusted=1 OR
 CONVERT(VARBINARY(MAX),c.definition)<>CONVERT(VARBINARY(MAX),x.expected))
 THROW 59671,N'Los controles de destinos Bre-B requieren revisión.',1;
 DECLARE @indexes TABLE(tab SYSNAME,n SYSNAME,cols NVARCHAR(400),uniq BIT,typ TINYINT,predicate NVARCHAR(100));
 INSERT @indexes VALUES('passport_breb_destinos_operacion','PK_breb_destino_operacion','id_destino_operacion',1,1,NULL),
 ('passport_breb_destinos_operacion','UQ_breb_destino_scope','id_destino_operacion,id_wallet,tipo_sujeto,id_usuario_actor',1,2,NULL),
 ('passport_breb_destinos_operacion','UQ_breb_destino_resolution','passport_resolution_id',1,2,NULL),
 ('passport_breb_destinos_operacion','IX_breb_destino_actor_fecha','id_usuario_actor,fecha_creacion',0,2,NULL),
 ('passport_breb_retiros','UX_breb_retiro_destino','id_destino_operacion',1,2,'id_destino_operacionisnotnull');
 IF EXISTS(SELECT 1 FROM @indexes x LEFT JOIN sys.indexes i ON i.object_id=OBJECT_ID('dbo.'+x.tab) AND i.name=x.n
 OUTER APPLY(SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY ic.key_ordinal) cols FROM sys.index_columns ic JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.key_ordinal>0) k
 WHERE i.index_id IS NULL OR i.is_unique<>x.uniq OR i.type<>x.typ OR i.is_disabled=1 OR i.is_hypothetical=1 OR k.cols<>x.cols
 OR ISNULL(LOWER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(i.filter_definition,'[',''),']',''),'(',''),')',''),' ','')),'')<>ISNULL(x.predicate,'')
 OR EXISTS(SELECT 1 FROM sys.index_columns ic WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id AND (ic.is_included_column=1 OR ic.is_descending_key=1)))
 THROW 59671,N'Los índices de destinos Bre-B requieren revisión.',1;
 DECLARE @fks TABLE(tab SYSNAME,n SYSNAME,target SYSNAME,cols NVARCHAR(400),refs NVARCHAR(400));
 INSERT @fks VALUES('passport_breb_destinos_operacion','FK_breb_destino_usuario','usuarios','id_usuario_actor','id_usuario'),
 ('passport_breb_destinos_operacion','FK_breb_destino_wallet','wallets','id_wallet','id_wallet'),
 ('passport_breb_destinos_operacion','FK_breb_destino_comercio','comercios','id_comercio','id_comercio'),
 ('passport_breb_retiros','FK_breb_retiro_llave','passport_breb_llaves','id_breb_llave','id_breb_llave'),
 ('passport_breb_retiros','FK_breb_retiro_wallet','wallets','id_wallet','id_wallet'),
 ('passport_breb_retiros','FK_breb_retiro_destino_scope','passport_breb_destinos_operacion','id_destino_operacion,id_wallet,tipo_sujeto,created_by_usuario','id_destino_operacion,id_wallet,tipo_sujeto,id_usuario_actor');
 IF EXISTS(SELECT 1 FROM @fks x LEFT JOIN sys.foreign_keys f ON f.parent_object_id=OBJECT_ID('dbo.'+x.tab) AND f.name=x.n
 OUTER APPLY(SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),p.name),',') WITHIN GROUP(ORDER BY fc.constraint_column_id) cols,STRING_AGG(CONVERT(NVARCHAR(MAX),r.name),',') WITHIN GROUP(ORDER BY fc.constraint_column_id) refs FROM sys.foreign_key_columns fc JOIN sys.columns p ON p.object_id=fc.parent_object_id AND p.column_id=fc.parent_column_id JOIN sys.columns r ON r.object_id=fc.referenced_object_id AND r.column_id=fc.referenced_column_id WHERE fc.constraint_object_id=f.object_id) k
 WHERE f.object_id IS NULL OR f.referenced_object_id<>OBJECT_ID('dbo.'+x.target) OR f.is_disabled=1 OR f.is_not_trusted=1 OR f.delete_referential_action<>0 OR f.update_referential_action<>0 OR k.cols<>x.cols OR k.refs<>x.refs)
 THROW 59671,N'Las relaciones de destinos Bre-B requieren revisión.',1;
 DECLARE @trigger NVARCHAR(MAX)=N'CREATE TRIGGER dbo.TR_breb_destino_inmutable ON dbo.passport_breb_destinos_operacion AFTER UPDATE AS
BEGIN
 SET NOCOUNT ON;
 IF EXISTS(SELECT id_destino_operacion,id_usuario_actor,id_wallet,CONVERT(VARBINARY(MAX),tipo_sujeto),id_comercio,monto,CONVERT(VARBINARY(MAX),moneda),CONVERT(VARBINARY(MAX),key_type),CONVERT(VARBINARY(MAX),key_value_hash),CONVERT(VARBINARY(MAX),key_value_masked),CONVERT(VARBINARY(MAX),titular_nombre_masked),CONVERT(VARBINARY(MAX),entidad_financiera),CONVERT(VARBINARY(MAX),cuenta_masked),CONVERT(VARBINARY(MAX),passport_resolution_id),fecha_creacion,fecha_expiracion FROM deleted
 EXCEPT SELECT id_destino_operacion,id_usuario_actor,id_wallet,CONVERT(VARBINARY(MAX),tipo_sujeto),id_comercio,monto,CONVERT(VARBINARY(MAX),moneda),CONVERT(VARBINARY(MAX),key_type),CONVERT(VARBINARY(MAX),key_value_hash),CONVERT(VARBINARY(MAX),key_value_masked),CONVERT(VARBINARY(MAX),titular_nombre_masked),CONVERT(VARBINARY(MAX),entidad_financiera),CONVERT(VARBINARY(MAX),cuenta_masked),CONVERT(VARBINARY(MAX),passport_resolution_id),fecha_creacion,fecha_expiracion FROM inserted)
 OR EXISTS(SELECT 1 FROM deleted d JOIN inserted i ON d.id_destino_operacion=i.id_destino_operacion
 WHERE d.fecha_consumo IS NOT NULL OR i.fecha_consumo IS NULL OR i.fecha_consumo<d.fecha_creacion)
 THROW 59672,N''El destino de la operación es inmutable.'',1;
END;';
 IF @existing=0 EXEC sys.sp_executesql @trigger;
 IF NOT EXISTS(SELECT 1 FROM sys.triggers t JOIN sys.sql_modules m ON t.object_id=m.object_id WHERE t.parent_id=OBJECT_ID('dbo.passport_breb_destinos_operacion') AND t.name='TR_breb_destino_inmutable' AND t.is_disabled=0 AND HASHBYTES('SHA2_256',m.definition)=HASHBYTES('SHA2_256',@trigger))
 THROW 59671,N'La inmutabilidad de destinos Bre-B requiere revisión.',1;
 COMMIT TRANSACTION;
END TRY
BEGIN CATCH
 IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;
 THROW;
END CATCH;
