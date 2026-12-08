/* Deshace TipoReembolso10_IndicePendientes.sql: deja IX_TipoReembolsoLoteItem_Pendientes como estaba, (LoteId, Id) sin columnas
   incluidas. No toca datos. */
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
CREATE INDEX IX_TipoReembolsoLoteItem_Pendientes ON dbo.TipoReembolsoLoteItem (LoteId, Id)
    WHERE EvaluacionId IS NULL AND Error IS NULL
    WITH (DROP_EXISTING = ON, ONLINE = ON);
GO
