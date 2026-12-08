/* La RED de ATENCIÓN AL CLIENTE (3-dic-2026). Nace de «buscar_prestador_convenio» (la herramienta del chat del cliente: misma
   regla de red del plan, de nivel y de convenio, mismos textos) pero es propia de la consola del asesor: cada filtro es una lista
   (lo que eligió en los combos), se pagina EN la base y no se corta a 20.000 caracteres. Lo pesado (sucursales, especialidades,
   staff) se calcula solo para la página que se muestra. Parámetros (todos texto; vacío = sin filtro):
     @ciudades        Tg04Ciudades.CodigoCiudad separados por coma (la del prestador o la de una sucursal activa)
     @tipos           Co03Convenio.TipoPrestador separados por «|»
     @especialidades  CodigoEspecialidad separados por coma (Co28 y Cm19)
     @sectores        sectores de sucursal separados por «|», en mayúsculas y sin tildes (como red_opciones)
     @convenios       prestadores elegidos (NumeroConvenio) separados por coma: salen con cualquier estado
     @centros         centros o clínicas (NumeroConvenio) separados por coma: salen SUS MÉDICOS de staff
     @convenio        «si» (en convenio o en la red de su plan), «no» (sin convenio: 41 y 71) o vacío (todos)
     @red             «red» (le conviene: en su red, de su nivel o en convenio) o «fuera»
     @orden           «red» (por defecto: lo que le conviene primero) o «nombre»
     @pagina, @tam    la página (desde 1) y su tamaño (5 a 50)
     @codigoProducto, @codigoPlan, @versionPlan, @nivel   el plan del contrato, para saber qué es «su red»
   Devuelve una fila por prestador, con Total (todos los que cumplen) para paginar. Solo lectura. */
SET NOCOUNT ON;
/* Cada conjunto se calcula UNA vez, en una variable de tabla con clave: como CTE, SQL Server los volvía a calcular en cada
   referencia (Pediatría en Guayaquil y Daule tardaba 4 s). */
DECLARE @Producto varchar(10) = LTRIM(RTRIM(ISNULL(@codigoProducto, ''))), @CodPlan varchar(20) = LTRIM(RTRIM(ISNULL(@codigoPlan, ''))),
        @Version int = TRY_CAST(@versionPlan AS int), @NivelDelPlan int = TRY_CAST(@nivel AS int),
        @Conv varchar(5) = LOWER(LTRIM(RTRIM(ISNULL(@convenio, '')))), @M int = 0;
