-- ============================================================
-- ROLLBACK de AtencionCliente01_Atenciones.sql — quita las tablas de atenciones y su esquema.
-- ⚠ Borra el registro de las atenciones. La aplicación sigue funcionando sin ellas (vuelve a anotar en BitacoraSeguridad).
-- ============================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;
IF OBJECT_ID(N'atencion.AtencionTicket', N'U') IS NOT NULL DROP TABLE atencion.AtencionTicket;
IF OBJECT_ID(N'atencion.Atencion', N'U') IS NOT NULL DROP TABLE atencion.Atencion;
IF SCHEMA_ID(N'atencion') IS NOT NULL AND NOT EXISTS (SELECT 1 FROM sys.objects WHERE schema_id = SCHEMA_ID(N'atencion'))
    EXEC (N'DROP SCHEMA atencion');
SELECT CASE WHEN SCHEMA_ID(N'atencion') IS NULL THEN 'Esquema atencion quitado' ELSE 'El esquema atencion sigue (tiene otros objetos)' END AS Resultado;
