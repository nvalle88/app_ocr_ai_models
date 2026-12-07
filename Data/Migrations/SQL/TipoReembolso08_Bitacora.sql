/* =============================================================================
   Clasificador de TIPO DE REEMBOLSO — bitácora: la hora de inicio y fin de cada paso (Nexus Aud).
   Rama operaciones/clasificacion-tipo-reembolso. Va DESPUÉS de TipoReembolso07_AdjuntosYErrores.sql.

   QUÉ CAMBIA (solo agrega; no borra ni cambia datos)
     TipoReembolsoPaso        un paso por fila, con hora de inicio y de fin:
                                por sobre   TICKET (llegó a Zendesk), SOBRE (datos del broker), ADJUNTOS (lista de
                                            adjuntos del ticket), DOCUMENTO (cada adjunto leído con OCR), TIPO (el
                                            análisis de cada tipo y su resultado), IA (lo que se le mandó y lo que
                                            contestó, completo), DECISION, ZENDESK (si se manda el tipo o por qué no).
                                por corrida BANDEJA (lectura de la vista de Zendesk: cuántos tickets).
     TipoReembolsoLoteItem    + TicketCreado  cuándo se creó el ticket en Zendesk (lo trae la bandeja).

   Este script NO escribe en Zendesk ni en ninguna base de Saludsa. Idempotente. Correr primero en db-nexus-test.
   Rollback: TipoReembolso08_ROLLBACK.sql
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

IF OBJECT_ID(N'dbo.TipoReembolsoPaso', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TipoReembolsoPaso
    (
        Id            bigint         IDENTITY(1,1) NOT NULL CONSTRAINT PK_TipoReembolsoPaso PRIMARY KEY,
        NumeroSobre   varchar(20)    NULL,          -- null en los pasos de la corrida
        LoteId        int            NULL,          -- la corrida en la que pasó (null si fue al abrir o recalificar)
        EvaluacionId  bigint         NULL,          -- la evaluación que dejó (null si falló antes)
        Paso          varchar(20)    NOT NULL,      -- TICKET | SOBRE | ADJUNTOS | DOCUMENTO | TIPO | IA | DECISION | ZENDESK | BANDEJA
        Detalle       nvarchar(300)  NULL,          -- el documento, el tipo, la vista…
        Resultado     nvarchar(400)  NULL,          -- lo que salió: leído, el error, Confirmado, 3.916 tickets…
        Inicio        datetime2(3)   NOT NULL,      -- UTC
        Fin           datetime2(3)   NULL,          -- UTC; null = no terminó
        Enviado       nvarchar(max)  NULL,          -- lo que se le mandó a la IA
        Respuesta     nvarchar(max)  NULL,          -- lo que contestó la IA, completo
        Usuario       nvarchar(256)  NULL
    );
    CREATE INDEX IX_TipoReembolsoPaso_Sobre ON dbo.TipoReembolsoPaso (NumeroSobre, Inicio) INCLUDE (Paso) WHERE NumeroSobre IS NOT NULL;
    CREATE INDEX IX_TipoReembolsoPaso_Lote ON dbo.TipoReembolsoPaso (LoteId, Inicio) WHERE LoteId IS NOT NULL;
    PRINT 'TipoReembolsoPaso creada.';
END
GO

IF COL_LENGTH(N'dbo.TipoReembolsoLoteItem', N'TicketCreado') IS NULL
BEGIN
    ALTER TABLE dbo.TipoReembolsoLoteItem ADD TicketCreado datetime2(0) NULL;
    PRINT 'TipoReembolsoLoteItem.TicketCreado agregada.';
END
GO

SELECT OBJECT_ID(N'dbo.TipoReembolsoPaso', N'U') AS TablaPaso, COL_LENGTH(N'dbo.TipoReembolsoLoteItem', N'TicketCreado') AS ColTicketCreado;
GO
