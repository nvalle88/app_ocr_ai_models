/* Copia de la consulta de la herramienta «tarifario_prestador» del chat del cliente (Req046r), validada contra producción. Si cambia allá, se vuelve a copiar. */
WITH par AS (
    SELECT
        Ciudad = CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(@ciudad, '')))) IN ('uio', 'pichincha') THEN 'Quito'
                      WHEN LOWER(LTRIM(RTRIM(ISNULL(@ciudad, '')))) IN ('gye', 'guayas') THEN 'Guayaquil'
                      WHEN LOWER(LTRIM(RTRIM(ISNULL(@ciudad, '')))) IN ('azuay') THEN 'Cuenca'
                      WHEN LOWER(ISNULL(@ciudad, '')) LIKE '%sto%domingo%' OR LOWER(ISNULL(@ciudad, '')) LIKE '%tsachil%' THEN 'Santo Domingo'
                      ELSE LTRIM(RTRIM(ISNULL(@ciudad, ''))) END,
        /* El parametro llega cortado a 400 caracteres: si la lista se paso de largo, el ultimo numero puede venir mocho y apuntar a OTRO convenio. Se descarta. */
        Lista = CASE WHEN LEN(ISNULL(@numeroConvenio, '')) >= 400 AND CHARINDEX(',', @numeroConvenio) > 0
                     THEN LEFT(@numeroConvenio, LEN(@numeroConvenio) - CHARINDEX(',', REVERSE(@numeroConvenio)))
                     ELSE ISNULL(@numeroConvenio, '') END,
        Producto = LTRIM(RTRIM(ISNULL(@codigoProducto, ''))),
        CodPlan = LTRIM(RTRIM(ISNULL(@codigoPlan, ''))),
        Version = TRY_CAST(@versionPlan AS int)
),
lista AS (
    SELECT DISTINCT Convenio = TRY_CAST(LTRIM(RTRIM(value)) AS int)
    FROM par CROSS APPLY STRING_SPLIT(par.Lista, ',')
    WHERE TRY_CAST(LTRIM(RTRIM(value)) AS int) > 0
),
/* Palabras de la prestacion: cada una por sus 5 primeras letras ('abdomen' encuentra ABDOMINAL), sin tildes y sin las que ya dice el servicio. */
pal AS (
    SELECT DISTINCT p = LEFT(LOWER(LTRIM(RTRIM(value))), 5)
    FROM STRING_SPLIT(REPLACE(REPLACE(REPLACE(ISNULL(@prestacion, ''), ',', ' '), '.', ' '), '-', ' '), ' ')
    WHERE LEN(LTRIM(RTRIM(value))) >= 4
      AND LOWER(LTRIM(RTRIM(value))) COLLATE Latin1_General_CI_AI NOT IN
          ('ecografia', 'ecografias', 'rayos', 'resonancia', 'magnetica', 'tomografia', 'examen', 'examenes',
           'laboratorio', 'prueba', 'pruebas', 'para', 'sobre', 'precio', 'cuanto', 'cuesta', 'hacer', 'hacerme')
),
/* Lo que el tarifario no sabe -nombre, si esta en convenio, ciudad, telefono, red- vive en Salud, en OTRO servidor.
   Se lee por el servidor enlazado PROGRESS_115 con consultas FIJAS que corren enteras del otro lado (medido: 0,2 a 0,7 s cada una).
   Con nombres de cuatro partes la misma lectura tardaba 20 a 30 s, porque el enlace no resuelve alla las comparaciones de texto. */
