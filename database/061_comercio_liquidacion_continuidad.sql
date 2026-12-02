/* COM01: one durable settlement receipt per sale, shared by all entry points.
   Initial installation only adds its own table/index. A rerun validates the
   existing shape; it does not repair incompatible schema or historical money. */
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET XACT_ABORT ON;
GO
BEGIN TRANSACTION;
IF OBJECT_ID('dbo.liquidacion_comercio_detalle','U') IS NULL
 OR OBJECT_ID('dbo.comercio_ventas_qr_disponibilidad','U') IS NULL
    THROW 51062, 'COM01: faltan las tablas previas de liquidacion; requiere revision manual.', 1;

IF EXISTS (SELECT id_venta_qr FROM dbo.liquidacion_comercio_detalle GROUP BY id_venta_qr HAVING COUNT(*) > 1)
    THROW 51061, 'COM01: existen liquidaciones historicas repetidas; requiere revision, sin cambios automaticos.', 1;
IF EXISTS (
    SELECT id_venta_qr FROM (
        SELECT referencia_id AS id_venta_qr FROM dbo.ledger_transacciones
        WHERE tipo_transaccion='LIQUIDACION_QR' AND referencia_tipo='ventas_qr'
        UNION ALL
        SELECT d.id_venta_qr FROM dbo.ledger_transacciones t
        JOIN dbo.comercio_ventas_qr_disponibilidad d ON d.id_disponibilidad=t.referencia_id
        WHERE t.tipo_transaccion='LIBERACION_DISPONIBILIDAD_QR' AND t.referencia_tipo='comercio_ventas_qr_disponibilidad'
    ) aplicaciones GROUP BY id_venta_qr HAVING COUNT(*) > 1
)
    THROW 51061, 'COM01: mas de un ledger historico de liquidacion por venta; requiere revision manual.', 1;

IF OBJECT_ID('dbo.comercio_liquidaciones_venta','U') IS NULL
BEGIN
    IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID('dbo.liquidacion_comercio_detalle') AND name='uq_liqdet_venta_continuidad')
        CREATE UNIQUE INDEX uq_liqdet_venta_continuidad ON dbo.liquidacion_comercio_detalle(id_venta_qr);
    CREATE TABLE dbo.comercio_liquidaciones_venta (
        id_venta_qr BIGINT NOT NULL CONSTRAINT pk_comercio_liquidacion_venta PRIMARY KEY,
        id_comercio BIGINT NOT NULL,
        id_wallet BIGINT NOT NULL,
        id_disponibilidad BIGINT NULL,
        id_transaccion_ledger BIGINT NOT NULL,
        comprobante_json NVARCHAR(MAX) NOT NULL,
        fecha_aplicacion DATETIME2 NOT NULL,
        CONSTRAINT uq_comercio_liquidacion_ledger UNIQUE(id_transaccion_ledger),
        CONSTRAINT fk_clv_venta FOREIGN KEY(id_venta_qr) REFERENCES dbo.ventas_qr(id_venta_qr),
        CONSTRAINT fk_clv_comercio FOREIGN KEY(id_comercio) REFERENCES dbo.comercios(id_comercio),
        CONSTRAINT fk_clv_wallet FOREIGN KEY(id_wallet) REFERENCES dbo.wallets(id_wallet),
        CONSTRAINT fk_clv_disponibilidad FOREIGN KEY(id_disponibilidad) REFERENCES dbo.comercio_ventas_qr_disponibilidad(id_disponibilidad),
        CONSTRAINT fk_clv_ledger FOREIGN KEY(id_transaccion_ledger) REFERENCES dbo.ledger_transacciones(id_transaccion_ledger),
        CONSTRAINT ck_clv_comprobante CHECK(ISJSON(comprobante_json)=1)
    );
END;

DECLARE @tabla INT=OBJECT_ID('dbo.comercio_liquidaciones_venta','U');
-- Exact built-in types, size/scale/nullability and ordinary (non-computed) columns.
IF @tabla IS NULL OR (SELECT COUNT(*) FROM sys.columns WHERE object_id=@tabla)<>7
 OR EXISTS (
    SELECT 1 FROM (VALUES
        ('id_venta_qr','bigint',8,19,0,0),
        ('id_comercio','bigint',8,19,0,0),
        ('id_wallet','bigint',8,19,0,0),
        ('id_disponibilidad','bigint',8,19,0,1),
        ('id_transaccion_ledger','bigint',8,19,0,0),
        ('comprobante_json','nvarchar',-1,0,0,0),
        ('fecha_aplicacion','datetime2',8,27,7,0)
    ) esperado(nombre,tipo,largo,precision_n,escala,nulo)
    LEFT JOIN sys.columns c ON c.object_id=@tabla AND c.name=esperado.nombre
    WHERE c.column_id IS NULL OR TYPE_NAME(c.user_type_id)<>esperado.tipo
        OR c.max_length<>esperado.largo OR c.precision<>esperado.precision_n OR c.scale<>esperado.escala
        OR c.is_nullable<>esperado.nulo OR c.is_identity<>0 OR c.is_computed<>0
        OR c.generated_always_type<>0 OR c.is_hidden<>0 OR c.is_sparse<>0 OR c.is_filestream<>0
 )
    THROW 51062, 'COM01: la forma de comercio_liquidaciones_venta no coincide; no se reparo el esquema.', 1;

