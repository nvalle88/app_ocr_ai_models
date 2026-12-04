/* Tarifario de ATENCIÓN AL CLIENTE (3-dic-2026). Nace de «tarifario_prestador» (la herramienta del chat del cliente) pero es
   propia de la consola del asesor: no se corta a 20.000 caracteres, se pagina EN la base y filtra por todo lo que trae el
   tarifario. Parámetros (todos texto; vacío = sin filtro):
     @prestacion       palabras de la prestación (cada una por sus 5 primeras letras, sin tildes)
     @servicios        tipos de servicio, separados por coma (lc,ed,rm…: Tarifario.TipoServicio)
     @ciudades         ciudades separadas por «|» (alias: uio, gye, pichincha…)
     @convenios        prestadores (NumeroConvenio) separados por coma
     @tarifas          tipos de tarifa separados por coma (tpa, n3a, starth…: Tarifario.TipoTarifario)
     @cobertura        «Ambulatorio» u «Hospitalario» (la del tipo de tarifa)
     @red              «red» (solo en su red) o «fuera»
     @enConvenio       «si» (solo convenio vigente) o «no»
     @precioMin, @precioMax, @conPrecio («1» = solo con precio vigente)
     @orden            «barato» (por defecto: su red primero y de más barato a más caro), «caro» o «prestador»
     @porPrestador     cuántos precios por prestador (por defecto 4; con prestadores elegidos, todos)
     @pagina, @tam     la página (desde 1) y su tamaño (hasta 50)
     @codigoProducto, @codigoPlan, @versionPlan   el plan del contrato, para saber qué es «su red»
   Devuelve una fila por precio, con Total (todas las filas que cumplen) para paginar. Solo lectura. */