enConvenio AS (
    SELECT * FROM OPENQUERY(PROGRESS_115, 'SELECT c.NumeroConvenio, c.NombrePrestador, c.TelefConsultorio1, c.TelefConsultorio2, c.DireccionConsultorio1, CiudadRegistro = LTRIM(RTRIM(cd.NombreCiudad)) FROM Salud.dbo.Co03Convenio c WITH (NOLOCK) LEFT JOIN Salud.dbo.Tg04Ciudades cd WITH (NOLOCK) ON cd.CodigoCiudad = c.CodigoCiudad WHERE c.EstadoConvenio = 1')
),
/* La red del plan, con la regla de la guia medica del App: superplan, agrupacion, red y convenio, con la red activa y vigente hoy. */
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
planConRed AS (
    SELECT Tiene = CASE WHEN EXISTS (SELECT 1 FROM redesPlan) THEN 1 ELSE 0 END
),
deSuRed AS (
    SELECT DISTINCT m.NumeroConvenio, m.EstadoConvenio, m.NombrePrestador, m.TelefConsultorio1, m.TelefConsultorio2, m.DireccionConsultorio1, m.CiudadRegistro
    FROM miembrosRed m
    JOIN redesPlan r ON r.CodigoRed = m.CodigoRed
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
sucCiudad AS (
    SELECT s.NumeroConvenio, Direccion = MIN(s.Direccion), Telefono = MIN(s.Telefono)
    FROM sucursales s CROSS JOIN par
    WHERE LEN(par.Ciudad) > 0 AND s.Ciudad LIKE par.Ciudad + '%' AND s.Ciudad NOT LIKE '%-NY'
    GROUP BY s.NumeroConvenio
),
convCiudad AS (
    SELECT v.*,
           RegistroEnCiudad = CASE WHEN LEN(par.Ciudad) > 0 AND v.CiudadRegistro LIKE par.Ciudad + '%' AND v.CiudadRegistro NOT LIKE '%-NY' THEN 1 ELSE 0 END,
           SucDireccion = sc.Direccion, SucTelefono = sc.Telefono
    FROM conv v
    CROSS JOIN par
    LEFT JOIN sucCiudad sc ON sc.NumeroConvenio = v.NumeroConvenio
    WHERE LEN(par.Ciudad) = 0
       OR (v.CiudadRegistro LIKE par.Ciudad + '%' AND v.CiudadRegistro NOT LIKE '%-NY')
       OR sc.NumeroConvenio IS NOT NULL
),
precio AS (
    SELECT tt.IdPrestacionPrestador, tt.Valor, tt.IdentTipoTarifario, tt.FechaFin,
           r = ROW_NUMBER() OVER (PARTITION BY tt.IdPrestacionPrestador ORDER BY tt.Valor)
    FROM Tarifario.Tarifario tt WITH (NOLOCK)
    WHERE ISNULL(tt.Estado, 1) = 1 AND tt.Valor >= 0.15
      AND (tt.FechaInicio IS NULL OR tt.FechaInicio <= GETDATE())
      AND (tt.FechaFin IS NULL OR tt.FechaFin >= CAST(GETDATE() AS date))
      AND (LEN(ISNULL(@tipoTarifa, '')) = 0 OR tt.IdentTipoTarifario = @tipoTarifa)
),
cand AS (
    SELECT t.IdPrestacionPrestador, t.NumeroConvenio, t.IdentServicio, t.NombrePrestacionS, t.PrecioPreferencialPrestacion, t.ObservacionPrestacion,
           pr.Valor, pr.IdentTipoTarifario, pr.FechaFin,
           v.NombrePrestador, v.EstadoConvenio, v.EsRed, v.RegistroEnCiudad, v.SucDireccion, v.SucTelefono,
           v.TelefConsultorio1, v.TelefConsultorio2, v.DireccionConsultorio1, v.CiudadRegistro
    FROM Tarifario.PrestacionPrestador t WITH (NOLOCK)
    JOIN convCiudad v ON v.NumeroConvenio = t.NumeroConvenio
    JOIN Tarifario.PrestadorTarifario pt WITH (NOLOCK) ON pt.NumeroConvenio = t.NumeroConvenio AND ISNULL(pt.Estado, 1) = 1
    LEFT JOIN precio pr ON pr.IdPrestacionPrestador = t.IdPrestacionPrestador AND pr.r = 1
    CROSS JOIN par
    WHERE ISNULL(t.Estado, 1) = 1
      AND NULLIF(LTRIM(RTRIM(t.NombrePrestacionS)), '') IS NOT NULL
      AND t.NombrePrestacionS NOT LIKE '%no homologada%'
      AND t.NombrePrestacionS NOT LIKE 'DUPLICADO%'
      AND (LEN(ISNULL(@servicio, '')) = 0 OR t.IdentServicio = @servicio)
      AND (LEN(ISNULL(@codigoSaludsa, '')) = 0 OR t.CodigoPrestacionS = TRY_CAST(@codigoSaludsa AS int))
      AND NOT EXISTS (SELECT 1 FROM pal
                      WHERE (t.NombrePrestacionS + ' ' + ISNULL(t.NombrePrestacionP, '')) COLLATE Latin1_General_CI_AI NOT LIKE '%' + pal.p + '%')
      AND (LEN(par.Lista) = 0 OR t.NumeroConvenio IN (SELECT Convenio FROM lista))
),
orden AS (
    SELECT k.*,
           n = ROW_NUMBER() OVER (PARTITION BY k.NumeroConvenio ORDER BY CASE WHEN k.Valor IS NULL THEN 1 ELSE 0 END, k.Valor, k.NombrePrestacionS, k.IdPrestacionPrestador)
    FROM cand k
),
puesto AS (
    SELECT o.*,
           pos = ROW_NUMBER() OVER (ORDER BY CASE WHEN o.EsRed = 1 THEN 0 ELSE 1 END, CASE WHEN o.Valor IS NULL THEN 1 ELSE 0 END,
                                             o.Valor, o.NombrePrestador, o.NumeroConvenio, o.NombrePrestacionS, o.IdPrestacionPrestador)
    FROM orden o
    CROSS JOIN par
    WHERE o.n <= CASE WHEN (SELECT COUNT(*) FROM lista) = 1 THEN 25 ELSE 4 END
      /* Sin servicio, prestacion, codigo ni convenio no hay nada que buscar: salian 25 cobros de hospital de 0,15 al azar. */
      AND (LEN(ISNULL(@servicio, '')) > 0 OR LEN(ISNULL(@prestacion, '')) > 0 OR LEN(ISNULL(@codigoSaludsa, '')) > 0 OR LEN(par.Lista) > 0)
),
fila AS (
    SELECT TOP 25
        o.pos,
        o.NumeroConvenio,
        Prestador = LEFT(LTRIM(RTRIM(o.NombrePrestador)), 60),
        Convenio = CASE o.EstadoConvenio WHEN 1 THEN 'EN CONVENIO' WHEN 2 THEN 'CONVENIO ANULADO' ELSE 'SIN CONVENIO' END,
        SuRed = CASE WHEN pc.Tiene = 0 THEN NULL WHEN o.EsRed = 1 THEN 'EN SU RED' ELSE 'FUERA DE SU RED' END,
        Ciudad = CASE WHEN LEN(p.Ciudad) = 0 OR o.RegistroEnCiudad = 1 THEN o.CiudadRegistro ELSE p.Ciudad + ' (sucursal)' END,
        Direccion = LEFT(CASE WHEN LEN(p.Ciudad) = 0 OR o.RegistroEnCiudad = 1 THEN NULLIF(LTRIM(RTRIM(o.DireccionConsultorio1)), '')
                              ELSE NULLIF(LTRIM(RTRIM(o.SucDireccion)), '') END, 100),
        Telefono = COALESCE(
            CASE WHEN LEN(p.Ciudad) > 0 AND o.RegistroEnCiudad = 0 AND LEN(LTRIM(RTRIM(ISNULL(o.SucTelefono, '')))) >= 7 THEN LTRIM(RTRIM(o.SucTelefono)) END,
            CASE WHEN LEN(LTRIM(RTRIM(ISNULL(o.TelefConsultorio1, '')))) >= 7
                      AND LEN(REPLACE(LTRIM(RTRIM(o.TelefConsultorio1)), LEFT(LTRIM(RTRIM(o.TelefConsultorio1)), 1), '')) > 0
                 THEN LTRIM(RTRIM(o.TelefConsultorio1)) END,
            CASE WHEN LEN(LTRIM(RTRIM(ISNULL(o.TelefConsultorio2, '')))) >= 7
                      AND LEN(REPLACE(LTRIM(RTRIM(o.TelefConsultorio2)), LEFT(LTRIM(RTRIM(o.TelefConsultorio2)), 1), '')) > 0
                 THEN LTRIM(RTRIM(o.TelefConsultorio2)) END),
        Servicio = ts.Nombre,
        Prestacion = LEFT(o.NombrePrestacionS, 80),
        PrecioVigente = o.Valor,
        TipoTarifa = o.IdentTipoTarifario,
        VigenteHasta = CONVERT(varchar(10), o.FechaFin, 120),
        Nota = NULLIF(LTRIM(
                 CASE WHEN o.Valor IS NULL THEN 'sin precio vigente cargado. ' ELSE '' END
               + CASE WHEN o.PrecioPreferencialPrestacion = 1 THEN 'precio preferencial. ' ELSE '' END
               + ISNULL(LEFT(NULLIF(LTRIM(RTRIM(o.ObservacionPrestacion)), ''), 80), '')), ''),
        /* Como se busco va solo en la primera fila: repetido en cada una se comia 2.000 de los 20.000 caracteres. */
        ComoSeBusco = CASE WHEN o.pos > 1 THEN NULL
                           WHEN LEN(p.Lista) > 0 THEN 'solo los convenios pedidos'
                           WHEN LEN(p.Ciudad) > 0 THEN 'prestadores de ' + p.Ciudad + ', de mas barato a mas caro, hasta 4 precios por prestador'
                           ELSE 'SIN ciudad: precios de todo el pais, de mas barato a mas caro' END
    FROM puesto o
    CROSS JOIN par p
    CROSS JOIN planConRed pc
    LEFT JOIN Tarifario.TipoServicio ts WITH (NOLOCK) ON ts.IdentServicio = o.IdentServicio
    ORDER BY o.pos
),
/* La respuesta se corta a 20.000 caracteres y un JSON cortado no se puede leer: se dejan fuera las ultimas filas antes de llegar. */
medida AS (
    SELECT f.*, Acumulado = SUM(CAST((ISNULL(LEN(f.Prestador), 0) + ISNULL(LEN(f.Convenio), 0) + ISNULL(LEN(f.SuRed), 0) + ISNULL(LEN(f.Ciudad), 0) + ISNULL(LEN(f.Direccion), 0) + ISNULL(LEN(f.Telefono), 0) + ISNULL(LEN(f.Servicio), 0) + ISNULL(LEN(f.Prestacion), 0) + ISNULL(LEN(f.TipoTarifa), 0) + ISNULL(LEN(f.VigenteHasta), 0) + ISNULL(LEN(f.Nota), 0) + ISNULL(LEN(f.ComoSeBusco), 0)) * 1.15 AS int) + 240) OVER (ORDER BY f.pos ROWS UNBOUNDED PRECEDING)
    FROM fila f
)
SELECT NumeroConvenio, Prestador, Convenio, SuRed, Ciudad, Direccion, Telefono, Servicio, Prestacion, PrecioVigente, TipoTarifa, VigenteHasta, Nota, ComoSeBusco
FROM medida
WHERE Acumulado <= 18000 OR pos = 1
ORDER BY pos