DECLARE @lCiu TABLE (v int PRIMARY KEY); DECLARE @lTip TABLE (v varchar(60) PRIMARY KEY); DECLARE @lEsp TABLE (v varchar(20) PRIMARY KEY);
DECLARE @lSec TABLE (v nvarchar(80) PRIMARY KEY); DECLARE @lCon TABLE (v int PRIMARY KEY); DECLARE @lCen TABLE (v int PRIMARY KEY);
INSERT INTO @lCiu SELECT DISTINCT TRY_CAST(LTRIM(RTRIM(value)) AS int) FROM STRING_SPLIT(ISNULL(@ciudades, ''), ',') WHERE TRY_CAST(LTRIM(RTRIM(value)) AS int) > 0;
INSERT INTO @lTip SELECT DISTINCT LTRIM(RTRIM(value)) FROM STRING_SPLIT(ISNULL(@tipos, ''), '|') WHERE LEN(LTRIM(RTRIM(value))) > 0;
INSERT INTO @lEsp SELECT DISTINCT LTRIM(RTRIM(value)) FROM STRING_SPLIT(ISNULL(@especialidades, ''), ',') WHERE LEN(LTRIM(RTRIM(value))) > 0;
INSERT INTO @lSec SELECT DISTINCT UPPER(LTRIM(RTRIM(value))) FROM STRING_SPLIT(ISNULL(@sectores, ''), '|') WHERE LEN(LTRIM(RTRIM(value))) > 0;
INSERT INTO @lCon SELECT DISTINCT TRY_CAST(LTRIM(RTRIM(value)) AS int) FROM STRING_SPLIT(ISNULL(@convenios, ''), ',') WHERE TRY_CAST(LTRIM(RTRIM(value)) AS int) > 0;
INSERT INTO @lCen SELECT DISTINCT TRY_CAST(LTRIM(RTRIM(value)) AS int) FROM STRING_SPLIT(ISNULL(@centros, ''), ',') WHERE TRY_CAST(LTRIM(RTRIM(value)) AS int) > 0;
DECLARE @hCiu bit = CASE WHEN EXISTS (SELECT 1 FROM @lCiu) THEN 1 ELSE 0 END, @hTip bit = CASE WHEN EXISTS (SELECT 1 FROM @lTip) THEN 1 ELSE 0 END,
        @hEsp bit = CASE WHEN EXISTS (SELECT 1 FROM @lEsp) THEN 1 ELSE 0 END, @hSec bit = CASE WHEN EXISTS (SELECT 1 FROM @lSec) THEN 1 ELSE 0 END,
        @hCon bit = CASE WHEN EXISTS (SELECT 1 FROM @lCon) THEN 1 ELSE 0 END, @hCen bit = CASE WHEN EXISTS (SELECT 1 FROM @lCen) THEN 1 ELSE 0 END;

/* La red del PLAN, con la misma regla de la guía médica del App (api-prestador DatosRedGuiaMedicaV2): 1) superplan -> agrupación
   -> red -> convenio, red activa y vigente hoy; 2) si no, la red preferencial por producto y nivel; 3) si no, decide el convenio. */
DECLARE @redes TABLE (CodigoRed varchar(50) PRIMARY KEY); DECLARE @enRed TABLE (NumeroConvenio int PRIMARY KEY);
INSERT INTO @redes
SELECT DISTINCT g.CodigoRed
FROM Salud.dbo.Pr02Planes p WITH (NOLOCK)
JOIN Salud.dbo.Co21PlanRed pr WITH (NOLOCK) ON pr.CodigoSuperPlan = p.CodigoSuperPlan
JOIN Salud.dbo.Co20GrupoRedes g WITH (NOLOCK) ON g.CodigoAgrupacion = pr.CodigoAgrupacion
WHERE p.CodigoProducto = @Producto AND p.CodigoPlan = @CodPlan AND p.VersionPlan = @Version;
IF EXISTS (SELECT 1 FROM @redes)
BEGIN
    SET @M = 1;
    INSERT INTO @enRed
    SELECT DISTINCT d.NumeroConvenio FROM Salud.dbo.Co19DetalleRed d WITH (NOLOCK)
    WHERE d.CodigoRed IN (SELECT CodigoRed FROM @redes)
      AND d.EstadoRed = 1 AND d.FechaInicio <= GETDATE() AND (d.FechaFin IS NULL OR d.FechaFin >= CAST(GETDATE() AS date));
END
ELSE IF EXISTS (SELECT 1 FROM Salud.dbo.Pr63RedAtencion r WITH (NOLOCK) WHERE r.Estado = 1 AND r.Producto = @Producto AND r.Nivel = @NivelDelPlan AND r.TipoOperacion = 'INC')
BEGIN
    SET @M = 2;
    INSERT INTO @enRed
    SELECT r.NumeroConvenio FROM Salud.dbo.Pr63RedAtencion r WITH (NOLOCK)
    WHERE r.Estado = 1 AND r.Producto = @Producto AND r.Nivel <= @NivelDelPlan AND r.TipoOperacion = 'INC'
    EXCEPT
    SELECT r.NumeroConvenio FROM Salud.dbo.Pr63RedAtencion r WITH (NOLOCK)
    WHERE r.Estado = 1 AND r.Producto = @Producto AND r.Nivel = @NivelDelPlan AND r.TipoOperacion = 'EXC';
