/* 069 — Versioned XPAY merchant processing fees and immutable payment quotes.
   Additive only. No rates are seeded; no historical payments/balances are rewritten.
   Run after 063/064/068. Repeated execution validates exact definitions, never repairs drift. */
SET NOCOUNT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
SET XACT_ABORT ON;
BEGIN TRANSACTION;
DECLARE @locked INT;
EXEC @locked=sys.sp_getapplock @Resource=N'XPAY:COMERCIO:TARIFAS', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=5000;
IF @locked<0 THROW 51069,'Tarifas: no se pudo adquirir el bloqueo de configuracion.',1;
IF OBJECT_ID('dbo.comercio_pasarela_cobros','U') IS NULL OR OBJECT_ID('dbo.comercio_pasarela_pagos','U') IS NULL
 OR OBJECT_ID('dbo.comercios_aliados','U') IS NULL OR OBJECT_ID('dbo.usuarios','U') IS NULL OR OBJECT_ID('dbo.unidades_negocio','U') IS NULL
 THROW 51069,'Tarifas: faltan las migraciones anteriores.',1;
IF (OBJECT_ID('dbo.comercio_tarifa_versiones','U') IS NULL AND OBJECT_ID('dbo.pasarela_tarifas_aplicadas','U') IS NOT NULL)
 OR (OBJECT_ID('dbo.comercio_tarifa_versiones','U') IS NOT NULL AND OBJECT_ID('dbo.pasarela_tarifas_aplicadas','U') IS NULL)
 THROW 51069,'Tarifas: esquema parcial, no se modifico.',1;
