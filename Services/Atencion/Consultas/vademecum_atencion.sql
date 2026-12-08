/* El VADEMÉCUM de ATENCIÓN AL CLIENTE (3-dic-2026). Nace de «buscar_medicina» (la herramienta del chat: misma manera de reconocer
   el nombre como lo dice el cliente —sin forma ni unidades, la dosis solo ordena, Glucophage = Glucofage—) pero es propia de la
   consola: filtra por todo lo que trae el catálogo y pagina EN la base. Parámetros (todos texto; vacío = sin filtro):
     @nombre        el nombre como lo dice el cliente («Losartán 50 mg», «Eutirox 100»)
     @principios    principios activos exactos (CFMedicina.PrincipioActivo) separados por «|»
     @farmacias     cadenas (NumeroConvenio) separadas por coma: solo las que esa farmacia despacha por crédito
     @tipo          «GENERICO» o «MARCA»
     @tratamiento   «AGUDO», «CRÓNICO» o «MIXTO» (CFMedicina.TipoTratamiento)
     @continuo      «1» = solo las de tratamiento continuo
     @conCredito    «1» = solo las que alguna farmacia despacha por crédito
     @inactivas     «1» = incluir las dadas de baja (por defecto, solo las del catálogo vigente)
     @pagina, @tam  la página (desde 1) y su tamaño (5 a 50)
   Devuelve una fila por medicina, con Total para paginar. Solo lectura. */
