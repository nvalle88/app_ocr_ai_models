/* Deshace TipoReembolso07_AdjuntosYErrores.sql. Pierde la lista de sobres con error, el número de adjunto y los
   intentos de cada documento leído (el texto leído se queda), la comparación App vs documentos de cada evaluación y el
   parámetro DIAS_MISMO_EVENTO. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB.', 16, 1);
    RETURN;
END
GO
IF OBJECT_ID(N'dbo.TipoReembolsoError', N'U') IS NOT NULL DROP TABLE dbo.TipoReembolsoError;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.TipoReembolsoDocumento') AND name = N'UX_TipoReembolsoDocumento_Adjunto')
    DROP INDEX UX_TipoReembolsoDocumento_Adjunto ON dbo.TipoReembolsoDocumento;
IF OBJECT_ID(N'dbo.DF_TipoReembolsoDocumento_Intentos', N'D') IS NOT NULL
    ALTER TABLE dbo.TipoReembolsoDocumento DROP CONSTRAINT DF_TipoReembolsoDocumento_Intentos;
IF COL_LENGTH(N'dbo.TipoReembolsoDocumento', N'Intentos') IS NOT NULL ALTER TABLE dbo.TipoReembolsoDocumento DROP COLUMN Intentos;
IF COL_LENGTH(N'dbo.TipoReembolsoDocumento', N'AdjuntoId') IS NOT NULL ALTER TABLE dbo.TipoReembolsoDocumento DROP COLUMN AdjuntoId;
GO
IF COL_LENGTH(N'dbo.TipoReembolsoEvaluacion', N'AtencionApp') IS NOT NULL
    ALTER TABLE dbo.TipoReembolsoEvaluacion DROP COLUMN AtencionApp, AtencionDocumentos, ValorApp, ValorDocumentos, DxApp, DxDocumentos, DxCoincide;
DELETE dbo.TipoReembolsoParametro WHERE Clave = 'DIAS_MISMO_EVENTO';
GO
