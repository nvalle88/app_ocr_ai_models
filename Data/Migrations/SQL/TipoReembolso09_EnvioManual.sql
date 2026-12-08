/* =============================================================================
   Clasificador de TIPO DE REEMBOLSO — enviar el tipo a Zendesk a mano, por tandas, y volver atrás (Nexus Aud).
   Rama operaciones/clasificacion-tipo-reembolso. Va DESPUÉS de TipoReembolso08_Bitacora.sql.

   QUÉ CAMBIA (solo agrega; no borra datos)
     TipoReembolsoTanda          un envío hecho de una vez: enviar los marcados o los de un filtro, volver a enviar o
                                 volver atrás. Quién, cuándo, de dónde salió (la corrida y el filtro) y qué quedó fuera.
     TipoReembolsoEnvio          + Tanda           la tanda en la que se pidió (null: los automáticos)
                                 + Producto        el producto del contrato, para buscar los envíos por producto
                                 + ValorVisto      lo que tenía el campo en Zendesk cuando la persona confirmó (null = sin tipo)
                                 + Sobrescribir    la persona confirmó cambiar el tipo que ya tenía el ticket
                                 + Deshace         el envío que este deshace (vuelve a poner lo que había antes)
                                 Categoria y ValorZendesk aceptan null: deshacer puede dejar el ticket sin tipo.
     TipoReembolsoEnvioIntento   + RespuestaZendesk lo que contestó Zendesk en ese intento, sin datos personales:
                                 el cambio que registró (antes y después) o el error tal cual.

   Este script NO escribe en Zendesk ni cambia parámetros: la escritura sigue como esté. Idempotente.
   Correr primero en db-nexus-test.
   Rollback: TipoReembolso09_ROLLBACK.sql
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

IF OBJECT_ID(N'dbo.TipoReembolsoTanda', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TipoReembolsoTanda
    (
        Id            int            IDENTITY(1,1) NOT NULL CONSTRAINT PK_TipoReembolsoTanda PRIMARY KEY,
        Accion        varchar(12)    NOT NULL,      -- ENVIAR | REENVIAR | DESHACER
        Origen        nvarchar(400)  NULL,          -- de dónde: «Corrida 1 · Hospitalario», «Sobre NA-…», «Envíos a Zendesk · Fallidos»
        LoteId        int            NULL,          -- la corrida, si salió de una
        Total         int            NOT NULL,      -- envíos anotados
        Sobrescriben  int            NOT NULL,      -- de esos, cuántos cambian un tipo que el ticket ya tenía
        Resumen       nvarchar(600)  NULL,          -- lo que quedó fuera y por qué
        Usuario       nvarchar(256)  NOT NULL,
        Creado        datetime2(0)   NOT NULL       -- UTC
    );
    PRINT 'TipoReembolsoTanda creada.';
END
GO

IF COL_LENGTH(N'dbo.TipoReembolsoEnvio', N'Tanda') IS NULL
    ALTER TABLE dbo.TipoReembolsoEnvio ADD Tanda int NULL;
IF COL_LENGTH(N'dbo.TipoReembolsoEnvio', N'Producto') IS NULL
    ALTER TABLE dbo.TipoReembolsoEnvio ADD Producto varchar(20) NULL;
IF COL_LENGTH(N'dbo.TipoReembolsoEnvio', N'ValorVisto') IS NULL
    ALTER TABLE dbo.TipoReembolsoEnvio ADD ValorVisto nvarchar(120) NULL;
IF COL_LENGTH(N'dbo.TipoReembolsoEnvio', N'Sobrescribir') IS NULL
    ALTER TABLE dbo.TipoReembolsoEnvio ADD Sobrescribir bit NOT NULL CONSTRAINT DF_TipoReembolsoEnvio_Sobrescribir DEFAULT (0);
IF COL_LENGTH(N'dbo.TipoReembolsoEnvio', N'Deshace') IS NULL
    ALTER TABLE dbo.TipoReembolsoEnvio ADD Deshace bigint NULL;
IF COL_LENGTH(N'dbo.TipoReembolsoEnvioIntento', N'RespuestaZendesk') IS NULL
    ALTER TABLE dbo.TipoReembolsoEnvioIntento ADD RespuestaZendesk nvarchar(max) NULL;
GO

IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.TipoReembolsoEnvio') AND name = N'Categoria' AND is_nullable = 0)
    ALTER TABLE dbo.TipoReembolsoEnvio ALTER COLUMN Categoria varchar(30) NULL;
IF EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.TipoReembolsoEnvio') AND name = N'ValorZendesk' AND is_nullable = 0)
    ALTER TABLE dbo.TipoReembolsoEnvio ALTER COLUMN ValorZendesk nvarchar(120) NULL;
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TipoReembolsoEnvio') AND name = N'IX_TipoReembolsoEnvio_Tanda')
    CREATE INDEX IX_TipoReembolsoEnvio_Tanda ON dbo.TipoReembolsoEnvio (Tanda, Estado) WHERE Tanda IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TipoReembolsoEnvio') AND name = N'IX_TipoReembolsoEnvio_Actualizado')
    CREATE INDEX IX_TipoReembolsoEnvio_Actualizado ON dbo.TipoReembolsoEnvio (Actualizado) INCLUDE (Estado, Categoria, Producto, Origen, Usuario, Tanda);
GO

SELECT OBJECT_ID(N'dbo.TipoReembolsoTanda', N'U') AS TablaTanda,
       COL_LENGTH(N'dbo.TipoReembolsoEnvio', N'ValorVisto') AS ColVisto,
       COL_LENGTH(N'dbo.TipoReembolsoEnvioIntento', N'RespuestaZendesk') AS ColRespuesta,
       (SELECT is_nullable FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.TipoReembolsoEnvio') AND name = N'Categoria') AS CategoriaAceptaNull;
GO
