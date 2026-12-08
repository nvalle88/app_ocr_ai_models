/* Copia de la consulta de la herramienta «buscar_prestador_convenio» del chat del cliente (Data/Migrations/SQL/Req046r_PROD_ChatClienteHerramientas.sql), validada contra producción. Si cambia allá, se vuelve a copiar.
   3-dic-2026: la red del plan y los filtros eran CTE usadas varias veces con IN (SELECT ... FROM cte), y SQL Server las recalculaba en cada
   referencia (lo mismo que llevó red_atencion a 98,9 s con un plan sin red propia). Ahora cada conjunto se calcula UNA vez, en una variable
   de tabla con clave, como en red_atencion.sql. Mismas columnas y mismos textos que antes. */
SET NOCOUNT ON;
/* Las variables internas no se llaman como ningún parámetro (SQL Server no distingue mayúsculas: @Nivel chocaría con @nivel). */
DECLARE @CiudadBuscada nvarchar(4000) = CASE WHEN LOWER(ISNULL(@ciudad, '')) IN ('gye', 'guayas') THEN 'Guayaquil'
                      WHEN LOWER(ISNULL(@ciudad, '')) IN ('uio', 'pichincha') THEN 'Quito'
                      WHEN LOWER(ISNULL(@ciudad, '')) IN ('azuay') THEN 'Cuenca'
                      WHEN LOWER(ISNULL(@ciudad, '')) LIKE '%sto%domingo%' OR LOWER(ISNULL(@ciudad, '')) LIKE '%tsachil%' THEN 'Santo Domingo'
                      WHEN LOWER(ISNULL(@ciudad, '')) LIKE '%manabi%' THEN 'Portoviejo'
                      ELSE LTRIM(RTRIM(ISNULL(@ciudad, ''))) END;
/* Parte del cuerpo o motivo de consulta -no un sintoma agudo- al nombre del catalogo. */
DECLARE @EspBuscada nvarchar(4000) = CASE
            WHEN LOWER(ISNULL(@especialidad, '')) LIKE '%ginecolog%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%embaraz%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%obstetr%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%matern%' THEN 'GINECOLOGIA'
            WHEN LOWER(ISNULL(@especialidad, '')) LIKE '%pediatr%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%ni_o%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%bebe%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%infant%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%hijo%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%hija%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%recien nacid%' THEN 'PEDIATRIA'
            WHEN LOWER(ISNULL(@especialidad, '')) LIKE '%cardio%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%corazon%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%presion%' THEN 'CARDIOLOGIA'
            WHEN LOWER(ISNULL(@especialidad, '')) LIKE '%traumat%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%ortoped%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%hueso%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%rodilla%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%columna%' THEN 'TRAUMATOLOGIA'
            WHEN LOWER(ISNULL(@especialidad, '')) LIKE '%oftalm%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%ojo%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%vista%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%lente%' THEN 'OFTALMOLOGIA'
            WHEN LOWER(ISNULL(@especialidad, '')) LIKE '%otorrino%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%oido%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%garganta%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%nariz%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%amigdal%' THEN 'OTORRINO'
            WHEN LOWER(ISNULL(@especialidad, '')) LIKE '%dermat%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%piel%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%acne%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%lunar%' THEN 'DERMATOLOGIA'
            WHEN LOWER(ISNULL(@especialidad, '')) LIKE '%gastro%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%estomago%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%digest%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%colon%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%higado%' THEN 'GASTROENTEROLOGIA'
            WHEN LOWER(ISNULL(@especialidad, '')) LIKE '%urolog%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%ri_on%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%prostata%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%orina%' THEN 'UROLOGIA'
            WHEN LOWER(ISNULL(@especialidad, '')) LIKE '%neuro%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%cerebro%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%migra_a%' THEN 'NEURO'
            WHEN LOWER(ISNULL(@especialidad, '')) LIKE '%internist%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%interna%' THEN 'MEDICINA INTERNA'
            WHEN LOWER(ISNULL(@especialidad, '')) LIKE '%cirug%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%operar%' OR LOWER(ISNULL(@especialidad, '')) LIKE '%operacion%' THEN 'CIRUGIA'
            ELSE LTRIM(RTRIM(ISNULL(@especialidad, ''))) END;
