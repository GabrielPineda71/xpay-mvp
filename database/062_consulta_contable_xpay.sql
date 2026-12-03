/* Consulta contable: one explicit read-only role, no user assignments.
   Reruns validate the existing row; incompatible/inactive roles are never
   repaired or reactivated automatically. Application authorization enforces
   the scope even when this role is combined with other roles. */
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
GO
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.roles','U') IS NULL
    THROW 51063, 'Consulta contable: falta la tabla roles; requiere revision manual.', 1;
IF EXISTS(SELECT 1 FROM sys.triggers WHERE parent_id=OBJECT_ID('dbo.roles') AND is_disabled=0)
    THROW 51063, 'Consulta contable: trigger activo de roles; requiere revision manual.', 1;

DECLARE @codigo VARCHAR(80)='CONSULTA_CONTABLE_XPAY';
DECLARE @nombre VARCHAR(150)='Consulta contable';
DECLARE @descripcion VARCHAR(500)='Consulta de transacciones y asientos del ledger, sin operaciones ni administracion.';
DECLARE @filas INT=(SELECT COUNT(*) FROM dbo.roles WITH(UPDLOCK,HOLDLOCK) WHERE codigo COLLATE Latin1_General_100_CI_AS=@codigo COLLATE Latin1_General_100_CI_AS);
IF @filas>1
    THROW 51063, 'Consulta contable: rol duplicado; requiere revision manual.', 1;
IF @filas=1 AND EXISTS (
    SELECT 1 FROM dbo.roles WHERE codigo COLLATE Latin1_General_100_CI_AS=@codigo COLLATE Latin1_General_100_CI_AS AND
        (codigo COLLATE Latin1_General_100_BIN2<>@codigo COLLATE Latin1_General_100_BIN2 OR DATALENGTH(codigo)<>DATALENGTH(@codigo)
         OR nombre COLLATE Latin1_General_100_BIN2<>@nombre COLLATE Latin1_General_100_BIN2 OR DATALENGTH(nombre)<>DATALENGTH(@nombre)
         OR descripcion IS NULL OR descripcion COLLATE Latin1_General_100_BIN2<>@descripcion COLLATE Latin1_General_100_BIN2
         OR DATALENGTH(descripcion)<>DATALENGTH(@descripcion)
         OR tipo_rol COLLATE Latin1_General_100_BIN2<>'XPAY' COLLATE Latin1_General_100_BIN2
         OR DATALENGTH(tipo_rol)<>DATALENGTH('XPAY')
         OR estado COLLATE Latin1_General_100_BIN2<>'ACTIVO' COLLATE Latin1_General_100_BIN2 OR DATALENGTH(estado)<>DATALENGTH('ACTIVO')))
    THROW 51063, 'Consulta contable: el rol existente es incompatible; no se modifico.', 1;
IF @filas=0
    INSERT INTO dbo.roles(codigo,nombre,descripcion,tipo_rol,estado)
    VALUES(@codigo,@nombre,@descripcion,'XPAY','ACTIVO');
IF (SELECT COUNT(*) FROM dbo.roles WHERE codigo=@codigo AND nombre=@nombre AND tipo_rol='XPAY' AND estado='ACTIVO')<>1
    THROW 51063, 'Consulta contable: verificacion del rol fallida.', 1;
COMMIT TRANSACTION;
GO
