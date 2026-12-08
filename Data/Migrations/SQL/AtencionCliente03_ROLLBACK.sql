-- ============================================================
-- ROLLBACK de AtencionCliente03_Preguntas.sql — quita atencion.Pregunta (no toca las demás).
-- ⚠ Borra las preguntas guardadas. La aplicación sigue funcionando sin ella (el chat responde pero no guarda).
-- ============================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF OBJECT_ID(N'atencion.Pregunta', N'U') IS NOT NULL DROP TABLE atencion.Pregunta;
SELECT name AS QuedaEnAtencion FROM sys.tables WHERE schema_id = SCHEMA_ID(N'atencion');
