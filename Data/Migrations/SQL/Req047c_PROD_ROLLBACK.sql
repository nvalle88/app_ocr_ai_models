-- ============================================================================
-- REQ-047c ROLLBACK (PROD db-nexus-aud) — quita los motivos de la carta al cliente.
-- Se borra el vínculo (Nexus apila todo prompt vinculado, activo o no) y el prompt queda inactivo, para no perder el texto.
-- Las cartas ya redactadas no se tocan.
-- ============================================================================
SET XACT_ABORT ON;
BEGIN TRAN;
DELETE FROM dbo.OPAIModelPrompt WHERE ModelCode = 'AGENTE_CARTA_CLIENTE' AND PromptCode = 'CARTA_CLIENTE_MOTIVOS';
UPDATE dbo.OPAIPrompt SET IsActive = 0, ModifiedDate = SYSUTCDATETIME() WHERE Code = 'CARTA_CLIENTE_MOTIVOS';
COMMIT;
SELECT p.Code, p.IsActive, (SELECT COUNT(*) FROM dbo.OPAIModelPrompt mp WHERE mp.PromptCode = p.Code) AS Vinculos
FROM dbo.OPAIPrompt p WHERE p.Code = 'CARTA_CLIENTE_MOTIVOS';
