/* Rollback de TipoReembolso12_MontoRevisarAteHos.sql: quita el parámetro. El motor 2026.12.10 vuelve a usar 1500 por defecto;
   para que no revise nada, en vez de borrar se pone 0 desde la pantalla. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB. Base actual: %s', 16, 1, @@SERVERNAME);
    SET NOEXEC ON;
END
GO
DELETE dbo.TipoReembolsoParametro WHERE Clave = 'MONTO_REVISAR_ATE_HOS';
PRINT CONCAT('Parámetro quitado: ', @@ROWCOUNT);
GO
SET NOEXEC OFF;
GO
