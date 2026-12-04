/* Copia de la consulta de la herramienta «buscar_medicina» del chat del cliente (Req046r), validada contra producción. Si cambia allá, se vuelve a copiar. */
WITH ent AS (
  /* El nombre como lo escribe el afiliado: 'Allegra 120 mg', 'Losartan 50mg x 30 tabletas', 'Eutirox 100'. */
  SELECT t = N' ' + LOWER(TRANSLATE(CAST(ISNULL(@nombre, N'') AS nvarchar(400)) COLLATE SQL_Latin1_General_CP1_CI_AI, N',.;:()/-_%[]"+*', N'               ')) + N' '
),
pal AS (
  SELECT DISTINCT w = LTRIM(RTRIM(value)) FROM ent CROSS APPLY STRING_SPLIT(ent.t, N' ') WHERE LEN(LTRIM(RTRIM(value))) > 0
),
/* Se separa el nombre de la dosis y de la forma: la dosis solo ordena, la forma y las unidades no cuentan. */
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
/* Las grafias de afuera se igualan a las del catalogo: Glucophage y Glucofage, Euthyrox y Eutirox. */
nombres AS (SELECT w = REPLACE(REPLACE(REPLACE(w, N'ph', N'f'), N'th', N't'), N'y', N'i') FROM clas WHERE Tipo = 'nombre'),
dosis AS (SELECT DISTINCT Num FROM clas WHERE Tipo = 'dosis' AND LEN(Num) > 0),
total AS (SELECT n = COUNT(*) FROM nombres),
cand AS (
  SELECT m.CodigoMedicinaSaludsa, m.Descripcion, m.PrincipioActivo, m.TipoProducto, m.TipoTratamiento, m.EsContinuo, m.Activo,
         m.CodigoBeneficio, m.CodigoBeneficioNuevosPlanes, m.AplicaIva,
         /* Cada palabra tiene que estar al principio de una palabra del catalogo: omeprazol no es esomeprazol. */
         Coinciden = (SELECT COUNT(*) FROM nombres x WHERE nm.D LIKE N'%[^a-z0-9]' + x.w + N'%' OR nm.P LIKE N'%[^a-z0-9]' + x.w + N'%'),
         /* 2 = la cifra va con su unidad (50MG, 1 GR, 5/10), 1 = la cifra aparece suelta (puede ser la cantidad de la caja). */
         DosisCoincide = CASE WHEN EXISTS (SELECT 1 FROM dosis d WHERE nm.D LIKE N'%[^0-9.]' + d.Num + N'[mgu%/]%' OR nm.D LIKE N'%[^0-9.]' + d.Num + N' [mgu]%') THEN 2
                              WHEN EXISTS (SELECT 1 FROM dosis d WHERE nm.D LIKE N'%[^0-9.]' + d.Num + N'[^0-9]%') THEN 1 ELSE 0 END
  FROM Saludsa.CreditoFarmacia.CFMedicina m WITH (NOLOCK)
  CROSS APPLY (SELECT D = N' ' + REPLACE(REPLACE(REPLACE(ISNULL(m.Descripcion, '') COLLATE SQL_Latin1_General_CP1_CI_AI, N'ph', N'f'), N'th', N't'), N'y', N'i') + N' ',
                      P = N' ' + REPLACE(REPLACE(REPLACE(ISNULL(m.PrincipioActivo, '') COLLATE SQL_Latin1_General_CP1_CI_AI, N'ph', N'f'), N'th', N't'), N'y', N'i') + N' ') nm
  WHERE (@principioActivo IS NULL OR LEN(@principioActivo) = 0
         OR m.PrincipioActivo COLLATE SQL_Latin1_General_CP1_CI_AI LIKE (N'%' + CAST(@principioActivo AS nvarchar(400)) + N'%') COLLATE SQL_Latin1_General_CP1_CI_AI)
    AND (@codigoSaludsa IS NULL OR LEN(@codigoSaludsa) = 0 OR m.CodigoMedicinaSaludsa = LTRIM(RTRIM(@codigoSaludsa)))
    AND (@tipoProducto IS NULL OR LEN(@tipoProducto) = 0 OR m.TipoProducto = @tipoProducto)
),
/* Las que tienen MAS palabras del nombre. Si ninguna las tiene todas, quedan las mejores y se marca como parcial. */
filtro AS (SELECT c.*, MaxC = MAX(c.Coinciden) OVER () FROM cand c),
/* Y si dio la dosis y alguna la tiene, solo esas: quien pregunta por Losartan 50 no quiere las de 100. */
filtro2 AS (SELECT f.*, MaxD = MAX(f.DosisCoincide) OVER () FROM filtro f WHERE f.Coinciden = f.MaxC),
elegidas AS (
  SELECT TOP 15 f.*, t.n AS TotalPalabras
  FROM filtro2 f CROSS JOIN total t
  WHERE ((t.n = 0 AND (LEN(ISNULL(@principioActivo, '')) > 0 OR LEN(ISNULL(@codigoSaludsa, '')) > 0)) OR (t.n > 0 AND f.Coinciden > 0))
    AND f.DosisCoincide = f.MaxD
  ORDER BY f.Activo DESC, CASE WHEN f.TipoProducto = 'GENERICO' THEN 0 ELSE 1 END, f.PrincipioActivo, f.Descripcion
)
SELECT TOP 15
  CodigoSaludsa = e.CodigoMedicinaSaludsa,
  Medicina = LEFT(e.Descripcion, 80),
  PrincipioActivo = LEFT(e.PrincipioActivo, 80),
  /* Justo lo que mas preguntan: generico o de marca. */
  GenericoOComercial = e.TipoProducto,
  e.TipoTratamiento,
  Continuo = CASE WHEN e.EsContinuo = 1 THEN 'tratamiento continuo' END,
  EstaEnElCatalogo = CASE WHEN e.Activo = 1 THEN 'SI consta en el catalogo de Saludsa' ELSE 'consta pero esta dada de baja' END,
  BeneficioDelPlan = e.CodigoBeneficio,
  BeneficioPlanesNuevos = e.CodigoBeneficioNuevosPlanes,
  /* Lo que se pasa tal cual a porcentaje_por_beneficio: ella elige el que corresponde al plan. */
  BeneficiosParaElPorcentaje = ISNULL(e.CodigoBeneficio, '') + ',' + ISNULL(e.CodigoBeneficioNuevosPlanes, ''),
  Iva = CASE WHEN e.AplicaIva = 1 THEN 'con IVA' ELSE 'sin IVA' END,
  /* En cuantas farmacias con convenio se puede pedir por credito. 0 = existe pero ninguna la despacha por credito. */
  FarmaciasConCredito = (SELECT COUNT(DISTINCT v.NumeroConvenio) FROM Saludsa.CreditoFarmacia.CFMedicinaPrestadorVademecum v WITH (NOLOCK)
                         WHERE v.CodigoMedicinaSaludsa = e.CodigoMedicinaSaludsa AND v.Activo = 1),
  /* Si es de marca: cuantos genericos activos hay del mismo principio activo. Para buscarlos: principioActivo + tipoProducto GENERICO. */
  GenericosMismoPrincipio = CASE WHEN e.TipoProducto = 'MARCA' THEN
      (SELECT COUNT(*) FROM Saludsa.CreditoFarmacia.CFMedicina g WITH (NOLOCK)
       WHERE g.TipoProducto = 'GENERICO' AND g.Activo = 1 AND g.PrincipioActivo = e.PrincipioActivo) END,
  ComoCoincide = CASE WHEN e.TotalPalabras = 0 THEN 'por principio activo o codigo'
                      WHEN e.Coinciden < e.TotalPalabras THEN 'PARCIAL: no aparece todo el nombre que se busco, confirmale cual es'
                      WHEN NOT EXISTS (SELECT 1 FROM dosis) THEN 'por el nombre'
                      WHEN e.DosisCoincide = 2 THEN 'por el nombre y la dosis'
                      WHEN e.DosisCoincide = 1 THEN 'por el nombre, la cifra aparece pero puede no ser la dosis: confirmala'
                      ELSE 'por el nombre, pero con OTRA dosis o presentacion' END
FROM elegidas e
ORDER BY e.Activo DESC, CASE WHEN e.TipoProducto = 'GENERICO' THEN 0 ELSE 1 END, e.PrincipioActivo, e.Descripcion