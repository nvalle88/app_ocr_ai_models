-- ============================================================
-- REQ-046z — Elegir el modelo de Claude por agente y probar otro modelo en Calidad.
--   dbo.Usage.Modelo            : con qué modelo se hizo cada llamada (cada una se cobra a su precio).
--   dbo.CorridaControl.ModeloCandidato : probar los casos de control con otro modelo antes de cambiar el auditor.
--   Base: db-nexus-aud (en producción OcrAiConnection y DefaultConnection son la misma base).
--   Solo AGREGA dos columnas que aceptan NULL: no reescribe filas ni toca índices. Si ya existen, no hace nada.
--   La app funciona sin ellas (las ignora); al reiniciarla después de correr esto, las empieza a usar.
-- ============================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF OBJECT_ID(N'dbo.Usage', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.Usage', N'Modelo') IS NULL
BEGIN
    ALTER TABLE dbo.Usage ADD Modelo varchar(100) NULL;
    PRINT 'dbo.Usage.Modelo agregada.';
END
ELSE PRINT 'dbo.Usage.Modelo: nada que hacer.';

IF OBJECT_ID(N'dbo.CorridaControl', N'U') IS NOT NULL AND COL_LENGTH(N'dbo.CorridaControl', N'ModeloCandidato') IS NULL
BEGIN
    ALTER TABLE dbo.CorridaControl ADD ModeloCandidato varchar(100) NULL;
    PRINT 'dbo.CorridaControl.ModeloCandidato agregada.';
END
ELSE PRINT 'dbo.CorridaControl.ModeloCandidato: nada que hacer.';

-- Comprobación: las dos deben salir con su largo (100).
SELECT 'Usage.Modelo' AS columna, COL_LENGTH(N'dbo.Usage', N'Modelo') AS largo
UNION ALL
SELECT 'CorridaControl.ModeloCandidato', COL_LENGTH(N'dbo.CorridaControl', N'ModeloCandidato');