IF OBJECT_ID('dbo.comercio_tarifa_versiones','U') IS NULL
BEGIN
CREATE TABLE dbo.comercio_tarifa_versiones (
    id_version BIGINT IDENTITY(1,1) NOT NULL,
    id_unidad_negocio BIGINT NOT NULL,
    id_comercio_aliado BIGINT NULL,
    vigente_desde_utc DATETIME2(7) NOT NULL,
    vigente_hasta_utc DATETIME2(7) NULL,
    heredar_general BIT NOT NULL,
    tipo_tarifa VARCHAR(12) COLLATE Latin1_General_100_BIN2 NOT NULL,
    valor_fijo DECIMAL(18,2) NOT NULL,
    porcentaje DECIMAL(9,4) NOT NULL,
    modo_iva VARCHAR(12) COLLATE Latin1_General_100_BIN2 NOT NULL,
    porcentaje_iva DECIMAL(9,4) NOT NULL,
    creado_por_usuario BIGINT NOT NULL,
    creado_utc DATETIME2(7) NOT NULL,
    CONSTRAINT pk_comercio_tarifa_versiones PRIMARY KEY (id_version),
    CONSTRAINT ck_ctv_vigencia CHECK (vigente_hasta_utc IS NULL OR vigente_hasta_utc > vigente_desde_utc),
    CONSTRAINT ck_ctv_formula CHECK (valor_fijo >= 0 AND porcentaje >= 0 AND porcentaje <= 100 AND porcentaje_iva >= 0 AND porcentaje_iva <= 100 AND tipo_tarifa IN ('FIJO','PORCENTAJE','MIXTO') AND DATALENGTH(tipo_tarifa)=LEN(tipo_tarifa) AND (tipo_tarifa <> 'FIJO' OR porcentaje=0) AND (tipo_tarifa <> 'PORCENTAJE' OR valor_fijo=0)),
    CONSTRAINT ck_ctv_iva CHECK (modo_iva IN ('SIN_IVA','ADICIONAL','INCLUIDO') AND DATALENGTH(modo_iva)=LEN(modo_iva) AND ((modo_iva='SIN_IVA' AND porcentaje_iva=0) OR (modo_iva IN ('ADICIONAL','INCLUIDO') AND porcentaje_iva>0))),
    CONSTRAINT ck_ctv_herencia CHECK (heredar_general=0 OR (id_comercio_aliado IS NOT NULL AND tipo_tarifa='FIJO' AND valor_fijo=0 AND porcentaje=0 AND modo_iva='SIN_IVA' AND porcentaje_iva=0)),
    CONSTRAINT fk_ctv_unidad FOREIGN KEY (id_unidad_negocio) REFERENCES dbo.unidades_negocio(id_unidad_negocio),
    CONSTRAINT fk_ctv_comercio FOREIGN KEY (id_comercio_aliado) REFERENCES dbo.comercios_aliados(id_comercio_aliado),
    CONSTRAINT fk_ctv_creador FOREIGN KEY (creado_por_usuario) REFERENCES dbo.usuarios(id_usuario)
);
CREATE UNIQUE INDEX uq_ctv_general_actual ON dbo.comercio_tarifa_versiones(id_unidad_negocio) WHERE id_comercio_aliado IS NULL AND vigente_hasta_utc IS NULL;
CREATE UNIQUE INDEX uq_ctv_comercio_actual ON dbo.comercio_tarifa_versiones(id_unidad_negocio,id_comercio_aliado) WHERE id_comercio_aliado IS NOT NULL AND vigente_hasta_utc IS NULL;
CREATE TABLE dbo.pasarela_tarifas_aplicadas (
    id_tarifa_aplicada BIGINT IDENTITY(1,1) NOT NULL,
    id_cobro BIGINT NULL,
    id_pago BIGINT NULL,
    id_version BIGINT NULL,
    origen VARCHAR(12) COLLATE Latin1_General_100_BIN2 NOT NULL,
    tipo_tarifa VARCHAR(12) COLLATE Latin1_General_100_BIN2 NOT NULL,
    valor_fijo DECIMAL(18,2) NOT NULL,
    porcentaje DECIMAL(9,4) NOT NULL,
    modo_iva VARCHAR(12) COLLATE Latin1_General_100_BIN2 NOT NULL,
    porcentaje_iva DECIMAL(9,4) NOT NULL,
    monto_bruto DECIMAL(18,2) NOT NULL,
    comision DECIMAL(18,2) NOT NULL,
    valor_iva DECIMAL(18,2) NOT NULL,
    total_descuento DECIMAL(18,2) NOT NULL,
    neto DECIMAL(18,2) NOT NULL,
    creado_utc DATETIME2(7) NOT NULL,
    CONSTRAINT pk_pasarela_tarifas_aplicadas PRIMARY KEY (id_tarifa_aplicada),
    CONSTRAINT ck_pta_propietario CHECK (id_cobro IS NOT NULL OR id_pago IS NOT NULL),
    CONSTRAINT ck_pta_origen CHECK (DATALENGTH(origen)=LEN(origen) AND ((origen IN ('GENERAL','COMERCIO') AND id_version IS NOT NULL) OR (origen='LEGADO' AND id_version IS NULL AND tipo_tarifa='FIJO' AND valor_fijo=0 AND porcentaje=0 AND modo_iva='SIN_IVA' AND porcentaje_iva=0 AND comision=0 AND valor_iva=0 AND total_descuento=0))),
    CONSTRAINT ck_pta_formula CHECK (valor_fijo >= 0 AND porcentaje >= 0 AND porcentaje <= 100 AND porcentaje_iva >= 0 AND porcentaje_iva <= 100 AND tipo_tarifa IN ('FIJO','PORCENTAJE','MIXTO') AND DATALENGTH(tipo_tarifa)=LEN(tipo_tarifa) AND (tipo_tarifa <> 'FIJO' OR porcentaje=0) AND (tipo_tarifa <> 'PORCENTAJE' OR valor_fijo=0)),
    CONSTRAINT ck_pta_iva CHECK (modo_iva IN ('SIN_IVA','ADICIONAL','INCLUIDO') AND DATALENGTH(modo_iva)=LEN(modo_iva) AND ((modo_iva='SIN_IVA' AND porcentaje_iva=0) OR (modo_iva IN ('ADICIONAL','INCLUIDO') AND porcentaje_iva>0))),
    CONSTRAINT ck_pta_totales CHECK (monto_bruto>0 AND comision>=0 AND valor_iva>=0 AND total_descuento>=0 AND neto>0 AND total_descuento<monto_bruto AND total_descuento=comision+valor_iva AND monto_bruto=neto+total_descuento),
    CONSTRAINT ck_pta_calculo CHECK (comision=CASE WHEN modo_iva='INCLUIDO' THEN ROUND(CAST(valor_fijo+ROUND(monto_bruto*porcentaje/100,2) AS DECIMAL(18,2))/CAST(1+porcentaje_iva/100 AS DECIMAL(9,6)),2) ELSE valor_fijo+ROUND(monto_bruto*porcentaje/100,2) END AND valor_iva=CASE WHEN modo_iva='ADICIONAL' THEN ROUND(comision*porcentaje_iva/100,2) WHEN modo_iva='INCLUIDO' THEN valor_fijo+ROUND(monto_bruto*porcentaje/100,2)-comision ELSE 0 END),
    CONSTRAINT fk_pta_cobro FOREIGN KEY (id_cobro) REFERENCES dbo.comercio_pasarela_cobros(id_cobro),
    CONSTRAINT fk_pta_pago FOREIGN KEY (id_pago) REFERENCES dbo.comercio_pasarela_pagos(id_pago),
    CONSTRAINT fk_pta_version FOREIGN KEY (id_version) REFERENCES dbo.comercio_tarifa_versiones(id_version)
);
CREATE UNIQUE INDEX uq_pta_cobro ON dbo.pasarela_tarifas_aplicadas(id_cobro) WHERE id_cobro IS NOT NULL;
CREATE UNIQUE INDEX uq_pta_pago ON dbo.pasarela_tarifas_aplicadas(id_pago) WHERE id_pago IS NOT NULL;
END;

