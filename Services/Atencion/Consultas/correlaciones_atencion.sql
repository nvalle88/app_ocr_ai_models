/* CORRELACIONES de ATENCIÓN AL CLIENTE (3-dic-2026): si un diagnóstico «va» con una prestación o una medicina
   (Salud.dbo.Lr46CorrelacionDXProcedimiento, solo las activas). Con los CÓDIGOS que eligió el asesor en los combos —no con texto—:
   la prestación usa el índice (la tabla está ordenada por NumeroProcedimiento) y no se confunde «diabetes» con «diabetes
   gestacional». Se pagina EN la base.

   Lo que importa es si APLICA, y cada consumidor lo decide distinto (4-dic-2026, reglas leídas de su configuración por
   «correlacion_reglas»):
     · Autorizaciones del Portal de prestadores (valorización de api-imed): basta con que esté activa en la tabla.
     · Crédito de farmacia (api-prestador): confirmada por una persona, O con Probabilidad mayor que el corte (69 → desde 70 %).
     · Un Proceso que no está en ninguna de las dos listas no lo usa nadie.

   Parámetros (todos texto; vacío = sin filtro):
     @dxs              códigos de diagnóstico separados por coma (los de 3 letras traen también sus subcódigos: E11 → E11.9)
     @prestaciones     NumeroProcedimiento separados por coma (prestaciones y medicinas: Lr05Procedimientos; también las medicinas
                       de un principio activo, resueltas antes en el catálogo de farmacia)
     @proceso          «portal» o «farmacia»
     @aplica           «1» = solo las que aplican
     @corte            el corte de probabilidad del crédito de farmacia
     @procFarmacia     los Proceso que acepta el crédito de farmacia, separados por coma
     @procPortal       los Proceso que acepta la valorización del Portal, separados por coma
     @pagina, @tam     la página (desde 1) y su tamaño (5 a 50)
   Las listas van a variables de tabla y lo de Lr46 se lee UNA vez (4-dic-2026): con las 77 medicinas de la metformina, la versión
   con CTE tardaba 51 s (crecía con cada código, la CTE se recalculaba); así, 1,2 s. Sin UPDATE: el motor de consultas es de solo
   lectura y solo deja escribir en variables de tabla con INSERT.
   Devuelve una fila por correlación, con Total para paginar y cuántas aplican en cada lado. Solo lectura. */
DECLARE @lDx TABLE (v varchar(20) PRIMARY KEY);
DECLARE @lPr TABLE (v int PRIMARY KEY);
DECLARE @lFar TABLE (v varchar(100) PRIMARY KEY);
DECLARE @lPor TABLE (v varchar(100) PRIMARY KEY);
INSERT INTO @lDx SELECT DISTINCT LEFT(UPPER(LTRIM(RTRIM(value))), 20) FROM STRING_SPLIT(ISNULL(@dxs, ''), ',') WHERE LEN(LTRIM(RTRIM(value))) > 0;
INSERT INTO @lPr SELECT DISTINCT TRY_CAST(LTRIM(RTRIM(value)) AS int) FROM STRING_SPLIT(ISNULL(@prestaciones, ''), ',') WHERE TRY_CAST(LTRIM(RTRIM(value)) AS int) > 0;
INSERT INTO @lFar SELECT DISTINCT LEFT(LTRIM(RTRIM(value)), 100) FROM STRING_SPLIT(ISNULL(@procFarmacia, ''), ',') WHERE LEN(LTRIM(RTRIM(value))) > 0;
INSERT INTO @lPor SELECT DISTINCT LEFT(LTRIM(RTRIM(value)), 100) FROM STRING_SPLIT(ISNULL(@procPortal, ''), ',') WHERE LEN(LTRIM(RTRIM(value))) > 0;
DECLARE @hayDx bit = CASE WHEN EXISTS (SELECT 1 FROM @lDx) THEN 1 ELSE 0 END, @hayPr bit = CASE WHEN EXISTS (SELECT 1 FROM @lPr) THEN 1 ELSE 0 END;

/* Las correlaciones activas que cumplen: con prestaciones, por índice (la tabla está ordenada por NumeroProcedimiento); solo con
   diagnósticos, por el código. Un diagnóstico de 3 letras trae también sus subcódigos. */
