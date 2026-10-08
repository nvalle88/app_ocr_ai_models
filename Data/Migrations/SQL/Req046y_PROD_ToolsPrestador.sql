-- ============================================================================
-- REQ-046y (PROD db-nexus-aud) — Tres tools nuevas para que el agente verifique a un prestador por su
-- cuenta, una por fuente (el SRI, ARCSA y ACESS); «nuestra base» ya la cubre resolver_convenio_por_ruc.
-- BindingType 'Prestador' lo atiende InternalApiToolExecutor: lee lo guardado en Nexus si no venció y,
-- si no, consulta en línea; la respuesta trae la URL pública para que el auditor lo compruebe.
-- Se habilitan para AGENTE_AUDITOR_CASOS y AGENTE_AUDITOR_MEDICINA, al final de su lista.
-- ⚠ REQUIERE la versión de Nexus con el BindingType 'Prestador' (publicar ANTES de correr esto).
-- Idempotente. Reversa: Req046y_PROD_ToolsPrestador_ROLLBACK.sql
-- ============================================================================
SET XACT_ABORT ON;
BEGIN TRAN;

DECLARE @t TABLE (Code varchar(50) PRIMARY KEY, Descripcion nvarchar(500), Schema_ nvarchar(max), Config nvarchar(200));
INSERT @t VALUES
('verificar_ruc_sri',
 N'Verifica un RUC en el SRI: razón social, estado (activo/suspendido/cancelado), actividad económica, si es contribuyente fantasma o con transacciones inexistentes, y sus establecimientos (abierto/cerrado; el de la factura son los 3 primeros dígitos de su número). Úsala con el RUC del emisor de cada factura. Cita la fuente y la fecha de consulta.',
 N'{"type":"object","properties":{"ruc":{"type":"string","description":"RUC de 13 dígitos del emisor de la factura."},"establecimiento":{"type":"string","description":"Establecimiento de la factura (los 3 primeros dígitos del número, p. ej. 001). Opcional."}},"required":["ruc"]}',
 N'{"fuente":"sri"}'),
('verificar_permiso_arcsa',
 N'Permiso de funcionamiento de ARCSA del establecimiento de la factura (farmacias y demás establecimientos que vigila ARCSA): número, vigencia y si está CADUCADO. No cubre hospitales ni consultorios (esos son de ACESS, sin consulta pública). Cita la fuente y la fecha.',
 N'{"type":"object","properties":{"ruc":{"type":"string","description":"RUC de 13 dígitos del emisor."},"establecimiento":{"type":"string","description":"Establecimiento de la factura (3 primeros dígitos del número, p. ej. 237)."}},"required":["ruc","establecimiento"]}',
 N'{"fuente":"arcsa"}'),
('verificar_titulos_acess',
 N'Títulos y especialidades que un profesional de la salud tiene registrados en ACESS (por su cédula, o su RUC si es persona natural). Sirve para ver si la especialidad que factura consta en su registro. Cita la fuente y la fecha.',
 N'{"type":"object","properties":{"cedula":{"type":"string","description":"Cédula de 10 dígitos del profesional, o su RUC de persona natural (cédula + 001)."}},"required":["cedula"]}',
 N'{"fuente":"acess"}');

INSERT dbo.OPAITool (Code, Name, Description, InputSchema, Strict, BindingType, BindingConfig, IsActive, VersionNumber, CreatedDate)
SELECT t.Code, t.Code, t.Descripcion, t.Schema_, 0, 'Prestador', t.Config, 1, 1, SYSUTCDATETIME()
FROM @t t WHERE NOT EXISTS (SELECT 1 FROM dbo.OPAITool x WHERE x.Code = t.Code);

DECLARE @agentes TABLE (ModelCode varchar(50));
INSERT @agentes VALUES ('AGENTE_AUDITOR_CASOS'), ('AGENTE_AUDITOR_MEDICINA');

INSERT dbo.OPAIModelTool (ModelCode, ToolCode, [Order], IsEnabled)
SELECT a.ModelCode, t.Code,
       ISNULL((SELECT MAX([Order]) FROM dbo.OPAIModelTool m WHERE m.ModelCode = a.ModelCode), 0) + ROW_NUMBER() OVER (PARTITION BY a.ModelCode ORDER BY t.Code),
       1
FROM @agentes a CROSS JOIN @t t
WHERE NOT EXISTS (SELECT 1 FROM dbo.OPAIModelTool x WHERE x.ModelCode = a.ModelCode AND x.ToolCode = t.Code);

SELECT o.Code, o.BindingType, o.BindingConfig, STRING_AGG(m.ModelCode, ', ') AS Agentes
FROM dbo.OPAITool o LEFT JOIN dbo.OPAIModelTool m ON m.ToolCode = o.Code
WHERE o.Code IN ('verificar_ruc_sri', 'verificar_permiso_arcsa', 'verificar_titulos_acess')
GROUP BY o.Code, o.BindingType, o.BindingConfig;

COMMIT;
