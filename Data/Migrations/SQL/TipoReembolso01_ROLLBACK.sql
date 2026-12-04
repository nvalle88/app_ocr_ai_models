/* Rollback de TipoReembolso01_Tablas.sql: borra las tablas del clasificador de tipo de reembolso (y lo evaluado y revisado en ellas). */
SET NOCOUNT ON;
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud')
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas) o db-nexus-aud. Base actual: %s', 16, 1, @@SERVERNAME);
    RETURN;
END
DROP TABLE IF EXISTS dbo.TipoReembolsoRevision;
DROP TABLE IF EXISTS dbo.TipoReembolsoEvaluacion;
DROP TABLE IF EXISTS dbo.TipoReembolsoRegla;
DROP TABLE IF EXISTS dbo.TipoReembolsoLista;
DROP TABLE IF EXISTS dbo.TipoReembolsoParametro;
DROP TABLE IF EXISTS dbo.TipoReembolsoCambio;
DROP TABLE IF EXISTS dbo.TipoReembolsoCategoria;
PRINT 'Tablas del clasificador de tipo de reembolso borradas.';
