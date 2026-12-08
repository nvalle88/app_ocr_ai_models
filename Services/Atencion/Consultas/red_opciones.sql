/* Las opciones de los combos del buscador de la RED de la consola del asesor (3-dic-2026), leídas una vez cada 12 horas.
   Una fila por opción: Campo, Valor (lo que viaja), Nombre (lo que se ve), Detalle y Orden (cuántos prestadores: los más usados
   primero). Solo lo que tiene prestadores en convenio (EstadoConvenio 1, medido: 1.314). Los prestadores SIN convenio (41: 50.879)
   no van aquí: el combo los busca en la base al teclear. Solo lectura.
     ciudad        Tg04Ciudades.CodigoCiudad — la del prestador o la de una sucursal activa
     tipo          Co03Convenio.TipoPrestador
     especialidad  Co02CatalogoEspecialidades.CodigoEspecialidad (Co28, la que usa la búsqueda)
     sector        Co13SucursalesConvenio.Sector, en mayúsculas y sin tildes («Valle de los Chillos» = «Los Chillos»)
     prestador     Co03Convenio.NumeroConvenio — en convenio (1 y 71)
     centro        el centro o clínica con médicos de staff (Co78), para buscar a sus médicos */
WITH conv AS (
    SELECT c.NumeroConvenio, c.NombrePrestador, TipoPrestador = LTRIM(RTRIM(c.TipoPrestador)), c.CodigoCiudad, c.EstadoConvenio
    FROM Salud.dbo.Co03Convenio c WITH (NOLOCK)
    WHERE c.EstadoConvenio IN (1, 71)
),
ciu AS (
    SELECT c.NumeroConvenio, c.CodigoCiudad FROM conv c WHERE c.EstadoConvenio = 1
    UNION
    SELECT s.NumeroConvenio, s.CodigoCiudad FROM Salud.dbo.Co13SucursalesConvenio s WITH (NOLOCK)
    JOIN conv c ON c.NumeroConvenio = s.NumeroConvenio AND c.EstadoConvenio = 1
    WHERE s.EsActivo = 1
),
sec AS (
    SELECT s.NumeroConvenio,
           Sector = CASE WHEN x.S IN ('VALLE DE LOS CHILLOS', 'LOS CHILLOS') THEN 'LOS CHILLOS' ELSE x.S END
    FROM Salud.dbo.Co13SucursalesConvenio s WITH (NOLOCK)
    JOIN conv c ON c.NumeroConvenio = s.NumeroConvenio AND c.EstadoConvenio = 1
    CROSS APPLY (SELECT S = UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(LTRIM(RTRIM(ISNULL(s.Sector, ''))), N'Á', 'A'), N'É', 'E'), N'Í', 'I'), N'Ó', 'O'), N'Ú', 'U'))) x
    WHERE s.EsActivo = 1 AND LEN(x.S) > 1
)
SELECT Campo = 'ciudad', Valor = CONVERT(varchar(12), cd.CodigoCiudad), Nombre = LTRIM(RTRIM(cd.NombreCiudad)),
       Detalle = NULLIF(LTRIM(RTRIM(cd.NombreProvincia)), ''), Orden = COUNT(DISTINCT u.NumeroConvenio)
FROM ciu u JOIN Salud.dbo.Tg04Ciudades cd WITH (NOLOCK) ON cd.CodigoCiudad = u.CodigoCiudad
WHERE cd.CodigoCiudad > 0 AND LEN(LTRIM(RTRIM(ISNULL(cd.NombreCiudad, '')))) > 0 AND cd.NombreCiudad NOT LIKE '%-NY'
GROUP BY cd.CodigoCiudad, cd.NombreCiudad, cd.NombreProvincia
UNION ALL
SELECT 'tipo', c.TipoPrestador, c.TipoPrestador, CONVERT(varchar(8), COUNT(*)) + ' en convenio', COUNT(*)
FROM conv c WHERE c.EstadoConvenio = 1 AND LEN(c.TipoPrestador) > 0 GROUP BY c.TipoPrestador
UNION ALL
SELECT 'especialidad', LTRIM(RTRIM(e.CodigoEspecialidad)), LTRIM(RTRIM(MAX(ce.NombreEspecalidad))), CONVERT(varchar(8), COUNT(DISTINCT e.NumeroConvenio)) + ' en convenio', COUNT(DISTINCT e.NumeroConvenio)
FROM Salud.dbo.Co28ConvenioCataloEspecialidad e WITH (NOLOCK)
JOIN conv c ON c.NumeroConvenio = e.NumeroConvenio AND c.EstadoConvenio = 1
JOIN Salud.dbo.Co02CatalogoEspecialidades ce WITH (NOLOCK) ON ce.CodigoEspecialidad = e.CodigoEspecialidad
WHERE ISNULL(e.Estado, 1) = 1 AND LEN(LTRIM(RTRIM(ISNULL(ce.NombreEspecalidad, '')))) > 0
GROUP BY LTRIM(RTRIM(e.CodigoEspecialidad))
UNION ALL
SELECT 'sector', s.Sector, s.Sector, CONVERT(varchar(8), COUNT(DISTINCT s.NumeroConvenio)) + ' en convenio', COUNT(DISTINCT s.NumeroConvenio)
FROM sec s GROUP BY s.Sector HAVING COUNT(*) >= 2
UNION ALL
SELECT 'prestador', CONVERT(varchar(12), c.NumeroConvenio), LEFT(LTRIM(RTRIM(c.NombrePrestador)), 80),
       Detalle = LTRIM(ISNULL(c.TipoPrestador, '') + ISNULL(' · ' + LTRIM(RTRIM(cd.NombreCiudad)), '')),
       Orden = CASE WHEN c.TipoPrestador LIKE 'Cl%nica%' THEN 3 WHEN c.TipoPrestador LIKE 'Centro%' THEN 2 ELSE 1 END
FROM conv c LEFT JOIN Salud.dbo.Tg04Ciudades cd WITH (NOLOCK) ON cd.CodigoCiudad = c.CodigoCiudad
WHERE LEN(LTRIM(RTRIM(ISNULL(c.NombrePrestador, '')))) > 0
UNION ALL
SELECT 'centro', CONVERT(varchar(12), c.NumeroConvenio), LEFT(LTRIM(RTRIM(MAX(c.NombrePrestador))), 80),
       Detalle = CONVERT(varchar(6), COUNT(DISTINCT s.NumeroConvenioMedico)) + ' médicos de staff', COUNT(DISTINCT s.NumeroConvenioMedico)
FROM Salud.dbo.Co78EmpresaConvenioStaffMedico s WITH (NOLOCK)
JOIN conv c ON c.NumeroConvenio = s.NumeroConvenioEmpresa AND c.EstadoConvenio = 1
JOIN Salud.dbo.Co03Convenio m WITH (NOLOCK) ON m.NumeroConvenio = s.NumeroConvenioMedico AND m.EstadoConvenio IN (1, 41)
WHERE s.Estado = 1
GROUP BY c.NumeroConvenio;
