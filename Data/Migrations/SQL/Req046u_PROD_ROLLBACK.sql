-- ROLLBACK de REQ-046u: el chat vuelve a usar los registros compartidos y se quitan sus copias 'cc_'.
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
UPDATE mt SET ToolCode = t.Code
FROM dbo.OPAIModelTool mt JOIN @t t ON mt.ToolCode = 'cc_' + t.Code
WHERE mt.ModelCode = 'AGENTE_CHAT_CLIENTE';
DELETE o FROM dbo.OPAITool o JOIN @t t ON o.Code = 'cc_' + t.Code
WHERE NOT EXISTS (SELECT 1 FROM dbo.OPAIModelTool mt WHERE mt.ToolCode = o.Code);
COMMIT;