WITH par AS (
    SELECT
        Producto = LTRIM(RTRIM(ISNULL(@codigoProducto, ''))),
        CodPlan = LTRIM(RTRIM(ISNULL(@codigoPlan, ''))),
        Version = TRY_CAST(@versionPlan AS int),
        Cobertura = LTRIM(RTRIM(ISNULL(@cobertura, ''))),
        Red = LOWER(LTRIM(RTRIM(ISNULL(@red, '')))),
        EnConv = LOWER(LTRIM(RTRIM(ISNULL(@enConvenio, '')))),
        PMin = TRY_CAST(REPLACE(@precioMin, ',', '.') AS decimal(18, 2)),
        PMax = TRY_CAST(REPLACE(@precioMax, ',', '.') AS decimal(18, 2)),
        ConPrecio = CASE WHEN @conPrecio = '1' THEN 1 ELSE 0 END,
        Orden = LOWER(ISNULL(@orden, '')),
        Pagina = CASE WHEN TRY_CAST(@pagina AS int) > 0 THEN TRY_CAST(@pagina AS int) ELSE 1 END,
        Tam = CASE WHEN TRY_CAST(@tam AS int) BETWEEN 5 AND 50 THEN TRY_CAST(@tam AS int) ELSE 20 END
),
ciu AS (
    SELECT DISTINCT Ciudad = CASE WHEN v IN ('uio', 'pichincha') THEN 'Quito' WHEN v IN ('gye', 'guayas') THEN 'Guayaquil'
                                  WHEN v = 'azuay' THEN 'Cuenca' WHEN v LIKE '%sto%domingo%' OR v LIKE '%tsachil%' THEN 'Santo Domingo'
                                  ELSE x END
    FROM (SELECT x = LTRIM(RTRIM(value)), v = LOWER(LTRIM(RTRIM(value))) FROM STRING_SPLIT(ISNULL(@ciudades, ''), '|')) s
    WHERE LEN(x) > 0
),
srv AS (SELECT DISTINCT s = LTRIM(RTRIM(value)) FROM STRING_SPLIT(ISNULL(@servicios, ''), ',') WHERE LEN(LTRIM(RTRIM(value))) > 0),
tar AS (SELECT DISTINCT t = LTRIM(RTRIM(value)) FROM STRING_SPLIT(ISNULL(@tarifas, ''), ',') WHERE LEN(LTRIM(RTRIM(value))) > 0),
lista AS (
    SELECT DISTINCT Convenio = TRY_CAST(LTRIM(RTRIM(value)) AS int)
    FROM STRING_SPLIT(ISNULL(@convenios, ''), ',')
    WHERE TRY_CAST(LTRIM(RTRIM(value)) AS int) > 0
),
pal AS (
    SELECT DISTINCT p = LEFT(LOWER(LTRIM(RTRIM(value))), 5)
    FROM STRING_SPLIT(REPLACE(REPLACE(REPLACE(ISNULL(@prestacion, ''), ',', ' '), '.', ' '), '-', ' '), ' ')
    WHERE LEN(LTRIM(RTRIM(value))) >= 4
      AND LOWER(LTRIM(RTRIM(value))) COLLATE Latin1_General_CI_AI NOT IN
          ('ecografia', 'ecografias', 'rayos', 'resonancia', 'magnetica', 'tomografia', 'examen', 'examenes',
           'laboratorio', 'prueba', 'pruebas', 'para', 'sobre', 'precio', 'cuanto', 'cuesta', 'hacer', 'hacerme')
),
/* Lo de Salud (nombre, convenio, ciudad, red) por el servidor enlazado, con consultas fijas que corren enteras del otro lado. */
enConvenio AS (
    SELECT * FROM OPENQUERY(PROGRESS_115, 'SELECT c.NumeroConvenio, c.NombrePrestador, c.TelefConsultorio1, c.TelefConsultorio2, c.DireccionConsultorio1, CiudadRegistro = LTRIM(RTRIM(cd.NombreCiudad)) FROM Salud.dbo.Co03Convenio c WITH (NOLOCK) LEFT JOIN Salud.dbo.Tg04Ciudades cd WITH (NOLOCK) ON cd.CodigoCiudad = c.CodigoCiudad WHERE c.EstadoConvenio = 1')
),
redesPlan AS (
    SELECT r.CodigoRed
    FROM OPENQUERY(PROGRESS_115, 'SELECT DISTINCT p.CodigoProducto, p.CodigoPlan, p.VersionPlan, g.CodigoRed FROM Salud.dbo.Pr02Planes p WITH (NOLOCK) JOIN Salud.dbo.Co21PlanRed pr WITH (NOLOCK) ON pr.CodigoSuperPlan = p.CodigoSuperPlan JOIN Salud.dbo.Co20GrupoRedes g WITH (NOLOCK) ON g.CodigoAgrupacion = pr.CodigoAgrupacion') r
    CROSS JOIN par
    WHERE r.CodigoProducto = par.Producto AND LTRIM(RTRIM(r.CodigoPlan)) = par.CodPlan AND r.VersionPlan = par.Version
),
miembrosRed AS (
    SELECT * FROM OPENQUERY(PROGRESS_115, 'SELECT DISTINCT d.CodigoRed, d.NumeroConvenio, c.EstadoConvenio, c.NombrePrestador, c.TelefConsultorio1, c.TelefConsultorio2, c.DireccionConsultorio1, CiudadRegistro = LTRIM(RTRIM(cd.NombreCiudad)) FROM Salud.dbo.Co19DetalleRed d WITH (NOLOCK) JOIN Salud.dbo.Co03Convenio c WITH (NOLOCK) ON c.NumeroConvenio = d.NumeroConvenio LEFT JOIN Salud.dbo.Tg04Ciudades cd WITH (NOLOCK) ON cd.CodigoCiudad = c.CodigoCiudad WHERE d.EstadoRed = 1 AND d.FechaInicio <= GETDATE() AND (d.FechaFin IS NULL OR d.FechaFin >= CAST(GETDATE() AS date)) AND c.EstadoConvenio <> 39')
),
sucursales AS (
    SELECT * FROM OPENQUERY(PROGRESS_115, 'SELECT s.NumeroConvenio, Ciudad = LTRIM(RTRIM(cd.NombreCiudad)), Direccion = MIN(s.Direccion), Telefono = MIN(s.Telefono1) FROM Salud.dbo.Co13SucursalesConvenio s WITH (NOLOCK) JOIN Salud.dbo.Tg04Ciudades cd WITH (NOLOCK) ON cd.CodigoCiudad = s.CodigoCiudad WHERE s.EsActivo = 1 GROUP BY s.NumeroConvenio, cd.NombreCiudad')
),
planConRed AS (SELECT Tiene = CASE WHEN EXISTS (SELECT 1 FROM redesPlan) THEN 1 ELSE 0 END),
deSuRed AS (
    SELECT DISTINCT m.NumeroConvenio, m.EstadoConvenio, m.NombrePrestador, m.TelefConsultorio1, m.TelefConsultorio2, m.DireccionConsultorio1, m.CiudadRegistro
    FROM miembrosRed m JOIN redesPlan r ON r.CodigoRed = m.CodigoRed
),
conv AS (
    SELECT u.NumeroConvenio, NombrePrestador = MAX(u.NombrePrestador), EstadoConvenio = MAX(u.EstadoConvenio),
           TelefConsultorio1 = MAX(u.TelefConsultorio1), TelefConsultorio2 = MAX(u.TelefConsultorio2),
           DireccionConsultorio1 = MAX(u.DireccionConsultorio1), CiudadRegistro = MAX(u.CiudadRegistro), EsRed = MAX(u.EsRed)
    FROM (SELECT NumeroConvenio, EstadoConvenio = 1, NombrePrestador, TelefConsultorio1, TelefConsultorio2, DireccionConsultorio1, CiudadRegistro, EsRed = 0 FROM enConvenio
          UNION ALL
          SELECT NumeroConvenio, EstadoConvenio, NombrePrestador, TelefConsultorio1, TelefConsultorio2, DireccionConsultorio1, CiudadRegistro, EsRed = 1 FROM deSuRed) u
    GROUP BY u.NumeroConvenio
),
/* Con ciudades: el prestador registrado en una de ellas, o con sucursal activa en una de ellas (y su dirección allí). */
sucCiudad AS (
    SELECT s.NumeroConvenio, Ciudad = MIN(s.Ciudad), Direccion = MIN(s.Direccion), Telefono = MIN(s.Telefono)
    FROM sucursales s JOIN ciu c ON s.Ciudad LIKE c.Ciudad + '%'
    WHERE s.Ciudad NOT LIKE '%-NY'
    GROUP BY s.NumeroConvenio
),
convCiudad AS (
    SELECT v.*,
           RegistroEnCiudad = CASE WHEN EXISTS (SELECT 1 FROM ciu c WHERE v.CiudadRegistro LIKE c.Ciudad + '%') AND v.CiudadRegistro NOT LIKE '%-NY' THEN 1 ELSE 0 END,
           SucCiudad = sc.Ciudad, SucDireccion = sc.Direccion, SucTelefono = sc.Telefono
    FROM conv v
    LEFT JOIN sucCiudad sc ON sc.NumeroConvenio = v.NumeroConvenio
    WHERE NOT EXISTS (SELECT 1 FROM ciu)
       OR (EXISTS (SELECT 1 FROM ciu c WHERE v.CiudadRegistro LIKE c.Ciudad + '%') AND v.CiudadRegistro NOT LIKE '%-NY')
       OR sc.NumeroConvenio IS NOT NULL
),
/* El precio vigente de cada prestación: el más bajo de los tipos de tarifa pedidos (o de todos), con el nombre de su tarifa. */
precio AS (
    SELECT tt.IdPrestacionPrestador, tt.Valor, tt.IdentTipoTarifario, tt.FechaFin, TarifaNombre = tp.Nombre, Cobertura = tc.Nombre,
           r = ROW_NUMBER() OVER (PARTITION BY tt.IdPrestacionPrestador ORDER BY tt.Valor)
    FROM Tarifario.Tarifario tt WITH (NOLOCK)
    LEFT JOIN Tarifario.TipoTarifario tp WITH (NOLOCK) ON tp.IdentTipoTarifario = tt.IdentTipoTarifario
    LEFT JOIN Tarifario.TipoCobertura tc WITH (NOLOCK) ON tc.IdTipoCobertura = tp.IdTipoCobertura
    CROSS JOIN par
    WHERE ISNULL(tt.Estado, 1) = 1 AND tt.Valor >= 0.15
      AND (tt.FechaInicio IS NULL OR tt.FechaInicio <= GETDATE())
      AND (tt.FechaFin IS NULL OR tt.FechaFin >= CAST(GETDATE() AS date))
      AND (NOT EXISTS (SELECT 1 FROM tar) OR tt.IdentTipoTarifario IN (SELECT t FROM tar))
      AND (LEN(par.Cobertura) = 0 OR tc.Nombre = par.Cobertura)
),
cand AS (
    SELECT t.IdPrestacionPrestador, t.NumeroConvenio, t.IdentServicio, t.NombrePrestacionS, t.PrecioPreferencialPrestacion, t.ObservacionPrestacion,
           pr.Valor, pr.IdentTipoTarifario, pr.TarifaNombre, pr.Cobertura, pr.FechaFin,
           v.NombrePrestador, v.EstadoConvenio, v.EsRed, v.RegistroEnCiudad, v.SucCiudad, v.SucDireccion, v.SucTelefono,
           v.TelefConsultorio1, v.TelefConsultorio2, v.DireccionConsultorio1, v.CiudadRegistro
    FROM Tarifario.PrestacionPrestador t WITH (NOLOCK)
    JOIN convCiudad v ON v.NumeroConvenio = t.NumeroConvenio
    JOIN Tarifario.PrestadorTarifario pt WITH (NOLOCK) ON pt.NumeroConvenio = t.NumeroConvenio AND ISNULL(pt.Estado, 1) = 1
    LEFT JOIN precio pr ON pr.IdPrestacionPrestador = t.IdPrestacionPrestador AND pr.r = 1
    CROSS JOIN par
    CROSS JOIN planConRed pc
    WHERE ISNULL(t.Estado, 1) = 1
      AND NULLIF(LTRIM(RTRIM(t.NombrePrestacionS)), '') IS NOT NULL
      AND t.NombrePrestacionS NOT LIKE '%no homologada%'
      AND t.NombrePrestacionS NOT LIKE 'DUPLICADO%'
      AND (NOT EXISTS (SELECT 1 FROM srv) OR t.IdentServicio IN (SELECT s FROM srv))
      AND NOT EXISTS (SELECT 1 FROM pal
                      WHERE (t.NombrePrestacionS + ' ' + ISNULL(t.NombrePrestacionP, '')) COLLATE Latin1_General_CI_AI NOT LIKE '%' + pal.p + '%')
      AND (NOT EXISTS (SELECT 1 FROM lista) OR t.NumeroConvenio IN (SELECT Convenio FROM lista))
      /* Con un filtro de tarifa, de cobertura, de precio o «solo con precio», lo que no tiene ese precio no va. */
      AND (pr.Valor IS NOT NULL OR (par.ConPrecio = 0 AND NOT EXISTS (SELECT 1 FROM tar) AND LEN(par.Cobertura) = 0 AND par.PMin IS NULL AND par.PMax IS NULL))
      AND (par.PMin IS NULL OR pr.Valor >= par.PMin)
      AND (par.PMax IS NULL OR pr.Valor <= par.PMax)
      AND (par.Red = '' OR pc.Tiene = 0 OR (par.Red = 'red' AND v.EsRed = 1) OR (par.Red = 'fuera' AND v.EsRed = 0))
      AND (par.EnConv = '' OR (par.EnConv = 'si' AND v.EstadoConvenio = 1) OR (par.EnConv = 'no' AND v.EstadoConvenio <> 1))
),
orden AS (
    SELECT k.*,
           n = ROW_NUMBER() OVER (PARTITION BY k.NumeroConvenio ORDER BY CASE WHEN k.Valor IS NULL THEN 1 ELSE 0 END, k.Valor, k.NombrePrestacionS, k.IdPrestacionPrestador)
    FROM cand k
),
puesto AS (
    SELECT o.*, Total = COUNT(*) OVER (),
           pos = ROW_NUMBER() OVER (ORDER BY
                CASE WHEN par.Orden = 'prestador' THEN o.NombrePrestador END,
                CASE WHEN par.Orden IN ('', 'barato') AND o.EsRed = 1 THEN 0 ELSE 1 END,
                CASE WHEN o.Valor IS NULL THEN 1 ELSE 0 END,
                CASE WHEN par.Orden = 'caro' THEN -o.Valor ELSE o.Valor END,
                o.NombrePrestador, o.NumeroConvenio, o.NombrePrestacionS, o.IdPrestacionPrestador)
    FROM orden o
    CROSS JOIN par
    WHERE o.n <= CASE WHEN EXISTS (SELECT 1 FROM lista) OR LOWER(ISNULL(@porPrestador, '')) = 'todos' THEN 500
                      WHEN TRY_CAST(@porPrestador AS int) BETWEEN 1 AND 50 THEN TRY_CAST(@porPrestador AS int) ELSE 4 END
      AND (EXISTS (SELECT 1 FROM srv) OR LEN(ISNULL(@prestacion, '')) > 0 OR EXISTS (SELECT 1 FROM lista))
)
SELECT o.Total,
    o.NumeroConvenio,
    Prestador = LEFT(LTRIM(RTRIM(o.NombrePrestador)), 60),
    Convenio = CASE o.EstadoConvenio WHEN 1 THEN 'EN CONVENIO' WHEN 2 THEN 'CONVENIO ANULADO' ELSE 'SIN CONVENIO' END,
    SuRed = CASE WHEN pc.Tiene = 0 THEN NULL WHEN o.EsRed = 1 THEN 'EN SU RED' ELSE 'FUERA DE SU RED' END,
    Ciudad = CASE WHEN NOT EXISTS (SELECT 1 FROM ciu) OR o.RegistroEnCiudad = 1 THEN o.CiudadRegistro ELSE o.SucCiudad + ' (sucursal)' END,
    Direccion = LEFT(CASE WHEN NOT EXISTS (SELECT 1 FROM ciu) OR o.RegistroEnCiudad = 1 THEN NULLIF(LTRIM(RTRIM(o.DireccionConsultorio1)), '')
                          ELSE NULLIF(LTRIM(RTRIM(o.SucDireccion)), '') END, 100),
    Telefono = COALESCE(
        CASE WHEN EXISTS (SELECT 1 FROM ciu) AND o.RegistroEnCiudad = 0 AND LEN(LTRIM(RTRIM(ISNULL(o.SucTelefono, '')))) >= 7 THEN LTRIM(RTRIM(o.SucTelefono)) END,
        CASE WHEN LEN(LTRIM(RTRIM(ISNULL(o.TelefConsultorio1, '')))) >= 7
                  AND LEN(REPLACE(LTRIM(RTRIM(o.TelefConsultorio1)), LEFT(LTRIM(RTRIM(o.TelefConsultorio1)), 1), '')) > 0
             THEN LTRIM(RTRIM(o.TelefConsultorio1)) END,
        CASE WHEN LEN(LTRIM(RTRIM(ISNULL(o.TelefConsultorio2, '')))) >= 7
                  AND LEN(REPLACE(LTRIM(RTRIM(o.TelefConsultorio2)), LEFT(LTRIM(RTRIM(o.TelefConsultorio2)), 1), '')) > 0
             THEN LTRIM(RTRIM(o.TelefConsultorio2)) END),
    Servicio = ts.Nombre,
    Prestacion = LEFT(o.NombrePrestacionS, 100),
    PrecioVigente = o.Valor,
    TipoTarifa = o.IdentTipoTarifario,
    Tarifa = o.TarifaNombre,
    Cobertura = o.Cobertura,
    VigenteHasta = CONVERT(varchar(10), o.FechaFin, 120),
    Nota = NULLIF(LTRIM(
             CASE WHEN o.Valor IS NULL THEN 'sin precio vigente cargado. ' ELSE '' END
           + CASE WHEN o.PrecioPreferencialPrestacion = 1 THEN 'precio preferencial. ' ELSE '' END
           + ISNULL(LEFT(NULLIF(LTRIM(RTRIM(o.ObservacionPrestacion)), ''), 80), '')), '')
FROM puesto o
CROSS JOIN par p
CROSS JOIN planConRed pc
LEFT JOIN Tarifario.TipoServicio ts WITH (NOLOCK) ON ts.IdentServicio = o.IdentServicio
WHERE o.pos > (p.Pagina - 1) * p.Tam AND o.pos <= p.Pagina * p.Tam
ORDER BY o.pos
