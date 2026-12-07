/* Deshace TipoReembolso06_ConfiguracionProbada.sql: quita lo que ese script AGREGÓ (listas, reglas, versiones del prompt)
   y apaga la IA en los tipos. Lo que solo cambió de valor (prendido/apagado, tipo de una frase) no vuelve atrás: para
   quitar el módulo entero se corren TipoReembolso05..01_ROLLBACK. */
SET NOCOUNT ON;
SET XACT_ABORT ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR(N'Este script es solo para db-nexus-test, db-nexus-aud o LocalDB.', 16, 1);
    SET NOEXEC ON;
END
GO
BEGIN TRANSACTION;
DELETE FROM dbo.TipoReembolsoLista WHERE ModificadoPor = N'script TipoReembolso06 (nuevo)';
DELETE FROM dbo.TipoReembolsoRegla WHERE ModificadoPor = N'script TipoReembolso06 (nuevo)';
DELETE FROM dbo.TipoReembolsoPrompt WHERE NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoEvaluacion e WHERE e.IaPromptVersion = dbo.TipoReembolsoPrompt.Version);
UPDATE dbo.TipoReembolsoCategoria SET DecideConIa = 0 WHERE ModificadoPor = N'script TipoReembolso06';
DELETE FROM dbo.TipoReembolsoCambio WHERE Usuario = N'script TipoReembolso06';
COMMIT TRANSACTION;
GO
SET NOEXEC OFF;
GO
