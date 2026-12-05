/* Deshace TipoReembolso04_EnviosZendesk.sql. Pierde la traza de lo escrito en Zendesk (lo escrito en los tickets se queda). */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB.', 16, 1);
    RETURN;
END
GO
IF OBJECT_ID(N'dbo.TipoReembolsoEnvioIntento', N'U') IS NOT NULL DROP TABLE dbo.TipoReembolsoEnvioIntento;
IF OBJECT_ID(N'dbo.TipoReembolsoEnvio', N'U') IS NOT NULL DROP TABLE dbo.TipoReembolsoEnvio;
DELETE FROM dbo.TipoReembolsoParametro WHERE Clave IN (N'ZD_ESCRIBIR', N'ZD_ESCRIBIR_REVISADOS', N'ZD_ESCRIBIR_NEXUS',
                                                      N'ZD_MAX_INTENTOS', N'ZD_POR_MINUTO', N'ZD_RESPETAR_PERSONAS');
GO