END

/* Los filtros que necesitan otra tabla, solo si se pidieron. Co28 no tiene índice por convenio: se lee una vez. */
DECLARE @fEsp TABLE (NumeroConvenio int PRIMARY KEY); DECLARE @fCiu TABLE (NumeroConvenio int PRIMARY KEY);
DECLARE @fSec TABLE (NumeroConvenio int PRIMARY KEY); DECLARE @fCen TABLE (NumeroConvenio int PRIMARY KEY);
IF @hEsp = 1
    INSERT INTO @fEsp
    SELECT e.NumeroConvenio FROM Salud.dbo.Co28ConvenioCataloEspecialidad e WITH (NOLOCK)
    WHERE ISNULL(e.Estado, 1) = 1 AND LTRIM(RTRIM(e.CodigoEspecialidad)) IN (SELECT v FROM @lEsp)
    UNION
    SELECT e2.NumeroConvenio FROM Salud.dbo.Cm19EspecialidadConvenio e2 WITH (NOLOCK)
    WHERE LTRIM(RTRIM(e2.CodigoEspecialidad)) IN (SELECT v FROM @lEsp);
IF @hCiu = 1 AND @hCon = 0
    INSERT INTO @fCiu
    SELECT c.NumeroConvenio FROM Salud.dbo.Co03Convenio c WITH (NOLOCK) WHERE c.CodigoCiudad IN (SELECT v FROM @lCiu)
    UNION
    SELECT s.NumeroConvenio FROM Salud.dbo.Co13SucursalesConvenio s WITH (NOLOCK) WHERE s.EsActivo = 1 AND s.CodigoCiudad IN (SELECT v FROM @lCiu);
IF @hSec = 1
    INSERT INTO @fSec
    SELECT DISTINCT s.NumeroConvenio
    FROM Salud.dbo.Co13SucursalesConvenio s WITH (NOLOCK)
    CROSS APPLY (SELECT S = UPPER(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(LTRIM(RTRIM(ISNULL(s.Sector, ''))), N'Á', 'A'), N'É', 'E'), N'Í', 'I'), N'Ó', 'O'), N'Ú', 'U'))) x
    WHERE s.EsActivo = 1
      AND (CASE WHEN x.S IN ('VALLE DE LOS CHILLOS', 'LOS CHILLOS') THEN 'LOS CHILLOS' ELSE x.S END) IN (SELECT v FROM @lSec)
      /* Con ciudad y sector, el sector tiene que ser de una sucursal en esa ciudad (el «Norte» de Quito no es el de Guayaquil). */
      AND (@hCiu = 0 OR s.CodigoCiudad IN (SELECT v FROM @lCiu));
IF @hCen = 1
    INSERT INTO @fCen
    SELECT DISTINCT s6.NumeroConvenioMedico FROM Salud.dbo.Co78EmpresaConvenioStaffMedico s6 WITH (NOLOCK)
    WHERE s6.Estado = 1 AND s6.NumeroConvenioEmpresa IN (SELECT v FROM @lCen);

/* Los candidatos: todo lo de los filtros, con lo que hace falta para decir si le conviene. */
DECLARE @cand TABLE (
    NumeroConvenio int PRIMARY KEY, Rucins varchar(30), NombrePrestador varchar(300), TipoPrestador varchar(100), EstadoConvenio int, CodigoCiudad int,
    NivelPrestadorDesde int, NivelPrestadorHasta int, DireccionConsultorio1 varchar(500), TelefConsultorio1 varchar(100), TelefConsultorio2 varchar(100),
    Telefono2 varchar(100), Celular varchar(100), EsRed int, ReglaNivel int);