CREATE TABLE #xpay069_expected (
    id_version BIGINT NULL,
    id_unidad_negocio BIGINT NULL,
    id_comercio_aliado BIGINT NULL,
    vigente_desde_utc DATETIME2(7) NULL,
    vigente_hasta_utc DATETIME2(7) NULL,
    heredar_general BIT NULL,
    tipo_tarifa VARCHAR(12) COLLATE Latin1_General_100_BIN2 NULL,
    valor_fijo DECIMAL(18,2) NULL,
    porcentaje DECIMAL(9,4) NULL,
    modo_iva VARCHAR(12) COLLATE Latin1_General_100_BIN2 NULL,
    porcentaje_iva DECIMAL(9,4) NULL,
    creado_por_usuario BIGINT NULL,
    creado_utc DATETIME2(7) NULL,
    id_tarifa_aplicada BIGINT NULL,
    id_cobro BIGINT NULL,
    id_pago BIGINT NULL,
    origen VARCHAR(12) COLLATE Latin1_General_100_BIN2 NULL,
    monto_bruto DECIMAL(18,2) NULL,
    comision DECIMAL(18,2) NULL,
    valor_iva DECIMAL(18,2) NULL,
    total_descuento DECIMAL(18,2) NULL,
    neto DECIMAL(18,2) NULL
);
DECLARE @expectedChecks TABLE(tabla SYSNAME,nombre SYSNAME,expresion NVARCHAR(MAX));
INSERT @expectedChecks VALUES
(N'comercio_tarifa_versiones',N'ck_ctv_vigencia',N'vigente_hasta_utc IS NULL OR vigente_hasta_utc > vigente_desde_utc'),
(N'comercio_tarifa_versiones',N'ck_ctv_formula',N'valor_fijo >= 0 AND porcentaje >= 0 AND porcentaje <= 100 AND porcentaje_iva >= 0 AND porcentaje_iva <= 100 AND tipo_tarifa IN (''FIJO'',''PORCENTAJE'',''MIXTO'') AND DATALENGTH(tipo_tarifa)=LEN(tipo_tarifa) AND (tipo_tarifa <> ''FIJO'' OR porcentaje=0) AND (tipo_tarifa <> ''PORCENTAJE'' OR valor_fijo=0)'),
(N'comercio_tarifa_versiones',N'ck_ctv_iva',N'modo_iva IN (''SIN_IVA'',''ADICIONAL'',''INCLUIDO'') AND DATALENGTH(modo_iva)=LEN(modo_iva) AND ((modo_iva=''SIN_IVA'' AND porcentaje_iva=0) OR (modo_iva IN (''ADICIONAL'',''INCLUIDO'') AND porcentaje_iva>0))'),
(N'comercio_tarifa_versiones',N'ck_ctv_herencia',N'heredar_general=0 OR (id_comercio_aliado IS NOT NULL AND tipo_tarifa=''FIJO'' AND valor_fijo=0 AND porcentaje=0 AND modo_iva=''SIN_IVA'' AND porcentaje_iva=0)'),
(N'pasarela_tarifas_aplicadas',N'ck_pta_propietario',N'id_cobro IS NOT NULL OR id_pago IS NOT NULL'),
(N'pasarela_tarifas_aplicadas',N'ck_pta_origen',N'DATALENGTH(origen)=LEN(origen) AND ((origen IN (''GENERAL'',''COMERCIO'') AND id_version IS NOT NULL) OR (origen=''LEGADO'' AND id_version IS NULL AND tipo_tarifa=''FIJO'' AND valor_fijo=0 AND porcentaje=0 AND modo_iva=''SIN_IVA'' AND porcentaje_iva=0 AND comision=0 AND valor_iva=0 AND total_descuento=0))'),
(N'pasarela_tarifas_aplicadas',N'ck_pta_formula',N'valor_fijo >= 0 AND porcentaje >= 0 AND porcentaje <= 100 AND porcentaje_iva >= 0 AND porcentaje_iva <= 100 AND tipo_tarifa IN (''FIJO'',''PORCENTAJE'',''MIXTO'') AND DATALENGTH(tipo_tarifa)=LEN(tipo_tarifa) AND (tipo_tarifa <> ''FIJO'' OR porcentaje=0) AND (tipo_tarifa <> ''PORCENTAJE'' OR valor_fijo=0)'),
(N'pasarela_tarifas_aplicadas',N'ck_pta_iva',N'modo_iva IN (''SIN_IVA'',''ADICIONAL'',''INCLUIDO'') AND DATALENGTH(modo_iva)=LEN(modo_iva) AND ((modo_iva=''SIN_IVA'' AND porcentaje_iva=0) OR (modo_iva IN (''ADICIONAL'',''INCLUIDO'') AND porcentaje_iva>0))'),
(N'pasarela_tarifas_aplicadas',N'ck_pta_totales',N'monto_bruto>0 AND comision>=0 AND valor_iva>=0 AND total_descuento>=0 AND neto>0 AND total_descuento<monto_bruto AND total_descuento=comision+valor_iva AND monto_bruto=neto+total_descuento'),
(N'pasarela_tarifas_aplicadas',N'ck_pta_calculo',N'comision=CASE WHEN modo_iva=''INCLUIDO'' THEN ROUND(CAST(valor_fijo+ROUND(monto_bruto*porcentaje/100,2) AS DECIMAL(18,2))/CAST(1+porcentaje_iva/100 AS DECIMAL(9,6)),2) ELSE valor_fijo+ROUND(monto_bruto*porcentaje/100,2) END AND valor_iva=CASE WHEN modo_iva=''ADICIONAL'' THEN ROUND(comision*porcentaje_iva/100,2) WHEN modo_iva=''INCLUIDO'' THEN valor_fijo+ROUND(monto_bruto*porcentaje/100,2)-comision ELSE 0 END');
DECLARE @table SYSNAME,@name SYSNAME,@expr NVARCHAR(MAX),@tempName SYSNAME,@sql NVARCHAR(MAX),@expected NVARCHAR(MAX),@actual NVARCHAR(MAX);
DECLARE checkCursor CURSOR LOCAL FAST_FORWARD FOR SELECT tabla,nombre,expresion FROM @expectedChecks;
OPEN checkCursor; FETCH NEXT FROM checkCursor INTO @table,@name,@expr;
WHILE @@FETCH_STATUS=0
BEGIN
 SET @tempName=N'xpay069_'+CONVERT(NVARCHAR(12),@@SPID)+N'_'+@name;
 SET @sql=N'ALTER TABLE #xpay069_expected ADD CONSTRAINT '+QUOTENAME(@tempName)+N' CHECK ('+@expr+N');';
 EXEC sys.sp_executesql @sql;
 SELECT @expected=definition FROM tempdb.sys.check_constraints WHERE parent_object_id=OBJECT_ID('tempdb..#xpay069_expected') AND name=@tempName;
 SET @actual=NULL;
 SELECT @actual=definition FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID(N'dbo.'+@table) AND name=@name AND is_disabled=0 AND is_not_trusted=0;
 IF @actual IS NULL OR @expected IS NULL OR @actual COLLATE Latin1_General_100_BIN2 <> @expected COLLATE Latin1_General_100_BIN2
  THROW 51069,'Tarifas: CHECK incompatible, no se modifico.',1;
 FETCH NEXT FROM checkCursor INTO @table,@name,@expr;
