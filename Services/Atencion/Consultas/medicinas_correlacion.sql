/* Las medicinas del catálogo (CreditoFarmacia.CFMedicina) para CORRELACIONES de la consola del asesor (4-dic-2026). Lr46 está en
   otra base (Salud), así que el principio activo se resuelve aquí y se cruza por el código de prestación: cada medicina vigente
   tiene su CodigoProcedimiento (= Lr46.NumeroProcedimiento; 9.173 de 9.173 el 4-dic-2026). Dos usos, en una sola consulta:
     @principios   principios activos exactos (como los ofrece el combo del vademécum) separados por «|»: todas sus medicinas vigentes
     @lista        NumeroProcedimiento separados por coma (los de una página de resultados, hasta 50): el principio de cada uno
   Una fila por código de prestación: CodigoProcedimiento, PrincipioActivo (ya legible: «Metformina + Sitagliptina») y Medicina.
   Solo lectura. */
WITH lPri AS (SELECT DISTINCT v = LTRIM(RTRIM(value)) FROM STRING_SPLIT(ISNULL(@principios, ''), '|') WHERE LEN(LTRIM(RTRIM(value))) > 0),
lCod AS (SELECT TOP 50 v = TRY_CAST(LTRIM(RTRIM(value)) AS int) FROM STRING_SPLIT(ISNULL(@lista, ''), ',') WHERE TRY_CAST(LTRIM(RTRIM(value)) AS int) > 0),
med AS (
  SELECT m.CodigoProcedimiento, p = LTRIM(RTRIM(m.PrincipioActivo)), m.Descripcion,
         n = ROW_NUMBER() OVER (PARTITION BY m.CodigoProcedimiento ORDER BY m.Activo DESC, m.CodigoMedicinaSaludsa DESC)
  FROM Saludsa.CreditoFarmacia.CFMedicina m WITH (NOLOCK)
  WHERE m.CodigoProcedimiento > 0
    AND ((m.Activo = 1 AND LTRIM(RTRIM(m.PrincipioActivo)) IN (SELECT v FROM lPri)) OR m.CodigoProcedimiento IN (SELECT v FROM lCod))
)
SELECT TOP 500 CodigoProcedimiento,
       PrincipioActivo = CASE WHEN LEN(ISNULL(p, '')) < 2 OR p = 'N/A' THEN NULL
                              ELSE REPLACE(REPLACE(CASE WHEN LEFT(p, 1) = ';' THEN STUFF(p, 1, 1, '') ELSE p END, ';', ' + '), '  ', ' ') END,
       Medicina = LTRIM(RTRIM(Descripcion))
FROM med
WHERE n = 1
ORDER BY CodigoProcedimiento;