INSERT INTO @cand
SELECT c.NumeroConvenio, c.Rucins, c.NombrePrestador, c.TipoPrestador, c.EstadoConvenio, c.CodigoCiudad,
       c.NivelPrestadorDesde, c.NivelPrestadorHasta, c.DireccionConsultorio1, c.TelefConsultorio1, c.TelefConsultorio2, c.Telefono2, c.Celular,
       EsRed = CASE WHEN @M = 0 THEN NULL WHEN r.NumeroConvenio IS NOT NULL THEN 1 ELSE 0 END,
       ReglaNivel = CASE WHEN @M = 0 AND c.EstadoConvenio = 1 AND @NivelDelPlan IS NOT NULL AND @Producto <> 'COR'
                          AND UPPER(ISNULL(c.TipoPrestador, '')) NOT LIKE 'CENTRO%'
                          AND c.NivelPrestadorHasta > 0 AND c.NivelPrestadorHasta >= c.NivelPrestadorDesde THEN 1 ELSE 0 END
FROM Salud.dbo.Co03Convenio c WITH (NOLOCK)
LEFT JOIN @enRed r ON r.NumeroConvenio = c.NumeroConvenio
WHERE c.EstadoConvenio NOT IN (39, 23)
  AND (   @hCon = 1 OR @hCen = 1
       OR (@Conv = 'si' AND (c.EstadoConvenio = 1 OR (@M = 1 AND r.NumeroConvenio IS NOT NULL)))
       OR (@Conv = 'no' AND c.EstadoConvenio IN (41, 71))
       OR (@Conv NOT IN ('si', 'no') AND (c.EstadoConvenio IN (1, 41, 71) OR (@M = 1 AND r.NumeroConvenio IS NOT NULL))))
  AND (@hCon = 0 OR c.NumeroConvenio IN (SELECT v FROM @lCon))
  AND (@hCen = 0 OR (c.NumeroConvenio IN (SELECT NumeroConvenio FROM @fCen) AND c.EstadoConvenio IN (1, 41)))
  /* La ciudad no filtra cuando se eligieron prestadores concretos: si ya se sabe cuál es, la ciudad sobra. */
  AND (@hCiu = 0 OR @hCon = 1 OR c.NumeroConvenio IN (SELECT NumeroConvenio FROM @fCiu))
  AND (@hTip = 0 OR LTRIM(RTRIM(c.TipoPrestador)) IN (SELECT v FROM @lTip))
  AND (@hEsp = 0 OR c.NumeroConvenio IN (SELECT NumeroConvenio FROM @fEsp))
  AND (@hSec = 0 OR c.NumeroConvenio IN (SELECT NumeroConvenio FROM @fSec))
OPTION (RECOMPILE);

