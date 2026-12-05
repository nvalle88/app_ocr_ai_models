/* =============================================================================
   Clasificador de TIPO DE REEMBOLSO — versiones del prompt de la IA (Nexus Aud).
   Rama operaciones/clasificacion-tipo-reembolso. Va DESPUÉS de TipoReembolso02_TiposConfigurables.sql.

   QUÉ CAMBIA (solo agrega)
     TipoReembolsoPrompt        cada versión guardada del prompt general de la IA: número, texto, por qué se cambió,
                                quién y cuándo. Una sola vigente. La vigente se copia también al agente
                                AGENTE_TIPO_REEMBOLSO (Agent.SystemPrompt), que es lo que usa la corrida.
                                La versión 1 la crea Nexus la primera vez que se abre el simulador, con el prompt que
                                tenga el agente en ese momento (la tabla Agent puede estar en otra base).
     TipoReembolsoEvaluacion    IaPromptVersion: con qué versión del prompt contestó la IA (NULL si no se le preguntó,
                                o si el prompt del agente se cambió fuera del simulador y no es ninguna versión).

   NO escribe en Zendesk ni en ninguna base de Saludsa. Correr primero en db-nexus-test.
   Rollback: TipoReembolso03_ROLLBACK.sql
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

IF OBJECT_ID(N'dbo.TipoReembolsoPrompt', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TipoReembolsoPrompt
    (
        Id         int            IDENTITY(1,1) NOT NULL CONSTRAINT PK_TipoReembolsoPrompt PRIMARY KEY,
        Version    int            NOT NULL,
        Texto      nvarchar(max)  NOT NULL,
        Nota       nvarchar(400)  NULL,
        Vigente    bit            NOT NULL CONSTRAINT DF_TipoReembolsoPrompt_Vigente DEFAULT (0),
        Usuario    nvarchar(256)  NOT NULL,
        FechaHora  datetime2(0)   NOT NULL,
        CONSTRAINT UQ_TipoReembolsoPrompt_Version UNIQUE (Version)
    );
    CREATE UNIQUE INDEX UX_TipoReembolsoPrompt_Vigente ON dbo.TipoReembolsoPrompt (Vigente) WHERE Vigente = 1;
    PRINT 'TipoReembolsoPrompt creada.';
END
GO

IF COL_LENGTH(N'dbo.TipoReembolsoEvaluacion', N'IaPromptVersion') IS NULL
BEGIN
    ALTER TABLE dbo.TipoReembolsoEvaluacion ADD IaPromptVersion int NULL;
    PRINT 'TipoReembolsoEvaluacion: IaPromptVersion agregada.';
END
GO
