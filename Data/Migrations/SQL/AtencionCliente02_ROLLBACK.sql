-- ============================================================
-- ROLLBACK de AtencionCliente02_Analisis.sql — quita Foto, Resumen y Evento (no toca Atencion ni AtencionTicket).
-- ⚠ Borra lo guardado en esas tablas. La aplicación sigue funcionando sin ellas.
-- ============================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF OBJECT_ID(N'atencion.Evento', N'U')  IS NOT NULL DROP TABLE atencion.Evento;
IF OBJECT_ID(N'atencion.Resumen', N'U') IS NOT NULL DROP TABLE atencion.Resumen;
IF OBJECT_ID(N'atencion.Foto', N'U')    IS NOT NULL DROP TABLE atencion.Foto;
SELECT name AS QuedaEnAtencion FROM sys.tables WHERE schema_id = SCHEMA_ID(N'atencion');