WITH par AS (
    SELECT
        Producto = LTRIM(RTRIM(ISNULL(@codigoProducto, ''))),
        CodPlan = LTRIM(RTRIM(ISNULL(@codigoPlan, ''))),
        Version = TRY_CAST(@versionPlan AS int),
        Nivel = TRY_CAST(@nivel AS int),
        Conv = LOWER(LTRIM(RTRIM(ISNULL(@convenio, '')))),
        Red = LOWER(LTRIM(RTRIM(ISNULL(@red, '')))),
        Orden = LOWER(LTRIM(RTRIM(ISNULL(@orden, '')))),
        Pagina = CASE WHEN TRY_CAST(@pagina AS int) > 0 THEN TRY_CAST(@pagina AS int) ELSE 1 END,
        Tam = CASE WHEN TRY_CAST(@tam AS int) BETWEEN 5 AND 50 THEN TRY_CAST(@tam AS int) ELSE 20 END
),
cand AS (SELECT k.*, M = @M, NivelPlan = @NivelDelPlan FROM @cand k),
/* Le conviene: en la red de su plan; en un plan sin red propia, de su nivel (regla de Armonix) o, si no aplica el nivel, en convenio. */
conv AS (
    SELECT k.*, Conviene = CASE WHEN k.M IN (1, 2) THEN k.EsRed
                                WHEN k.ReglaNivel = 1 THEN CASE WHEN k.NivelPlan < k.NivelPrestadorDesde THEN 0 ELSE 1 END
                                WHEN k.EstadoConvenio = 1 THEN 1 ELSE 0 END
    FROM cand k
),
orden AS (
    SELECT k.*, Total = COUNT(*) OVER (),
           pos = ROW_NUMBER() OVER (ORDER BY
                     CASE WHEN p.Orden = 'nombre' THEN 0 ELSE 1 - k.Conviene END,
                     CASE WHEN p.Orden = 'nombre' THEN 0 ELSE CASE k.EstadoConvenio WHEN 1 THEN 0 WHEN 41 THEN 1 WHEN 71 THEN 2 ELSE 3 END END,
                     LTRIM(k.NombrePrestador), k.NumeroConvenio)
    FROM conv k CROSS JOIN par p
    WHERE p.Red = '' OR (p.Red = 'red' AND k.Conviene = 1) OR (p.Red = 'fuera' AND k.Conviene = 0)
),
pagina AS (
    SELECT o.* FROM orden o CROSS JOIN par p
    WHERE o.pos > (p.Pagina - 1) * p.Tam AND o.pos <= p.Pagina * p.Tam
)
SELECT
    t.Total,
    t.NumeroConvenio,
    Ruc = t.Rucins,
    Prestador = LEFT(LTRIM(RTRIM(t.NombrePrestador)), 90),
    TipoPrestador = LTRIM(RTRIM(t.TipoPrestador)),
    t.Conviene,
    Convenio = CASE t.EstadoConvenio WHEN 1 THEN 'EN CONVENIO' WHEN 2 THEN 'CONVENIO ANULADO' WHEN 71 THEN 'SIN CONVENIO (71)' ELSE 'SIN CONVENIO' END,
    SuRed = CASE WHEN t.M = 1 AND t.EsRed = 1 THEN 'EN SU RED'
                 WHEN t.M = 1 THEN 'FUERA DE SU RED'
                 WHEN t.M = 2 AND t.EsRed = 1 THEN 'EN SU RED PREFERENCIAL'
                 WHEN t.M = 2 THEN 'FUERA DE SU RED PREFERENCIAL'
                 WHEN t.ReglaNivel = 1 THEN CASE WHEN t.NivelPlan < t.NivelPrestadorDesde THEN 'NIVEL SUPERIOR AL DE SU PLAN' ELSE 'DE SU NIVEL' END END,
    QueSignifica = CASE
        WHEN t.M = 1 AND t.EsRed = 1 THEN 'Está en la red de su plan: se le aplica el porcentaje CON convenio de su plan.'
        WHEN t.M = 1 THEN 'NO está en la red de su plan: si se atiende aquí se le aplica el porcentaje SIN convenio de su plan, que es menor y en algunos planes es cero.'
                          + CASE WHEN t.EstadoConvenio = 1 THEN ' Tiene convenio con Salud S.A., pero para su plan eso no basta: cuenta la red.' ELSE '' END
        WHEN t.ReglaNivel = 1 AND t.NivelPlan < t.NivelPrestadorDesde
             THEN 'En convenio, pero es de nivel ' + CONVERT(varchar(3), t.NivelPrestadorDesde) + ' a ' + CONVERT(varchar(3), t.NivelPrestadorHasta)
                  + ' y su plan es de nivel ' + CONVERT(varchar(3), t.NivelPlan) + ': su plan reconoce los valores de su nivel, la diferencia la paga usted, y en una hospitalización el porcentaje baja por cada nivel de diferencia (' + CONVERT(varchar(3), t.NivelPrestadorDesde - t.NivelPlan) + ').'
        WHEN t.ReglaNivel = 1 THEN 'En convenio y de su nivel de plan: se le aplica el porcentaje CON convenio de su plan.'
        ELSE CASE WHEN t.M = 2 AND t.EsRed = 1 THEN 'Está en la red preferencial de su plan corporativo. '
                  WHEN t.M = 2 THEN 'No está en la red preferencial de su plan corporativo. ' ELSE '' END
           + CASE t.EstadoConvenio
                 WHEN 1 THEN 'En convenio con Salud S.A.: se le aplica el porcentaje CON convenio de su plan.'
                 WHEN 41 THEN 'Sin convenio con Salud S.A.: puede atenderse y pedir el reembolso, pero con el porcentaje SIN convenio de su plan, que suele ser menor.'
                 WHEN 2 THEN 'Su convenio con Salud S.A. está anulado: ya no se le aplica el porcentaje con convenio. Antes de atenderse, confirme en el 6020920.'
                 ELSE 'Sin convenio con Salud S.A.: antes de atenderse allí, confirme en el 6020920 cómo se le reembolsaría.' END
        END,
    Ciudad = LTRIM(RTRIM(cd.NombreCiudad)),
    NivelDesde = t.NivelPrestadorDesde,
    NivelHasta = t.NivelPrestadorHasta,
    Especialidades = LEFT(esp.Especialidades, 200),
    Direccion = LEFT(COALESCE(NULLIF(LTRIM(RTRIM(t.DireccionConsultorio1)), ''), suc.Direccion), 160),
    /* El teléfono del CONSULTORIO primero; el celular, que en un médico puede ser el personal, solo si no hay otro. */
    Telefono = COALESCE(
        CASE WHEN LEN(LTRIM(RTRIM(ISNULL(t.TelefConsultorio1, '')))) >= 7 AND LEN(REPLACE(LTRIM(RTRIM(t.TelefConsultorio1)), LEFT(LTRIM(RTRIM(t.TelefConsultorio1)), 1), '')) > 0 THEN LTRIM(RTRIM(t.TelefConsultorio1)) END,
        CASE WHEN LEN(LTRIM(RTRIM(ISNULL(t.TelefConsultorio2, '')))) >= 7 AND LEN(REPLACE(LTRIM(RTRIM(t.TelefConsultorio2)), LEFT(LTRIM(RTRIM(t.TelefConsultorio2)), 1), '')) > 0 THEN LTRIM(RTRIM(t.TelefConsultorio2)) END,
        CASE WHEN LEN(LTRIM(RTRIM(ISNULL(t.Telefono2, '')))) >= 7 AND LEN(REPLACE(LTRIM(RTRIM(t.Telefono2)), LEFT(LTRIM(RTRIM(t.Telefono2)), 1), '')) > 0 THEN LTRIM(RTRIM(t.Telefono2)) END,
        suc.Telefono,
        CASE WHEN LEN(LTRIM(RTRIM(ISNULL(t.Celular, '')))) >= 7 AND LEN(REPLACE(LTRIM(RTRIM(t.Celular)), LEFT(LTRIM(RTRIM(t.Celular)), 1), '')) > 0 THEN LTRIM(RTRIM(t.Celular)) END),
    Sucursales = suc.Cuantas,
    Sectores = LEFT(suc.Sectores, 120),
    MedicosDeStaff = staff.Cuantos,
    AlgunosMedicosDeStaff = LEFT(staff.Medicos, 200),
    TrabajaEn = LEFT(trabaja.Centros, 160),
    ComoSeBusco = CASE WHEN t.pos > 1 THEN NULL
                       WHEN t.M = 1 THEN 'Su plan tiene red propia: manda si está en su red.'
                       WHEN t.M = 2 THEN 'Su plan tiene red preferencial: el porcentaje lo decide el convenio.'
                       WHEN LEN(p.CodPlan) = 0 OR p.Version IS NULL THEN 'No se conoce el plan con su versión: no se revisó la red.'
                       ELSE 'Su plan no tiene red propia: deciden el convenio y el nivel.' END