END;
CLOSE checkCursor; DEALLOCATE checkCursor;
DROP TABLE #xpay069_expected;
DECLARE @columns TABLE(tabla SYSNAME,nombre SYSNAME,tipo SYSNAME,largo INT,precision_n INT,escala INT,nulable BIT,identidad BIT,collation_n SYSNAME NULL);
INSERT @columns VALUES
(N'comercio_tarifa_versiones',N'id_version',N'bigint',8,19,0,0,1,NULL),
(N'comercio_tarifa_versiones',N'id_unidad_negocio',N'bigint',8,19,0,0,0,NULL),
(N'comercio_tarifa_versiones',N'id_comercio_aliado',N'bigint',8,19,0,1,0,NULL),
(N'comercio_tarifa_versiones',N'vigente_desde_utc',N'datetime2',8,27,7,0,0,NULL),
(N'comercio_tarifa_versiones',N'vigente_hasta_utc',N'datetime2',8,27,7,1,0,NULL),
(N'comercio_tarifa_versiones',N'heredar_general',N'bit',1,1,0,0,0,NULL),
(N'comercio_tarifa_versiones',N'tipo_tarifa',N'varchar',12,0,0,0,0,N'Latin1_General_100_BIN2'),
(N'comercio_tarifa_versiones',N'valor_fijo',N'decimal',9,18,2,0,0,NULL),
(N'comercio_tarifa_versiones',N'porcentaje',N'decimal',5,9,4,0,0,NULL),
(N'comercio_tarifa_versiones',N'modo_iva',N'varchar',12,0,0,0,0,N'Latin1_General_100_BIN2'),
(N'comercio_tarifa_versiones',N'porcentaje_iva',N'decimal',5,9,4,0,0,NULL),
(N'comercio_tarifa_versiones',N'creado_por_usuario',N'bigint',8,19,0,0,0,NULL),
(N'comercio_tarifa_versiones',N'creado_utc',N'datetime2',8,27,7,0,0,NULL),
(N'pasarela_tarifas_aplicadas',N'id_tarifa_aplicada',N'bigint',8,19,0,0,1,NULL),
(N'pasarela_tarifas_aplicadas',N'id_cobro',N'bigint',8,19,0,1,0,NULL),
(N'pasarela_tarifas_aplicadas',N'id_pago',N'bigint',8,19,0,1,0,NULL),
(N'pasarela_tarifas_aplicadas',N'id_version',N'bigint',8,19,0,1,0,NULL),
(N'pasarela_tarifas_aplicadas',N'origen',N'varchar',12,0,0,0,0,N'Latin1_General_100_BIN2'),
(N'pasarela_tarifas_aplicadas',N'tipo_tarifa',N'varchar',12,0,0,0,0,N'Latin1_General_100_BIN2'),
(N'pasarela_tarifas_aplicadas',N'valor_fijo',N'decimal',9,18,2,0,0,NULL),
(N'pasarela_tarifas_aplicadas',N'porcentaje',N'decimal',5,9,4,0,0,NULL),
(N'pasarela_tarifas_aplicadas',N'modo_iva',N'varchar',12,0,0,0,0,N'Latin1_General_100_BIN2'),
(N'pasarela_tarifas_aplicadas',N'porcentaje_iva',N'decimal',5,9,4,0,0,NULL),
(N'pasarela_tarifas_aplicadas',N'monto_bruto',N'decimal',9,18,2,0,0,NULL),
(N'pasarela_tarifas_aplicadas',N'comision',N'decimal',9,18,2,0,0,NULL),
(N'pasarela_tarifas_aplicadas',N'valor_iva',N'decimal',9,18,2,0,0,NULL),
(N'pasarela_tarifas_aplicadas',N'total_descuento',N'decimal',9,18,2,0,0,NULL),
(N'pasarela_tarifas_aplicadas',N'neto',N'decimal',9,18,2,0,0,NULL),
(N'pasarela_tarifas_aplicadas',N'creado_utc',N'datetime2',8,27,7,0,0,NULL);
IF EXISTS(SELECT 1 FROM @columns e LEFT JOIN sys.columns c ON c.object_id=OBJECT_ID(N'dbo.'+e.tabla) AND c.name=e.nombre
 LEFT JOIN sys.types t ON t.user_type_id=c.user_type_id
 WHERE c.column_id IS NULL OR t.name<>e.tipo OR c.max_length<>e.largo OR c.precision<>e.precision_n OR c.scale<>e.escala
 OR c.is_nullable<>e.nulable OR c.is_identity<>e.identidad OR c.is_computed<>0 OR c.default_object_id<>0
 OR c.generated_always_type<>0 OR c.encryption_type IS NOT NULL OR ISNULL(c.collation_name,'')<>ISNULL(e.collation_n,''))
 THROW 51069,'Tarifas: columnas incompatibles, no se modifico.',1;
