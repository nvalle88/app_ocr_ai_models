-- ============================================================================
-- REQ-046u (PROD db-nexus-aud) — El chat del cliente deja de COMPARTIR tools con otros agentes.
--
-- Hasta hoy, 16 tools del AGENTE_CHAT_CLIENTE eran el MISMO registro que usan Auditoría de Casos
-- (AGENTE_AUDITOR_CASOS), el auditor de la bandeja (AGENTE_AUDITOR_MEDICINA), el análisis de sobres
-- (AGENTE_CLAUDE) y el portal (AGENTE_PORTAL_CLIENTE). Un cambio hecho para el chat (Req046r, 1-oct)
-- cambiaba también la auditoría.
--
-- Ahora el chat tiene SU copia de cada una: código 'cc_<tool>', MISMO nombre visible (el modelo y el
-- prompt del chat no cambian) y el contenido de hoy. Los demás agentes siguen con los registros
-- originales, tal como están. Desde aquí, un cambio para el chat se hace sobre 'cc_…' y no toca a nadie más.
--
-- ⚠ REQUIERE la versión de Nexus que resuelve la tool por NOMBRE entre las del agente
--   (InternalApiToolExecutor.CodigoDelAgenteAsync). Con la versión anterior, el chat se quedaría sin
--   esas 16 tools ("no está habilitada para el agente"). Correr DESPUÉS de publicar.
-- Idempotente. Reversa: Req046u_PROD_ROLLBACK.sql
-- ============================================================================
SET XACT_ABORT ON;
BEGIN TRAN;

DECLARE @t TABLE (Code varchar(50) PRIMARY KEY);
INSERT @t (Code) VALUES
  ('buscar_medicina'),
  ('buscar_prestador_convenio'),
  ('buscar_sucursales_cerca'),
  ('coberturas_y_topes_del_plan'),
  ('codigo_liquidacion_y_cobertura'),
  ('consultar_autorizaciones'),
  ('consultar_coberturas_plan'),
  ('consultar_deducible_contrato'),
  ('consultar_detalle_sobre_bd'),
  ('consultar_liquidacion_sobre_bd'),
  ('consultar_sobre_bd'),
  ('copago_del_prestador'),
  ('factura_ya_pagada_bd'),
  ('historial_reembolsos_cliente_bd'),
  ('precio_consulta_medico'),
  ('tarifario_prestador');

-- 1) La copia del chat, con el contenido de hoy
INSERT dbo.OPAITool (Code, Name, Description, InputSchema, Strict, BindingType, BindingConfig, IsActive, VersionNumber, CreatedDate)
SELECT 'cc_' + o.Code, o.Name, o.Description, o.InputSchema, o.Strict, o.BindingType, o.BindingConfig, o.IsActive, o.VersionNumber, SYSUTCDATETIME()
FROM dbo.OPAITool o JOIN @t t ON t.Code = o.Code
WHERE NOT EXISTS (SELECT 1 FROM dbo.OPAITool x WHERE x.Code = 'cc_' + o.Code);

-- 2) El chat pasa a usar su copia (mismo orden y mismo IsEnabled)
UPDATE mt SET ToolCode = 'cc_' + mt.ToolCode
FROM dbo.OPAIModelTool mt JOIN @t t ON t.Code = mt.ToolCode
WHERE mt.ModelCode = 'AGENTE_CHAT_CLIENTE'
  AND EXISTS (SELECT 1 FROM dbo.OPAITool x WHERE x.Code = 'cc_' + mt.ToolCode);

-- Verificación: el chat ya no comparte ninguna tool con otro agente (debe salir 0)
SELECT COUNT(*) AS ToolsDelChatCompartidas
FROM dbo.OPAIModelTool c JOIN dbo.OPAIModelTool o ON o.ToolCode = c.ToolCode AND o.ModelCode <> c.ModelCode
WHERE c.ModelCode = 'AGENTE_CHAT_CLIENTE';
SELECT COUNT(*) AS CopiasCc FROM dbo.OPAITool WHERE Code LIKE 'cc[_]%';

COMMIT;
