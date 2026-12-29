-- Explicit company inflow receipt, without a Wallet opening or a budget grant.
-- Provider payment ownership remains globally unique across all products.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
BEGIN TRY
 BEGIN TRANSACTION;
 DECLARE @locked INT;
 EXEC @locked=sys.sp_getapplock @Resource=N'XPAY:SCHEMA:TESORERIA:APORTES',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000;
 IF @locked<0 THROW 59730,N'El esquema de aportes está ocupado.',1;
 IF OBJECT_ID('dbo.wallet_recargas_breb_inbox','U') IS NULL OR OBJECT_ID('dbo.passport_inbound_asignaciones','U') IS NULL
 OR OBJECT_ID('dbo.tesoreria_presupuestos','U') IS NULL OR OBJECT_ID('dbo.cuentas_operativas','U') IS NULL
   THROW 59730,N'Faltan los esquemas previos de aportes.',1;
 IF OBJECT_ID('dbo.tesoreria_aportes') IS NOT NULL AND OBJECT_ID('dbo.tesoreria_aportes','U') IS NULL
   THROW 59730,N'El recibo de aportes no es una tabla compatible.',1;
 DECLARE @triggers TABLE(n SYSNAME,parent SYSNAME,source NVARCHAR(MAX));
 INSERT @triggers VALUES
  ('TR_tes_aporte_inmutable','tesoreria_aportes',N'CREATE TRIGGER dbo.TR_tes_aporte_inmutable ON dbo.tesoreria_aportes AFTER UPDATE,DELETE AS BEGIN SET NOCOUNT ON; THROW 59731,N''Un aporte aplicado es inmutable.'',1; END;'),
  ('TR_tes_aporte_vinculo','tesoreria_aportes',N'CREATE TRIGGER dbo.TR_tes_aporte_vinculo ON dbo.tesoreria_aportes AFTER INSERT AS BEGIN
   SET NOCOUNT ON;
   IF EXISTS(SELECT 1 FROM inserted a
    LEFT JOIN dbo.passport_inbound_asignaciones o ON o.passport_payment_id=a.passport_payment_id
    LEFT JOIN dbo.wallet_recargas_breb_inbox i ON i.id_inbox=a.id_inbox
    LEFT JOIN dbo.cuentas_operativas c ON c.id_cuenta_operativa=a.id_cuenta_operativa
    LEFT JOIN dbo.ledger_cuentas l ON l.id_cuenta=c.id_cuenta_ledger
    LEFT JOIN dbo.ledger_transacciones t ON t.id_transaccion_ledger=a.id_transaccion_ledger
    WHERE o.producto<>''TESORERIA_APORTE'' OR o.id_recurso<>a.id_inbox OR o.passport_payment_id IS NULL
     OR i.passport_payment_id<>a.passport_payment_id OR i.valor<>a.valor OR i.moneda<>''COP'' OR i.direccion<>''INBOUND'' OR i.estado_passport<>''SETTLED'' OR i.conflicto<>0
     OR i.valor IS NULL OR i.moneda IS NULL OR i.direccion IS NULL OR i.estado_passport IS NULL
     OR i.id_wallet IS NOT NULL OR i.id_recarga IS NOT NULL OR i.id_usuario_asignado IS NOT NULL OR NULLIF(LTRIM(RTRIM(i.referencia_qr)),'''') IS NOT NULL
     OR c.account_id_fingerprint<>a.account_id_fingerprint OR c.ambiente<>a.ambiente OR c.proveedor<>''PASSPORT'' OR c.institucion<>''COOPCENTRAL'' OR c.moneda<>''COP'' OR c.estado<>''ACTIVA''
     OR l.codigo<>''110103'' OR l.estado<>''ACTIVA'' OR t.id_unidad_negocio<>l.id_unidad_negocio
     OR t.tipo_transaccion<>''TESORERIA_APORTE'' OR t.estado<>''REGISTRADA'' OR t.valor_total<>a.valor OR t.creado_por<>a.id_usuario_actor)
      THROW 59732,N''El aporte no corresponde a la evidencia y al propietario bancario.'',1;
  END;'),
  ('TR_tes_aporte_propietario_inmutable','passport_inbound_asignaciones',N'CREATE TRIGGER dbo.TR_tes_aporte_propietario_inmutable ON dbo.passport_inbound_asignaciones AFTER UPDATE,DELETE AS BEGIN
   SET NOCOUNT ON;
   IF EXISTS(SELECT 1 FROM deleted d JOIN dbo.tesoreria_aportes a ON a.passport_payment_id=d.passport_payment_id)
    THROW 59733,N''El propietario de un aporte aplicado es inmutable.'',1;
  END;');
 IF OBJECT_ID('dbo.tesoreria_aportes','U') IS NULL
 BEGIN
  CREATE TABLE dbo.tesoreria_aportes (
   id_aporte BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_tes_aporte PRIMARY KEY,
   id_operacion UNIQUEIDENTIFIER NOT NULL CONSTRAINT UQ_tes_aporte_operacion UNIQUE,
   id_inbox BIGINT NOT NULL CONSTRAINT UQ_tes_aporte_inbox UNIQUE,
   id_cuenta_operativa BIGINT NOT NULL,
   id_usuario_actor BIGINT NOT NULL,
   request_hash BINARY(32) NOT NULL,
   passport_payment_id VARCHAR(36) NOT NULL CONSTRAINT UQ_tes_aporte_pago UNIQUE,
   account_id_fingerprint NVARCHAR(12) NOT NULL,
   ambiente NVARCHAR(20) NOT NULL,
   origen NVARCHAR(30) NOT NULL,
   valor DECIMAL(18,2) NOT NULL,
   moneda NVARCHAR(3) NOT NULL,
   referencia_soporte NVARCHAR(200) NOT NULL,
   id_transaccion_ledger BIGINT NOT NULL CONSTRAINT UQ_tes_aporte_ledger UNIQUE,
   fecha_aplicacion DATETIME2(7) NOT NULL,
   estado NVARCHAR(20) NOT NULL,
   CONSTRAINT FK_tes_aporte_inbox FOREIGN KEY(id_inbox) REFERENCES dbo.wallet_recargas_breb_inbox(id_inbox),
   CONSTRAINT FK_tes_aporte_cuenta FOREIGN KEY(id_cuenta_operativa) REFERENCES dbo.cuentas_operativas(id_cuenta_operativa),
   CONSTRAINT FK_tes_aporte_actor FOREIGN KEY(id_usuario_actor) REFERENCES dbo.usuarios(id_usuario),
   CONSTRAINT FK_tes_aporte_ledger FOREIGN KEY(id_transaccion_ledger) REFERENCES dbo.ledger_transacciones(id_transaccion_ledger),
   CONSTRAINT FK_tes_aporte_owner FOREIGN KEY(passport_payment_id) REFERENCES dbo.passport_inbound_asignaciones(passport_payment_id),
   CONSTRAINT CK_tes_aporte_importe CHECK(valor>0 AND moneda=N'COP'),
   CONSTRAINT CK_tes_aporte_tipo CHECK(origen=N'PRESTAMO_SOCIOS' AND estado=N'APLICADO'),
   CONSTRAINT CK_tes_aporte_identidad CHECK(id_operacion<>'00000000-0000-0000-0000-000000000000' AND LEN(passport_payment_id)=36 AND passport_payment_id<>'00000000-0000-0000-0000-000000000000' AND TRY_CONVERT(UNIQUEIDENTIFIER,passport_payment_id) IS NOT NULL),
   CONSTRAINT CK_tes_aporte_fuente CHECK(LEN(account_id_fingerprint)=12 AND account_id_fingerprint COLLATE Latin1_General_100_BIN2 NOT LIKE N'%[^0-9A-F]%' AND ambiente IN(N'SANDBOX',N'PRODUCCION')),
   CONSTRAINT CK_tes_aporte_soporte CHECK(LEN(LTRIM(RTRIM(referencia_soporte))) BETWEEN 10 AND 200)
  );
  DECLARE @triggerSource NVARCHAR(MAX);
  DECLARE install_aporte_triggers CURSOR LOCAL FAST_FORWARD FOR SELECT source FROM @triggers;
  OPEN install_aporte_triggers; FETCH NEXT FROM install_aporte_triggers INTO @triggerSource;
  WHILE @@FETCH_STATUS=0 BEGIN EXEC sys.sp_executesql @triggerSource; FETCH NEXT FROM install_aporte_triggers INTO @triggerSource; END;
  CLOSE install_aporte_triggers; DEALLOCATE install_aporte_triggers;
 END;
 -- Existing layouts are verified; an incomplete or weakened table is not repaired.
 DECLARE @columns TABLE(n SYSNAME,t SYSNAME,l SMALLINT,p TINYINT,s TINYINT,ident BIT);
 INSERT @columns VALUES
 ('id_aporte','bigint',8,19,0,1),('id_operacion','uniqueidentifier',16,0,0,0),('id_inbox','bigint',8,19,0,0),
 ('id_cuenta_operativa','bigint',8,19,0,0),('id_usuario_actor','bigint',8,19,0,0),('request_hash','binary',32,0,0,0),
 ('passport_payment_id','varchar',36,0,0,0),('account_id_fingerprint','nvarchar',24,0,0,0),('ambiente','nvarchar',40,0,0,0),
 ('origen','nvarchar',60,0,0,0),('valor','decimal',9,18,2,0),('moneda','nvarchar',6,0,0,0),('referencia_soporte','nvarchar',400,0,0,0),
 ('id_transaccion_ledger','bigint',8,19,0,0),('fecha_aplicacion','datetime2',8,27,7,0),('estado','nvarchar',40,0,0,0);
 IF (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.tesoreria_aportes'))<>16 OR EXISTS(
 SELECT 1 FROM @columns e LEFT JOIN sys.columns c ON c.object_id=OBJECT_ID('dbo.tesoreria_aportes') AND c.name=e.n
 WHERE c.column_id IS NULL OR TYPE_NAME(c.user_type_id)<>e.t OR c.max_length<>e.l OR c.precision<>e.p OR c.scale<>e.s
 OR c.is_nullable<>0 OR c.is_identity<>e.ident OR c.is_computed<>0 OR c.generated_always_type<>0 OR c.is_sparse<>0 OR c.is_hidden<>0)
   THROW 59730,N'Las columnas de aportes son incompatibles.',1;
 DECLARE @indexes TABLE(n SYSNAME,c SYSNAME,pk BIT);
 INSERT @indexes VALUES('PK_tes_aporte','id_aporte',1),('UQ_tes_aporte_operacion','id_operacion',0),('UQ_tes_aporte_inbox','id_inbox',0),('UQ_tes_aporte_pago','passport_payment_id',0),('UQ_tes_aporte_ledger','id_transaccion_ledger',0);
 IF EXISTS(SELECT 1 FROM @indexes x LEFT JOIN sys.indexes i ON i.object_id=OBJECT_ID('dbo.tesoreria_aportes') AND i.name=x.n
 WHERE i.index_id IS NULL OR i.is_unique<>1 OR i.is_primary_key<>x.pk OR i.is_disabled<>0 OR i.has_filter<>0 OR i.ignore_dup_key<>0
 OR (SELECT COUNT(*) FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id)<>1
 OR NOT EXISTS(SELECT 1 FROM sys.index_columns k JOIN sys.columns c ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.key_ordinal=1 AND k.is_descending_key=0 AND c.name=x.c))
   THROW 59730,N'La unicidad de aportes es incompatible.',1;
 DECLARE @fks TABLE(n SYSNAME,c SYSNAME,rt SYSNAME,rc SYSNAME);
 INSERT @fks VALUES('FK_tes_aporte_inbox','id_inbox','wallet_recargas_breb_inbox','id_inbox'),('FK_tes_aporte_cuenta','id_cuenta_operativa','cuentas_operativas','id_cuenta_operativa'),('FK_tes_aporte_actor','id_usuario_actor','usuarios','id_usuario'),('FK_tes_aporte_ledger','id_transaccion_ledger','ledger_transacciones','id_transaccion_ledger'),('FK_tes_aporte_owner','passport_payment_id','passport_inbound_asignaciones','passport_payment_id');
 IF EXISTS(SELECT 1 FROM @fks x LEFT JOIN sys.foreign_keys f ON f.parent_object_id=OBJECT_ID('dbo.tesoreria_aportes') AND f.name=x.n
 WHERE f.object_id IS NULL OR f.is_disabled<>0 OR f.is_not_trusted<>0 OR f.delete_referential_action<>0 OR f.update_referential_action<>0
 OR f.referenced_object_id<>OBJECT_ID('dbo.'+x.rt) OR (SELECT COUNT(*) FROM sys.foreign_key_columns k WHERE k.constraint_object_id=f.object_id)<>1
 OR NOT EXISTS(SELECT 1 FROM sys.foreign_key_columns k JOIN sys.columns pc ON pc.object_id=k.parent_object_id AND pc.column_id=k.parent_column_id JOIN sys.columns rc ON rc.object_id=k.referenced_object_id AND rc.column_id=k.referenced_column_id WHERE k.constraint_object_id=f.object_id AND pc.name=x.c AND rc.name=x.rc))
   THROW 59730,N'Los vínculos de aportes son incompatibles.',1;
 DECLARE @checks TABLE(n SYSNAME,expr NVARCHAR(MAX));
 INSERT @checks VALUES
 ('CK_tes_aporte_importe',N'valor>0 AND moneda=N''COP'''),
 ('CK_tes_aporte_tipo',N'origen=N''PRESTAMO_SOCIOS'' AND estado=N''APLICADO'''),
 ('CK_tes_aporte_identidad',N'id_operacion<>''00000000-0000-0000-0000-000000000000'' AND LEN(passport_payment_id)=36 AND passport_payment_id<>''00000000-0000-0000-0000-000000000000'' AND TRY_CONVERT(UNIQUEIDENTIFIER,passport_payment_id) IS NOT NULL'),
 ('CK_tes_aporte_fuente',N'LEN(account_id_fingerprint)=12 AND account_id_fingerprint COLLATE Latin1_General_100_BIN2 NOT LIKE N''%[^0-9A-F]%'' AND ambiente IN(N''SANDBOX'',N''PRODUCCION'')'),
 ('CK_tes_aporte_soporte',N'LEN(LTRIM(RTRIM(referencia_soporte))) BETWEEN 10 AND 200');
 DECLARE @n SYSNAME,@expr NVARCHAR(MAX),@expected NVARCHAR(MAX),@ddl NVARCHAR(MAX);
 DECLARE checks_aportes CURSOR LOCAL FAST_FORWARD FOR SELECT n,expr FROM @checks;
 OPEN checks_aportes; FETCH NEXT FROM checks_aportes INTO @n,@expr;
 WHILE @@FETCH_STATUS=0
 BEGIN
  SET @expected=NULL;
  SET @ddl=N'SELECT TOP(0) * INTO #tes_aporte_expected FROM dbo.tesoreria_aportes; ALTER TABLE #tes_aporte_expected ADD CHECK('+@expr+N'); SELECT @out=definition FROM tempdb.sys.check_constraints WHERE parent_object_id=OBJECT_ID(''tempdb..#tes_aporte_expected''); DROP TABLE #tes_aporte_expected;';
  EXEC sys.sp_executesql @ddl,N'@out NVARCHAR(MAX) OUTPUT',@out=@expected OUTPUT;
  IF @expected IS NULL OR NOT EXISTS(SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id=OBJECT_ID('dbo.tesoreria_aportes') AND c.name=@n AND c.is_disabled=0 AND c.is_not_trusted=0 AND c.is_not_for_replication=0 AND CONVERT(VARBINARY(MAX),c.definition)=CONVERT(VARBINARY(MAX),@expected))
   THROW 59730,N'Los controles de aportes son incompatibles.',1;
  FETCH NEXT FROM checks_aportes INTO @n,@expr;
 END;
 CLOSE checks_aportes; DEALLOCATE checks_aportes;
 IF EXISTS(SELECT 1 FROM @triggers e LEFT JOIN sys.triggers t ON t.object_id=OBJECT_ID('dbo.'+e.n)
   WHERE t.object_id IS NULL OR t.parent_id<>OBJECT_ID('dbo.'+e.parent) OR t.is_disabled<>0 OR t.is_instead_of_trigger<>0
    OR CONVERT(VARBINARY(MAX),OBJECT_DEFINITION(t.object_id))<>CONVERT(VARBINARY(MAX),e.source)
    OR NOT EXISTS(SELECT 1 FROM sys.sql_modules m WHERE m.object_id=t.object_id AND m.uses_ansi_nulls=1 AND m.uses_quoted_identifier=1))
 OR EXISTS(SELECT 1 FROM sys.triggers t WHERE t.parent_id=OBJECT_ID('dbo.tesoreria_aportes') AND t.is_disabled=0 AND NOT EXISTS(SELECT 1 FROM @triggers e WHERE t.name=e.n))
   THROW 59730,N'Falta la protección exacta del recibo aplicado.',1;
 -- This is the reviewed, additive ownership upgrade. Never accept arbitrary
 -- custom products or an already weakened source constraint.
 DECLARE @old NVARCHAR(MAX),@new NVARCHAR(MAX),@actual NVARCHAR(MAX);
 EXEC sys.sp_executesql N'CREATE TABLE #tes_owner_old(producto VARCHAR(32),id_recurso BIGINT,CHECK(producto IN (''WALLET_PERSONA'',''LIBRANZA'',''PASARELA_COBRO'',''PASARELA_FIJO'') AND id_recurso>0)); SELECT @out=definition FROM tempdb.sys.check_constraints WHERE parent_object_id=OBJECT_ID(''tempdb..#tes_owner_old'');DROP TABLE #tes_owner_old;',N'@out NVARCHAR(MAX) OUTPUT',@out=@old OUTPUT;
 EXEC sys.sp_executesql N'CREATE TABLE #tes_owner_new(producto VARCHAR(32),id_recurso BIGINT,CHECK(producto IN (''WALLET_PERSONA'',''LIBRANZA'',''PASARELA_COBRO'',''PASARELA_FIJO'',''TESORERIA_APORTE'') AND id_recurso>0)); SELECT @out=definition FROM tempdb.sys.check_constraints WHERE parent_object_id=OBJECT_ID(''tempdb..#tes_owner_new'');DROP TABLE #tes_owner_new;',N'@out NVARCHAR(MAX) OUTPUT',@out=@new OUTPUT;
 SELECT @actual=definition FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.passport_inbound_asignaciones') AND name='ck_passport_inbound_owner' AND is_disabled=0 AND is_not_trusted=0 AND is_not_for_replication=0;
 IF @actual IS NULL OR @old IS NULL OR @new IS NULL OR (CONVERT(VARBINARY(MAX),@actual)<>CONVERT(VARBINARY(MAX),@old) AND CONVERT(VARBINARY(MAX),@actual)<>CONVERT(VARBINARY(MAX),@new))
   THROW 59730,N'El propietario global del pago es incompatible.',1;
 IF CONVERT(VARBINARY(MAX),@actual)=CONVERT(VARBINARY(MAX),@old)
 BEGIN
  ALTER TABLE dbo.passport_inbound_asignaciones DROP CONSTRAINT ck_passport_inbound_owner;
  ALTER TABLE dbo.passport_inbound_asignaciones WITH CHECK ADD CONSTRAINT ck_passport_inbound_owner CHECK(producto IN ('WALLET_PERSONA','LIBRANZA','PASARELA_COBRO','PASARELA_FIJO','TESORERIA_APORTE') AND id_recurso>0);
 END;
 DECLARE @unit BIGINT;
 IF (SELECT COUNT(*) FROM dbo.unidades_negocio WHERE codigo='XPAY_COL' AND estado='ACTIVA')<>1 THROW 59730,N'La unidad XPAY debe ser única y activa.',1;
 SELECT @unit=id_unidad_negocio FROM dbo.unidades_negocio WHERE codigo='XPAY_COL' AND estado='ACTIVA';
 IF EXISTS(SELECT 1 FROM dbo.ledger_cuentas WHERE id_unidad_negocio=@unit AND codigo='230105'
   AND (CONVERT(VARBINARY(MAX),nombre)<>CONVERT(VARBINARY(MAX),CAST('Préstamos de socios declarados' AS VARCHAR(200)))
    OR CONVERT(VARBINARY(MAX),tipo_cuenta)<>CONVERT(VARBINARY(MAX),CAST('PASIVO' AS VARCHAR(50)))
    OR subtipo_cuenta IS NULL OR CONVERT(VARBINARY(MAX),subtipo_cuenta)<>CONVERT(VARBINARY(MAX),CAST('TESORERIA_PRESTAMO_SOCIOS' AS VARCHAR(80)))
    OR naturaleza<>'C' OR permite_movimiento<>1 OR estado<>'ACTIVA'))
  THROW 59730,N'La cuenta de préstamos existente requiere revisión.',1;
 IF NOT EXISTS(SELECT 1 FROM dbo.ledger_cuentas WHERE id_unidad_negocio=@unit AND codigo='230105')
  INSERT dbo.ledger_cuentas(id_unidad_negocio,codigo,nombre,tipo_cuenta,subtipo_cuenta,naturaleza,permite_movimiento,estado)
  VALUES(@unit,'230105','Préstamos de socios declarados','PASIVO','TESORERIA_PRESTAMO_SOCIOS','C',1,'ACTIVA');
 COMMIT TRANSACTION;
END TRY
BEGIN CATCH
 IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;
 THROW;
END CATCH;
