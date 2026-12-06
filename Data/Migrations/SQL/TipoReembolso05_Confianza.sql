/* =============================================================================
   Clasificador de TIPO DE REEMBOLSO — confianza de cada decisión y sugerencia en revisión (Nexus Aud).
   Rama operaciones/clasificacion-tipo-reembolso. Va DESPUÉS de TipoReembolso04_EnviosZendesk.sql.

   QUÉ CAMBIA (solo agrega)
     TipoReembolsoEvaluacion.Confianza   % de la regla que decidió; si el sobre va a revisión, el de la sugerencia.
     TipoReembolsoEvaluacion.Regla       la regla que decidió o que sugiere (AMB_MONTO, OCR_INGRESO_ALTA, REGLA_12, IA…).
     TipoReembolsoEvaluacion.Sugerencia  si va a revisión: el tipo que sugiere Nexus.
   El % de cada regla fija va en TipoReembolsoParametro como CONF_<regla> (0.92 = 92 %) y se pone desde la pantalla
   «Tipos de reembolso» después de medir. Este script NO crea ninguno: sin valor, la regla decide como hasta hoy.

   Correr primero en db-nexus-test. Rollback: TipoReembolso05_ROLLBACK.sql
   ============================================================================= */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB. Base actual: %s', 16, 1, @@SERVERNAME);
    RETURN;
END
GO
IF COL_LENGTH(N'dbo.TipoReembolsoEvaluacion', N'Confianza') IS NULL
    ALTER TABLE dbo.TipoReembolsoEvaluacion ADD Confianza decimal(5,4) NULL;
IF COL_LENGTH(N'dbo.TipoReembolsoEvaluacion', N'Regla') IS NULL
    ALTER TABLE dbo.TipoReembolsoEvaluacion ADD Regla varchar(60) NULL;
IF COL_LENGTH(N'dbo.TipoReembolsoEvaluacion', N'Sugerencia') IS NULL
    ALTER TABLE dbo.TipoReembolsoEvaluacion ADD Sugerencia varchar(20) NULL;
GO
PRINT N'TipoReembolso05: columnas Confianza, Regla y Sugerencia listas.';
GO
