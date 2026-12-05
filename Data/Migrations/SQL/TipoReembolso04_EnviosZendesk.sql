/* =============================================================================
   Clasificador de TIPO DE REEMBOLSO — escritura del tipo en Zendesk, trazada y con reintentos (Nexus Aud).
   Rama operaciones/clasificacion-tipo-reembolso. Va DESPUÉS de TipoReembolso03_PromptVersiones.sql.

   QUÉ CAMBIA (solo agrega)
     TipoReembolsoEnvio          un envío por sobre: qué tipo hay que poner en el campo «Tipo de Reembolso» del ticket,
                                 de dónde salió (revisión de una persona o decisión de Nexus), su estado
                                 (Pendiente, Escrito, Omitido, Fallido, Cancelado), cuántos intentos lleva, cuándo es el
                                 próximo y el motivo del último resultado. Solo un envío abierto (Pendiente o Fallido)
                                 por sobre: si el tipo cambia antes de enviarse, se actualiza ese mismo.
     TipoReembolsoEnvioIntento   cada intento: fecha, resultado, respuesta de Zendesk, valor antes y después.
     TipoReembolsoParametro      ZD_ESCRIBIR (0 = apagado), ZD_ESCRIBIR_REVISADOS, ZD_ESCRIBIR_NEXUS, ZD_MAX_INTENTOS,
                                 ZD_POR_MINUTO, ZD_RESPETAR_PERSONAS. La escritura queda APAGADA.

   Este script NO escribe en Zendesk. Correr primero en db-nexus-test.
   Rollback: TipoReembolso04_ROLLBACK.sql
   ============================================================================= */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB. Base actual: %s', 16, 1, @@SERVERNAME);
    RETURN;
END
GO

IF OBJECT_ID(N'dbo.TipoReembolsoEnvio', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TipoReembolsoEnvio
    (
        Id              bigint         IDENTITY(1,1) NOT NULL CONSTRAINT PK_TipoReembolsoEnvio PRIMARY KEY,
        NumeroSobre     varchar(20)    NOT NULL,
        Ticket          bigint         NULL,
        Categoria       varchar(30)    NOT NULL,
        ValorZendesk    nvarchar(120)  NOT NULL,
        Origen          varchar(20)    NOT NULL,       -- Revision | Nexus
        EvaluacionId    bigint         NULL,
        RevisionId      bigint         NULL,
        Estado          varchar(20)    NOT NULL,       -- Pendiente | Escrito | Omitido | Fallido | Cancelado
        Intentos        int            NOT NULL CONSTRAINT DF_TipoReembolsoEnvio_Intentos DEFAULT (0),
        ProximoIntento  datetime2(0)   NULL,
        Motivo          nvarchar(600)  NULL,
        ValorAntes      nvarchar(120)  NULL,
        Usuario         nvarchar(256)  NOT NULL,
        Creado          datetime2(0)   NOT NULL,
        Actualizado     datetime2(0)   NOT NULL,
        Escrito         datetime2(0)   NULL
    );
    CREATE UNIQUE INDEX UX_TipoReembolsoEnvio_Abierto ON dbo.TipoReembolsoEnvio (NumeroSobre) WHERE Estado IN ('Pendiente', 'Fallido');
    CREATE INDEX IX_TipoReembolsoEnvio_Cola ON dbo.TipoReembolsoEnvio (Estado, ProximoIntento) INCLUDE (NumeroSobre, Ticket);
    CREATE INDEX IX_TipoReembolsoEnvio_Sobre ON dbo.TipoReembolsoEnvio (NumeroSobre, Id);
    PRINT 'TipoReembolsoEnvio creada.';
END
GO

IF OBJECT_ID(N'dbo.TipoReembolsoEnvioIntento', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TipoReembolsoEnvioIntento
    (
        Id            bigint         IDENTITY(1,1) NOT NULL CONSTRAINT PK_TipoReembolsoEnvioIntento PRIMARY KEY,
        EnvioId       bigint         NOT NULL CONSTRAINT FK_TipoReembolsoEnvioIntento_Envio REFERENCES dbo.TipoReembolsoEnvio (Id),
        FechaHora     datetime2(0)   NOT NULL,
        Resultado     varchar(20)    NOT NULL,         -- Escrito | Omitido | Reintentar | Fallido | Pedido | Cancelado
        Http          int            NULL,
        Mensaje       nvarchar(1000) NULL,
        ValorAntes    nvarchar(120)  NULL,
        ValorDespues  nvarchar(120)  NULL,
        Usuario       nvarchar(256)  NULL
    );
    CREATE INDEX IX_TipoReembolsoEnvioIntento_Envio ON dbo.TipoReembolsoEnvioIntento (EnvioId, Id);
    PRINT 'TipoReembolsoEnvioIntento creada.';
END
GO

DECLARE @p TABLE (Clave nvarchar(60), Valor nvarchar(400));
INSERT INTO @p VALUES (N'ZD_ESCRIBIR', N'0'), (N'ZD_ESCRIBIR_REVISADOS', N'1'), (N'ZD_ESCRIBIR_NEXUS', N'0'),
                      (N'ZD_MAX_INTENTOS', N'5'), (N'ZD_POR_MINUTO', N'30'), (N'ZD_RESPETAR_PERSONAS', N'1');
INSERT INTO dbo.TipoReembolsoParametro (Clave, Valor, ModificadoPor, Modificado)
SELECT p.Clave, p.Valor, N'script TipoReembolso04', SYSUTCDATETIME()
FROM @p p WHERE NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro x WHERE x.Clave = p.Clave);
PRINT CONCAT('Parámetros de la escritura en Zendesk agregados: ', @@ROWCOUNT, ' (la escritura queda apagada).');
GO