IF EXISTS(SELECT 1 FROM (VALUES ('comercio_tarifa_versiones',13),('pasarela_tarifas_aplicadas',16)) e(tabla,n)
 WHERE (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.'+e.tabla))<>e.n)
 THROW 51069,'Tarifas: numero de columnas incompatible, no se modifico.',1;
IF EXISTS(SELECT 1 FROM sys.identity_columns WHERE object_id IN (OBJECT_ID('dbo.comercio_tarifa_versiones'),OBJECT_ID('dbo.pasarela_tarifas_aplicadas'))
 AND (CONVERT(BIGINT,seed_value)<>1 OR CONVERT(BIGINT,increment_value)<>1))
 THROW 51069,'Tarifas: identidad incompatible, no se modifico.',1;
DECLARE @indexes TABLE(tabla SYSNAME,nombre SYSNAME,columnas NVARCHAR(200),filtro NVARCHAR(200),primaria BIT);
INSERT @indexes VALUES
(N'comercio_tarifa_versiones',N'pk_comercio_tarifa_versiones',N'id_version',N'',1),
(N'comercio_tarifa_versiones',N'uq_ctv_general_actual',N'id_unidad_negocio',N'ID_COMERCIO_ALIADOISNULLANDVIGENTE_HASTA_UTCISNULL',0),
(N'comercio_tarifa_versiones',N'uq_ctv_comercio_actual',N'id_unidad_negocio,id_comercio_aliado',N'ID_COMERCIO_ALIADOISNOTNULLANDVIGENTE_HASTA_UTCISNULL',0),
(N'pasarela_tarifas_aplicadas',N'pk_pasarela_tarifas_aplicadas',N'id_tarifa_aplicada',N'',1),
(N'pasarela_tarifas_aplicadas',N'uq_pta_cobro',N'id_cobro',N'ID_COBROISNOTNULL',0),
(N'pasarela_tarifas_aplicadas',N'uq_pta_pago',N'id_pago',N'ID_PAGOISNOTNULL',0);
IF EXISTS(SELECT 1 FROM @indexes e LEFT JOIN sys.indexes i ON i.object_id=OBJECT_ID(N'dbo.'+e.tabla) AND i.name=e.nombre
 WHERE i.index_id IS NULL OR i.is_unique<>1 OR i.is_primary_key<>e.primaria OR i.is_disabled<>0 OR i.is_hypothetical<>0 OR i.ignore_dup_key<>0
 OR i.type<>CASE WHEN e.primaria=1 THEN 1 ELSE 2 END
 OR UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(i.filter_definition,''),' ',''),'[',''),']',''),'(',''),')',''),CHAR(9),''),CHAR(13),''),CHAR(10),''))<>e.filtro
 OR (SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY k.key_ordinal) FROM sys.index_columns k JOIN sys.columns c
 ON c.object_id=k.object_id AND c.column_id=k.column_id WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND k.is_included_column=0)<>e.columnas
 OR EXISTS(SELECT 1 FROM sys.index_columns k WHERE k.object_id=i.object_id AND k.index_id=i.index_id AND (k.is_included_column=1 OR k.is_descending_key=1)))
 THROW 51069,'Tarifas: indice incompatible, no se modifico.',1;
