/* Con cuántos diagnósticos ACEPTA el crédito de farmacia cada medicina de una lista (@lista: NumeroProcedimiento separados por coma,
   hasta 50): el vademécum lo usa para ofrecer «va con N diagnósticos» en cada medicina. Cuenta solo las correlaciones que aplican
   para farmacia (4-dic-2026): Proceso en @procFarmacia y confirmada por una persona o con Probabilidad mayor que @corte (69 → desde
   70 %); las demás están en la tabla pero el crédito las niega. La tabla está ordenada por NumeroProcedimiento: es una búsqueda por
   índice. Solo lectura. */
SELECT c.NumeroProcedimiento, Diagnosticos = COUNT(*), Confirmadas = SUM(CASE WHEN c.EsConfirmado = 1 THEN 1 ELSE 0 END)
FROM Salud.dbo.Lr46CorrelacionDXProcedimiento c WITH (NOLOCK)
WHERE c.Activo = 1
  AND c.NumeroProcedimiento IN (SELECT TOP 50 TRY_CAST(LTRIM(RTRIM(value)) AS int) FROM STRING_SPLIT(ISNULL(@lista, ''), ',') WHERE TRY_CAST(LTRIM(RTRIM(value)) AS int) > 0)
  AND LTRIM(RTRIM(c.Proceso)) IN (SELECT LTRIM(RTRIM(value)) FROM STRING_SPLIT(ISNULL(@procFarmacia, ''), ','))
  AND (ISNULL(c.EsConfirmado, 0) = 1 OR c.Probabilidad > TRY_CAST(@corte AS decimal(9, 2)))
GROUP BY c.NumeroProcedimiento;
