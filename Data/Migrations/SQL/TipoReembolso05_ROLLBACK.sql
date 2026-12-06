/* Deshace TipoReembolso05_Confianza.sql: quita las columnas y los % de las reglas (CONF_*). Pierde la confianza guardada. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB.', 16, 1);
    RETURN;
END
GO
IF COL_LENGTH(N'dbo.TipoReembolsoEvaluacion', N'Confianza') IS NOT NULL ALTER TABLE dbo.TipoReembolsoEvaluacion DROP COLUMN Confianza;
IF COL_LENGTH(N'dbo.TipoReembolsoEvaluacion', N'Regla') IS NOT NULL ALTER TABLE dbo.TipoReembolsoEvaluacion DROP COLUMN Regla;
IF COL_LENGTH(N'dbo.TipoReembolsoEvaluacion', N'Sugerencia') IS NOT NULL ALTER TABLE dbo.TipoReembolsoEvaluacion DROP COLUMN Sugerencia;
DELETE FROM dbo.TipoReembolsoParametro WHERE Clave LIKE N'CONF[_]%';
GO