DECLARE @c TABLE (CodigoDiagnostico varchar(20), NumeroProcedimiento int, Proceso varchar(100), EsConfirmado int, Probabilidad decimal(9, 2));
IF @hayPr = 1
  INSERT INTO @c
  SELECT LTRIM(RTRIM(c.CodigoDiagnostico)), c.NumeroProcedimiento, LEFT(LTRIM(RTRIM(ISNULL(c.Proceso, ''))), 100), ISNULL(c.EsConfirmado, 0), c.Probabilidad
  FROM @lPr p JOIN Salud.dbo.Lr46CorrelacionDXProcedimiento c WITH (NOLOCK) ON c.NumeroProcedimiento = p.v
  WHERE c.Activo = 1
    AND (@hayDx = 0 OR EXISTS (SELECT 1 FROM @lDx d WHERE c.CodigoDiagnostico = d.v OR (LEN(d.v) = 3 AND c.CodigoDiagnostico LIKE d.v + '%')));
ELSE IF @hayDx = 1
  INSERT INTO @c
  SELECT LTRIM(RTRIM(c.CodigoDiagnostico)), c.NumeroProcedimiento, LEFT(LTRIM(RTRIM(ISNULL(c.Proceso, ''))), 100), ISNULL(c.EsConfirmado, 0), c.Probabilidad
  FROM Salud.dbo.Lr46CorrelacionDXProcedimiento c WITH (NOLOCK)
  WHERE c.Activo = 1
    AND EXISTS (SELECT 1 FROM @lDx d WHERE c.CodigoDiagnostico = d.v OR (LEN(d.v) = 3 AND c.CodigoDiagnostico LIKE d.v + '%'));

WITH par AS (
  SELECT Proc_ = LOWER(LTRIM(RTRIM(ISNULL(@proceso, '')))),
         SoloAplica = CASE WHEN @aplica = '1' THEN 1 ELSE 0 END,
         Corte = TRY_CAST(@corte AS decimal(9, 2)),
         Pagina = CASE WHEN TRY_CAST(@pagina AS int) > 0 THEN TRY_CAST(@pagina AS int) ELSE 1 END,
         Tam = CASE WHEN TRY_CAST(@tam AS int) BETWEEN 5 AND 50 THEN TRY_CAST(@tam AS int) ELSE 25 END
),
marcado AS (
  SELECT k.*, x.EsPortal, x.EsFarmacia,
         Aplica = CASE WHEN x.EsPortal = 1 THEN 1
                       WHEN x.EsFarmacia = 1 AND (k.EsConfirmado = 1 OR k.Probabilidad > par.Corte) THEN 1
                       ELSE 0 END
  FROM @c k CROSS JOIN par
  CROSS APPLY (SELECT EsPortal = CASE WHEN EXISTS (SELECT 1 FROM @lPor l WHERE l.v = k.Proceso) THEN 1 ELSE 0 END,
                      EsFarmacia = CASE WHEN EXISTS (SELECT 1 FROM @lFar l WHERE l.v = k.Proceso) THEN 1 ELSE 0 END) x
),
cuentas AS (
  SELECT DePortal = ISNULL(SUM(CASE WHEN Aplica = 1 AND EsPortal = 1 THEN 1 ELSE 0 END), 0),
         DeFarmacia = ISNULL(SUM(CASE WHEN Aplica = 1 AND EsFarmacia = 1 THEN 1 ELSE 0 END), 0),
         NoAplican = ISNULL(SUM(1 - Aplica), 0),
         /* Diagnósticos distintos que aplican: con un principio activo cada diagnóstico se repite por cada medicina. */
         DxPortal = COUNT(DISTINCT CASE WHEN Aplica = 1 AND EsPortal = 1 THEN CodigoDiagnostico END),
         DxFarmacia = COUNT(DISTINCT CASE WHEN Aplica = 1 AND EsFarmacia = 1 THEN CodigoDiagnostico END),
         DxAplican = COUNT(DISTINCT CASE WHEN Aplica = 1 THEN CodigoDiagnostico END),
         MedConCorrelacion = COUNT(DISTINCT NumeroProcedimiento)
  FROM marcado
),
orden AS (
  SELECT m.*, Total = COUNT(*) OVER (),
         pos = ROW_NUMBER() OVER (ORDER BY m.Aplica DESC, m.EsConfirmado DESC, ISNULL(m.Probabilidad, -1) DESC, m.CodigoDiagnostico, m.NumeroProcedimiento)
  FROM marcado m CROSS JOIN par
  WHERE (par.Proc_ = '' OR (par.Proc_ = 'portal' AND m.EsPortal = 1) OR (par.Proc_ = 'farmacia' AND m.EsFarmacia = 1))
    AND (par.SoloAplica = 0 OR m.Aplica = 1)
)
SELECT o.Total, cu.DePortal, cu.DeFarmacia, cu.NoAplican, cu.DxPortal, cu.DxFarmacia, cu.DxAplican, cu.MedConCorrelacion, Corte = par.Corte,
       Diagnostico = o.CodigoDiagnostico,
       NombreDiagnostico = LEFT(LTRIM(RTRIM(d.NombreEspanol)), 100),
       o.NumeroProcedimiento,
       Prestacion = LEFT(LTRIM(RTRIM(p.NombreEspanol)), 100),
       Donde = CASE WHEN o.EsPortal = 1 THEN 'portal' WHEN o.EsFarmacia = 1 THEN 'farmacia' ELSE 'nadie' END,
       o.Proceso,
       o.Aplica,
       Confirmada = o.EsConfirmado,
       o.Probabilidad,
       /* De la prestación (Lr05, 4-dic-2026): tarifarios Salud y Harvard, beneficio (Pr07), grupo anatómico (Lr06), estado y fecha
          de fin. La fecha de fin solo cuenta si es una fecha real: 0001-01-01 (1.055 con correlación) es «sin dato» y 2050-12-31
          (2.999) es «sin fin». Con fecha real ya pasada y correlación activa había 50 el 4-dic-2026. */
       p.CodigoSalud, p.PuntosSalud, p.CodigoHarvard, p.PuntosHarvard,
       CodigoBeneficio = LTRIM(RTRIM(p.CodigoBeneficio)), Beneficio = LTRIM(RTRIM(b.NombreBeneficio)),
       /* Lr06 y Lr07 tienen 22 títulos con las tildes dañadas por una conversión de página de códigos (850 leída como 1252):
          «REUMµTICAS», «RI¥ON», «REPARACIàN», «FÖSTULA», «QUIRéRGICOS», «CAT?TER». Se corrigen al mostrarlos (4-dic-2026), con collation BINARIA: la de la base no distingue acentos y «à» reemplazaba
          toda «A». */
       GrupoAnatomia = LTRIM(RTRIM(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ga.Titulo COLLATE Latin1_General_BIN, NCHAR(181), N'Á'), NCHAR(165), N'Ñ'), NCHAR(224), N'Ó'), NCHAR(214), N'Í'), NCHAR(233), N'Ú'), NCHAR(162), N'ó'), NCHAR(65533), N'É'))),
       PrEstado = p.Estado,
       PrFechaFin = CASE WHEN YEAR(p.FechaFin) BETWEEN 1900 AND 2049 THEN p.FechaFin END,
       /* Del diagnóstico (Lr13): su grupo (Lr07; los subcódigos lo tienen en 0 y heredan el del código padre) y las marcas que
          sí tienen datos. Excluido, CoberturaMaternidad, CarenciaAmbulatoria y CicloCorto están en 0 en los 14.257 diagnósticos, y
          EsCongenito no sirve: está en 1 en 5.232, entre ellos las complicaciones de la diabetes (E11.1) o la artritis piógena (M00). */
       GrupoDiagnostico = LTRIM(RTRIM(REPLACE(REPLACE(REPLACE(gd.Titulo COLLATE Latin1_General_BIN, NCHAR(181), N'Á'), NCHAR(165), N'Ñ'), NCHAR(65533), N'É'))), DxEstado = d.Estado,
       d.Catastrofico, d.Raro, d.Hereditario, d.Maternidad
