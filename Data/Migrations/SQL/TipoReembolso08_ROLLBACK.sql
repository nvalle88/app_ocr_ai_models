/* Deshace TipoReembolso08_Bitacora.sql. Pierde la bitácora de pasos y la hora de creación de los tickets en las corridas. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB.', 16, 1);
    RETURN;
END
GO
IF OBJECT_ID(N'dbo.TipoReembolsoPaso', N'U') IS NOT NULL DROP TABLE dbo.TipoReembolsoPaso;
IF COL_LENGTH(N'dbo.TipoReembolsoLoteItem', N'TicketCreado') IS NOT NULL ALTER TABLE dbo.TipoReembolsoLoteItem DROP COLUMN TicketCreado;
GO