DECLARE @TipoBuscado nvarchar(4000) = CASE
            WHEN LOWER(ISNULL(@tipo, '')) LIKE '%hospital%' OR LOWER(ISNULL(@tipo, '')) LIKE '%clinic%' OR LOWER(ISNULL(@tipo, '')) LIKE '%hospitaliz%' OR LOWER(ISNULL(@tipo, '')) LIKE '%emergenc%' THEN 'Hospital'
            WHEN LOWER(ISNULL(@tipo, '')) LIKE '%farmac%' OR LOWER(ISNULL(@tipo, '')) LIKE '%botic%' OR LOWER(ISNULL(@tipo, '')) LIKE '%medicin%' OR LOWER(ISNULL(@tipo, '')) LIKE '%remedi%' THEN 'Farmacia'
            WHEN LOWER(ISNULL(@tipo, '')) LIKE '%imagen%' OR LOWER(ISNULL(@tipo, '')) LIKE '%radiograf%' OR LOWER(ISNULL(@tipo, '')) LIKE '%ecograf%' OR LOWER(ISNULL(@tipo, '')) LIKE '%resonanc%' OR LOWER(ISNULL(@tipo, '')) LIKE '%tomograf%' OR LOWER(ISNULL(@tipo, '')) LIKE '%rayos%' OR LOWER(ISNULL(@tipo, '')) LIKE '%mamograf%' THEN 'Laboratorio Imagen'
            WHEN LOWER(ISNULL(@tipo, '')) LIKE '%laborator%' OR LOWER(ISNULL(@tipo, '')) LIKE '%examen%' OR LOWER(ISNULL(@tipo, '')) LIKE '%analisis%' OR LOWER(ISNULL(@tipo, '')) LIKE '%sangre%' OR LOWER(ISNULL(@tipo, '')) LIKE '%muestra%' THEN 'Laboratorio'
            WHEN LOWER(ISNULL(@tipo, '')) LIKE '%centro%' OR LOWER(ISNULL(@tipo, '')) LIKE '%consultor%' THEN 'Centro'
            WHEN LOWER(ISNULL(@tipo, '')) LIKE '%doctor%' OR LOWER(ISNULL(@tipo, '')) LIKE '%medic%' OR LOWER(ISNULL(@tipo, '')) LIKE '%especialist%' OR LOWER(ISNULL(@tipo, '')) LIKE '%galen%' THEN 'Medico'
            ELSE LTRIM(RTRIM(ISNULL(@tipo, ''))) END;
/* El parametro llega cortado a 400 caracteres: si la lista se paso de largo, el ultimo numero puede venir mocho y apuntar a OTRO convenio. Se descarta. */
DECLARE @ListaConv nvarchar(4000) = CASE WHEN LEN(ISNULL(@numeroConvenio, '')) >= 400 AND CHARINDEX(',', @numeroConvenio) > 0
                     THEN LEFT(@numeroConvenio, LEN(@numeroConvenio) - CHARINDEX(',', REVERSE(@numeroConvenio)))
                     ELSE ISNULL(@numeroConvenio, '') END;
/* Preguntar por UN prestador concreto -RUC, nombre, convenio- trae todos sus estados para decir la verdad de ese. Una busqueda general trae solo los que estan en convenio. */
DECLARE @PorUnPrestador int = CASE WHEN LEN(ISNULL(@ruc, '')) > 0 OR LEN(ISNULL(@nombre, '')) > 0 OR LEN(ISNULL(@numeroConvenio, '')) > 0 THEN 1 ELSE 0 END,
        @ConSinConvenio int = CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(@incluirSinConvenio, '')))) IN ('1', 'true', 'si') THEN 1 ELSE 0 END,
        @HayCentro int = CASE WHEN LEN(ISNULL(@enCentro, '')) > 0 THEN 1 ELSE 0 END,
        @Producto varchar(50) = LTRIM(RTRIM(ISNULL(@codigoProducto, ''))), @CodPlan varchar(100) = LTRIM(RTRIM(ISNULL(@codigoPlan, ''))),
        @Version int = TRY_CAST(@versionPlan AS int), @NivelDelPlan int = TRY_CAST(@nivel AS int), @M int = 0;