FROM pagina t
CROSS JOIN par p
LEFT JOIN Salud.dbo.Tg04Ciudades cd WITH (NOLOCK) ON cd.CodigoCiudad = t.CodigoCiudad
OUTER APPLY (
    SELECT Cuantas = COUNT(*),
           Direccion = MIN(NULLIF(LTRIM(RTRIM(s.Direccion)), '')),
           Telefono = MIN(CASE WHEN LEN(LTRIM(RTRIM(ISNULL(s.Telefono1, '')))) >= 7 AND LEN(REPLACE(LTRIM(RTRIM(s.Telefono1)), LEFT(LTRIM(RTRIM(s.Telefono1)), 1), '')) > 0 THEN LTRIM(RTRIM(s.Telefono1)) END),
           Sectores = STUFF((SELECT DISTINCT TOP 6 ', ' + LTRIM(RTRIM(z.Sector)) FROM Salud.dbo.Co13SucursalesConvenio z WITH (NOLOCK)
                             WHERE z.NumeroConvenio = t.NumeroConvenio AND z.EsActivo = 1 AND LEN(ISNULL(z.Sector, '')) > 1 FOR XML PATH('')), 1, 2, '')
    FROM Salud.dbo.Co13SucursalesConvenio s WITH (NOLOCK)
    WHERE s.NumeroConvenio = t.NumeroConvenio AND s.EsActivo = 1) suc
