-- ============================================================
-- REQ-046j (PROD db-nexus-aud) — Sube el techo de tokens del dictamen.
-- El dictamen son 6 secciones + los segmentos verbatim de procedencia
-- (textoOrigen) de cada cobertura/carencia/exclusión. Con 8000 tokens el
-- modelo cortaba la salida a la mitad y devolvía un JSON inválido, que la
-- pantalla mostraba como "el motor no devolvió un dictamen estructurado".
-- 16000 da margen suficiente. Idempotente. Solo en db-nexus-aud.
-- ============================================================
IF DB_NAME() <> N'db-nexus-aud'
BEGIN
    RAISERROR('Req046j solo permitido en db-nexus-aud. Abortado.', 16, 1);
    RETURN;
END;
SET NOCOUNT ON;

UPDATE dbo.Agent SET MaxTokens = 16000
 WHERE Code = 'AGENTE_AUDITOR_CASOS' AND (MaxTokens IS NULL OR MaxTokens < 16000);

SELECT Code, MaxTokens, ThinkingMode FROM dbo.Agent WHERE Code = 'AGENTE_AUDITOR_CASOS';