/* Las variables de tabla llevan solo enteros: sin columnas de texto no hay choque de intercalación con tempdb. */
DECLARE @lista TABLE (Convenio int PRIMARY KEY);
INSERT INTO @lista SELECT DISTINCT TRY_CAST(LTRIM(RTRIM(value)) AS int) FROM STRING_SPLIT(@ListaConv, ',') WHERE TRY_CAST(LTRIM(RTRIM(value)) AS int) > 0;

/* La red del PLAN, con la misma regla de la guia medica del App (api-prestador DatosRedGuiaMedicaV2):
   1) superplan -> agrupacion -> red -> convenio, red activa y vigente hoy. Es la que usa la liquidacion de los planes nuevos (STAR, SKY, PRO, 65 PLUS, OPTIMUS).
   2) Si el plan no tiene esa, la red preferencial por producto y nivel (hoy solo corporativo nivel 3 y 4).
   3) Si no hay ninguna, el plan no tiene red propia y decide el convenio. */
DECLARE @enRed TABLE (NumeroConvenio int PRIMARY KEY);
IF EXISTS (SELECT 1 FROM Salud.dbo.Pr02Planes p WITH (NOLOCK)
           JOIN Salud.dbo.Co21PlanRed pr WITH (NOLOCK) ON pr.CodigoSuperPlan = p.CodigoSuperPlan
           JOIN Salud.dbo.Co20GrupoRedes g WITH (NOLOCK) ON g.CodigoAgrupacion = pr.CodigoAgrupacion
           WHERE p.CodigoProducto = @Producto AND p.CodigoPlan = @CodPlan AND p.VersionPlan = @Version)
BEGIN
    SET @M = 1;
    INSERT INTO @enRed
    SELECT DISTINCT d.NumeroConvenio
    FROM Salud.dbo.Co19DetalleRed d WITH (NOLOCK)
    WHERE d.CodigoRed IN (SELECT g.CodigoRed
                          FROM Salud.dbo.Pr02Planes p WITH (NOLOCK)
                          JOIN Salud.dbo.Co21PlanRed pr WITH (NOLOCK) ON pr.CodigoSuperPlan = p.CodigoSuperPlan
                          JOIN Salud.dbo.Co20GrupoRedes g WITH (NOLOCK) ON g.CodigoAgrupacion = pr.CodigoAgrupacion
                          WHERE p.CodigoProducto = @Producto AND p.CodigoPlan = @CodPlan AND p.VersionPlan = @Version)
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

/* Los filtros que necesitan otra tabla, solo si se pidieron. */
DECLARE @conEspecialidad TABLE (NumeroConvenio int PRIMARY KEY);
DECLARE @enLaCiudad TABLE (NumeroConvenio int PRIMARY KEY);
DECLARE @delCentro TABLE (NumeroConvenio int PRIMARY KEY);
/* La especialidad se busca en la tabla GRANDE (Co28) y por codigo, con la pequena (Cm19) de respaldo. Se calcula UNA vez: Co28 no tiene indice por convenio, y mirarla fila a fila hizo que psicologia en Riobamba pasara de 60 s. */
IF LEN(@EspBuscada) > 0
    INSERT INTO @conEspecialidad
    SELECT e.NumeroConvenio
    FROM Salud.dbo.Co28ConvenioCataloEspecialidad e WITH (NOLOCK)
    LEFT JOIN Salud.dbo.Co02CatalogoEspecialidades ce WITH (NOLOCK) ON ce.CodigoEspecialidad = e.CodigoEspecialidad
    WHERE ISNULL(e.Estado, 1) = 1
      AND (ce.NombreEspecalidad LIKE '%' + @EspBuscada + '%' OR e.CodigoEspecialidad = LEFT(@EspBuscada, 3))
    UNION
    SELECT e2.NumeroConvenio
    FROM Salud.dbo.Cm19EspecialidadConvenio e2 WITH (NOLOCK)
    WHERE e2.DescripcionEspecilidad LIKE '%' + @EspBuscada + '%' OR e2.CodigoEspecialidad = LEFT(@EspBuscada, 3);
