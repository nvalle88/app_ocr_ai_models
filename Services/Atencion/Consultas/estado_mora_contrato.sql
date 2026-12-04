/* Copia de la consulta de la herramienta «estado_mora_contrato» del chat del cliente (Data/Migrations/SQL/Req046r_PROD_ChatClienteHerramientas.sql), validada contra producción. Si cambia allá, se vuelve a copiar. */
WITH llave AS (
    /* El contrato por su llave completa (numero del carnet + region + producto), y solo si
       alguna persona del caso -la lista la pone el sistema- es beneficiaria de el. */
    SELECT Numero   = TRY_CAST(NULLIF(LTRIM(RTRIM(@numeroContrato)), '') AS int),
           Region   = NULLIF(LTRIM(RTRIM(@region)), ''),
           Producto = NULLIF(LTRIM(RTRIM(@codigoProducto)), '')
    WHERE LEN(ISNULL(@personas, '')) > 0
),
ct AS (
    SELECT c.Region, c.CodigoProducto, c.ContratoNumero, c.CodigoContrato,
           c.CodigoEstadoContrato, c.Moroso
    FROM llave l
    JOIN Salud.dbo.Cl04Contratos c WITH (NOLOCK)
      ON  c.Region = l.Region AND c.CodigoProducto = l.Producto AND c.ContratoNumero = l.Numero
    WHERE EXISTS (SELECT 1
                  FROM Salud.dbo.Cl05Beneficiarios b WITH (NOLOCK)
                  WHERE b.Region = c.Region AND b.CodigoProducto = c.CodigoProducto
                    AND b.ContratoNumero = c.ContratoNumero
                    AND b.PersonaNumero IN (SELECT TRY_CAST(LTRIM(RTRIM(value)) AS int)
                                            FROM STRING_SPLIT(@personas, ',')))
),
cuotas AS (
    /* 29 = En Mora (es lo que bloquea), 28 = Por Cobrar (la del periodo, aun no vencida).
       Se cuentan igual que la App: todas las lineas del contrato en ese estado. */
    SELECT EnMora       = SUM(CASE WHEN r.EstatusDetalleRemesa = 29 THEN 1 ELSE 0 END),
           MontoEnMora  = SUM(CASE WHEN r.EstatusDetalleRemesa = 29 THEN r.ValorCuota ELSE 0 END),
           MoraDesde    = MIN(CASE WHEN r.EstatusDetalleRemesa = 29 THEN r.FacturadoDesde END),
           PorCobrar    = SUM(CASE WHEN r.EstatusDetalleRemesa = 28 THEN 1 ELSE 0 END),
           MontoPorCobrar = SUM(CASE WHEN r.EstatusDetalleRemesa = 28 THEN r.ValorCuota ELSE 0 END)
    FROM ct
    JOIN Salud.dbo.Cr02DetalleRemesa r WITH (NOLOCK)
      ON r.CodigoContrato = ct.CodigoContrato
    WHERE r.EstatusDetalleRemesa IN (28, 29)
),
manual AS (
    /* El ultimo bloqueo o desbloqueo hecho a mano desde Armonix (transaccion 57), de los
       ultimos seis meses: uno mas viejo ya no explica el estado de hoy. */
    SELECT TOP 1 m.FechaMovimiento, m.HoraMovimiento, m.DatoAnterior
    FROM ct
    JOIN Salud.dbo.Cl08Movimientos m WITH (NOLOCK)
      ON  m.ContratoNumero = ct.ContratoNumero AND m.Region = ct.Region AND m.CodigoProducto = ct.CodigoProducto
    WHERE m.CodigoTransaccion = 57 AND m.Campo = 'cl04.moroso'
      AND m.FechaMovimiento >= DATEADD(month, -6, CAST(GETDATE() AS date))
    ORDER BY m.FechaMovimiento DESC, m.HoraMovimiento DESC
)
SELECT
    TipoDeContrato   = CASE WHEN ct.CodigoProducto IN ('IND', 'ONC', 'XPR') THEN 'individual'
                            WHEN LOWER(LTRIM(RTRIM(pr.TipoProducto))) = 'empresarial' THEN 'de empresa'
                            ELSE 'otro' END,
    EstadoDelContrato = ISNULL(NULLIF(LTRIM(RTRIM(ec.NombreEstadoContrato)), ''), 'no consta'),
    Bloqueado        = CASE WHEN ct.Moroso = 1 THEN 'SI' ELSE 'NO' END,
    CuotasEnMora     = ISNULL(q.EnMora, 0),
    MontoEnMora      = CAST(ROUND(ISNULL(q.MontoEnMora, 0), 2) AS decimal(12, 2)),
    DebeDesde        = CONVERT(varchar(10), q.MoraDesde, 23),
    CuotaPorVencer   = ISNULL(q.PorCobrar, 0),
    MontoPorVencer   = CAST(ROUND(ISNULL(q.MontoPorCobrar, 0), 2) AS decimal(12, 2)),
    UltimoCambioManual = CASE WHEN mn.FechaMovimiento IS NULL THEN 'ninguno'
                              ELSE CASE WHEN mn.DatoAnterior LIKE '%SI -- > NO%'
                                        THEN 'desbloqueado a mano' ELSE 'bloqueado a mano' END
                                   + ' el ' + CONVERT(varchar(10), mn.FechaMovimiento, 23) END,
    QueSignifica = CASE
        WHEN ct.Moroso = 1 AND ISNULL(q.EnMora, 0) > 0
            THEN 'Bloqueado por ' + CAST(q.EnMora AS varchar(5)) + ' cuota(s) en mora. Se desbloquea al ponerse al dia.'
        WHEN ct.Moroso = 1 AND ct.CodigoProducto IN ('COR', 'POO', 'CPO')
            THEN 'Bloqueado por un pago pendiente de su empresa: en un contrato de empresa la cuota no la paga el afiliado. Lo resuelve el area de Talento Humano de su empresa.'
        WHEN ct.Moroso = 1
            THEN 'Bloqueado sin cuotas en mora registradas: no se explica con lo que hay aqui y lo revisa Servicio al Cliente.'
        WHEN ISNULL(q.EnMora, 0) > 0
            THEN 'No esta bloqueado ahora, aunque registra ' + CAST(q.EnMora AS varchar(5)) + ' cuota(s) en mora.'
        ELSE 'Al dia: el contrato no esta bloqueado.' END
FROM ct
LEFT JOIN cuotas q ON 1 = 1
LEFT JOIN manual mn ON 1 = 1
LEFT JOIN Salud.dbo.Pr01Productos pr WITH (NOLOCK) ON pr.CodigoProducto = ct.CodigoProducto
LEFT JOIN Salud.dbo.Cl13EstadoContrato ec WITH (NOLOCK) ON ec.CodigoEstadoContrato = ct.CodigoEstadoContrato