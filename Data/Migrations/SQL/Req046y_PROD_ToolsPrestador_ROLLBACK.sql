-- ROLLBACK de REQ-046y (tools): se quitan las tres tools de verificación de prestadores y su habilitación.
SET XACT_ABORT ON;
BEGIN TRAN;
DELETE FROM dbo.OPAIModelTool WHERE ToolCode IN ('verificar_ruc_sri', 'verificar_permiso_arcsa', 'verificar_titulos_acess');
DELETE FROM dbo.OPAITool WHERE Code IN ('verificar_ruc_sri', 'verificar_permiso_arcsa', 'verificar_titulos_acess') AND BindingType = 'Prestador';
COMMIT;
