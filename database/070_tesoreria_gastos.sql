-- Additive treasury domain. No Wallet, historical ledger, funds, bank payment,
-- credentials or operational-account seed is created by this migration.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
SET XACT_ABORT ON;
BEGIN TRY
 BEGIN TRANSACTION;
 IF OBJECT_ID('dbo.cuentas_operativas','U') IS NULL OR OBJECT_ID('dbo.usuarios','U') IS NULL
    OR OBJECT_ID('dbo.ledger_transacciones','U') IS NULL
    THROW 59700,N'Faltan tablas requeridas para tesorería.',1;

 DECLARE @tables TABLE(n SYSNAME);
 INSERT @tables VALUES('tesoreria_presupuestos'),('tesoreria_presupuesto_revisiones'),('tesoreria_gastos'),
 ('tesoreria_gasto_lineas'),('tesoreria_destinos'),('tesoreria_intentos_pago'),('tesoreria_reservas'),('tesoreria_retenciones');
 DECLARE @existing INT=(SELECT COUNT(*) FROM @tables WHERE OBJECT_ID('dbo.'+n,'U') IS NOT NULL);
 IF @existing NOT IN(0,8) THROW 59701,N'Esquema parcial de tesorería; requiere revisión.',1;
 IF @existing=0
 BEGIN
  CREATE TABLE dbo.tesoreria_presupuestos(
   id_cuenta_operativa BIGINT NOT NULL,
   tope_solicitado DECIMAL(18,2) NOT NULL CONSTRAINT DF_tes_pres_tope DEFAULT 0,
   fondos_asignados DECIMAL(18,2) NOT NULL CONSTRAINT DF_tes_pres_fondos DEFAULT 0,
   version BIGINT NOT NULL CONSTRAINT DF_tes_pres_version DEFAULT 0,
   fecha_creacion DATETIME2 NOT NULL,fecha_actualizacion DATETIME2 NOT NULL,
   CONSTRAINT PK_tes_pres PRIMARY KEY(id_cuenta_operativa),
   CONSTRAINT FK_tes_pres_cuenta FOREIGN KEY(id_cuenta_operativa) REFERENCES dbo.cuentas_operativas(id_cuenta_operativa),
   CONSTRAINT CK_tes_pres_importes CHECK(tope_solicitado>=0 AND fondos_asignados>=0 AND fondos_asignados<=tope_solicitado AND version>=0),
   CONSTRAINT CK_tes_pres_fechas CHECK(fecha_actualizacion>=fecha_creacion)
  );
  CREATE TABLE dbo.tesoreria_presupuesto_revisiones(
   id_operacion UNIQUEIDENTIFIER NOT NULL,id_cuenta_operativa BIGINT NOT NULL,id_usuario_actor BIGINT NOT NULL,
   request_hash BINARY(32) NOT NULL,tipo NVARCHAR(20) NOT NULL,origen NVARCHAR(30) NOT NULL,observacion NVARCHAR(1000) NOT NULL,
   tope_anterior DECIMAL(18,2) NOT NULL,tope_resultante DECIMAL(18,2) NOT NULL,
   fondos_anteriores DECIMAL(18,2) NOT NULL,fondos_resultantes DECIMAL(18,2) NOT NULL,
   version_anterior BIGINT NOT NULL,version_resultante BIGINT NOT NULL,version_cobertura BIGINT NULL,fecha_operacion DATETIME2 NOT NULL,
   CONSTRAINT PK_tes_revision PRIMARY KEY(id_operacion),
   CONSTRAINT UQ_tes_revision_version UNIQUE(id_cuenta_operativa,version_resultante),
   CONSTRAINT FK_tes_revision_presupuesto FOREIGN KEY(id_cuenta_operativa) REFERENCES dbo.tesoreria_presupuestos(id_cuenta_operativa),
   CONSTRAINT FK_tes_revision_actor FOREIGN KEY(id_usuario_actor) REFERENCES dbo.usuarios(id_usuario),
   CONSTRAINT CK_tes_revision_id CHECK(id_operacion<>'00000000-0000-0000-0000-000000000000'),
   CONSTRAINT CK_tes_revision_importes CHECK(tope_anterior>=0 AND tope_resultante>=0 AND fondos_anteriores>=0 AND fondos_resultantes>=0
      AND fondos_anteriores<=tope_anterior AND fondos_resultantes<=tope_resultante),
   CONSTRAINT CK_tes_revision_version CHECK(version_anterior>=0 AND version_anterior<9223372036854775807 AND version_resultante=version_anterior+1),
   CONSTRAINT CK_tes_revision_tipo CHECK((tipo='PLANIFICACION' AND fondos_anteriores=fondos_resultantes AND version_cobertura IS NULL) OR (tipo='ASIGNACION' AND version_cobertura>=0 AND version_cobertura IS NOT NULL)),
   CONSTRAINT CK_tes_revision_origen CHECK(origen IN('PRESTAMO_SOCIOS','APORTE_CAPITAL','INGRESOS_OPERACION','OTRO_DOCUMENTADO') AND LEN(LTRIM(RTRIM(observacion)))>0)
  );
  CREATE TABLE dbo.tesoreria_gastos(
   id_gasto UNIQUEIDENTIFIER NOT NULL,id_cuenta_operativa BIGINT NOT NULL,id_usuario_actor BIGINT NOT NULL,request_hash BINARY(32) NOT NULL,
   version BIGINT NOT NULL,estado NVARCHAR(40) NOT NULL,moneda NVARCHAR(3) NOT NULL,
   total_base DECIMAL(18,2) NOT NULL,total_impuestos DECIMAL(18,2) NOT NULL,total_retenciones DECIMAL(18,2) NOT NULL,
   neto_proveedor DECIMAL(18,2) NOT NULL,reserva_bruta DECIMAL(18,2) NOT NULL,
   fecha_creacion DATETIME2 NOT NULL,fecha_actualizacion DATETIME2 NOT NULL,
   CONSTRAINT PK_tes_gasto PRIMARY KEY(id_gasto),
   CONSTRAINT UQ_tes_gasto_cuenta UNIQUE(id_gasto,id_cuenta_operativa),
   CONSTRAINT FK_tes_gasto_presupuesto FOREIGN KEY(id_cuenta_operativa) REFERENCES dbo.tesoreria_presupuestos(id_cuenta_operativa),
   CONSTRAINT FK_tes_gasto_actor FOREIGN KEY(id_usuario_actor) REFERENCES dbo.usuarios(id_usuario),
   CONSTRAINT CK_tes_gasto_id CHECK(id_gasto<>'00000000-0000-0000-0000-000000000000'),
   CONSTRAINT CK_tes_gasto_importes CHECK(total_base>0 AND total_impuestos>=0 AND total_retenciones>=0 AND neto_proveedor>0
     AND reserva_bruta=total_base+total_impuestos AND neto_proveedor+total_retenciones=reserva_bruta AND moneda='COP'),
   CONSTRAINT CK_tes_gasto_version CHECK(version>=1 AND fecha_actualizacion>=fecha_creacion),
   CONSTRAINT CK_tes_gasto_estado CHECK(estado IN('BORRADOR','PREPARADO','RESERVADO','ENVIADO_PASSPORT','LIQUIDADO','RECHAZADO','ERROR','REVISION'))
  );
  CREATE INDEX IX_tes_gasto_cuenta_fecha ON dbo.tesoreria_gastos(id_cuenta_operativa,fecha_creacion);
  CREATE TABLE dbo.tesoreria_gasto_lineas(
   id_gasto UNIQUEIDENTIFIER NOT NULL,orden INT NOT NULL,concepto NVARCHAR(200) NOT NULL,
   base DECIMAL(18,2) NOT NULL,impuestos DECIMAL(18,2) NOT NULL,retenciones DECIMAL(18,2) NOT NULL,
   bruto DECIMAL(18,2) NOT NULL,neto DECIMAL(18,2) NOT NULL,
   CONSTRAINT PK_tes_linea PRIMARY KEY(id_gasto,orden),
   CONSTRAINT FK_tes_linea_gasto FOREIGN KEY(id_gasto) REFERENCES dbo.tesoreria_gastos(id_gasto),
   CONSTRAINT CK_tes_linea_orden CHECK(orden BETWEEN 1 AND 100 AND LEN(LTRIM(RTRIM(concepto)))>0),
   CONSTRAINT CK_tes_linea_importes CHECK(base>0 AND impuestos>=0 AND retenciones>=0 AND bruto=base+impuestos AND neto>=0 AND neto+retenciones=bruto)
  );
  CREATE TABLE dbo.tesoreria_destinos(
   id_preparacion UNIQUEIDENTIFIER NOT NULL,id_gasto UNIQUEIDENTIFIER NOT NULL,version_gasto BIGINT NOT NULL,
   id_usuario_actor BIGINT NOT NULL,version_seguridad_actor INT NOT NULL,neto_proveedor DECIMAL(18,2) NOT NULL,moneda NVARCHAR(3) NOT NULL,
   key_type NVARCHAR(10) NOT NULL,key_value_hash NVARCHAR(64) NOT NULL,key_value_masked NVARCHAR(100) NOT NULL,
   titular_nombre_masked NVARCHAR(100) NOT NULL,entidad_financiera NVARCHAR(150) NOT NULL,cuenta_masked NVARCHAR(50) NOT NULL,
   passport_resolution_id NVARCHAR(100) NOT NULL,fecha_creacion DATETIME2 NOT NULL,fecha_expiracion DATETIME2 NOT NULL,fecha_consumo DATETIME2 NULL,
   CONSTRAINT PK_tes_destino PRIMARY KEY(id_preparacion),
   CONSTRAINT UQ_tes_destino_scope UNIQUE(id_preparacion,id_gasto,id_usuario_actor),
   CONSTRAINT UQ_tes_destino_resolution UNIQUE(passport_resolution_id),
   CONSTRAINT FK_tes_destino_gasto FOREIGN KEY(id_gasto) REFERENCES dbo.tesoreria_gastos(id_gasto),
   CONSTRAINT FK_tes_destino_actor FOREIGN KEY(id_usuario_actor) REFERENCES dbo.usuarios(id_usuario),
   CONSTRAINT CK_tes_destino_id CHECK(id_preparacion<>'00000000-0000-0000-0000-000000000000'),
   CONSTRAINT CK_tes_destino_importes CHECK(neto_proveedor>0 AND moneda='COP' AND version_gasto>=1 AND version_seguridad_actor>=0),
   CONSTRAINT CK_tes_destino_key CHECK(key_type IN('ID','PHONE','EMAIL','ALPHA','BCODE') AND LEN(key_value_hash)=64
     AND LEN(key_value_masked)>0 AND LEN(titular_nombre_masked)>0 AND LEN(entidad_financiera)>0 AND LEN(cuenta_masked)>0 AND LEN(passport_resolution_id)>0),
   CONSTRAINT CK_tes_destino_fechas CHECK(fecha_expiracion>fecha_creacion AND fecha_expiracion<=DATEADD(MINUTE,5,fecha_creacion)
     AND (fecha_consumo IS NULL OR (fecha_consumo>=fecha_creacion AND fecha_consumo<fecha_expiracion)))
  );
  CREATE TABLE dbo.tesoreria_intentos_pago(
   id_intento UNIQUEIDENTIFIER NOT NULL,id_operacion UNIQUEIDENTIFIER NOT NULL,id_gasto UNIQUEIDENTIFIER NOT NULL,
   id_preparacion UNIQUEIDENTIFIER NOT NULL,id_cuenta_operativa BIGINT NOT NULL,id_usuario_actor BIGINT NOT NULL,
   request_hash BINARY(32) NOT NULL,version_gasto BIGINT NOT NULL,estado NVARCHAR(40) NOT NULL,
   neto_proveedor DECIMAL(18,2) NOT NULL,moneda NVARCHAR(3) NOT NULL,passport_resolution_id NVARCHAR(100) NOT NULL,
   passport_resolution_expires_at_utc DATETIME2 NOT NULL,account_id_fingerprint NVARCHAR(12) NOT NULL,
   config_key_reference NVARCHAR(100) NOT NULL,ambiente NVARCHAR(20) NOT NULL,passport_payment_id NVARCHAR(100) NULL,
   codigo_error NVARCHAR(100) NULL,id_transaccion_ledger BIGINT NULL,fecha_creacion DATETIME2 NOT NULL,
   fecha_envio_passport DATETIME2 NULL,fecha_finalizacion DATETIME2 NULL,fecha_actualizacion DATETIME2 NOT NULL,
   CONSTRAINT PK_tes_intento PRIMARY KEY(id_intento),
   CONSTRAINT UQ_tes_intento_cuenta UNIQUE(id_intento,id_cuenta_operativa),
   CONSTRAINT UQ_tes_intento_operacion UNIQUE(id_operacion),CONSTRAINT UQ_tes_intento_gasto UNIQUE(id_gasto),
   CONSTRAINT UQ_tes_intento_preparacion UNIQUE(id_preparacion),CONSTRAINT UQ_tes_intento_resolution UNIQUE(passport_resolution_id),
   CONSTRAINT FK_tes_intento_gasto_cuenta FOREIGN KEY(id_gasto,id_cuenta_operativa) REFERENCES dbo.tesoreria_gastos(id_gasto,id_cuenta_operativa),
   CONSTRAINT FK_tes_intento_destino_actor FOREIGN KEY(id_preparacion,id_gasto,id_usuario_actor) REFERENCES dbo.tesoreria_destinos(id_preparacion,id_gasto,id_usuario_actor),
   CONSTRAINT FK_tes_intento_ledger FOREIGN KEY(id_transaccion_ledger) REFERENCES dbo.ledger_transacciones(id_transaccion_ledger),
   CONSTRAINT CK_tes_intento_ids CHECK(id_intento<>'00000000-0000-0000-0000-000000000000' AND id_operacion<>'00000000-0000-0000-0000-000000000000'),
   CONSTRAINT CK_tes_intento_importes CHECK(neto_proveedor>0 AND moneda='COP' AND version_gasto>=1),
   CONSTRAINT CK_tes_intento_estado CHECK(estado IN('PENDIENTE_ENVIO_PASSPORT','ENVIADO_PASSPORT','LIQUIDADO','RECHAZADO','ERROR','REVISION')),
   CONSTRAINT CK_tes_intento_origen CHECK(LEN(account_id_fingerprint)=12 AND LEN(config_key_reference)>0 AND LEN(passport_resolution_id)>0 AND ambiente IN('SANDBOX','PRODUCCION')),
   CONSTRAINT CK_tes_intento_fechas CHECK(passport_resolution_expires_at_utc>fecha_creacion AND fecha_actualizacion>=fecha_creacion
     AND (fecha_envio_passport IS NULL OR fecha_envio_passport>=fecha_creacion) AND (fecha_finalizacion IS NULL OR fecha_finalizacion>=fecha_creacion)
     AND (estado<>'PENDIENTE_ENVIO_PASSPORT' OR (fecha_envio_passport IS NULL AND fecha_finalizacion IS NULL))
     AND (estado NOT IN('ENVIADO_PASSPORT','LIQUIDADO') OR fecha_envio_passport IS NOT NULL)
     AND (estado NOT IN('LIQUIDADO','RECHAZADO','ERROR') OR fecha_finalizacion IS NOT NULL)
     AND (estado<>'LIQUIDADO' OR (passport_payment_id IS NOT NULL AND id_transaccion_ledger IS NOT NULL)))
  );
  CREATE UNIQUE INDEX UX_tes_intento_payment ON dbo.tesoreria_intentos_pago(passport_payment_id) WHERE passport_payment_id IS NOT NULL;
  CREATE INDEX IX_tes_intento_estado_fecha ON dbo.tesoreria_intentos_pago(estado,fecha_creacion);
  CREATE TABLE dbo.tesoreria_reservas(
   id_intento UNIQUEIDENTIFIER NOT NULL,id_cuenta_operativa BIGINT NOT NULL,bruto DECIMAL(18,2) NOT NULL,
   neto DECIMAL(18,2) NOT NULL,retenido DECIMAL(18,2) NOT NULL,estado NVARCHAR(20) NOT NULL,
   fecha_creacion DATETIME2 NOT NULL,fecha_finalizacion DATETIME2 NULL,
   CONSTRAINT PK_tes_reserva PRIMARY KEY(id_intento),
   CONSTRAINT FK_tes_reserva_intento_cuenta FOREIGN KEY(id_intento,id_cuenta_operativa) REFERENCES dbo.tesoreria_intentos_pago(id_intento,id_cuenta_operativa),
   CONSTRAINT CK_tes_reserva_importes CHECK(bruto>0 AND neto>0 AND retenido>=0 AND bruto=neto+retenido),
   CONSTRAINT CK_tes_reserva_estado CHECK((estado='ACTIVA' AND fecha_finalizacion IS NULL) OR (estado IN('CONSUMIDA','LIBERADA') AND fecha_finalizacion>=fecha_creacion))
  );
  CREATE INDEX IX_tes_reserva_cuenta_estado ON dbo.tesoreria_reservas(id_cuenta_operativa,estado);
  CREATE TABLE dbo.tesoreria_retenciones(
   id_intento UNIQUEIDENTIFIER NOT NULL,id_cuenta_operativa BIGINT NOT NULL,valor DECIMAL(18,2) NOT NULL,
   estado NVARCHAR(20) NOT NULL,fecha_creacion DATETIME2 NOT NULL,
   CONSTRAINT PK_tes_retencion PRIMARY KEY(id_intento),
   CONSTRAINT FK_tes_retencion_intento_cuenta FOREIGN KEY(id_intento,id_cuenta_operativa) REFERENCES dbo.tesoreria_intentos_pago(id_intento,id_cuenta_operativa),
   CONSTRAINT CK_tes_retencion_importe CHECK(valor>0),CONSTRAINT CK_tes_retencion_estado CHECK(estado='PENDIENTE')
  );
  CREATE INDEX IX_tes_retencion_cuenta_estado ON dbo.tesoreria_retenciones(id_cuenta_operativa,estado);
 END;

 -- Re-entry validates reviewed metadata rather than repairing partial objects.
 DECLARE @columns TABLE(tab SYSNAME,n SYSNAME,t SYSNAME,l SMALLINT,nullable BIT);
 INSERT @columns VALUES
 ('tesoreria_destinos','id_preparacion','uniqueidentifier',16,0),
 ('tesoreria_destinos','id_gasto','uniqueidentifier',16,0),
 ('tesoreria_destinos','version_gasto','bigint',8,0),
 ('tesoreria_destinos','id_usuario_actor','bigint',8,0),
 ('tesoreria_destinos','version_seguridad_actor','int',4,0),
 ('tesoreria_destinos','neto_proveedor','decimal',9,0),
 ('tesoreria_destinos','moneda','nvarchar',6,0),
 ('tesoreria_destinos','key_type','nvarchar',20,0),
 ('tesoreria_destinos','key_value_hash','nvarchar',128,0),
 ('tesoreria_destinos','key_value_masked','nvarchar',200,0),
 ('tesoreria_destinos','titular_nombre_masked','nvarchar',200,0),
 ('tesoreria_destinos','entidad_financiera','nvarchar',300,0),
 ('tesoreria_destinos','cuenta_masked','nvarchar',100,0),
 ('tesoreria_destinos','passport_resolution_id','nvarchar',200,0),
 ('tesoreria_destinos','fecha_creacion','datetime2',8,0),
 ('tesoreria_destinos','fecha_expiracion','datetime2',8,0),
 ('tesoreria_destinos','fecha_consumo','datetime2',8,1),
 ('tesoreria_gastos','id_gasto','uniqueidentifier',16,0),
 ('tesoreria_gastos','id_cuenta_operativa','bigint',8,0),
 ('tesoreria_gastos','id_usuario_actor','bigint',8,0),
 ('tesoreria_gastos','request_hash','binary',32,0),
 ('tesoreria_gastos','version','bigint',8,0),
 ('tesoreria_gastos','estado','nvarchar',80,0),
 ('tesoreria_gastos','moneda','nvarchar',6,0),
 ('tesoreria_gastos','total_base','decimal',9,0),
 ('tesoreria_gastos','total_impuestos','decimal',9,0),
 ('tesoreria_gastos','total_retenciones','decimal',9,0),
 ('tesoreria_gastos','neto_proveedor','decimal',9,0),
 ('tesoreria_gastos','reserva_bruta','decimal',9,0),
 ('tesoreria_gastos','fecha_creacion','datetime2',8,0),
 ('tesoreria_gastos','fecha_actualizacion','datetime2',8,0),
 ('tesoreria_gasto_lineas','id_gasto','uniqueidentifier',16,0),
 ('tesoreria_gasto_lineas','orden','int',4,0),
 ('tesoreria_gasto_lineas','concepto','nvarchar',400,0),
 ('tesoreria_gasto_lineas','base','decimal',9,0),
 ('tesoreria_gasto_lineas','impuestos','decimal',9,0),
 ('tesoreria_gasto_lineas','retenciones','decimal',9,0),
 ('tesoreria_gasto_lineas','bruto','decimal',9,0),
 ('tesoreria_gasto_lineas','neto','decimal',9,0),
 ('tesoreria_intentos_pago','id_intento','uniqueidentifier',16,0),
 ('tesoreria_intentos_pago','id_operacion','uniqueidentifier',16,0),
 ('tesoreria_intentos_pago','id_gasto','uniqueidentifier',16,0),
 ('tesoreria_intentos_pago','id_preparacion','uniqueidentifier',16,0),
 ('tesoreria_intentos_pago','id_cuenta_operativa','bigint',8,0),
 ('tesoreria_intentos_pago','id_usuario_actor','bigint',8,0),
 ('tesoreria_intentos_pago','request_hash','binary',32,0),
 ('tesoreria_intentos_pago','version_gasto','bigint',8,0),
 ('tesoreria_intentos_pago','estado','nvarchar',80,0),
 ('tesoreria_intentos_pago','neto_proveedor','decimal',9,0),
 ('tesoreria_intentos_pago','moneda','nvarchar',6,0),
 ('tesoreria_intentos_pago','passport_resolution_id','nvarchar',200,0),
 ('tesoreria_intentos_pago','passport_resolution_expires_at_utc','datetime2',8,0),
 ('tesoreria_intentos_pago','account_id_fingerprint','nvarchar',24,0),
 ('tesoreria_intentos_pago','config_key_reference','nvarchar',200,0),
 ('tesoreria_intentos_pago','ambiente','nvarchar',40,0),
 ('tesoreria_intentos_pago','passport_payment_id','nvarchar',200,1),
 ('tesoreria_intentos_pago','codigo_error','nvarchar',200,1),
 ('tesoreria_intentos_pago','id_transaccion_ledger','bigint',8,1),
 ('tesoreria_intentos_pago','fecha_creacion','datetime2',8,0),
 ('tesoreria_intentos_pago','fecha_envio_passport','datetime2',8,1),
 ('tesoreria_intentos_pago','fecha_finalizacion','datetime2',8,1),
 ('tesoreria_intentos_pago','fecha_actualizacion','datetime2',8,0),
 ('tesoreria_reservas','id_intento','uniqueidentifier',16,0),
 ('tesoreria_reservas','id_cuenta_operativa','bigint',8,0),
 ('tesoreria_reservas','bruto','decimal',9,0),
 ('tesoreria_reservas','neto','decimal',9,0),
 ('tesoreria_reservas','retenido','decimal',9,0),
 ('tesoreria_reservas','estado','nvarchar',40,0),
 ('tesoreria_reservas','fecha_creacion','datetime2',8,0),
 ('tesoreria_reservas','fecha_finalizacion','datetime2',8,1),
 ('tesoreria_retenciones','id_intento','uniqueidentifier',16,0),
 ('tesoreria_retenciones','id_cuenta_operativa','bigint',8,0),
 ('tesoreria_retenciones','valor','decimal',9,0),
 ('tesoreria_retenciones','estado','nvarchar',40,0),
 ('tesoreria_retenciones','fecha_creacion','datetime2',8,0),
 ('tesoreria_presupuestos','id_cuenta_operativa','bigint',8,0),
 ('tesoreria_presupuestos','tope_solicitado','decimal',9,0),
 ('tesoreria_presupuestos','fondos_asignados','decimal',9,0),
 ('tesoreria_presupuestos','version','bigint',8,0),
 ('tesoreria_presupuestos','fecha_creacion','datetime2',8,0),
 ('tesoreria_presupuestos','fecha_actualizacion','datetime2',8,0),
 ('tesoreria_presupuesto_revisiones','id_operacion','uniqueidentifier',16,0),
 ('tesoreria_presupuesto_revisiones','id_cuenta_operativa','bigint',8,0),
 ('tesoreria_presupuesto_revisiones','id_usuario_actor','bigint',8,0),
 ('tesoreria_presupuesto_revisiones','request_hash','binary',32,0),
 ('tesoreria_presupuesto_revisiones','tipo','nvarchar',40,0),
 ('tesoreria_presupuesto_revisiones','origen','nvarchar',60,0),
 ('tesoreria_presupuesto_revisiones','observacion','nvarchar',2000,0),
 ('tesoreria_presupuesto_revisiones','tope_anterior','decimal',9,0),
 ('tesoreria_presupuesto_revisiones','tope_resultante','decimal',9,0),
 ('tesoreria_presupuesto_revisiones','fondos_anteriores','decimal',9,0),
 ('tesoreria_presupuesto_revisiones','fondos_resultantes','decimal',9,0),
 ('tesoreria_presupuesto_revisiones','version_anterior','bigint',8,0),
 ('tesoreria_presupuesto_revisiones','version_resultante','bigint',8,0),
 ('tesoreria_presupuesto_revisiones','version_cobertura','bigint',8,1),
 ('tesoreria_presupuesto_revisiones','fecha_operacion','datetime2',8,0);
 IF EXISTS(SELECT 1 FROM @columns x LEFT JOIN sys.columns c ON c.object_id=OBJECT_ID('dbo.'+x.tab) AND c.name=x.n
 WHERE c.column_id IS NULL OR TYPE_NAME(c.user_type_id)<>x.t OR c.max_length<>x.l OR c.is_nullable<>x.nullable OR c.is_identity=1 OR c.is_computed=1)
 OR EXISTS(SELECT 1 FROM @tables t WHERE (SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.'+t.n))<>(SELECT COUNT(*) FROM @columns WHERE tab=t.n))
 OR EXISTS(SELECT 1 FROM sys.columns c JOIN @tables t ON c.object_id=OBJECT_ID('dbo.'+t.n)
 WHERE TYPE_NAME(c.user_type_id)='decimal' AND (c.precision<>18 OR c.scale<>2))
 THROW 59701,N'Las columnas de tesorería requieren revisión.',1;
 DECLARE @checks TABLE(tab SYSNAME,n SYSNAME,expected NVARCHAR(MAX));
 INSERT @checks VALUES
 ('tesoreria_presupuestos','CK_tes_pres_importes',N'tope_solicitado>=0 AND fondos_asignados>=0 AND fondos_asignados<=tope_solicitado AND version>=0'),
 ('tesoreria_presupuestos','CK_tes_pres_fechas',N'fecha_actualizacion>=fecha_creacion'),
 ('tesoreria_presupuesto_revisiones','CK_tes_revision_id',N'id_operacion<>''00000000-0000-0000-0000-000000000000'''),
 ('tesoreria_presupuesto_revisiones','CK_tes_revision_importes',N'tope_anterior>=0 AND tope_resultante>=0 AND fondos_anteriores>=0 AND fondos_resultantes>=0
      AND fondos_anteriores<=tope_anterior AND fondos_resultantes<=tope_resultante'),
 ('tesoreria_presupuesto_revisiones','CK_tes_revision_version',N'version_anterior>=0 AND version_anterior<9223372036854775807 AND version_resultante=version_anterior+1'),
 ('tesoreria_presupuesto_revisiones','CK_tes_revision_tipo',N'(tipo=''PLANIFICACION'' AND fondos_anteriores=fondos_resultantes AND version_cobertura IS NULL) OR (tipo=''ASIGNACION'' AND version_cobertura>=0 AND version_cobertura IS NOT NULL)'),
 ('tesoreria_presupuesto_revisiones','CK_tes_revision_origen',N'origen IN(''PRESTAMO_SOCIOS'',''APORTE_CAPITAL'',''INGRESOS_OPERACION'',''OTRO_DOCUMENTADO'') AND LEN(LTRIM(RTRIM(observacion)))>0'),
 ('tesoreria_gastos','CK_tes_gasto_id',N'id_gasto<>''00000000-0000-0000-0000-000000000000'''),
 ('tesoreria_gastos','CK_tes_gasto_importes',N'total_base>0 AND total_impuestos>=0 AND total_retenciones>=0 AND neto_proveedor>0
     AND reserva_bruta=total_base+total_impuestos AND neto_proveedor+total_retenciones=reserva_bruta AND moneda=''COP'''),
 ('tesoreria_gastos','CK_tes_gasto_version',N'version>=1 AND fecha_actualizacion>=fecha_creacion'),
 ('tesoreria_gastos','CK_tes_gasto_estado',N'estado IN(''BORRADOR'',''PREPARADO'',''RESERVADO'',''ENVIADO_PASSPORT'',''LIQUIDADO'',''RECHAZADO'',''ERROR'',''REVISION'')'),
 ('tesoreria_gasto_lineas','CK_tes_linea_orden',N'orden BETWEEN 1 AND 100 AND LEN(LTRIM(RTRIM(concepto)))>0'),
 ('tesoreria_gasto_lineas','CK_tes_linea_importes',N'base>0 AND impuestos>=0 AND retenciones>=0 AND bruto=base+impuestos AND neto>=0 AND neto+retenciones=bruto'),
 ('tesoreria_destinos','CK_tes_destino_id',N'id_preparacion<>''00000000-0000-0000-0000-000000000000'''),
 ('tesoreria_destinos','CK_tes_destino_importes',N'neto_proveedor>0 AND moneda=''COP'' AND version_gasto>=1 AND version_seguridad_actor>=0'),
 ('tesoreria_destinos','CK_tes_destino_key',N'key_type IN(''ID'',''PHONE'',''EMAIL'',''ALPHA'',''BCODE'') AND LEN(key_value_hash)=64
     AND LEN(key_value_masked)>0 AND LEN(titular_nombre_masked)>0 AND LEN(entidad_financiera)>0 AND LEN(cuenta_masked)>0 AND LEN(passport_resolution_id)>0'),
 ('tesoreria_destinos','CK_tes_destino_fechas',N'fecha_expiracion>fecha_creacion AND fecha_expiracion<=DATEADD(MINUTE,5,fecha_creacion)
     AND (fecha_consumo IS NULL OR (fecha_consumo>=fecha_creacion AND fecha_consumo<fecha_expiracion))'),
 ('tesoreria_intentos_pago','CK_tes_intento_ids',N'id_intento<>''00000000-0000-0000-0000-000000000000'' AND id_operacion<>''00000000-0000-0000-0000-000000000000'''),
 ('tesoreria_intentos_pago','CK_tes_intento_importes',N'neto_proveedor>0 AND moneda=''COP'' AND version_gasto>=1'),
 ('tesoreria_intentos_pago','CK_tes_intento_estado',N'estado IN(''PENDIENTE_ENVIO_PASSPORT'',''ENVIADO_PASSPORT'',''LIQUIDADO'',''RECHAZADO'',''ERROR'',''REVISION'')'),
 ('tesoreria_intentos_pago','CK_tes_intento_origen',N'LEN(account_id_fingerprint)=12 AND LEN(config_key_reference)>0 AND LEN(passport_resolution_id)>0 AND ambiente IN(''SANDBOX'',''PRODUCCION'')'),
 ('tesoreria_intentos_pago','CK_tes_intento_fechas',N'passport_resolution_expires_at_utc>fecha_creacion AND fecha_actualizacion>=fecha_creacion
     AND (fecha_envio_passport IS NULL OR fecha_envio_passport>=fecha_creacion) AND (fecha_finalizacion IS NULL OR fecha_finalizacion>=fecha_creacion)
     AND (estado<>''PENDIENTE_ENVIO_PASSPORT'' OR (fecha_envio_passport IS NULL AND fecha_finalizacion IS NULL))
     AND (estado NOT IN(''ENVIADO_PASSPORT'',''LIQUIDADO'') OR fecha_envio_passport IS NOT NULL)
     AND (estado NOT IN(''LIQUIDADO'',''RECHAZADO'',''ERROR'') OR fecha_finalizacion IS NOT NULL)
     AND (estado<>''LIQUIDADO'' OR (passport_payment_id IS NOT NULL AND id_transaccion_ledger IS NOT NULL))'),
 ('tesoreria_reservas','CK_tes_reserva_importes',N'bruto>0 AND neto>0 AND retenido>=0 AND bruto=neto+retenido'),
 ('tesoreria_reservas','CK_tes_reserva_estado',N'(estado=''ACTIVA'' AND fecha_finalizacion IS NULL) OR (estado IN(''CONSUMIDA'',''LIBERADA'') AND fecha_finalizacion>=fecha_creacion)'),
 ('tesoreria_retenciones','CK_tes_retencion_importe',N'valor>0'),
 ('tesoreria_retenciones','CK_tes_retencion_estado',N'estado=''PENDIENTE''');
 DECLARE @checkName SYSNAME,@expression NVARCHAR(MAX),@canonical NVARCHAR(MAX),@compile NVARCHAR(MAX);
 DECLARE reviewed_checks CURSOR LOCAL FAST_FORWARD FOR SELECT n,expected FROM @checks;
 OPEN reviewed_checks;FETCH NEXT FROM reviewed_checks INTO @checkName,@expression;
 WHILE @@FETCH_STATUS=0
 BEGIN
  SET @canonical=NULL;
  SET @compile=N'CREATE TABLE #tes_reviewed_check([id_preparacion] uniqueidentifier NULL,[id_gasto] uniqueidentifier NULL,[version_gasto] bigint NULL,[id_usuario_actor] bigint NULL,[version_seguridad_actor] int NULL,[neto_proveedor] decimal(18,2) NULL,[moneda] nvarchar(3) NULL,[key_type] nvarchar(10) NULL,[key_value_hash] nvarchar(64) NULL,[key_value_masked] nvarchar(100) NULL,[titular_nombre_masked] nvarchar(100) NULL,[entidad_financiera] nvarchar(150) NULL,[cuenta_masked] nvarchar(50) NULL,[passport_resolution_id] nvarchar(100) NULL,[fecha_creacion] datetime2 NULL,[fecha_expiracion] datetime2 NULL,[fecha_consumo] datetime2 NULL,[id_cuenta_operativa] bigint NULL,[request_hash] binary(32) NULL,[version] bigint NULL,[estado] nvarchar(40) NULL,[total_base] decimal(18,2) NULL,[total_impuestos] decimal(18,2) NULL,[total_retenciones] decimal(18,2) NULL,[reserva_bruta] decimal(18,2) NULL,[fecha_actualizacion] datetime2 NULL,[orden] int NULL,[concepto] nvarchar(200) NULL,[base] decimal(18,2) NULL,[impuestos] decimal(18,2) NULL,[retenciones] decimal(18,2) NULL,[bruto] decimal(18,2) NULL,[neto] decimal(18,2) NULL,[id_intento] uniqueidentifier NULL,[id_operacion] uniqueidentifier NULL,[passport_resolution_expires_at_utc] datetime2 NULL,[account_id_fingerprint] nvarchar(12) NULL,[config_key_reference] nvarchar(100) NULL,[ambiente] nvarchar(20) NULL,[passport_payment_id] nvarchar(100) NULL,[codigo_error] nvarchar(100) NULL,[id_transaccion_ledger] bigint NULL,[fecha_envio_passport] datetime2 NULL,[fecha_finalizacion] datetime2 NULL,[retenido] decimal(18,2) NULL,[valor] decimal(18,2) NULL,[tope_solicitado] decimal(18,2) NULL,[fondos_asignados] decimal(18,2) NULL,[tipo] nvarchar(20) NULL,[origen] nvarchar(30) NULL,[observacion] nvarchar(1000) NULL,[tope_anterior] decimal(18,2) NULL,[tope_resultante] decimal(18,2) NULL,[fondos_anteriores] decimal(18,2) NULL,[fondos_resultantes] decimal(18,2) NULL,[version_anterior] bigint NULL,[version_resultante] bigint NULL,[version_cobertura] bigint NULL,[fecha_operacion] datetime2 NULL,CHECK('+@expression+N'));
   SELECT @out=definition FROM tempdb.sys.check_constraints WHERE parent_object_id=OBJECT_ID(''tempdb..#tes_reviewed_check'');DROP TABLE #tes_reviewed_check;';
  EXEC sys.sp_executesql @compile,N'@out NVARCHAR(MAX) OUTPUT',@out=@canonical OUTPUT;
  IF @canonical IS NULL THROW 59701,N'No se pudo comprobar el control de tesorería.',1;
  UPDATE @checks SET expected=@canonical WHERE n=@checkName;
  FETCH NEXT FROM reviewed_checks INTO @checkName,@expression;
 END;
 CLOSE reviewed_checks;DEALLOCATE reviewed_checks;
 IF EXISTS(SELECT 1 FROM @checks x LEFT JOIN sys.check_constraints c ON c.parent_object_id=OBJECT_ID('dbo.'+x.tab) AND c.name=x.n
 WHERE c.object_id IS NULL OR c.is_disabled=1 OR c.is_not_trusted=1 OR CONVERT(VARBINARY(MAX),c.definition)<>CONVERT(VARBINARY(MAX),x.expected))
 THROW 59701,N'Los controles de tesorería requieren revisión.',1;
 DECLARE @fks TABLE(tab SYSNAME,n SYSNAME,target SYSNAME,cols NVARCHAR(200),refs NVARCHAR(200));
 INSERT @fks VALUES
 ('tesoreria_presupuestos','FK_tes_pres_cuenta','cuentas_operativas','id_cuenta_operativa','id_cuenta_operativa'),
 ('tesoreria_presupuesto_revisiones','FK_tes_revision_presupuesto','tesoreria_presupuestos','id_cuenta_operativa','id_cuenta_operativa'),
 ('tesoreria_presupuesto_revisiones','FK_tes_revision_actor','usuarios','id_usuario_actor','id_usuario'),
 ('tesoreria_gastos','FK_tes_gasto_presupuesto','tesoreria_presupuestos','id_cuenta_operativa','id_cuenta_operativa'),
 ('tesoreria_gastos','FK_tes_gasto_actor','usuarios','id_usuario_actor','id_usuario'),
 ('tesoreria_gasto_lineas','FK_tes_linea_gasto','tesoreria_gastos','id_gasto','id_gasto'),
 ('tesoreria_destinos','FK_tes_destino_gasto','tesoreria_gastos','id_gasto','id_gasto'),
 ('tesoreria_destinos','FK_tes_destino_actor','usuarios','id_usuario_actor','id_usuario'),
 ('tesoreria_intentos_pago','FK_tes_intento_gasto_cuenta','tesoreria_gastos','id_gasto,id_cuenta_operativa','id_gasto,id_cuenta_operativa'),
 ('tesoreria_intentos_pago','FK_tes_intento_destino_actor','tesoreria_destinos','id_preparacion,id_gasto,id_usuario_actor','id_preparacion,id_gasto,id_usuario_actor'),
 ('tesoreria_intentos_pago','FK_tes_intento_ledger','ledger_transacciones','id_transaccion_ledger','id_transaccion_ledger'),
 ('tesoreria_reservas','FK_tes_reserva_intento_cuenta','tesoreria_intentos_pago','id_intento,id_cuenta_operativa','id_intento,id_cuenta_operativa'),
 ('tesoreria_retenciones','FK_tes_retencion_intento_cuenta','tesoreria_intentos_pago','id_intento,id_cuenta_operativa','id_intento,id_cuenta_operativa');
 IF EXISTS(SELECT 1 FROM @fks x LEFT JOIN sys.foreign_keys f ON f.parent_object_id=OBJECT_ID('dbo.'+x.tab) AND f.name=x.n
 OUTER APPLY(SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),p.name),',') WITHIN GROUP(ORDER BY fc.constraint_column_id) cols,
 STRING_AGG(CONVERT(NVARCHAR(MAX),r.name),',') WITHIN GROUP(ORDER BY fc.constraint_column_id) refs FROM sys.foreign_key_columns fc
 JOIN sys.columns p ON p.object_id=fc.parent_object_id AND p.column_id=fc.parent_column_id
 JOIN sys.columns r ON r.object_id=fc.referenced_object_id AND r.column_id=fc.referenced_column_id WHERE fc.constraint_object_id=f.object_id) k
 WHERE f.object_id IS NULL OR f.referenced_object_id<>OBJECT_ID('dbo.'+x.target) OR f.is_disabled=1 OR f.is_not_trusted=1
 OR f.delete_referential_action<>0 OR f.update_referential_action<>0 OR k.cols<>x.cols OR k.refs<>x.refs)
 THROW 59701,N'Las relaciones de tesorería requieren revisión.',1;

 DECLARE @indexes TABLE(tab SYSNAME,n SYSNAME,cols NVARCHAR(200),uniq BIT,predicate NVARCHAR(100));
 INSERT @indexes VALUES
 ('tesoreria_presupuestos','PK_tes_pres','id_cuenta_operativa',1,NULL),
 ('tesoreria_presupuesto_revisiones','PK_tes_revision','id_operacion',1,NULL),
 ('tesoreria_presupuesto_revisiones','UQ_tes_revision_version','id_cuenta_operativa,version_resultante',1,NULL),
 ('tesoreria_gastos','PK_tes_gasto','id_gasto',1,NULL),
 ('tesoreria_gastos','UQ_tes_gasto_cuenta','id_gasto,id_cuenta_operativa',1,NULL),
 ('tesoreria_gasto_lineas','PK_tes_linea','id_gasto,orden',1,NULL),
 ('tesoreria_destinos','PK_tes_destino','id_preparacion',1,NULL),
 ('tesoreria_destinos','UQ_tes_destino_scope','id_preparacion,id_gasto,id_usuario_actor',1,NULL),
 ('tesoreria_destinos','UQ_tes_destino_resolution','passport_resolution_id',1,NULL),
 ('tesoreria_intentos_pago','PK_tes_intento','id_intento',1,NULL),
 ('tesoreria_intentos_pago','UQ_tes_intento_cuenta','id_intento,id_cuenta_operativa',1,NULL),
 ('tesoreria_intentos_pago','UQ_tes_intento_operacion','id_operacion',1,NULL),
 ('tesoreria_intentos_pago','UQ_tes_intento_gasto','id_gasto',1,NULL),
 ('tesoreria_intentos_pago','UQ_tes_intento_preparacion','id_preparacion',1,NULL),
 ('tesoreria_intentos_pago','UQ_tes_intento_resolution','passport_resolution_id',1,NULL),
 ('tesoreria_intentos_pago','UX_tes_intento_payment','passport_payment_id',1,'passport_payment_idisnotnull'),
 ('tesoreria_reservas','PK_tes_reserva','id_intento',1,NULL),
 ('tesoreria_retenciones','PK_tes_retencion','id_intento',1,NULL);
 IF EXISTS(SELECT 1 FROM @indexes x LEFT JOIN sys.indexes i ON i.object_id=OBJECT_ID('dbo.'+x.tab) AND i.name=x.n
 OUTER APPLY(SELECT STRING_AGG(CONVERT(NVARCHAR(MAX),c.name),',') WITHIN GROUP(ORDER BY ic.key_ordinal) cols
 FROM sys.index_columns ic JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
 WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.key_ordinal>0) k
 WHERE i.index_id IS NULL OR i.is_unique<>x.uniq OR i.is_disabled=1 OR i.is_hypothetical=1 OR k.cols<>x.cols
 OR ISNULL(LOWER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(i.filter_definition,'[',''),']',''),'(',''),')',''),' ','')),'')<>ISNULL(x.predicate,'')
 OR EXISTS(SELECT 1 FROM sys.index_columns ic WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id AND (ic.is_included_column=1 OR ic.is_descending_key=1)))
 THROW 59701,N'La unicidad de tesorería requiere revisión.',1;

 -- Database guards are also checked on re-entry. No UPDATE is used to repair
 -- monetary history, and no DELETE is exposed by the application.
 DECLARE @triggers TABLE(n SYSNAME,tab SYSNAME,body NVARCHAR(MAX));
 INSERT @triggers VALUES
 ('TR_tes_revision_inmutable','tesoreria_presupuesto_revisiones',N'IF EXISTS(SELECT 1 FROM deleted) THROW 59702,N''La revisión de presupuesto es inmutable.'',1;'),
 ('TR_tes_linea_inmutable','tesoreria_gasto_lineas',N'IF EXISTS(SELECT 1 FROM deleted) THROW 59702,N''La línea de gasto es inmutable.'',1;'),
 ('TR_tes_retencion_inmutable','tesoreria_retenciones',N'IF EXISTS(SELECT 1 FROM deleted) THROW 59702,N''La retención pendiente es inmutable.'',1;'),
 ('TR_tes_pres_version','tesoreria_presupuestos',N'IF EXISTS(SELECT 1 FROM inserted i LEFT JOIN deleted d ON i.id_cuenta_operativa=d.id_cuenta_operativa WHERE (d.id_cuenta_operativa IS NULL AND (i.version<>0 OR i.tope_solicitado<>0 OR i.fondos_asignados<>0)) OR (d.id_cuenta_operativa IS NOT NULL AND (d.version=9223372036854775807 OR i.version<>d.version+1 OR i.fecha_creacion<>d.fecha_creacion))) THROW 59702,N''El presupuesto exige inicio en cero y una nueva versión.'',1;'),
 ('TR_tes_gasto_inmutable','tesoreria_gastos',N'IF EXISTS(SELECT id_gasto,id_cuenta_operativa,id_usuario_actor,request_hash,CONVERT(VARBINARY(MAX),moneda),total_base,total_impuestos,total_retenciones,neto_proveedor,reserva_bruta,fecha_creacion FROM deleted EXCEPT SELECT id_gasto,id_cuenta_operativa,id_usuario_actor,request_hash,CONVERT(VARBINARY(MAX),moneda),total_base,total_impuestos,total_retenciones,neto_proveedor,reserva_bruta,fecha_creacion FROM inserted) OR EXISTS(SELECT 1 FROM deleted d JOIN inserted i ON i.id_gasto=d.id_gasto WHERE i.version<>d.version) THROW 59702,N''Los importes y la versión monetaria del gasto son inmutables.'',1;'),
 ('TR_tes_destino_inmutable','tesoreria_destinos',N'IF EXISTS(SELECT id_preparacion,id_gasto,version_gasto,id_usuario_actor,version_seguridad_actor,neto_proveedor,CONVERT(VARBINARY(MAX),moneda),CONVERT(VARBINARY(MAX),key_type),CONVERT(VARBINARY(MAX),key_value_hash),CONVERT(VARBINARY(MAX),key_value_masked),CONVERT(VARBINARY(MAX),titular_nombre_masked),CONVERT(VARBINARY(MAX),entidad_financiera),CONVERT(VARBINARY(MAX),cuenta_masked),CONVERT(VARBINARY(MAX),passport_resolution_id),fecha_creacion,fecha_expiracion FROM deleted EXCEPT SELECT id_preparacion,id_gasto,version_gasto,id_usuario_actor,version_seguridad_actor,neto_proveedor,CONVERT(VARBINARY(MAX),moneda),CONVERT(VARBINARY(MAX),key_type),CONVERT(VARBINARY(MAX),key_value_hash),CONVERT(VARBINARY(MAX),key_value_masked),CONVERT(VARBINARY(MAX),titular_nombre_masked),CONVERT(VARBINARY(MAX),entidad_financiera),CONVERT(VARBINARY(MAX),cuenta_masked),CONVERT(VARBINARY(MAX),passport_resolution_id),fecha_creacion,fecha_expiracion FROM inserted) OR EXISTS(SELECT 1 FROM deleted d JOIN inserted i ON i.id_preparacion=d.id_preparacion WHERE d.fecha_consumo IS NOT NULL OR i.fecha_consumo IS NULL) THROW 59702,N''La preparación de destinatario es inmutable.'',1;'),
 ('TR_tes_intento_inmutable','tesoreria_intentos_pago',N'IF EXISTS(SELECT id_intento,id_operacion,id_gasto,id_preparacion,id_cuenta_operativa,id_usuario_actor,request_hash,version_gasto,neto_proveedor,CONVERT(VARBINARY(MAX),moneda),CONVERT(VARBINARY(MAX),passport_resolution_id),passport_resolution_expires_at_utc,CONVERT(VARBINARY(MAX),account_id_fingerprint),CONVERT(VARBINARY(MAX),config_key_reference),CONVERT(VARBINARY(MAX),ambiente),fecha_creacion FROM deleted EXCEPT SELECT id_intento,id_operacion,id_gasto,id_preparacion,id_cuenta_operativa,id_usuario_actor,request_hash,version_gasto,neto_proveedor,CONVERT(VARBINARY(MAX),moneda),CONVERT(VARBINARY(MAX),passport_resolution_id),passport_resolution_expires_at_utc,CONVERT(VARBINARY(MAX),account_id_fingerprint),CONVERT(VARBINARY(MAX),config_key_reference),CONVERT(VARBINARY(MAX),ambiente),fecha_creacion FROM inserted) OR EXISTS(SELECT 1 FROM deleted d JOIN inserted i ON i.id_intento=d.id_intento WHERE (d.passport_payment_id IS NOT NULL AND (i.passport_payment_id IS NULL OR CONVERT(VARBINARY(MAX),d.passport_payment_id)<>CONVERT(VARBINARY(MAX),i.passport_payment_id))) OR (d.fecha_envio_passport IS NOT NULL AND (i.fecha_envio_passport IS NULL OR i.fecha_envio_passport<>d.fecha_envio_passport)) OR (d.estado<>''PENDIENTE_ENVIO_PASSPORT'' AND i.estado=''PENDIENTE_ENVIO_PASSPORT'') OR (d.estado IN(''LIQUIDADO'',''RECHAZADO'',''ERROR'') AND i.estado<>d.estado)) THROW 59702,N''La identidad y el origen del intento son inmutables.'',1;'),
 ('TR_tes_reserva_inmutable','tesoreria_reservas',N'IF EXISTS(SELECT id_intento,id_cuenta_operativa,bruto,neto,retenido,fecha_creacion FROM deleted EXCEPT SELECT id_intento,id_cuenta_operativa,bruto,neto,retenido,fecha_creacion FROM inserted) OR EXISTS(SELECT 1 FROM deleted d JOIN inserted i ON i.id_intento=d.id_intento WHERE d.estado<>''ACTIVA'' OR i.estado NOT IN(''CONSUMIDA'',''LIBERADA'')) THROW 59702,N''La reserva bruta es inmutable y solo finaliza una vez.'',1;');
 DECLARE @name SYSNAME,@table SYSNAME,@body NVARCHAR(MAX),@ddl NVARCHAR(MAX);
 DECLARE reviewed_triggers CURSOR LOCAL FAST_FORWARD FOR SELECT n,tab,body FROM @triggers;
 OPEN reviewed_triggers;FETCH NEXT FROM reviewed_triggers INTO @name,@table,@body;
 WHILE @@FETCH_STATUS=0
 BEGIN
  SET @ddl=N'CREATE TRIGGER dbo.'+QUOTENAME(@name)+N' ON dbo.'+QUOTENAME(@table)+N' AFTER INSERT,UPDATE AS BEGIN SET NOCOUNT ON; '+@body+N' END;';
  IF @existing=0 EXEC sys.sp_executesql @ddl;
  IF NOT EXISTS(SELECT 1 FROM sys.triggers t JOIN sys.sql_modules m ON m.object_id=t.object_id
    WHERE t.parent_id=OBJECT_ID('dbo.'+@table) AND t.name=@name AND t.is_disabled=0
      AND HASHBYTES('SHA2_256',m.definition)=HASHBYTES('SHA2_256',@ddl))
    THROW 59701,N'La inmutabilidad de tesorería requiere revisión.',1;
  FETCH NEXT FROM reviewed_triggers INTO @name,@table,@body;
 END;
 CLOSE reviewed_triggers;DEALLOCATE reviewed_triggers;
 COMMIT TRANSACTION;
END TRY
BEGIN CATCH
 IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;
 THROW;
END CATCH;
