/* Prestadores SIN convenio (41 y 71) o con el convenio anulado (2) cuyo nombre o RUC tiene TODAS las palabras escritas (@p1…@p4,
   sin tildes). Es lo que el combo «Prestador» de la red suma a su catálogo en memoria, que trae solo los en convenio: así se puede
   responder «¿el doctor X está en convenio?» aunque no lo esté. Hasta 20. Solo lectura. */
SELECT TOP 20
    Valor = CONVERT(varchar(12), c.NumeroConvenio),
    Nombre = LEFT(LTRIM(RTRIM(c.NombrePrestador)), 80),
    Detalle = CASE c.EstadoConvenio WHEN 2 THEN 'convenio anulado' ELSE 'sin convenio' END
              + ISNULL(' · ' + NULLIF(LTRIM(RTRIM(c.TipoPrestador)), ''), '') + ISNULL(' · ' + NULLIF(LTRIM(RTRIM(cd.NombreCiudad)), ''), '')
FROM Salud.dbo.Co03Convenio c WITH (NOLOCK)
LEFT JOIN Salud.dbo.Tg04Ciudades cd WITH (NOLOCK) ON cd.CodigoCiudad = c.CodigoCiudad
CROSS APPLY (SELECT T = (c.NombrePrestador + ' ' + ISNULL(c.Rucins, '')) COLLATE SQL_Latin1_General_CP1_CI_AI) x
WHERE c.EstadoConvenio IN (2, 41, 71)
  AND (@p1 IS NULL OR x.T LIKE '%' + @p1 + '%')
  AND (@p2 IS NULL OR x.T LIKE '%' + @p2 + '%')
  AND (@p3 IS NULL OR x.T LIKE '%' + @p3 + '%')
  AND (@p4 IS NULL OR x.T LIKE '%' + @p4 + '%')
ORDER BY CASE c.EstadoConvenio WHEN 41 THEN 0 WHEN 71 THEN 1 ELSE 2 END, c.NombrePrestador;
