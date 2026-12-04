/* Copia de la consulta de la herramienta «mis_certificados» del chat del cliente (Data/Migrations/SQL/Req046r_PROD_ChatClienteHerramientas.sql), validada contra producción. Si cambia allá, se vuelve a copiar. */
WITH llave AS (
    /* El contrato por su llave COMPLETA (numero del carnet + region + producto): el numero
       suelto se repite entre regiones y productos. Sin las tres partes no se busca nada, y
       sin las personas del caso -que pone el sistema- tampoco. */
    SELECT Numero   = TRY_CAST(NULLIF(LTRIM(RTRIM(@numeroContrato)), '') AS int),
           Region   = NULLIF(LTRIM(RTRIM(@region)), ''),
           Producto = NULLIF(LTRIM(RTRIM(@codigoProducto)), ''),
           Tipo     = CASE UPPER(LTRIM(RTRIM(ISNULL(@tipo, ''))))
                        WHEN 'TVL' THEN 'TVL' WHEN 'TRAVEL' THEN 'TVL'
                        WHEN 'IND' THEN 'IND' WHEN 'COBERTURA' THEN 'IND' END,
           Hoy      = CAST(GETDATE() AS date)
    WHERE LEN(ISNULL(@personas, '')) > 0
),
c AS (
    SELECT c.NumeroCertificado, c.TipoCertificado, c.FechaGeneracion, c.FechaFinVigencia,
           c.Origen, c.NombrePais, c.FechaInicioViaje, c.FechaFinViaje,
           EsVigente = CASE WHEN CAST(c.FechaFinVigencia AS date) >= l.Hoy THEN 1 ELSE 0 END
    FROM llave l
    JOIN dbo.Certificados c WITH (NOLOCK)
      ON  c.NumeroContrato = l.Numero
      AND c.Region         = l.Region
      AND c.CodigoProducto = l.Producto
    WHERE l.Numero IS NOT NULL AND l.Region IS NOT NULL AND l.Producto IS NOT NULL
      /* Solo los dos tipos que emiten la App, el Portal y el asesor. PRE no tiene
         significado verificado y los de tipo vacio son de 2025 o antes: ya vencieron. */
      AND c.TipoCertificado IN ('IND', 'TVL')
      AND (l.Tipo IS NULL OR c.TipoCertificado = l.Tipo)
      AND c.FechaGeneracion >= DATEADD(month, -12, l.Hoy)
),
o AS (
    SELECT c.*,
           Orden = ROW_NUMBER() OVER (PARTITION BY c.EsVigente ORDER BY c.FechaGeneracion DESC),
           VigentesEnTotal = SUM(c.EsVigente) OVER ()
    FROM c
)
SELECT TOP 12
    Certificado   = o.NumeroCertificado,
    Tipo          = CASE o.TipoCertificado
                      WHEN 'IND' THEN 'Certificado de cobertura (constancia de afiliacion y coberturas)'
                      WHEN 'TVL' THEN 'Certificado Saludsa Travel (asistencia en viajes al exterior)' END,
    Vigente       = CASE WHEN o.EsVigente = 1 THEN 'SI' ELSE 'NO, ya vencio' END,
    EmitidoEl     = CONVERT(varchar(10), o.FechaGeneracion, 23),
    ValidoHasta   = CONVERT(varchar(10), o.FechaFinVigencia, 23),
    Viaje         = CASE WHEN o.TipoCertificado = 'TVL'
                         THEN LEFT(ISNULL(NULLIF(LTRIM(RTRIM(o.NombrePais)), ''), 'pais no consta'), 80)
                              + ', del ' + ISNULL(CONVERT(varchar(10), o.FechaInicioViaje, 23), 'no consta')
                              + ' al ' + ISNULL(CONVERT(varchar(10), o.FechaFinViaje, 23), 'no consta') END,
    SeEmitioDesde = CASE o.Origen
                      WHEN 'App Android'     THEN 'la App'
                      WHEN 'App IOS'         THEN 'la App'
                      WHEN 'Portal Clientes' THEN 'el Portal de Clientes'
                      WHEN 'Armonix'         THEN 'un asesor de Salud S.A.'
                      ELSE 'no consta' END,
    VigentesEnTotal = o.VigentesEnTotal,
    /* Solo el vigente lleva enlace: uno vencido ya no sirve para presentarlo. */
    EnlaceDelCertificado = CASE WHEN o.EsVigente = 1
                                THEN '/Studio/ChatCliente/Certificado?numero=' + o.NumeroCertificado END
FROM o
WHERE o.EsVigente = 1 OR o.Orden <= 2
ORDER BY o.EsVigente DESC, o.FechaGeneracion DESC