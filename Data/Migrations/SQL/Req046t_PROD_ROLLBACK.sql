-- ROLLBACK de REQ-046t: vuelve a 'SaludProcedimientos' (version 2).
UPDATE dbo.OPAITool
SET BindingConfig = REPLACE(BindingConfig, N'"connection":"SaludReclamos"', N'"connection":"SaludProcedimientos"'),
    VersionNumber = 2
WHERE Code = 'resolver_convenio_por_ruc' AND VersionNumber = 3;