/* La ciudad no filtra cuando ya se pidieron convenios concretos: entonces ni se calcula. */
IF LEN(@CiudadBuscada) > 0 AND LEN(@ListaConv) = 0
    INSERT INTO @enLaCiudad
    SELECT c.NumeroConvenio
    FROM Salud.dbo.Co03Convenio c WITH (NOLOCK)
    JOIN Salud.dbo.Tg04Ciudades cd WITH (NOLOCK) ON cd.CodigoCiudad = c.CodigoCiudad
    WHERE cd.NombreCiudad LIKE '%' + @CiudadBuscada + '%' AND cd.NombreCiudad NOT LIKE '%-NY'
    UNION
    SELECT s.NumeroConvenio
    FROM Salud.dbo.Co13SucursalesConvenio s WITH (NOLOCK)
    JOIN Salud.dbo.Tg04Ciudades cd WITH (NOLOCK) ON cd.CodigoCiudad = s.CodigoCiudad
    WHERE s.EsActivo = 1 AND cd.NombreCiudad LIKE '%' + @CiudadBuscada + '%' AND cd.NombreCiudad NOT LIKE '%-NY';
IF @HayCentro = 1
    INSERT INTO @delCentro
    SELECT DISTINCT s6.NumeroConvenioMedico
    FROM Salud.dbo.Co78EmpresaConvenioStaffMedico s6 WITH (NOLOCK)
    JOIN Salud.dbo.Co03Convenio emp2 WITH (NOLOCK) ON emp2.NumeroConvenio = s6.NumeroConvenioEmpresa
    WHERE s6.Estado = 1 AND emp2.EstadoConvenio = 1
      AND (emp2.NombrePrestador LIKE '%' + @enCentro + '%' OR CONVERT(varchar(12), emp2.NumeroConvenio) = @enCentro);

/* Los candidatos: solo la llave; el resto se vuelve a leer de Co03 por su clave primaria. */
DECLARE @cand TABLE (NumeroConvenio int PRIMARY KEY);
INSERT INTO @cand
SELECT c.NumeroConvenio
FROM Salud.dbo.Co03Convenio c WITH (NOLOCK)
LEFT JOIN @enRed r ON r.NumeroConvenio = c.NumeroConvenio
WHERE c.EstadoConvenio NOT IN (39, 23)
  /* Que estados entran. 41 es 'No Convenio' (catalogo Cl13EstadoContrato), NO un activo: la liquidacion le aplica el porcentaje SIN convenio. */
  AND (   @PorUnPrestador = 1
       OR c.EstadoConvenio = 1
       OR (@M = 1 AND r.NumeroConvenio IS NOT NULL)
       OR ((@ConSinConvenio = 1 OR @HayCentro = 1) AND c.EstadoConvenio IN (41, 71)))
  AND (LEN(ISNULL(@ruc, '')) = 0 OR c.Rucins = @ruc)
  AND (LEN(ISNULL(@nombre, '')) = 0 OR c.NombrePrestador LIKE '%' + @nombre + '%')
  AND (LEN(@ListaConv) = 0 OR c.NumeroConvenio IN (SELECT Convenio FROM @lista))
  /* La ciudad no filtra cuando ya se pidieron convenios concretos: si ya se sabe cual es, la ciudad sobra. */
  AND (LEN(@CiudadBuscada) = 0 OR LEN(@ListaConv) > 0 OR c.NumeroConvenio IN (SELECT NumeroConvenio FROM @enLaCiudad))
  AND (LEN(@TipoBuscado) = 0 OR c.TipoPrestador LIKE '%' + @TipoBuscado + '%')
  AND (LEN(@EspBuscada) = 0 OR c.NumeroConvenio IN (SELECT NumeroConvenio FROM @conEspecialidad))
  AND (@HayCentro = 0 OR c.NumeroConvenio IN (SELECT NumeroConvenio FROM @delCentro))
  AND (LEN(ISNULL(@cerca, '')) = 0 OR EXISTS (
          SELECT 1 FROM Salud.dbo.Co13SucursalesConvenio s3 WITH (NOLOCK)
          WHERE s3.NumeroConvenio = c.NumeroConvenio AND s3.EsActivo = 1
            AND (s3.Sector LIKE '%' + @cerca + '%' OR s3.Direccion LIKE '%' + @cerca + '%')))