-- The PK and both uniqueness guarantees must be real, enabled, unfiltered,
-- and have exactly the intended single key, without additional key/include columns.
IF EXISTS (
    SELECT 1 FROM (VALUES
        (@tabla,'pk_comercio_liquidacion_venta','id_venta_qr',1,1,0),
        (@tabla,'uq_comercio_liquidacion_ledger','id_transaccion_ledger',2,0,1),
        (OBJECT_ID('dbo.liquidacion_comercio_detalle'),'uq_liqdet_venta_continuidad','id_venta_qr',2,0,0)
    ) esperado(objeto,nombre,columna,tipo,es_pk,es_constraint_unique)
    LEFT JOIN sys.indexes i ON i.object_id=esperado.objeto AND i.name=esperado.nombre
    WHERE i.index_id IS NULL OR i.is_unique<>1 OR i.is_disabled<>0 OR i.is_hypothetical<>0
        OR i.has_filter<>0 OR i.filter_definition IS NOT NULL OR i.ignore_dup_key<>0
        OR i.type<>esperado.tipo OR i.is_primary_key<>esperado.es_pk
        OR i.is_unique_constraint<>esperado.es_constraint_unique
        OR (SELECT COUNT(*) FROM sys.index_columns ic WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id)<>1
        OR NOT EXISTS (
            SELECT 1 FROM sys.index_columns ic JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
            WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.key_ordinal=1
                AND ic.is_included_column=0 AND c.name=esperado.columna
        )
 )
    THROW 51062, 'COM01: faltan garantias de unicidad exactas y habilitadas; no se repararon los indices.', 1;

IF (SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id=@tabla)<>5
 OR EXISTS (
    SELECT 1 FROM (VALUES
        ('fk_clv_venta','id_venta_qr','dbo.ventas_qr','id_venta_qr'),
        ('fk_clv_comercio','id_comercio','dbo.comercios','id_comercio'),
        ('fk_clv_wallet','id_wallet','dbo.wallets','id_wallet'),
        ('fk_clv_disponibilidad','id_disponibilidad','dbo.comercio_ventas_qr_disponibilidad','id_disponibilidad'),
        ('fk_clv_ledger','id_transaccion_ledger','dbo.ledger_transacciones','id_transaccion_ledger')
    ) esperado(nombre,columna,tabla_referida,columna_referida)
    LEFT JOIN sys.foreign_keys f ON f.parent_object_id=@tabla AND f.name=esperado.nombre
    WHERE f.object_id IS NULL OR f.is_disabled<>0 OR f.is_not_trusted<>0 OR f.is_not_for_replication<>0
        OR f.delete_referential_action<>0 OR f.update_referential_action<>0
        OR f.referenced_object_id<>OBJECT_ID(esperado.tabla_referida,'U')
        OR (SELECT COUNT(*) FROM sys.foreign_key_columns fc WHERE fc.constraint_object_id=f.object_id)<>1
        OR NOT EXISTS (
            SELECT 1 FROM sys.foreign_key_columns fc
            JOIN sys.columns p ON p.object_id=fc.parent_object_id AND p.column_id=fc.parent_column_id
            JOIN sys.columns r ON r.object_id=fc.referenced_object_id AND r.column_id=fc.referenced_column_id
            WHERE fc.constraint_object_id=f.object_id AND p.name=esperado.columna AND r.name=esperado.columna_referida
        )
 )
    THROW 51062, 'COM01: las relaciones del comprobante no son las esperadas y verificadas; requiere revision.', 1;

IF NOT EXISTS (
    SELECT 1 FROM sys.check_constraints c WHERE c.parent_object_id=@tabla AND c.name='ck_clv_comprobante'
        AND c.is_disabled=0 AND c.is_not_trusted=0 AND c.is_not_for_replication=0
        AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(LOWER(c.definition),'[',''),']',''),'(',''),')',''),' ','')='isjsoncomprobante_json=1'
 )
    THROW 51062, 'COM01: falta la validacion JSON verificada; no se alteraron datos ni esquema ajeno.', 1;
COMMIT TRANSACTION;
GO
