/* Para cada medicina de la página del vademécum (por su código Saludsa), en qué farmacia va por crédito, con qué código la
   tiene esa farmacia y con qué nombre (CFMedicinaPrestadorVademecum activo + CFPrestador). La cadena, si el código de la
   farmacia no tiene fila propia, sale de cualquier fila de su convenio. Solo lee. (4-dic-2026) */
DECLARE @m TABLE (Codigo varchar(30) PRIMARY KEY);
INSERT INTO @m SELECT DISTINCT LTRIM(RTRIM(value)) FROM STRING_SPLIT(@codigos, ',') WHERE LEN(LTRIM(RTRIM(value))) > 0;
WITH cad AS (SELECT NumeroConvenio, Nombre = MAX(LTRIM(RTRIM(Nombre))) FROM Saludsa.CreditoFarmacia.CFPrestador WITH (NOLOCK) GROUP BY NumeroConvenio)
SELECT TOP 400
       CodigoSaludsa = LTRIM(RTRIM(v.CodigoMedicinaSaludsa)),
       Farmacia = COALESCE(NULLIF(LTRIM(RTRIM(p.Nombre)), ''), c.Nombre, 'Convenio ' + CONVERT(varchar(20), v.NumeroConvenio)),
       v.NumeroConvenio,
       CodigoEnFarmacia = LTRIM(RTRIM(v.CodigoMedicinaPrestador)),
       NombreEnFarmacia = LEFT(LTRIM(RTRIM(p.Descripcion)), 120)
FROM Saludsa.CreditoFarmacia.CFMedicinaPrestadorVademecum v WITH (NOLOCK)
JOIN @m m ON m.Codigo = LTRIM(RTRIM(v.CodigoMedicinaSaludsa))
LEFT JOIN Saludsa.CreditoFarmacia.CFPrestador p WITH (NOLOCK) ON p.NumeroConvenio = v.NumeroConvenio AND p.CodigoMedicinaPrestador = v.CodigoMedicinaPrestador
LEFT JOIN cad c ON c.NumeroConvenio = v.NumeroConvenio
WHERE v.Activo = 1
ORDER BY v.CodigoMedicinaSaludsa, 2, v.CodigoMedicinaPrestador;
