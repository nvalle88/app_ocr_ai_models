/* Deshace TipoReembolso11_CobrosConfigurables.sql: quita las listas COBRO_INTERNACION y COBRO_QUIROFANO, también lo que
   se haya agregado o apagado después desde la pantalla. El motor vuelve a los cobros de siempre (los que sembró el 11). */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB.', 16, 1);
    SET NOEXEC ON;
END
GO
DELETE FROM dbo.TipoReembolsoLista WHERE Lista IN ('COBRO_INTERNACION', 'COBRO_QUIROFANO');
PRINT CONCAT('Cobros quitados: ', @@ROWCOUNT);
GO
SET NOEXEC OFF;
GO
