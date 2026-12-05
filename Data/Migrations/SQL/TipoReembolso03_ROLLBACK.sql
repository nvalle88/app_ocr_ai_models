/* Deshace TipoReembolso03_PromptVersiones.sql. Pierde el historial de versiones del prompt (el agente conserva el vigente). */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB.', 16, 1);
    RETURN;
END
GO
IF COL_LENGTH(N'dbo.TipoReembolsoEvaluacion', N'IaPromptVersion') IS NOT NULL
    ALTER TABLE dbo.TipoReembolsoEvaluacion DROP COLUMN IaPromptVersion;
IF OBJECT_ID(N'dbo.TipoReembolsoPrompt', N'U') IS NOT NULL
    DROP TABLE dbo.TipoReembolsoPrompt;
GO
