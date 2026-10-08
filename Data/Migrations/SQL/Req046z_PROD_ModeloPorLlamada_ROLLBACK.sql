-- ============================================================
-- REQ-046z — ROLLBACK: quita las dos columnas (se pierde con qué modelo se hizo cada llamada y cada prueba).
--   Antes de correrlo, reiniciar la app con el código anterior o dejar que la nueva las ignore al arrancar.
-- ============================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF COL_LENGTH(N'dbo.Usage', N'Modelo') IS NOT NULL
BEGIN
    ALTER TABLE dbo.Usage DROP COLUMN Modelo;
    PRINT 'dbo.Usage.Modelo quitada.';
END

IF COL_LENGTH(N'dbo.CorridaControl', N'ModeloCandidato') IS NOT NULL
BEGIN
    ALTER TABLE dbo.CorridaControl DROP COLUMN ModeloCandidato;
    PRINT 'dbo.CorridaControl.ModeloCandidato quitada.';
END
