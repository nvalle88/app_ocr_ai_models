/* =============================================================================
   Clasificador de TIPO DE REEMBOLSO — todos los adjuntos del ticket y los sobres con error (Nexus Aud).
   Rama operaciones/clasificacion-tipo-reembolso. Va DESPUÉS de TipoReembolso06_ConfiguracionProbada.sql.

   QUÉ CAMBIA (solo agrega; no borra ni cambia datos)
     TipoReembolsoDocumento   + AdjuntoId  número del adjunto en Zendesk: cada adjunto del ticket (de todos los
                                           comentarios) es una fila. Las filas viejas quedan con NULL.
                              + Intentos   cuántas veces se intentó leer (1 por defecto). Uno que falla se reintenta
                                           hasta 3 veces en las corridas.
                              + índice único (NumeroSobre, AdjuntoId) para los que tienen número de adjunto.
     TipoReembolsoError       un sobre que no se pudo clasificar: en qué paso se quedó (SOBRE, ADJUNTOS, DOCUMENTO, IA),
                              el mensaje, los intentos y cuándo. Se borra la fila cuando el sobre se clasifica bien.
     TipoReembolsoEvaluacion  + lo que dijo el cliente en el App frente a lo que muestran los documentos, para
                                estadísticas (no decide): AtencionApp/AtencionDocumentos, ValorApp/ValorDocumentos,
                                DxApp/DxDocumentos/DxCoincide. Las evaluaciones viejas quedan con NULL.
     TipoReembolsoParametro   + DIAS_MISMO_EVENTO = 7 (propuesta a validar): días antes del ingreso y después del alta
                                en que una factura todavía es del mismo evento.

   Este script NO escribe en Zendesk ni en ninguna base de Saludsa. Idempotente. Correr primero en db-nexus-test.
   Rollback: TipoReembolso07_ROLLBACK.sql
   ============================================================================= */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;   -- los índices filtrados lo exigen; sqlcmd lo trae apagado
SET ANSI_NULLS ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB. Base actual: %s', 16, 1, @@SERVERNAME);
    RETURN;
END
GO

IF COL_LENGTH(N'dbo.TipoReembolsoDocumento', N'AdjuntoId') IS NULL
BEGIN
    ALTER TABLE dbo.TipoReembolsoDocumento ADD AdjuntoId bigint NULL;
    PRINT 'TipoReembolsoDocumento.AdjuntoId agregada.';
END
GO
IF COL_LENGTH(N'dbo.TipoReembolsoDocumento', N'Intentos') IS NULL
BEGIN
    ALTER TABLE dbo.TipoReembolsoDocumento ADD Intentos int NOT NULL CONSTRAINT DF_TipoReembolsoDocumento_Intentos DEFAULT (1);
    PRINT 'TipoReembolsoDocumento.Intentos agregada.';
END
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TipoReembolsoDocumento') AND name = N'UX_TipoReembolsoDocumento_Adjunto')
BEGIN
    CREATE UNIQUE INDEX UX_TipoReembolsoDocumento_Adjunto ON dbo.TipoReembolsoDocumento (NumeroSobre, AdjuntoId) WHERE AdjuntoId IS NOT NULL;
    PRINT 'UX_TipoReembolsoDocumento_Adjunto creado.';
END
GO

IF OBJECT_ID(N'dbo.TipoReembolsoError', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TipoReembolsoError
    (
        NumeroSobre  varchar(20)    NOT NULL CONSTRAINT PK_TipoReembolsoError PRIMARY KEY,
        Ticket       bigint         NULL,
        Paso         varchar(12)    NOT NULL,       -- SOBRE | ADJUNTOS | DOCUMENTO | IA
        Mensaje      nvarchar(400)  NOT NULL,
        Intentos     int            NOT NULL,
        Primero      datetime2(0)   NOT NULL,
        Ultimo       datetime2(0)   NOT NULL,
        Usuario      nvarchar(256)  NOT NULL
    );
    CREATE INDEX IX_TipoReembolsoError_Paso ON dbo.TipoReembolsoError (Paso, Ultimo) INCLUDE (Intentos, Ticket);
    CREATE INDEX IX_TipoReembolsoError_Ultimo ON dbo.TipoReembolsoError (Ultimo) INCLUDE (Paso, Intentos, Ticket);
    PRINT 'TipoReembolsoError creada.';
END
GO

IF COL_LENGTH(N'dbo.TipoReembolsoEvaluacion', N'AtencionApp') IS NULL
BEGIN
    ALTER TABLE dbo.TipoReembolsoEvaluacion ADD
        AtencionApp         bit             NULL,
        AtencionDocumentos  bit             NULL,
        ValorApp            decimal(18,2)   NULL,
        ValorDocumentos     decimal(18,2)   NULL,
        DxApp               varchar(200)    NULL,
        DxDocumentos        varchar(200)    NULL,
        DxCoincide          bit             NULL;
    PRINT 'TipoReembolsoEvaluacion: columnas de la comparación App vs documentos agregadas.';
END
GO

IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'DIAS_MISMO_EVENTO')
BEGIN
    INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion)
    VALUES ('DIAS_MISMO_EVENTO', N'7', N'Días antes del ingreso y después del alta en que una factura todavía es del mismo evento. Fuera de eso, una factura ambulatoria hace pensar en Mixto, y una epicrisis cuya internación queda lejos de las facturas es de otro evento.');
    PRINT 'Parámetro DIAS_MISMO_EVENTO agregado.';
END
GO