WITH par AS (
  SELECT Tipo = UPPER(LTRIM(RTRIM(ISNULL(@tipo, '')))),
         Trat = UPPER(LTRIM(RTRIM(ISNULL(@tratamiento, '')))) COLLATE SQL_Latin1_General_CP1_CI_AI,
         Continuo = CASE WHEN @continuo = '1' THEN 1 ELSE 0 END,
         ConCredito = CASE WHEN @conCredito = '1' THEN 1 ELSE 0 END,
         Inactivas = CASE WHEN @inactivas = '1' THEN 1 ELSE 0 END,
         Pagina = CASE WHEN TRY_CAST(@pagina AS int) > 0 THEN TRY_CAST(@pagina AS int) ELSE 1 END,
         Tam = CASE WHEN TRY_CAST(@tam AS int) BETWEEN 5 AND 50 THEN TRY_CAST(@tam AS int) ELSE 20 END
),
lPri AS (SELECT DISTINCT v = LTRIM(RTRIM(value)) FROM STRING_SPLIT(ISNULL(@principios, ''), '|') WHERE LEN(LTRIM(RTRIM(value))) > 0),
lFar AS (SELECT DISTINCT v = TRY_CAST(LTRIM(RTRIM(value)) AS int) FROM STRING_SPLIT(ISNULL(@farmacias, ''), ',') WHERE TRY_CAST(LTRIM(RTRIM(value)) AS int) > 0),
hay AS (SELECT Pri = CASE WHEN EXISTS (SELECT 1 FROM lPri) THEN 1 ELSE 0 END, Far = CASE WHEN EXISTS (SELECT 1 FROM lFar) THEN 1 ELSE 0 END),
ent AS (
  SELECT t = N' ' + LOWER(TRANSLATE(CAST(ISNULL(@nombre, N'') AS nvarchar(400)) COLLATE SQL_Latin1_General_CP1_CI_AI, N',.;:()/-_%[]"+*', N'               ')) + N' '
),
pal AS (SELECT DISTINCT w = LTRIM(RTRIM(value)) FROM ent CROSS APPLY STRING_SPLIT(ent.t, N' ') WHERE LEN(LTRIM(RTRIM(value))) > 0),
clas AS (
  SELECT w,
         Tipo = CASE WHEN w LIKE N'[0-9]%' THEN 'dosis'
                     WHEN w LIKE N'%[0-9]%' THEN 'ruido'
                     WHEN LEN(w) < 3 THEN 'ruido'
                     WHEN w IN (N'mg', N'mgs', N'mcg', N'ug', N'gr', N'grs', N'gramo', N'gramos', N'ml', N'cc', N'ui', N'mgr',
                                N'tab', N'tabs', N'tableta', N'tabletas', N'comp', N'com', N'comprimido', N'comprimidos', N'cap', N'caps', N'capsula', N'capsulas',
                                N'gragea', N'grageas', N'jarabe', N'jbe', N'susp', N'suspension', N'sol', N'solucion', N'gotas', N'got', N'crema', N'gel', N'unguento',
                                N'pomada', N'amp', N'ampolla', N'ampollas', N'inyectable', N'iny', N'sobre', N'sobres', N'sob', N'caja', N'cajas', N'frasco', N'fco',
                                N'spray', N'aerosol', N'inhalador', N'parche', N'parches', N'ovulos', N'blister', N'unidades', N'und', N'pastilla', N'pastillas',
                                N'del', N'las', N'los', N'con', N'para', N'por', N'una', N'unos', N'unas', N'medicina', N'medicamento', N'generico', N'generica',
                                N'marca', N'comercial', N'remedio', N'cada', N'dia', N'diaria') THEN 'ruido'
                     ELSE 'nombre' END,
         Num = CASE WHEN w LIKE N'[0-9]%' THEN LEFT(w, PATINDEX(N'%[^0-9.]%', w + N'x') - 1) END
  FROM pal
),
nombres AS (SELECT w = REPLACE(REPLACE(REPLACE(w, N'ph', N'f'), N'th', N't'), N'y', N'i') FROM clas WHERE Tipo = 'nombre'),
dosis AS (SELECT DISTINCT Num FROM clas WHERE Tipo = 'dosis' AND LEN(Num) > 0),
total AS (SELECT n = COUNT(*) FROM nombres),
/* Las cadenas de farmacia y sus nombres (CFPrestador): 11 hoy. */
farm AS (SELECT NumeroConvenio, Nombre = MAX(LTRIM(RTRIM(Nombre))) FROM Saludsa.CreditoFarmacia.CFPrestador WITH (NOLOCK) GROUP BY NumeroConvenio),
cand AS (
  SELECT m.CodigoMedicinaSaludsa, m.Descripcion, m.PrincipioActivo, m.TipoProducto, m.TipoTratamiento, m.EsContinuo, m.Activo,
         m.CodigoBeneficio, m.CodigoBeneficioNuevosPlanes, m.AplicaIva, m.CodigoProcedimiento,
         Coinciden = (SELECT COUNT(*) FROM nombres x WHERE nm.D LIKE N'%[^a-z0-9]' + x.w + N'%' OR nm.P LIKE N'%[^a-z0-9]' + x.w + N'%'),
         DosisCoincide = CASE WHEN EXISTS (SELECT 1 FROM dosis d WHERE nm.D LIKE N'%[^0-9.]' + d.Num + N'[mgu%/]%' OR nm.D LIKE N'%[^0-9.]' + d.Num + N' [mgu]%') THEN 2
                              WHEN EXISTS (SELECT 1 FROM dosis d WHERE nm.D LIKE N'%[^0-9.]' + d.Num + N'[^0-9]%') THEN 1 ELSE 0 END,
         /* Por cadena (Sana Sana tiene dos convenios: es una farmacia para el cliente). */
         Credito = (SELECT COUNT(DISTINCT fa.Nombre) FROM Saludsa.CreditoFarmacia.CFMedicinaPrestadorVademecum v WITH (NOLOCK)
                    JOIN farm fa ON fa.NumeroConvenio = v.NumeroConvenio
                    WHERE v.CodigoMedicinaSaludsa = m.CodigoMedicinaSaludsa AND v.Activo = 1)
  FROM Saludsa.CreditoFarmacia.CFMedicina m WITH (NOLOCK)
  CROSS JOIN par CROSS JOIN hay
  CROSS APPLY (SELECT D = N' ' + REPLACE(REPLACE(REPLACE(ISNULL(m.Descripcion, '') COLLATE SQL_Latin1_General_CP1_CI_AI, N'ph', N'f'), N'th', N't'), N'y', N'i') + N' ',
                      P = N' ' + REPLACE(REPLACE(REPLACE(ISNULL(m.PrincipioActivo, '') COLLATE SQL_Latin1_General_CP1_CI_AI, N'ph', N'f'), N'th', N't'), N'y', N'i') + N' ') nm
  WHERE (par.Inactivas = 1 OR m.Activo = 1)
    AND m.TipoProducto <> 'N/A'
    AND (hay.Pri = 0 OR LTRIM(RTRIM(m.PrincipioActivo)) IN (SELECT v FROM lPri))
    AND (par.Tipo = '' OR m.TipoProducto = par.Tipo)
    AND (par.Trat = '' OR m.TipoTratamiento COLLATE SQL_Latin1_General_CP1_CI_AI = par.Trat)
    AND (par.Continuo = 0 OR m.EsContinuo = 1)
    AND (hay.Far = 0 OR EXISTS (SELECT 1 FROM Saludsa.CreditoFarmacia.CFMedicinaPrestadorVademecum v2 WITH (NOLOCK)
                                WHERE v2.CodigoMedicinaSaludsa = m.CodigoMedicinaSaludsa AND v2.Activo = 1 AND v2.NumeroConvenio IN (SELECT v FROM lFar)))
),
/* Con nombre: las que tienen MÁS palabras de él (si ninguna las tiene todas, quedan las mejores: parcial) y, si dio la dosis y
   alguna la tiene, solo esas. Sin nombre: todas las que cumplen los filtros. */