OUTER APPLY (
    SELECT Especialidades = STUFF((
        SELECT DISTINCT ', ' + COALESCE(NULLIF(LTRIM(RTRIM(ce2.NombreEspecalidad)), ''), e.CodigoEspecialidad)
        FROM Salud.dbo.Co28ConvenioCataloEspecialidad e WITH (NOLOCK)
        LEFT JOIN Salud.dbo.Co02CatalogoEspecialidades ce2 WITH (NOLOCK) ON ce2.CodigoEspecialidad = e.CodigoEspecialidad
        WHERE e.NumeroConvenio = t.NumeroConvenio AND ISNULL(e.Estado, 1) = 1 FOR XML PATH('')), 1, 2, '')) esp
OUTER APPLY (
    SELECT Cuantos = COUNT(*),
           Medicos = STUFF((SELECT DISTINCT TOP 8 ', ' + LTRIM(RTRIM(m.NombrePrestador))
                            FROM Salud.dbo.Co78EmpresaConvenioStaffMedico s4 WITH (NOLOCK)
                            JOIN Salud.dbo.Co03Convenio m WITH (NOLOCK) ON m.NumeroConvenio = s4.NumeroConvenioMedico
                            WHERE s4.NumeroConvenioEmpresa = t.NumeroConvenio AND s4.Estado = 1 AND m.EstadoConvenio IN (1, 41) FOR XML PATH('')), 1, 2, '')
    FROM Salud.dbo.Co78EmpresaConvenioStaffMedico s3 WITH (NOLOCK)
    JOIN Salud.dbo.Co03Convenio m3 WITH (NOLOCK) ON m3.NumeroConvenio = s3.NumeroConvenioMedico
    WHERE s3.NumeroConvenioEmpresa = t.NumeroConvenio AND s3.Estado = 1 AND m3.EstadoConvenio IN (1, 41)) staff
OUTER APPLY (
    SELECT Centros = STUFF((SELECT DISTINCT TOP 5 ', ' + LTRIM(RTRIM(emp.NombrePrestador))
                            FROM Salud.dbo.Co78EmpresaConvenioStaffMedico s5 WITH (NOLOCK)
                            JOIN Salud.dbo.Co03Convenio emp WITH (NOLOCK) ON emp.NumeroConvenio = s5.NumeroConvenioEmpresa
                            WHERE s5.NumeroConvenioMedico = t.NumeroConvenio AND s5.Estado = 1 AND emp.EstadoConvenio = 1 FOR XML PATH('')), 1, 2, '')) trabaja
ORDER BY t.pos;
