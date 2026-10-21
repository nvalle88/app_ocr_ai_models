-- ============================================================================
-- REQ-047b ROLLBACK (PROD db-nexus-aud) — apaga el agente de la carta al cliente.
-- No se borra: las ejecuciones de las cartas ya redactadas (dbo.StepExecution.ModelCode) apuntan a él. Inactivo, la
-- tarjeta «Carta al cliente» deja de aparecer y no se redactan más cartas; las ya guardadas en el caso no se tocan.
-- ============================================================================
SET XACT_ABORT ON;
BEGIN TRAN;
UPDATE dbo.Agent SET IsActive = 0, ModifiedDate = SYSUTCDATETIME() WHERE Code = 'AGENTE_CARTA_CLIENTE';
COMMIT;
SELECT Code, IsActive, ModifiedDate FROM dbo.Agent WHERE Code = 'AGENTE_CARTA_CLIENTE';