OPTION (RECOMPILE);

/* De aquí en adelante, como antes: «par» y «cand» dan las mismas columnas que daban. */
WITH par AS (
    SELECT Ciudad = @CiudadBuscada, Especialidad = @EspBuscada, Buscar = @TipoBuscado, PorUnPrestador = @PorUnPrestador,
           ConSinConvenio = @ConSinConvenio, CodPlan = @CodPlan, Version = @Version
),
cand AS (
    SELECT c.NumeroConvenio, c.Rucins, c.NombrePrestador, c.TipoPrestador, c.EstadoConvenio, c.CodigoCiudad,
           c.NivelPrestadorDesde, c.NivelPrestadorHasta, c.DireccionConsultorio1,
           c.TelefConsultorio1, c.TelefConsultorio2, c.Telefono2, c.Celular,
           EsRed = CASE WHEN @M = 0 THEN NULL WHEN r.NumeroConvenio IS NOT NULL THEN 1 ELSE 0 END,
           M = @M, NivelPlan = @NivelDelPlan, ProductoPlan = @Producto
    FROM @cand k
    JOIN Salud.dbo.Co03Convenio c WITH (NOLOCK) ON c.NumeroConvenio = k.NumeroConvenio
    LEFT JOIN @enRed r ON r.NumeroConvenio = k.NumeroConvenio
),
top20 AS (
    SELECT TOP 20 k.*, Total = COUNT(*) OVER (),
           pos = ROW_NUMBER() OVER (ORDER BY CASE WHEN k.EsRed = 1 THEN 0 ELSE 1 END,
                                             CASE k.EstadoConvenio WHEN 1 THEN 0 WHEN 41 THEN 1 WHEN 71 THEN 2 ELSE 3 END,
                                             k.NombrePrestador, k.NumeroConvenio)
    FROM cand k
    ORDER BY pos
),
fila AS (
    SELECT
        t.pos,
        t.NumeroConvenio,
        Ruc = t.Rucins,
        Prestador = LEFT(LTRIM(RTRIM(t.NombrePrestador)), 70),
        t.TipoPrestador,
        Convenio = CASE t.EstadoConvenio WHEN 1 THEN 'EN CONVENIO' WHEN 2 THEN 'CONVENIO ANULADO' WHEN 71 THEN 'SIN CONVENIO (71)' ELSE 'SIN CONVENIO' END,
        SuRed = CASE WHEN t.M = 1 AND t.EsRed = 1 THEN 'EN SU RED'
                     WHEN t.M = 1 THEN 'FUERA DE SU RED'
                     WHEN t.M = 2 AND t.EsRed = 1 THEN 'EN SU RED PREFERENCIAL'
                     WHEN t.M = 2 THEN 'FUERA DE SU RED PREFERENCIAL'
             /* Planes tradicionales (sin red propia): cuenta el NIVEL, con la regla de Armonix
                (EncontrarNivel): si el nivel del plan cae en el rango del prestador, o el prestador es
                de un nivel menor, es de su nivel, y si el prestador empieza en un nivel MAYOR, la
                cobertura baja por cada nivel de diferencia. No aplica a corporativos ni a centros. */
             WHEN t.M = 0 AND t.EstadoConvenio = 1 AND t.NivelPlan IS NOT NULL AND t.ProductoPlan <> 'COR'
                  AND UPPER(ISNULL(t.TipoPrestador, '')) NOT LIKE 'CENTRO%'
                  AND t.NivelPrestadorHasta > 0 AND t.NivelPrestadorHasta >= t.NivelPrestadorDesde
                  THEN CASE WHEN t.NivelPlan < t.NivelPrestadorDesde THEN 'NIVEL SUPERIOR AL DE SU PLAN' ELSE 'DE SU NIVEL' END
             END,
        QueSignifica = CASE
            WHEN t.M = 1 AND t.EsRed = 1 THEN 'Esta en la red de su plan: se le aplica el porcentaje CON convenio de su plan.'
            WHEN t.M = 1 THEN 'NO esta en la red de su plan: si se atiende aqui se le aplica el porcentaje SIN convenio de su plan, que es menor y en algunos planes es cero.'
                              + CASE WHEN t.EstadoConvenio = 1 THEN ' Tiene convenio con Salud S.A., pero para su plan eso no basta: cuenta la red.' ELSE '' END
            WHEN t.M = 0 AND t.EstadoConvenio = 1 AND t.NivelPlan IS NOT NULL AND t.ProductoPlan <> 'COR'
                 AND UPPER(ISNULL(t.TipoPrestador, '')) NOT LIKE 'CENTRO%'
                 AND t.NivelPrestadorHasta > 0 AND t.NivelPrestadorHasta >= t.NivelPrestadorDesde
                 AND t.NivelPlan < t.NivelPrestadorDesde
                 THEN 'En convenio, pero es de nivel ' + CONVERT(varchar(3), t.NivelPrestadorDesde) + ' a ' + CONVERT(varchar(3), t.NivelPrestadorHasta)
                      + ' y su plan es de nivel ' + CONVERT(varchar(3), t.NivelPlan) + ': su plan reconoce los valores de su nivel, la diferencia la paga usted, y en una hospitalizacion el porcentaje baja por cada nivel de diferencia (' + CONVERT(varchar(3), t.NivelPrestadorDesde - t.NivelPlan) + ').'
            WHEN t.M = 0 AND t.EstadoConvenio = 1 AND t.NivelPlan IS NOT NULL AND t.ProductoPlan <> 'COR'
                 AND UPPER(ISNULL(t.TipoPrestador, '')) NOT LIKE 'CENTRO%'
                 AND t.NivelPrestadorHasta > 0 AND t.NivelPrestadorHasta >= t.NivelPrestadorDesde
                 THEN 'En convenio y de su nivel de plan: se le aplica el porcentaje CON convenio de su plan.'
            ELSE CASE WHEN t.M = 2 AND t.EsRed = 1 THEN 'Esta en la red preferencial de su plan corporativo. '
                      WHEN t.M = 2 THEN 'No esta en la red preferencial de su plan corporativo. ' ELSE '' END
               + CASE t.EstadoConvenio
                     WHEN 1 THEN 'En convenio con Salud S.A.: se le aplica el porcentaje CON convenio de su plan.'
                     WHEN 41 THEN 'Sin convenio con Salud S.A.: puede atenderse y pedir el reembolso, pero con el porcentaje SIN convenio de su plan, que suele ser menor.'
                     WHEN 2 THEN 'Su convenio con Salud S.A. esta anulado: ya no se le aplica el porcentaje con convenio. Antes de atenderse, confirme en el 6020920.'
                     ELSE 'Sin convenio con Salud S.A.: antes de atenderse alli, confirme en el 6020920 como se le reembolsaria.' END
            END,
        Ciudad = LTRIM(RTRIM(cd.NombreCiudad)),
        NivelDesde = t.NivelPrestadorDesde,
        NivelHasta = t.NivelPrestadorHasta,
        Especialidades = LEFT(esp.Especialidades, 120),
        Direccion = LEFT(COALESCE(NULLIF(LTRIM(RTRIM(t.DireccionConsultorio1)), ''), suc.Direccion), 140),
        /* El telefono del CONSULTORIO primero (lleno en 1.318 de los 1.319 en convenio). El celular, que en un medico puede ser el personal, solo si no hay otro. Fuera los numeros cortos o de un solo digito repetido. */
        Telefono = COALESCE(
            CASE WHEN LEN(LTRIM(RTRIM(ISNULL(t.TelefConsultorio1, '')))) >= 7 AND LEN(REPLACE(LTRIM(RTRIM(t.TelefConsultorio1)), LEFT(LTRIM(RTRIM(t.TelefConsultorio1)), 1), '')) > 0 THEN LTRIM(RTRIM(t.TelefConsultorio1)) END,
            CASE WHEN LEN(LTRIM(RTRIM(ISNULL(t.TelefConsultorio2, '')))) >= 7 AND LEN(REPLACE(LTRIM(RTRIM(t.TelefConsultorio2)), LEFT(LTRIM(RTRIM(t.TelefConsultorio2)), 1), '')) > 0 THEN LTRIM(RTRIM(t.TelefConsultorio2)) END,
            CASE WHEN LEN(LTRIM(RTRIM(ISNULL(t.Telefono2, '')))) >= 7 AND LEN(REPLACE(LTRIM(RTRIM(t.Telefono2)), LEFT(LTRIM(RTRIM(t.Telefono2)), 1), '')) > 0 THEN LTRIM(RTRIM(t.Telefono2)) END,
            suc.Telefono,
            CASE WHEN LEN(LTRIM(RTRIM(ISNULL(t.Celular, '')))) >= 7 AND LEN(REPLACE(LTRIM(RTRIM(t.Celular)), LEFT(LTRIM(RTRIM(t.Celular)), 1), '')) > 0 THEN LTRIM(RTRIM(t.Celular)) END),
        Sucursales = suc.Cuantas,
        Sectores = LEFT(suc.Sectores, 80),
        Servicios = LEFT(suc.Servicios, 120),
        MedicosDeStaff = staff.Cuantos,
        AlgunosMedicosDeStaff = LEFT(staff.Medicos, 160),
        TrabajaEn = LEFT(trabaja.Centros, 120),
        SobreElStaff = CASE WHEN staff.Cuantos > 0 THEN 'Centro con medicos de staff: con uno de ellos suele salir mas barato que el mismo medico por su cuenta.'
                            WHEN trabaja.Centros IS NOT NULL THEN 'Atiende en un centro en convenio: preguntar el precio de staff, que suele ser menor.' END,
        ComoSeTradujo = NULLIF(LTRIM(
              CASE WHEN LEN(ISNULL(@tipo, '')) > 0 AND LOWER(@tipo) <> LOWER(p.Buscar) THEN ' tipo: ' + @tipo + ' -> ' + p.Buscar ELSE '' END
            + CASE WHEN LEN(ISNULL(@ciudad, '')) > 0 AND LOWER(@ciudad) <> LOWER(p.Ciudad) THEN ' ciudad: ' + @ciudad + ' -> ' + p.Ciudad ELSE '' END
            + CASE WHEN LEN(ISNULL(@especialidad, '')) > 0 AND LOWER(@especialidad) <> LOWER(p.Especialidad) THEN ' especialidad: ' + @especialidad + ' -> ' + p.Especialidad ELSE '' END), ''),
        /* Va solo en la primera fila. */
        ComoSeBusco = CASE WHEN t.pos > 1 THEN NULL ELSE
              CONVERT(varchar(10), t.Total) + ' encontrados. '
            + CASE WHEN p.PorUnPrestador = 1 THEN 'Se pidio un prestador concreto: salen todos sus estados. '
                   WHEN p.ConSinConvenio = 1 OR LEN(ISNULL(@enCentro, '')) > 0 THEN 'Incluye prestadores SIN convenio. '
                   ELSE 'Solo prestadores EN CONVENIO' + CASE WHEN t.M = 1 THEN ' o de la red de su plan' ELSE '' END + '. ' END
            + CASE WHEN t.M = 1 THEN 'Su plan tiene red propia: manda SuRed.'
                   WHEN t.M = 2 THEN 'Su plan tiene red preferencial: el porcentaje lo decide el convenio.'
                   WHEN LEN(p.CodPlan) = 0 OR p.Version IS NULL THEN 'No se paso el plan con su version: no se reviso la red.'
                   ELSE 'Su plan no tiene red propia: decide el convenio.' END END
    FROM top20 t
    CROSS JOIN par p
    LEFT JOIN Salud.dbo.Tg04Ciudades cd WITH (NOLOCK) ON cd.CodigoCiudad = t.CodigoCiudad
    OUTER APPLY (
        SELECT Cuantas = COUNT(*),
               Direccion = MIN(NULLIF(LTRIM(RTRIM(s.Direccion)), '')),
               Telefono = MIN(CASE WHEN LEN(LTRIM(RTRIM(ISNULL(s.Telefono1, '')))) >= 7 AND LEN(REPLACE(LTRIM(RTRIM(s.Telefono1)), LEFT(LTRIM(RTRIM(s.Telefono1)), 1), '')) > 0 THEN LTRIM(RTRIM(s.Telefono1)) END),
               Sectores = STUFF((SELECT DISTINCT TOP 6 ', ' + LTRIM(RTRIM(z.Sector)) FROM Salud.dbo.Co13SucursalesConvenio z WITH (NOLOCK)
                                 WHERE z.NumeroConvenio = t.NumeroConvenio AND z.EsActivo = 1 AND LEN(ISNULL(z.Sector, '')) > 1 FOR XML PATH('')), 1, 2, ''),
               Servicios = STUFF((SELECT DISTINCT TOP 4 ' | ' + LEFT(CONVERT(nvarchar(1000), w.Servicios), 120) FROM Salud.dbo.Co13SucursalesConvenio w WITH (NOLOCK)
                                  WHERE w.NumeroConvenio = t.NumeroConvenio AND w.EsActivo = 1 AND LEN(ISNULL(w.Servicios, '')) > 2 FOR XML PATH('')), 1, 3, '')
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
),
/* La respuesta se corta a 20.000 caracteres y un JSON cortado no se puede leer: se dejan fuera las ultimas filas antes de llegar.
   Largo estimado por fila: textos x 1,15 -cada tilde sale escapada en el JSON, seis caracteres- mas 380 de nombres de campo y numeros. */
medida AS (
    SELECT f.*, Acumulado = SUM(CAST((ISNULL(LEN(f.Ruc), 0) + ISNULL(LEN(f.Prestador), 0) + ISNULL(LEN(f.TipoPrestador), 0) + ISNULL(LEN(f.Convenio), 0) + ISNULL(LEN(f.SuRed), 0) + ISNULL(LEN(f.QueSignifica), 0) + ISNULL(LEN(f.Ciudad), 0) + ISNULL(LEN(f.Especialidades), 0) + ISNULL(LEN(f.Direccion), 0) + ISNULL(LEN(f.Telefono), 0) + ISNULL(LEN(f.Sectores), 0) + ISNULL(LEN(f.Servicios), 0) + ISNULL(LEN(f.AlgunosMedicosDeStaff), 0) + ISNULL(LEN(f.TrabajaEn), 0) + ISNULL(LEN(f.SobreElStaff), 0) + ISNULL(LEN(f.ComoSeTradujo), 0) + ISNULL(LEN(f.ComoSeBusco), 0)) * 1.15 AS int) + 380) OVER (ORDER BY f.pos ROWS UNBOUNDED PRECEDING)
    FROM fila f
)
SELECT NumeroConvenio, Ruc, Prestador, TipoPrestador, Convenio, SuRed, QueSignifica, Ciudad, NivelDesde, NivelHasta, Especialidades, Direccion, Telefono, Sucursales, Sectores, Servicios, MedicosDeStaff, AlgunosMedicosDeStaff, TrabajaEn, SobreElStaff, ComoSeTradujo, ComoSeBusco
FROM medida
WHERE Acumulado <= 18000 OR pos = 1
ORDER BY pos