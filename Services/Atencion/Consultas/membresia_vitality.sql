/* Copia de la consulta de la herramienta «membresia_vitality» del chat del cliente (Data/Migrations/SQL/Req046r_PROD_ChatClienteHerramientas.sql), validada contra producción. Si cambia allá, se vuelve a copiar. */
WITH p AS (
    /* Las personas del caso las pone el sistema. Vacio = no se lee nada. */
    SELECT DISTINCT PersonaNumero = TRY_CAST(LTRIM(RTRIM(value)) AS int)
    FROM STRING_SPLIT(@personas, ',')
    WHERE LEN(ISNULL(@personas, '')) > 0
),
f AS (
    SELECT Persona  = TRY_CAST(NULLIF(LTRIM(RTRIM(@numeroPersona)), '') AS int),
           Numero   = TRY_CAST(NULLIF(LTRIM(RTRIM(@numeroContrato)), '') AS int),
           Region   = NULLIF(LTRIM(RTRIM(@region)), ''),
           Producto = NULLIF(LTRIM(RTRIM(@codigoProducto)), ''),
           Hoy      = CAST(GETDATE() AS date)
),
v AS (
    SELECT v.*, f.Hoy,
           DeEsteContrato = CASE WHEN f.Numero IS NULL THEN 'no se indico el contrato'
                                 WHEN v.ContratoNumero = f.Numero
                                  AND (f.Region IS NULL OR v.Region = f.Region)
                                  AND (f.Producto IS NULL OR v.CodigoProducto = f.Producto) THEN 'SI'
                                 ELSE 'NO, es de otro contrato de la misma persona' END,
           /* Una fila por persona: la del contrato del caso si se dio y, entre varias, la
              viva (activa, suspendida, reactivada, en espera) antes que la cancelada. */
           Orden = ROW_NUMBER() OVER (
                     PARTITION BY v.PersonaNumero
                     ORDER BY CASE WHEN f.Numero IS NOT NULL AND v.ContratoNumero = f.Numero THEN 0 ELSE 1 END,
                              CASE v.EstadoSuscripcion WHEN 'A' THEN 1 WHEN 'M' THEN 2 WHEN 'R' THEN 3 WHEN 'W' THEN 4 ELSE 9 END,
                              v.FechaMembresiaDesde DESC, v.Id DESC)
    FROM dbo.RegistroVpms v WITH (NOLOCK)
    CROSS JOIN f
    WHERE v.PersonaNumero IN (SELECT PersonaNumero FROM p)
      AND (f.Persona IS NULL OR v.PersonaNumero = f.Persona)
)
SELECT TOP 10
    NumeroPersona = v.PersonaNumero,
    Rol           = CASE WHEN v.EsTitular = 'S' THEN 'titular' ELSE 'dependiente' END,
    Membresia     = CASE v.IdTipoMembresiaVitality WHEN 2 THEN 'Vitality Lite' ELSE 'Vitality' END,
    Estado        = CASE v.EstadoSuscripcion
                      WHEN 'A' THEN 'Activa'
                      WHEN 'R' THEN 'Activa (reactivada)'
                      WHEN 'M' THEN 'Suspendida: el contrato tiene cuotas pendientes de pago'
                      WHEN 'W' THEN 'En espera: la membresia todavia no se activa'
                      WHEN 'X' THEN 'Cancelada'
                      ELSE 'Estado no reconocido' END,
    ActivaDesde   = CONVERT(varchar(10), v.FechaMembresiaDesde, 23),
    YaEmpezo      = CASE WHEN v.FechaMembresiaDesde IS NULL THEN 'no consta'
                         WHEN v.FechaMembresiaDesde > v.Hoy THEN 'NO, empieza el ' + CONVERT(varchar(10), v.FechaMembresiaDesde, 23)
                         ELSE 'SI' END,
    VigenteHasta  = CONVERT(varchar(10), v.FechaMembresiaHasta, 23),
    CanceladaEl   = CASE WHEN v.EstadoSuscripcion = 'X' THEN CONVERT(varchar(10), v.FechaCancelacion, 23) END,
    YaSeRegistroEnLaAppVitality = CASE WHEN v.FechaEnrolamientoApp IS NOT NULL
                                       THEN 'SI, el ' + CONVERT(varchar(10), v.FechaEnrolamientoApp, 23) ELSE 'NO' END,
    /* El codigo solo sirve para registrarse: se da a quien aun no lo hizo y tiene la
       membresia viva. Es lo mismo que la App de Salud S.A. muestra en su seccion Vitality. */
    CodigoDeRegistro = CASE WHEN v.FechaEnrolamientoApp IS NULL
                             AND v.EstadoSuscripcion IN ('A', 'R')
                             AND LEN(LTRIM(RTRIM(ISNULL(v.CodigoRegistro, '')))) >= 6
                            THEN LTRIM(RTRIM(v.CodigoRegistro)) END,
    /* El correo con el que esta, o debe quedar, inscrito, enmascarado con puntos y no con
       asteriscos: tres asteriscos en markdown se leen como negrita y cursiva. */
    CorreoDeRegistro = CASE WHEN a.Pos > 1 AND LEN(d.Dominio) > 0
                            THEN LEFT(e.Correo, 1) + N'•••' + CHAR(64) + LEFT(d.Dominio, 1) + N'•••'
                                 + CASE WHEN CHARINDEX('.', d.Dominio) > 0
                                        THEN SUBSTRING(d.Dominio, CHARINDEX('.', d.Dominio), 40) ELSE '' END
                            ELSE 'no consta' END,
    ContratoEnMora = CASE WHEN v.EsMorosoSalud = 1 THEN 'SI' ELSE 'NO' END,
    Categoria      = NULLIF(LTRIM(RTRIM(v.CategoriaActual)), ''),
    Puntos         = v.Puntos,
    PuntosPorActividadFisica = v.PuntosActividadFisica,
    DeEsteContrato = v.DeEsteContrato,
    DatosAl        = CONVERT(varchar(10), CASE WHEN v.FechaActualizacion > v.Hoy THEN v.Hoy ELSE v.FechaActualizacion END, 23)
FROM v
CROSS APPLY (SELECT Correo = LTRIM(RTRIM(ISNULL(v.CorreoCliente, '')))) e
CROSS APPLY (SELECT Pos = CHARINDEX(CHAR(64), e.Correo)) a
CROSS APPLY (SELECT Dominio = CASE WHEN a.Pos > 1 THEN SUBSTRING(e.Correo, a.Pos + 1, 200) ELSE '' END) d
WHERE v.Orden = 1
ORDER BY CASE WHEN v.EsTitular = 'S' THEN 0 ELSE 1 END, v.PersonaNumero