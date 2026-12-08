/* Correlación diagnóstico ↔ prestación o medicina (Salud.dbo.Lr46CorrelacionDXProcedimiento), para que el asesor busque si un
   diagnóstico «va» con lo que le recetaron o le pidieron. Solo las activas. Proceso: PortalAmbulatorio = la usan IMED y el Portal
   al autorizar; ProcesoAI / ProcesoIA = la usa el crédito de farmacia (medicinas). Confirmada = la revisó una persona.
   Medido el 1-dic-2026: 0,6 a 1,4 s con la base en memoria (13,8 s la primera vez, en frío). */
SELECT TOP 40
  Diagnostico = LTRIM(RTRIM(c.CodigoDiagnostico)),
  NombreDiagnostico = LEFT(d.NombreEspanol, 90),
  c.NumeroProcedimiento,
  Prestacion = LEFT(p.NombreEspanol, 90),
  Proceso = LTRIM(RTRIM(c.Proceso)),
  Confirmada = CASE WHEN ISNULL(c.EsConfirmado, 0) = 1 THEN 'SI' ELSE 'NO' END,
  Probabilidad = c.Probabilidad
FROM Salud.dbo.Lr46CorrelacionDXProcedimiento c WITH (NOLOCK)
JOIN Salud.dbo.Lr05Procedimientos p WITH (NOLOCK) ON p.NumeroProcedimiento = c.NumeroProcedimiento
LEFT JOIN Salud.dbo.Lr13Diagnosticos d WITH (NOLOCK) ON d.CodigoDiagnostico = c.CodigoDiagnostico
WHERE c.Activo = 1
  AND (LEN(ISNULL(@dx, '')) > 0 OR LEN(ISNULL(@prestacion, '')) > 0)
  AND (LEN(ISNULL(@dx, '')) = 0 OR c.CodigoDiagnostico LIKE @dx + '%' OR d.NombreEspanol LIKE '%' + @dx + '%')
  AND (LEN(ISNULL(@prestacion, '')) = 0 OR p.NombreEspanol LIKE '%' + @prestacion + '%')
ORDER BY ISNULL(c.EsConfirmado, 0) DESC, c.Probabilidad DESC, d.NombreEspanol, p.NombreEspanol;
