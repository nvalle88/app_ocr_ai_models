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
     @prestaciones     NumeroProcedimiento separados por coma (prestaciones y medicinas: Lr05Procedimientos)
     @proceso          «portal» o «farmacia»
     @aplica           «1» = solo las que aplican
     @corte            el corte de probabilidad del crédito de farmacia
     @procFarmacia     los Proceso que acepta el crédito de farmacia, separados por coma
     @procPortal       los Proceso que acepta la valorización del Portal, separados por coma
     @pagina, @tam     la página (desde 1) y su tamaño (5 a 50)
   Devuelve una fila por correlación, con Total para paginar y cuántas aplican en cada lado. Solo lectura. */
WITH par AS (
  SELECT Proc_ = LOWER(LTRIM(RTRIM(ISNULL(@proceso, '')))),
         SoloAplica = CASE WHEN @aplica = '1' THEN 1 ELSE 0 END,
         Corte = TRY_CAST(@corte AS decimal(9, 2)),
         Pagina = CASE WHEN TRY_CAST(@pagina AS int) > 0 THEN TRY_CAST(@pagina AS int) ELSE 1 END,
         Tam = CASE WHEN TRY_CAST(@tam AS int) BETWEEN 5 AND 50 THEN TRY_CAST(@tam AS int) ELSE 25 END
),
lDx AS (SELECT DISTINCT v = UPPER(LTRIM(RTRIM(value))) FROM STRING_SPLIT(ISNULL(@dxs, ''), ',') WHERE LEN(LTRIM(RTRIM(value))) > 0),
lPr AS (SELECT DISTINCT v = TRY_CAST(LTRIM(RTRIM(value)) AS int) FROM STRING_SPLIT(ISNULL(@prestaciones, ''), ',') WHERE TRY_CAST(LTRIM(RTRIM(value)) AS int) > 0),
lFar AS (SELECT DISTINCT v = LTRIM(RTRIM(value)) FROM STRING_SPLIT(ISNULL(@procFarmacia, ''), ',') WHERE LEN(LTRIM(RTRIM(value))) > 0),
lPor AS (SELECT DISTINCT v = LTRIM(RTRIM(value)) FROM STRING_SPLIT(ISNULL(@procPortal, ''), ',') WHERE LEN(LTRIM(RTRIM(value))) > 0),
hay AS (SELECT Dx = CASE WHEN EXISTS (SELECT 1 FROM lDx) THEN 1 ELSE 0 END, Pr = CASE WHEN EXISTS (SELECT 1 FROM lPr) THEN 1 ELSE 0 END),
cand AS (
  SELECT c.CodigoDiagnostico, c.NumeroProcedimiento, Proceso = LTRIM(RTRIM(ISNULL(c.Proceso, ''))), c.EsConfirmado, c.Probabilidad
  FROM Salud.dbo.Lr46CorrelacionDXProcedimiento c WITH (NOLOCK)
  CROSS JOIN hay
  WHERE c.Activo = 1
    AND (hay.Dx = 1 OR hay.Pr = 1)
    AND (hay.Pr = 0 OR c.NumeroProcedimiento IN (SELECT v FROM lPr))
    AND (hay.Dx = 0 OR EXISTS (SELECT 1 FROM lDx d WHERE c.CodigoDiagnostico = d.v OR (LEN(d.v) = 3 AND c.CodigoDiagnostico LIKE d.v + '%')))
),
marcado AS (
  SELECT k.*, x.EsPortal, x.EsFarmacia,
         Aplica = CASE WHEN x.EsPortal = 1 THEN 1
                       WHEN x.EsFarmacia = 1 AND (ISNULL(k.EsConfirmado, 0) = 1 OR k.Probabilidad > par.Corte) THEN 1
                       ELSE 0 END
  FROM cand k CROSS JOIN par
  CROSS APPLY (SELECT EsPortal = CASE WHEN k.Proceso IN (SELECT v FROM lPor) THEN 1 ELSE 0 END,
                      EsFarmacia = CASE WHEN k.Proceso IN (SELECT v FROM lFar) THEN 1 ELSE 0 END) x
),
cuentas AS (
  SELECT DePortal = ISNULL(SUM(CASE WHEN Aplica = 1 AND EsPortal = 1 THEN 1 ELSE 0 END), 0),
         DeFarmacia = ISNULL(SUM(CASE WHEN Aplica = 1 AND EsFarmacia = 1 THEN 1 ELSE 0 END), 0),
         NoAplican = ISNULL(SUM(1 - Aplica), 0)
  FROM marcado
),
orden AS (
  SELECT m.*, Total = COUNT(*) OVER (),
         pos = ROW_NUMBER() OVER (ORDER BY m.Aplica DESC, ISNULL(m.EsConfirmado, 0) DESC, ISNULL(m.Probabilidad, -1) DESC, m.CodigoDiagnostico, m.NumeroProcedimiento)
  FROM marcado m CROSS JOIN par
  WHERE (par.Proc_ = '' OR (par.Proc_ = 'portal' AND m.EsPortal = 1) OR (par.Proc_ = 'farmacia' AND m.EsFarmacia = 1))
    AND (par.SoloAplica = 0 OR m.Aplica = 1)
)
SELECT o.Total, cu.DePortal, cu.DeFarmacia, cu.NoAplican, Corte = par.Corte,
       Diagnostico = LTRIM(RTRIM(o.CodigoDiagnostico)),
       NombreDiagnostico = LEFT(LTRIM(RTRIM(d.NombreEspanol)), 100),
       o.NumeroProcedimiento,
       Prestacion = LEFT(LTRIM(RTRIM(p.NombreEspanol)), 100),
       Donde = CASE WHEN o.EsPortal = 1 THEN 'portal' WHEN o.EsFarmacia = 1 THEN 'farmacia' ELSE 'nadie' END,
       o.Proceso,
       o.Aplica,
       Confirmada = CASE WHEN ISNULL(o.EsConfirmado, 0) = 1 THEN 1 ELSE 0 END,
       o.Probabilidad
FROM orden o CROSS JOIN par CROSS JOIN cuentas cu
LEFT JOIN Salud.dbo.Lr05Procedimientos p WITH (NOLOCK) ON p.NumeroProcedimiento = o.NumeroProcedimiento
LEFT JOIN Salud.dbo.Lr13Diagnosticos d WITH (NOLOCK) ON d.CodigoDiagnostico = o.CodigoDiagnostico
WHERE o.pos > (par.Pagina - 1) * par.Tam AND o.pos <= par.Pagina * par.Tam
ORDER BY o.pos;
