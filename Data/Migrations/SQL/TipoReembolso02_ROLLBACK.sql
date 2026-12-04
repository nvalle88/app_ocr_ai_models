/* Deshace TipoReembolso02_TiposConfigurables.sql. Pierde lo configurado por tipo y el tipo de cada valor de las listas. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB.', 16, 1);
    RETURN;
END
GO
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_TipoReembolsoLoteItem_Sobre') DROP INDEX IX_TipoReembolsoLoteItem_Sobre ON dbo.TipoReembolsoLoteItem;
IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_TipoReembolsoEvaluacion_Vigentes') DROP INDEX IX_TipoReembolsoEvaluacion_Vigentes ON dbo.TipoReembolsoEvaluacion;
GO
IF COL_LENGTH(N'dbo.TipoReembolsoLista', N'Categoria') IS NOT NULL
BEGIN
    DELETE dbo.TipoReembolsoLista WHERE Lista IN ('DX', 'PRODUCTO');
    ALTER TABLE dbo.TipoReembolsoLista DROP CONSTRAINT FK_TipoReembolsoLista_Categoria, DF_TipoReembolsoLista_Decide;
    ALTER TABLE dbo.TipoReembolsoLista DROP COLUMN Categoria, Decide;
END
GO
IF COL_LENGTH(N'dbo.TipoReembolsoCategoria', N'DecideConDocumentos') IS NOT NULL
BEGIN
    ALTER TABLE dbo.TipoReembolsoCategoria DROP CONSTRAINT DF_TipoReembolsoCategoria_Docs, DF_TipoReembolsoCategoria_Ia;
    ALTER TABLE dbo.TipoReembolsoCategoria DROP COLUMN Descripcion, DefinicionIa, DecideConDocumentos, DecideConIa,
                                                       IaConfianzaMinima, PrecisionMinima, ModificadoPor, Modificado;
END
GO
