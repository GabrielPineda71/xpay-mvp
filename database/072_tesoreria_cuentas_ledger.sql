-- Treasury catalogue only. No opening balance, payment, Wallet or ledger
-- movement is created. Invoice tax amounts remain in the gross expense;
-- this account does not claim an automatic deductible VAT/input-tax credit.
-- 230104 is represented by tesoreria_retenciones in coverage and must not
-- also be counted by the generic TAX_PENDING bucket.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
BEGIN TRY
 BEGIN TRANSACTION;
 IF OBJECT_ID('dbo.unidades_negocio','U') IS NULL OR OBJECT_ID('dbo.ledger_cuentas','U') IS NULL
    THROW 59720,N'Falta el catálogo contable requerido para tesorería.',1;
 IF EXISTS(SELECT 1 FROM sys.triggers WHERE parent_id=OBJECT_ID('dbo.ledger_cuentas') AND is_disabled=0)
    THROW 59720,N'El catálogo contable tiene un trigger activo; requiere revisión.',1;
 DECLARE @unidad BIGINT;
 IF (SELECT COUNT(*) FROM dbo.unidades_negocio WITH(UPDLOCK,HOLDLOCK)
     WHERE codigo COLLATE Latin1_General_100_CI_AS='XPAY_COL')<>1
    THROW 59720,N'La unidad XPAY_COL no es única.',1;
 SELECT @unidad=id_unidad_negocio FROM dbo.unidades_negocio
 WHERE codigo COLLATE Latin1_General_100_BIN2='XPAY_COL' COLLATE Latin1_General_100_BIN2
   AND DATALENGTH(codigo)=DATALENGTH('XPAY_COL')
   AND estado COLLATE Latin1_General_100_BIN2='ACTIVA' COLLATE Latin1_General_100_BIN2
   AND DATALENGTH(estado)=DATALENGTH('ACTIVA');
 IF @unidad IS NULL THROW 59720,N'La unidad XPAY_COL debe estar activa y ser exacta.',1;
 DECLARE @esperadas TABLE(codigo VARCHAR(50),nombre VARCHAR(200),tipo_cuenta VARCHAR(50),subtipo_cuenta VARCHAR(80),naturaleza CHAR(1));
 INSERT @esperadas VALUES
 ('410106','Gasto operativo pendiente de clasificación','GASTO','TESORERIA_GASTOS','D'),
 ('230104','Retenciones gastos Tesorería','PASIVO','TESORERIA_RETENCIONES','C');
 IF EXISTS(SELECT 1 FROM @esperadas e CROSS APPLY(
    SELECT COUNT(*) total FROM dbo.ledger_cuentas c WITH(UPDLOCK,HOLDLOCK)
    WHERE c.id_unidad_negocio=@unidad AND c.codigo COLLATE Latin1_General_100_CI_AS=e.codigo COLLATE Latin1_General_100_CI_AS) n WHERE n.total>1)
    THROW 59720,N'Las cuentas de tesorería están duplicadas.',1;
 IF EXISTS(SELECT 1 FROM @esperadas e JOIN dbo.ledger_cuentas c
    ON c.id_unidad_negocio=@unidad AND c.codigo COLLATE Latin1_General_100_CI_AS=e.codigo COLLATE Latin1_General_100_CI_AS
    WHERE CONVERT(VARBINARY(MAX),c.codigo)<>CONVERT(VARBINARY(MAX),e.codigo)
       OR CONVERT(VARBINARY(MAX),c.nombre)<>CONVERT(VARBINARY(MAX),e.nombre)
       OR CONVERT(VARBINARY(MAX),c.tipo_cuenta)<>CONVERT(VARBINARY(MAX),e.tipo_cuenta)
       OR c.subtipo_cuenta IS NULL OR CONVERT(VARBINARY(MAX),c.subtipo_cuenta)<>CONVERT(VARBINARY(MAX),e.subtipo_cuenta)
       OR CONVERT(VARBINARY(MAX),c.naturaleza)<>CONVERT(VARBINARY(MAX),e.naturaleza)
       OR c.permite_movimiento<>1 OR CONVERT(VARBINARY(MAX),c.estado)<>CONVERT(VARBINARY(MAX),CAST('ACTIVA' AS VARCHAR(30))))
    THROW 59720,N'Una cuenta de tesorería existente es incompatible; no se modificó.',1;
 INSERT dbo.ledger_cuentas(id_unidad_negocio,codigo,nombre,tipo_cuenta,subtipo_cuenta,naturaleza,permite_movimiento,estado)
 SELECT @unidad,e.codigo,e.nombre,e.tipo_cuenta,e.subtipo_cuenta,e.naturaleza,1,'ACTIVA' FROM @esperadas e
 WHERE NOT EXISTS(SELECT 1 FROM dbo.ledger_cuentas c WHERE c.id_unidad_negocio=@unidad
    AND c.codigo COLLATE Latin1_General_100_CI_AS=e.codigo COLLATE Latin1_General_100_CI_AS);
 IF (SELECT COUNT(*) FROM dbo.ledger_cuentas c JOIN @esperadas e
     ON c.id_unidad_negocio=@unidad AND CONVERT(VARBINARY(MAX),c.codigo)=CONVERT(VARBINARY(MAX),e.codigo))<>2
    THROW 59720,N'No se pudo comprobar el catálogo de tesorería.',1;
 COMMIT TRANSACTION;
END TRY
BEGIN CATCH
 IF @@TRANCOUNT>0 ROLLBACK TRANSACTION;
 THROW;
END CATCH;
