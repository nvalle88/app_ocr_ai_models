/* =============================================================================
   Clasificador de TIPO DE REEMBOLSO — monto que hace revisar un Ambulatorio con «Atención hospitalaria» (Nexus Aud).
   Rama operaciones/clasificacion-tipo-reembolso. Va DESPUÉS de TipoReembolso11_CobrosConfigurables.sql.

   QUÉ HACE
     Agrega el parámetro MONTO_REVISAR_ATE_HOS = 1500 en dbo.TipoReembolsoParametro, para que se vea y se cambie desde la
     pantalla (Reglas › Ambulatorio). Motor 2026.12.10: si sale Ambulatorio pero el cliente marcó «Atención hospitalaria»
     y declaró este monto o más, el sobre va a revisión. 0 = no se revisa.
     Sin esta fila el motor usa 1500 igual: el orden script/publicación no cambia el resultado; solo la pantalla muestra
     el campo vacío hasta que se corra.

   Agrega solo si falta: no pisa un valor puesto desde la pantalla. Idempotente. Correr primero en db-nexus-test.
   Rollback: TipoReembolso12_ROLLBACK.sql
   ============================================================================= */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB. Base actual: %s', 16, 1, @@SERVERNAME);
    SET NOEXEC ON;
END
GO
IF OBJECT_ID(N'dbo.TipoReembolsoParametro') IS NULL
BEGIN
    RAISERROR(N'Faltan TipoReembolso01..11: córrelos antes.', 16, 1);
    SET NOEXEC ON;
END
GO
BEGIN TRANSACTION;
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'MONTO_REVISAR_ATE_HOS')
    INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion)
    VALUES ('MONTO_REVISAR_ATE_HOS', N'1500', N'Si sale Ambulatorio pero el cliente marcó «Atención hospitalaria» y declaró este monto o más, va a revisión. 0 = no se revisa.');
PRINT CONCAT('Parámetro agregado: ', @@ROWCOUNT);
SELECT Clave, Valor FROM dbo.TipoReembolsoParametro WHERE Clave = 'MONTO_REVISAR_ATE_HOS';
COMMIT TRANSACTION;
GO
SET NOEXEC OFF;
GO