DECLARE @fks TABLE(tabla SYSNAME,nombre SYSNAME,columna SYSNAME,destino SYSNAME,referida SYSNAME);
INSERT @fks VALUES
(N'comercio_tarifa_versiones',N'fk_ctv_unidad',N'id_unidad_negocio',N'unidades_negocio',N'id_unidad_negocio'),
(N'comercio_tarifa_versiones',N'fk_ctv_comercio',N'id_comercio_aliado',N'comercios_aliados',N'id_comercio_aliado'),
(N'comercio_tarifa_versiones',N'fk_ctv_creador',N'creado_por_usuario',N'usuarios',N'id_usuario'),
(N'pasarela_tarifas_aplicadas',N'fk_pta_cobro',N'id_cobro',N'comercio_pasarela_cobros',N'id_cobro'),
(N'pasarela_tarifas_aplicadas',N'fk_pta_pago',N'id_pago',N'comercio_pasarela_pagos',N'id_pago'),
(N'pasarela_tarifas_aplicadas',N'fk_pta_version',N'id_version',N'comercio_tarifa_versiones',N'id_version');
IF EXISTS(SELECT 1 FROM @fks e LEFT JOIN sys.foreign_keys f ON f.parent_object_id=OBJECT_ID(N'dbo.'+e.tabla) AND f.name=e.nombre
 WHERE f.object_id IS NULL OR f.referenced_object_id<>OBJECT_ID(N'dbo.'+e.destino) OR f.is_disabled<>0 OR f.is_not_trusted<>0
 OR f.delete_referential_action<>0 OR f.update_referential_action<>0
 OR (SELECT COUNT(*) FROM sys.foreign_key_columns k WHERE k.constraint_object_id=f.object_id)<>1
 OR NOT EXISTS(SELECT 1 FROM sys.foreign_key_columns k JOIN sys.columns p ON p.object_id=k.parent_object_id AND p.column_id=k.parent_column_id
 JOIN sys.columns r ON r.object_id=k.referenced_object_id AND r.column_id=k.referenced_column_id
 WHERE k.constraint_object_id=f.object_id AND p.name=e.columna AND r.name=e.referida))
 THROW 51069,'Tarifas: relacion incompatible, no se modifico.',1;