filtro AS (SELECT c.*, MaxC = MAX(c.Coinciden) OVER () FROM cand c CROSS JOIN par WHERE par.ConCredito = 0 OR c.Credito > 0),
filtro2 AS (SELECT f.*, MaxD = MAX(f.DosisCoincide) OVER () FROM filtro f CROSS JOIN total t WHERE t.n = 0 OR (f.Coinciden = f.MaxC AND f.Coinciden > 0)),
orden AS (
  SELECT f.*, t.n AS TotalPalabras, Total = COUNT(*) OVER (),
         pos = ROW_NUMBER() OVER (ORDER BY f.Activo DESC, CASE WHEN f.TipoProducto = 'GENERICO' THEN 0 ELSE 1 END, f.PrincipioActivo, f.Descripcion)
  FROM filtro2 f CROSS JOIN total t
  WHERE t.n = 0 OR NOT EXISTS (SELECT 1 FROM dosis) OR f.DosisCoincide = f.MaxD
)
SELECT
  e.Total,
  CodigoSaludsa = e.CodigoMedicinaSaludsa,
  Medicina = LEFT(e.Descripcion, 100),
  PrincipioActivo = LEFT(REPLACE(CASE WHEN LEFT(LTRIM(e.PrincipioActivo), 1) = ';' THEN STUFF(LTRIM(RTRIM(e.PrincipioActivo)), 1, 1, '') ELSE LTRIM(RTRIM(e.PrincipioActivo)) END, ';', ' + '), 100),
  PrincipioValor = LTRIM(RTRIM(e.PrincipioActivo)),
  GenericoOComercial = e.TipoProducto,
  e.TipoTratamiento,
  Continuo = CASE WHEN e.EsContinuo = 1 THEN 1 ELSE 0 END,
  e.Activo,
  /* El procedimiento de la medicina en Lr05: con él se buscan sus correlaciones (Lr46, ProcesoAI). */
  e.CodigoProcedimiento,
  BeneficiosParaElPorcentaje = ISNULL(e.CodigoBeneficio, '') + ',' + ISNULL(e.CodigoBeneficioNuevosPlanes, ''),
  Iva = CASE WHEN e.AplicaIva = 1 THEN 'con IVA' ELSE 'sin IVA' END,
  FarmaciasConCredito = e.Credito,
  Farmacias = STUFF((SELECT DISTINCT ', ' + fa.Nombre FROM Saludsa.CreditoFarmacia.CFMedicinaPrestadorVademecum v WITH (NOLOCK)
                     JOIN farm fa ON fa.NumeroConvenio = v.NumeroConvenio
                     WHERE v.CodigoMedicinaSaludsa = e.CodigoMedicinaSaludsa AND v.Activo = 1 FOR XML PATH('')), 1, 2, ''),
  GenericosMismoPrincipio = CASE WHEN e.TipoProducto = 'MARCA' THEN
      (SELECT COUNT(*) FROM Saludsa.CreditoFarmacia.CFMedicina g WITH (NOLOCK)
       WHERE g.TipoProducto = 'GENERICO' AND g.Activo = 1 AND LTRIM(RTRIM(g.PrincipioActivo)) = LTRIM(RTRIM(e.PrincipioActivo))) END,
  ComoCoincide = CASE WHEN e.TotalPalabras = 0 THEN NULL
                      WHEN e.Coinciden < e.TotalPalabras THEN 'PARCIAL: no aparece todo el nombre que se buscó, confírmale cuál es'
                      WHEN NOT EXISTS (SELECT 1 FROM dosis) THEN NULL
                      WHEN e.DosisCoincide = 2 THEN 'por el nombre y la dosis'
                      WHEN e.DosisCoincide = 1 THEN 'la cifra aparece, pero puede no ser la dosis: confírmala'
                      ELSE 'con OTRA dosis o presentación' END
FROM orden e CROSS JOIN par p
WHERE e.pos > (p.Pagina - 1) * p.Tam AND e.pos <= p.Pagina * p.Tam
ORDER BY e.pos;
