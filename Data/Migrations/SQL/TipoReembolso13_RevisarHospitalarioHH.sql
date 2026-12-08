/* =============================================================================
   Clasificador de TIPO DE REEMBOLSO — Hospitalario y HH los revisa siempre una persona (Nexus Aud).
   Rama operaciones/clasificacion-tipo-reembolso. Va DESPUÉS de TipoReembolso12_MontoRevisarAteHos.sql.

   QUÉ HACE
     Agrega REVISAR_HOSPITALARIO = 1 y REVISAR_HH = 1 en dbo.TipoReembolsoParametro, para que se vean y se cambien desde
     la pantalla (Reglas › Hospitalario y Reglas › HH). Motor 2026.12.11: aunque los documentos confirmen uno de esos
     tipos, el sobre va a revisión con ese tipo como sugerencia. 0 = lo decide el motor.
     Sin estas filas el motor ya los manda a revisión: el orden script/publicación no cambia el resultado; solo la
     pantalla no tiene fila que guardar hasta que se corra.

   Agrega solo si falta: no pisa un valor puesto desde la pantalla. Idempotente. Correr primero en db-nexus-test.
   Rollback: TipoReembolso13_ROLLBACK.sql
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
    RAISERROR(N'Faltan TipoReembolso01..12: córrelos antes.', 16, 1);
    SET NOEXEC ON;
END
GO
BEGIN TRANSACTION;
DECLARE @n int = 0;
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'REVISAR_HOSPITALARIO')
BEGIN
    INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion)
    VALUES ('REVISAR_HOSPITALARIO', N'1', N'1 = aunque los documentos confirmen Hospitalario, el sobre va a revisión con esa sugerencia. 0 = lo decide el motor.');
    SET @n += 1;
END
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'REVISAR_HH')
BEGIN
    INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion)
    VALUES ('REVISAR_HH', N'1', N'1 = aunque los documentos confirmen HH, el sobre va a revisión con esa sugerencia. 0 = lo decide el motor.');
    SET @n += 1;
END
PRINT CONCAT('Parámetros agregados: ', @n);
SELECT Clave, Valor FROM dbo.TipoReembolsoParametro WHERE Clave IN ('REVISAR_HOSPITALARIO', 'REVISAR_HH');
COMMIT TRANSACTION;
GO
SET NOEXEC OFF;
GO