IF (SELECT COUNT(*) FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.comercio_tarifa_versiones'))<>4
 OR (SELECT COUNT(*) FROM sys.check_constraints WHERE parent_object_id=OBJECT_ID('dbo.pasarela_tarifas_aplicadas'))<>6
 OR (SELECT COUNT(*) FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.comercio_tarifa_versiones') AND index_id>0)<>3
 OR (SELECT COUNT(*) FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.pasarela_tarifas_aplicadas') AND index_id>0)<>3
 OR (SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.comercio_tarifa_versiones'))<>3
 OR (SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('dbo.pasarela_tarifas_aplicadas'))<>3
 THROW 51069,'Tarifas: estructura adicional incompatible, no se modifico.',1;
IF EXISTS(SELECT 1 FROM dbo.comercio_tarifa_versiones a JOIN dbo.comercio_tarifa_versiones b
 ON a.id_unidad_negocio=b.id_unidad_negocio AND (a.id_comercio_aliado=b.id_comercio_aliado OR (a.id_comercio_aliado IS NULL AND b.id_comercio_aliado IS NULL))
 AND a.id_version<b.id_version AND a.vigente_desde_utc<ISNULL(b.vigente_hasta_utc,'9999-12-31T23:59:59.9999999')
 AND b.vigente_desde_utc<ISNULL(a.vigente_hasta_utc,'9999-12-31T23:59:59.9999999'))
 THROW 51069,'Tarifas: vigencias superpuestas, no se modifico.',1;
COMMIT;
