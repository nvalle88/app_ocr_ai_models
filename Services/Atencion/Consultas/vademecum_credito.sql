/* El porcentaje con que el CRÉDITO DE FARMACIA aprobó estas medicinas a los clientes de SU MISMO plan (producto + plan + versión)
   en los últimos 6 meses: la misma fuente que usa el informe de crédito de farmacia (CFMedicamento.Cobertura, Aprobado = 1).
   Dos claves: por la medicina exacta (M + código Saludsa) y por el beneficio con que se liquidó (B + código: A010 marca,
   A011 genérica…). De cada clave, el porcentaje que más se repite y cuántas veces salió. Solo lee. (4-dic-2026) */
DECLARE @m TABLE (Codigo int PRIMARY KEY);
INSERT INTO @m SELECT DISTINCT TRY_CAST(LTRIM(RTRIM(value)) AS int) FROM STRING_SPLIT(@codigos, ',') WHERE TRY_CAST(LTRIM(RTRIM(value)) AS int) > 0;
DECLARE @b TABLE (Codigo varchar(10) PRIMARY KEY);
INSERT INTO @b SELECT DISTINCT LTRIM(RTRIM(value)) FROM STRING_SPLIT(@beneficios, ',') WHERE LEN(LTRIM(RTRIM(value))) BETWEEN 1 AND 10;
DECLARE @desde datetime = DATEADD(month, -6, GETDATE());
DECLARE @a TABLE (Med int, Ben varchar(10), Cobertura decimal(9, 2));
INSERT INTO @a
SELECT TRY_CAST(md.CodigoProductoSalud AS int), LTRIM(RTRIM(md.CodigoBeneficio)), md.Cobertura
FROM Saludsa.CreditoFarmacia.CFSolicitud s WITH (NOLOCK)
JOIN Saludsa.CreditoFarmacia.CFMedicamento md WITH (NOLOCK) ON md.IdSolicitud = s.Id
WHERE s.Producto = @producto AND s.CodigoPlan = @plan AND (@version IS NULL OR s.VersionPlan = TRY_CAST(@version AS int))
  AND s.FechaCreacion >= @desde AND md.Aprobado = 1 AND md.Cobertura IS NOT NULL
  AND (TRY_CAST(md.CodigoProductoSalud AS int) IN (SELECT Codigo FROM @m) OR LTRIM(RTRIM(md.CodigoBeneficio)) IN (SELECT Codigo FROM @b));
/* Cada fila cuenta para su medicina (si es de la página) y para su beneficio (si es de los pedidos). */
WITH k AS (SELECT Clave = 'M' + CONVERT(varchar(12), a.Med), a.Cobertura FROM @a a WHERE a.Med IN (SELECT Codigo FROM @m)
           UNION ALL SELECT 'B' + a.Ben, a.Cobertura FROM @a a WHERE a.Ben IN (SELECT Codigo FROM @b)),
     g AS (SELECT Clave, Cobertura, n = COUNT(*) FROM k GROUP BY Clave, Cobertura),
     r AS (SELECT Clave, Cobertura, n, Veces = SUM(n) OVER (PARTITION BY Clave), Distintos = COUNT(*) OVER (PARTITION BY Clave),
                  pos = ROW_NUMBER() OVER (PARTITION BY Clave ORDER BY n DESC, Cobertura DESC) FROM g)
SELECT Clave, Porcentaje = Cobertura, VecesEse = n, Veces, Distintos FROM r WHERE pos = 1;
