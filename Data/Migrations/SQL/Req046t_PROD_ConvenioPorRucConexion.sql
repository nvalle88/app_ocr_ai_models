-- REQ-046t (PROD db-nexus-aud) — resolver_convenio_por_ruc apunta a una conexión que SÍ existe.
-- Desde que se creó (26-ago) usaba 'SaludProcedimientos', que web-nexus-aud no tiene: todas las
-- llamadas fallaban y el dictamen concluía "red abierta" sin haber podido mirar el convenio.
-- La consulta lee Salud.dbo.Co03Convenio, que es la base Salud de 'SaludReclamos' (probado: 0,2-0,6 s).
-- Solo cambia la conexión; la consulta queda igual. Idempotente.
UPDATE dbo.OPAITool
SET BindingConfig = REPLACE(BindingConfig, N'"connection":"SaludProcedimientos"', N'"connection":"SaludReclamos"'),
    VersionNumber = 3
WHERE Code = 'resolver_convenio_por_ruc' AND VersionNumber = 2
  AND BindingConfig LIKE N'%"connection":"SaludProcedimientos"%';
SELECT Code, VersionNumber, JSON_VALUE(BindingConfig, '$.connection') AS Conexion FROM dbo.OPAITool WHERE Code = 'resolver_convenio_por_ruc';
