/* Las opciones de los combos del VADEMÉCUM de la consola del asesor (3-dic-2026), leídas una vez cada 12 horas. Una fila por
   opción: Campo, Valor, Nombre, Detalle y Orden (cuántas medicinas: las más comunes primero). Solo lectura.
     principio   CFMedicina.PrincipioActivo de las medicinas vigentes (1.447)
     farmacia    la cadena (NumeroConvenio, nombre de CFPrestador) y cuántas medicinas despacha por crédito (11) */
WITH farm AS (SELECT NumeroConvenio, Nombre = MAX(LTRIM(RTRIM(Nombre))) FROM Saludsa.CreditoFarmacia.CFPrestador WITH (NOLOCK) GROUP BY NumeroConvenio)
SELECT Campo = 'principio', Valor = m.p,
       Nombre = REPLACE(REPLACE(CASE WHEN LEFT(m.p, 1) = ';' THEN STUFF(m.p, 1, 1, '') ELSE m.p END, ';', ' + '), '  ', ' '),
       Detalle = CONVERT(varchar(8), COUNT(*)) + CASE WHEN COUNT(*) = 1 THEN ' medicina' ELSE ' medicinas' END
                 + CASE WHEN SUM(m.Gen) > 0 THEN ' · ' + CONVERT(varchar(8), SUM(m.Gen)) + CASE WHEN SUM(m.Gen) = 1 THEN ' genérica' ELSE ' genéricas' END ELSE '' END,
       Orden = COUNT(*)
FROM (SELECT p = LTRIM(RTRIM(PrincipioActivo)), Gen = CASE WHEN TipoProducto = 'GENERICO' THEN 1 ELSE 0 END
      FROM Saludsa.CreditoFarmacia.CFMedicina WITH (NOLOCK)
      WHERE Activo = 1 AND LEN(LTRIM(RTRIM(ISNULL(PrincipioActivo, '')))) > 1 AND LTRIM(RTRIM(PrincipioActivo)) <> 'N/A') m
GROUP BY m.p
UNION ALL
/* Por cadena: Sana Sana tiene dos convenios y va como uno (el valor lleva los dos, separados por coma). */
SELECT 'farmacia',
       Valor = STUFF((SELECT ',' + CONVERT(varchar(12), f2.NumeroConvenio) FROM farm f2 WHERE f2.Nombre = f.Nombre FOR XML PATH('')), 1, 1, ''),
       f.Nombre, CONVERT(varchar(8), COUNT(DISTINCT v.CodigoMedicinaSaludsa)) + ' medicinas por crédito', COUNT(DISTINCT v.CodigoMedicinaSaludsa)
FROM Saludsa.CreditoFarmacia.CFMedicinaPrestadorVademecum v WITH (NOLOCK)
JOIN farm f ON f.NumeroConvenio = v.NumeroConvenio
WHERE v.Activo = 1
GROUP BY f.Nombre;
