/* Rollback de TipoReembolso01_Tablas.sql: borra las tablas del clasificador de tipo de reembolso (y lo evaluado y revisado en ellas). */
SET NOCOUNT ON;
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB. Base actual: %s', 16, 1, @@SERVERNAME);
    RETURN;
END
DROP TABLE IF EXISTS dbo.TipoReembolsoLoteItem;
DROP TABLE IF EXISTS dbo.TipoReembolsoLote;
DROP TABLE IF EXISTS dbo.TipoReembolsoDocumento;
DROP TABLE IF EXISTS dbo.TipoReembolsoRevision;
DROP TABLE IF EXISTS dbo.TipoReembolsoEvaluacion;
DROP TABLE IF EXISTS dbo.TipoReembolsoRegla;
DROP TABLE IF EXISTS dbo.TipoReembolsoLista;
DROP TABLE IF EXISTS dbo.TipoReembolsoParametro;
DROP TABLE IF EXISTS dbo.TipoReembolsoCambio;
DROP TABLE IF EXISTS dbo.TipoReembolsoCategoria;
-- El agente solo se borra si nunca se usó (StepExecution tiene FK contra dbo.Agent).
IF OBJECT_ID(N'dbo.Agent', N'U') IS NOT NULL DELETE dbo.Agent WHERE Code = 'AGENTE_TIPO_REEMBOLSO'
   AND (OBJECT_ID(N'dbo.StepExecution', N'U') IS NULL OR NOT EXISTS (SELECT 1 FROM dbo.StepExecution WHERE ModelCode = 'AGENTE_TIPO_REEMBOLSO'));
PRINT 'Tablas del clasificador de tipo de reembolso borradas.';
