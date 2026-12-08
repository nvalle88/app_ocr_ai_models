/* Las opciones de los filtros del tarifario de Atención al cliente (3-dic-2026), en una sola lectura: tipos de servicio, tipos
   de tarifa, prestadores con tarifario y ciudades donde hay prestadores. La aplicación la guarda 12 horas y busca en ella al
   teclear (en el servidor). Columnas: Campo, Valor, Nombre, Detalle, Orden. Solo lectura. */
WITH conv AS (
    SELECT * FROM OPENQUERY(PROGRESS_115, 'SELECT c.NumeroConvenio, c.NombrePrestador, Ciudad = LTRIM(RTRIM(cd.NombreCiudad)) FROM Salud.dbo.Co03Convenio c WITH (NOLOCK) LEFT JOIN Salud.dbo.Tg04Ciudades cd WITH (NOLOCK) ON cd.CodigoCiudad = c.CodigoCiudad')
),
ciudades AS (
    SELECT * FROM OPENQUERY(PROGRESS_115, 'SELECT Ciudad = LTRIM(RTRIM(cd.NombreCiudad)), Prestadores = COUNT(DISTINCT s.NumeroConvenio) FROM Salud.dbo.Co13SucursalesConvenio s WITH (NOLOCK) JOIN Salud.dbo.Tg04Ciudades cd WITH (NOLOCK) ON cd.CodigoCiudad = s.CodigoCiudad WHERE s.EsActivo = 1 GROUP BY LTRIM(RTRIM(cd.NombreCiudad))')
)
SELECT Campo = 'servicio', Valor = CAST(ts.IdentServicio AS nvarchar(120)) COLLATE DATABASE_DEFAULT, Nombre = CAST(ts.Nombre AS nvarchar(200)) COLLATE DATABASE_DEFAULT, Detalle = CAST(NULL AS nvarchar(120)) COLLATE DATABASE_DEFAULT,
       Orden = (SELECT COUNT(*) FROM Tarifario.PrestacionPrestador t WITH (NOLOCK) WHERE t.IdentServicio = ts.IdentServicio AND ISNULL(t.Estado, 1) = 1)
FROM Tarifario.TipoServicio ts WITH (NOLOCK)
WHERE ISNULL(ts.Estado, 1) = 1
UNION ALL
SELECT 'tarifa', CAST(tp.IdentTipoTarifario AS nvarchar(120)) COLLATE DATABASE_DEFAULT, CAST(tp.Nombre AS nvarchar(200)) COLLATE DATABASE_DEFAULT, CAST(tc.Nombre AS nvarchar(120)) COLLATE DATABASE_DEFAULT,
       (SELECT COUNT(*) FROM Tarifario.Tarifario x WITH (NOLOCK) WHERE x.IdentTipoTarifario = tp.IdentTipoTarifario AND ISNULL(x.Estado, 1) = 1 AND (x.FechaFin IS NULL OR x.FechaFin >= CAST(GETDATE() AS date)))
FROM Tarifario.TipoTarifario tp WITH (NOLOCK)
LEFT JOIN Tarifario.TipoCobertura tc WITH (NOLOCK) ON tc.IdTipoCobertura = tp.IdTipoCobertura
WHERE ISNULL(tp.Estado, 1) = 1
UNION ALL
SELECT 'prestador', CAST(pt.NumeroConvenio AS nvarchar(120)) COLLATE DATABASE_DEFAULT, CAST(LTRIM(RTRIM(MAX(c.NombrePrestador))) AS nvarchar(200)) COLLATE DATABASE_DEFAULT, CAST(MAX(c.Ciudad) AS nvarchar(120)) COLLATE DATABASE_DEFAULT,
       (SELECT COUNT(*) FROM Tarifario.PrestacionPrestador t WITH (NOLOCK) WHERE t.NumeroConvenio = pt.NumeroConvenio AND ISNULL(t.Estado, 1) = 1)
FROM Tarifario.PrestadorTarifario pt WITH (NOLOCK)
JOIN conv c ON c.NumeroConvenio = pt.NumeroConvenio
WHERE ISNULL(pt.Estado, 1) = 1
GROUP BY pt.NumeroConvenio
UNION ALL
SELECT 'ciudad', CAST(c.Ciudad AS nvarchar(120)) COLLATE DATABASE_DEFAULT, CAST(c.Ciudad AS nvarchar(200)) COLLATE DATABASE_DEFAULT, CAST(NULL AS nvarchar(120)) COLLATE DATABASE_DEFAULT, c.Prestadores
FROM ciudades c
WHERE LEN(c.Ciudad) > 0 AND c.Ciudad NOT LIKE '%-NY'