FROM orden o CROSS JOIN par CROSS JOIN cuentas cu
LEFT JOIN Salud.dbo.Lr05Procedimientos p WITH (NOLOCK) ON p.NumeroProcedimiento = o.NumeroProcedimiento
LEFT JOIN Salud.dbo.Lr13Diagnosticos d WITH (NOLOCK) ON d.CodigoDiagnostico = o.CodigoDiagnostico
LEFT JOIN Salud.dbo.Lr13Diagnosticos dp WITH (NOLOCK) ON dp.CodigoDiagnostico = d.DiagnosticoPrincipal AND dp.CodigoDiagnostico <> d.CodigoDiagnostico
LEFT JOIN Salud.dbo.Pr07CatalogoBeneficios b WITH (NOLOCK) ON b.CodigoBeneficio = p.CodigoBeneficio
LEFT JOIN Salud.dbo.Lr06ProcedimientosAnatomicos ga WITH (NOLOCK) ON ga.Grupo = p.GrupoAnatomia
LEFT JOIN Salud.dbo.Lr07GrupoDiagnosticos gd WITH (NOLOCK) ON gd.Grupo = COALESCE(NULLIF(d.GrupoDiagnostico, 0), dp.GrupoDiagnostico)
WHERE o.pos > (par.Pagina - 1) * par.Tam AND o.pos <= par.Pagina * par.Tam
ORDER BY o.pos;
