/* Las opciones de los combos de CORRELACIONES de la consola del asesor (3-dic-2026), leídas una vez cada 12 horas: solo lo que
   tiene alguna correlación activa (para no ofrecer lo que nunca va a salir). Una fila por opción: Campo, Valor, Nombre, Detalle y
   Orden (cuántas correlaciones: lo más usado primero). Solo lectura.
     dx          Lr46.CodigoDiagnostico con su nombre (Lr13)
     prestacion  Lr46.NumeroProcedimiento con su nombre (Lr05): prestaciones y medicinas */
WITH act AS (
  SELECT CodigoDiagnostico = LTRIM(RTRIM(CodigoDiagnostico)), NumeroProcedimiento,
         EsPortal = CASE WHEN Proceso LIKE '%PortalAmbulatorio%' THEN 1 ELSE 0 END
  FROM Salud.dbo.Lr46CorrelacionDXProcedimiento WITH (NOLOCK)
  WHERE Activo = 1
),
dx AS (SELECT CodigoDiagnostico, n = COUNT(*) FROM act GROUP BY CodigoDiagnostico),
pr AS (SELECT NumeroProcedimiento, n = COUNT(*), Portal = MAX(EsPortal), Farmacia = MAX(1 - EsPortal) FROM act GROUP BY NumeroProcedimiento)
SELECT Campo = 'dx', Valor = x.CodigoDiagnostico,
       Nombre = x.CodigoDiagnostico + ' · ' + ISNULL(UPPER(LEFT(LTRIM(d.NombreEspanol), 1)) + LOWER(SUBSTRING(LTRIM(RTRIM(d.NombreEspanol)), 2, 120)), 'sin nombre en el catálogo'),
       Detalle = CONVERT(varchar(8), x.n) + CASE WHEN x.n = 1 THEN ' correlación' ELSE ' correlaciones' END,
       Orden = x.n
FROM dx x
OUTER APPLY (SELECT TOP 1 NombreEspanol FROM Salud.dbo.Lr13Diagnosticos c WITH (NOLOCK) WHERE c.CodigoDiagnostico = x.CodigoDiagnostico) d
UNION ALL
SELECT 'prestacion', CONVERT(varchar(12), x.NumeroProcedimiento),
       ISNULL(UPPER(LEFT(LTRIM(p.NombreEspanol), 1)) + LOWER(SUBSTRING(LTRIM(RTRIM(p.NombreEspanol)), 2, 120)), 'Procedimiento ' + CONVERT(varchar(12), x.NumeroProcedimiento)),
       Detalle = CASE WHEN x.Portal = 1 AND x.Farmacia = 1 THEN 'Portal y crédito de farmacia' WHEN x.Portal = 1 THEN 'autorizaciones del Portal' ELSE 'crédito de farmacia' END
                 + ' · ' + CONVERT(varchar(8), x.n) + CASE WHEN x.n = 1 THEN ' diagnóstico' ELSE ' diagnósticos' END,
       x.n
FROM pr x
LEFT JOIN Salud.dbo.Lr05Procedimientos p WITH (NOLOCK) ON p.NumeroProcedimiento = x.NumeroProcedimiento;
