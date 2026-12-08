/* Deshace TipoReembolso09_EnvioManual.sql. Pierde las tandas, la respuesta de Zendesk de cada intento y lo que se vio al
   confirmar. No corre si hay envíos que dejan un ticket sin tipo (Categoria o ValorZendesk en null): esos se cancelan o
   se borran antes, a mano y con su revisión. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB.', 16, 1);
    RETURN;
END
GO
IF EXISTS (SELECT 1 FROM dbo.TipoReembolsoEnvio WHERE Categoria IS NULL OR ValorZendesk IS NULL)
    THROW 50009, 'Hay envíos sin tipo (deshacer a «sin tipo»): no se puede volver a exigir el tipo. Revisarlos antes.', 1;
GO
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TipoReembolsoEnvio') AND name = N'IX_TipoReembolsoEnvio_Actualizado')
    DROP INDEX IX_TipoReembolsoEnvio_Actualizado ON dbo.TipoReembolsoEnvio;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TipoReembolsoEnvio') AND name = N'IX_TipoReembolsoEnvio_Tanda')
    DROP INDEX IX_TipoReembolsoEnvio_Tanda ON dbo.TipoReembolsoEnvio;
GO
ALTER TABLE dbo.TipoReembolsoEnvio ALTER COLUMN Categoria varchar(30) NOT NULL;
ALTER TABLE dbo.TipoReembolsoEnvio ALTER COLUMN ValorZendesk nvarchar(120) NOT NULL;
IF OBJECT_ID(N'dbo.DF_TipoReembolsoEnvio_Sobrescribir', N'D') IS NOT NULL
    ALTER TABLE dbo.TipoReembolsoEnvio DROP CONSTRAINT DF_TipoReembolsoEnvio_Sobrescribir;
IF COL_LENGTH(N'dbo.TipoReembolsoEnvio', N'Sobrescribir') IS NOT NULL ALTER TABLE dbo.TipoReembolsoEnvio DROP COLUMN Sobrescribir;
IF COL_LENGTH(N'dbo.TipoReembolsoEnvio', N'ValorVisto') IS NOT NULL ALTER TABLE dbo.TipoReembolsoEnvio DROP COLUMN ValorVisto;
IF COL_LENGTH(N'dbo.TipoReembolsoEnvio', N'Deshace') IS NOT NULL ALTER TABLE dbo.TipoReembolsoEnvio DROP COLUMN Deshace;
IF COL_LENGTH(N'dbo.TipoReembolsoEnvio', N'Producto') IS NOT NULL ALTER TABLE dbo.TipoReembolsoEnvio DROP COLUMN Producto;
IF COL_LENGTH(N'dbo.TipoReembolsoEnvio', N'Tanda') IS NOT NULL ALTER TABLE dbo.TipoReembolsoEnvio DROP COLUMN Tanda;
IF COL_LENGTH(N'dbo.TipoReembolsoEnvioIntento', N'RespuestaZendesk') IS NOT NULL ALTER TABLE dbo.TipoReembolsoEnvioIntento DROP COLUMN RespuestaZendesk;
GO
IF OBJECT_ID(N'dbo.TipoReembolsoTanda', N'U') IS NOT NULL DROP TABLE dbo.TipoReembolsoTanda;
GO
