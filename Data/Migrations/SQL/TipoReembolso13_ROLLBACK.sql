/* Rollback de TipoReembolso13_RevisarHospitalarioHH.sql: quita los dos parámetros. El motor 2026.12.11 los sigue mandando
   a revisión por defecto; para que el motor los decida, en vez de borrar se pone «No» desde la pantalla. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB. Base actual: %s', 16, 1, @@SERVERNAME);
    SET NOEXEC ON;
END
GO
DELETE dbo.TipoReembolsoParametro WHERE Clave IN ('REVISAR_HOSPITALARIO', 'REVISAR_HH');
PRINT CONCAT('Parámetros quitados: ', @@ROWCOUNT);
GO
SET NOEXEC OFF;
GO
