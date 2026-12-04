/* Copia de la consulta de la herramienta «liquidacion_de_autorizacion_bd» del chat del cliente (Req046r), validada contra producción. Si cambia allá, se vuelve a copiar. */
WITH r AS (
  /* Los reclamos que nacieron de ESA autorizacion, solo de las personas del contrato del caso.
     Es la union que usa Armonix para la carta electronica IMED / Portal
     (Lr02 por ContratoNumero + CodigoProducto + Region + NumeroAutorizacion). */
  SELECT r.PersonaNumero, r.Region, r.CodigoProducto, r.ContratoNumero, r.NumeroReclamo, r.NumeroAlcance,
         r.EstadoReclamo, r.NumeroSobre, r.FechaLiquidacionReclamo, r.MontoPresentado, r.MontoCubierto, r.MontoNoCubierto,
         r.MontoDeducible, r.MontoCopago, r.MontoBonificado, r.MontoGastoAdministrativo,
         Vigente = CASE WHEN r.EstadoReclamo = 2 THEN 0 ELSE 1 END
  FROM Salud.dbo.Lr02Reclamos r WITH (NOLOCK)
  WHERE LEN(ISNULL(@personas, '')) > 0
    AND r.PersonaNumero IN (SELECT TRY_CAST(LTRIM(RTRIM(value)) AS int) FROM STRING_SPLIT(@personas, ','))
    AND r.ContratoNumero = TRY_CAST(@contrato AS int)
    AND (LEN(ISNULL(@codigoProducto, '')) = 0 OR r.CodigoProducto = @codigoProducto)
    AND (LEN(ISNULL(@region, '')) = 0 OR r.Region = @region)
    AND TRY_CAST(@numeroAutorizacion AS int) > 0
    AND r.NumeroAutorizacion = TRY_CAST(@numeroAutorizacion AS int)
), d AS (
  /* Copago: en las autorizaciones electronicas una linea NO cubierta trae ValorCopago = lo presentado,
     que es el mismo dinero que el no cubierto. Se topa en lo cubierto menos el deducible para no
     contarlo dos veces. GastoAdmFee: lo que la linea descuenta ademas del copago (es el fee de la
     carta electronica, medido igual al ValorFee de la extension de Lr04). */
  SELECT r.NumeroReclamo, r.NumeroAlcance, dl.CodigoBeneficio,
         EsHonorario = CASE WHEN dl.CodigoBeneficio = 'H001' THEN 1 ELSE 0 END,
         Beneficio = cb.NombreBeneficio,
         Procedimiento = ISNULL(NULLIF(LTRIM(RTRIM(dl.DescripcionGastoIncurrido)), ''), p.NombreEspanol),
         Medico = dl.NombrePrestador, Funcion = LTRIM(RTRIM(ISNULL(dl.FuncionPrestador, ''))),
         dl.CantidadPresentada, dl.ValorPresentado, dl.ValorArancel, dl.ValorCubierto, dl.ValorNoCubierto,
         dl.ValorDeducible, dl.ValorBonificado,
         Copago = CASE WHEN dl.ValorCopago > dl.ValorCubierto - dl.ValorDeducible
                       THEN CASE WHEN dl.ValorCubierto - dl.ValorDeducible > 0 THEN dl.ValorCubierto - dl.ValorDeducible ELSE 0 END
                       ELSE dl.ValorCopago END,
         Motivo = CASE WHEN dl.ValorNoCubierto > 0
                       THEN ISNULL(NULLIF(CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(dl.Observaciones, '')))) IN ('copago', 'deducible') THEN ''
                                               ELSE LTRIM(RTRIM(ISNULL(dl.Observaciones, ''))) END, ''), 'no quedo registrado el motivo') END
  FROM r
  JOIN Salud.dbo.Lr04DetalleReclamo dl WITH (NOLOCK)
    ON dl.PersonaNumero = r.PersonaNumero AND dl.Region = r.Region AND dl.CodigoProducto = r.CodigoProducto
   AND dl.ContratoNumero = r.ContratoNumero AND dl.NumeroReclamo = r.NumeroReclamo AND dl.NumeroAlcance = r.NumeroAlcance
  LEFT JOIN Salud.dbo.Pr07CatalogoBeneficios cb WITH (NOLOCK) ON cb.CodigoBeneficio = dl.CodigoBeneficio
  LEFT JOIN Salud.dbo.Lr05Procedimientos p WITH (NOLOCK) ON p.NumeroProcedimiento = dl.NumeroProcedimiento
  WHERE r.Vigente = 1
), d2 AS (
  SELECT d.*, GastoAdmFee = CASE WHEN d.ValorCubierto - d.ValorDeducible - d.Copago - d.ValorBonificado > 0.015
                                 THEN d.ValorCubierto - d.ValorDeducible - d.Copago - d.ValorBonificado ELSE 0 END
  FROM d
), g AS (
  SELECT NumeroReclamo, NumeroAlcance, CodigoBeneficio, Beneficio = MAX(Beneficio), Lineas = COUNT(*),
         Presentado = SUM(ValorPresentado), Cubierto = SUM(ValorCubierto), NoCubierto = SUM(ValorNoCubierto),
         Deducible = SUM(ValorDeducible), Copago = SUM(Copago), PagaSaludsa = SUM(ValorBonificado), GastoAdmFee = SUM(GastoAdmFee)
  FROM d2 WHERE EsHonorario = 0 GROUP BY NumeroReclamo, NumeroAlcance, CodigoBeneficio
), tot AS (
  SELECT NumeroReclamo, NumeroAlcance, Filas = COUNT(*) FROM (
    SELECT NumeroReclamo, NumeroAlcance FROM d2 WHERE EsHonorario = 1
    UNION ALL SELECT NumeroReclamo, NumeroAlcance FROM g) x GROUP BY NumeroReclamo, NumeroAlcance
), s AS (
  SELECT NumeroReclamo, NumeroAlcance, Presentado = SUM(ValorPresentado), Cubierto = SUM(ValorCubierto), NoCubierto = SUM(ValorNoCubierto),
         Deducible = SUM(ValorDeducible), Copago = SUM(Copago), PagaSaludsa = SUM(ValorBonificado), GastoAdmFee = SUM(GastoAdmFee)
  FROM d2 GROUP BY NumeroReclamo, NumeroAlcance
), tt AS (
  SELECT r.NumeroReclamo, r.NumeroAlcance, r.Vigente, r.EstadoReclamo, r.NumeroSobre, r.FechaLiquidacionReclamo, Filas = ISNULL(t.Filas, 0),
         Presentado = ISNULL(s.Presentado, r.MontoPresentado), Cubierto = ISNULL(s.Cubierto, r.MontoCubierto),
         NoCubierto = ISNULL(s.NoCubierto, r.MontoNoCubierto), Deducible = ISNULL(s.Deducible, r.MontoDeducible),
         Copago = ISNULL(s.Copago, r.MontoCopago), PagaSaludsa = ISNULL(s.PagaSaludsa, r.MontoBonificado),
         FeeLineas = ISNULL(s.GastoAdmFee, 0), FeeReclamo = ISNULL(r.MontoGastoAdministrativo, 0)
  FROM r
  LEFT JOIN s ON s.NumeroReclamo = r.NumeroReclamo AND s.NumeroAlcance = r.NumeroAlcance
  LEFT JOIN tot t ON t.NumeroReclamo = r.NumeroReclamo AND t.NumeroAlcance = r.NumeroAlcance
), filas AS (
  /* 1) Una fila TOTAL por reclamo, todas primero. Un reclamo anulado sale solo con su TOTAL.
     En Concepto va la resta ya hecha y si cuadra: el modelo la lee, no la calcula. */
  SELECT Orden1 = 0, Orden2 = 1 - tt.Vigente, tt.NumeroReclamo, tt.NumeroAlcance, OrdenTipo = 0, Orden3 = CONVERT(decimal(14,2), 0),
         Fila = 'TOTAL',
         Estado = CASE WHEN tt.Vigente = 0 THEN 'ANULADO: ya no rige. No uses estos valores.'
                       ELSE CONCAT('estado del reclamo: ', ISNULL(e.NombreEstadoContrato, CONVERT(varchar(10), tt.EstadoReclamo)),
                                   CASE WHEN tt.FechaLiquidacionReclamo IS NOT NULL THEN CONCAT(', fecha de liquidacion ', CONVERT(varchar(10), tt.FechaLiquidacionReclamo, 23)) END,
                                   CASE WHEN tt.NumeroSobre LIKE 'NA-%' THEN CONCAT(', por reembolso del sobre ', tt.NumeroSobre) END,
                                   ', filas de detalle: ', tt.Filas) END,
         Concepto = CONVERT(nvarchar(400), CASE WHEN tt.Vigente = 0 THEN N'Liquidacion anulada'
              ELSE CONCAT(N'Total: presentado ', FORMAT(tt.Presentado, 'N2', 'es-EC'), ' - no cubierto ', FORMAT(tt.NoCubierto, 'N2', 'es-EC'),
                          ' - deducible ', FORMAT(tt.Deducible, 'N2', 'es-EC'), ' - copago ', FORMAT(tt.Copago, 'N2', 'es-EC'),
                          CASE WHEN tt.FeeLineas > 0 THEN CONCAT(' - gasto administrativo de las lineas ', FORMAT(tt.FeeLineas, 'N2', 'es-EC')) END,
                          ' = paga Saludsa ', FORMAT(tt.PagaSaludsa, 'N2', 'es-EC'),
                          CASE WHEN tt.FeeReclamo > 0 THEN CONCAT('. Aparte va a su cargo el fee (gasto administrativo) de ', FORMAT(tt.FeeReclamo, 'N2', 'es-EC')) END,
                          CASE WHEN ABS(tt.Presentado - tt.NoCubierto - tt.Cubierto) <= 0.02
                                AND ABS(tt.Cubierto - tt.Deducible - tt.Copago - tt.FeeLineas - tt.PagaSaludsa) <= 0.02
                               THEN N' (cuadra)' ELSE N' (NO cuadra: no muestres un total, di que se revisara)' END) END),
         Medico = CONVERT(nvarchar(100), NULL), Rol = CONVERT(varchar(40), NULL),
         Cantidad = CONVERT(decimal(12,2), NULL),
         Presentado = tt.Presentado, ArancelSaludsa = CONVERT(decimal(14,2), NULL),
         Cubierto = tt.Cubierto, NoCubierto = tt.NoCubierto, Deducible = tt.Deducible, Copago = tt.Copago,
         PagaSaludsa = tt.PagaSaludsa,
         GastoAdmFee = tt.FeeReclamo,
         LeCorrespondeAUsted = tt.NoCubierto + tt.Deducible + tt.Copago + tt.FeeReclamo,
         Motivo = CONVERT(nvarchar(400), NULL)
  FROM tt
  LEFT JOIN Salud.dbo.Cl13EstadoContrato e WITH (NOLOCK) ON e.CodigoEstadoContrato = tt.EstadoReclamo
  UNION ALL
  /* 2) Cada honorario medico por separado: quien, en que rol, cuanto cobro y hasta cuanto reconoce Saludsa. */
  SELECT 1, 0, d2.NumeroReclamo, d2.NumeroAlcance, 1, CONVERT(decimal(14,2), -d2.ValorPresentado),
         'HONORARIO', NULL,
         LEFT(d2.Procedimiento, 70), LEFT(d2.Medico, 50),
         CASE d2.Funcion WHEN 'Principal' THEN 'medico principal' WHEN 'Anestesista' THEN 'anestesiologo' WHEN 'Anestesia' THEN 'anestesiologo'
                         WHEN 'AYUDANTE' THEN 'ayudante' WHEN '' THEN NULL ELSE LEFT(d2.Funcion, 40) END,
         d2.CantidadPresentada,
         d2.ValorPresentado, d2.ValorArancel, d2.ValorCubierto, d2.ValorNoCubierto, d2.ValorDeducible, d2.Copago, d2.ValorBonificado,
         NULLIF(d2.GastoAdmFee, 0), NULL, LEFT(d2.Motivo, 160)
  FROM d2 WHERE d2.EsHonorario = 1
  UNION ALL
  /* 3) El resto, sumado por beneficio (servicios hospitalarios, medicinas, laboratorio...), con sus motivos. */
  SELECT 1, 0, g.NumeroReclamo, g.NumeroAlcance, 2, CONVERT(decimal(14,2), -g.Presentado),
         'DETALLE', NULL,
         CONCAT(g.Beneficio, CASE WHEN g.Lineas > 1 THEN CONCAT(' (', g.Lineas, ' lineas)') END), NULL, NULL, NULL,
         g.Presentado, NULL, g.Cubierto, g.NoCubierto, g.Deducible, g.Copago, g.PagaSaludsa,
         NULLIF(g.GastoAdmFee, 0), NULL,
         (SELECT LEFT(STRING_AGG(CONVERT(nvarchar(max), m.Motivo), ' | '), 240)
            FROM (SELECT DISTINCT x.Motivo FROM d2 x
                  WHERE x.EsHonorario = 0 AND x.NumeroReclamo = g.NumeroReclamo AND x.NumeroAlcance = g.NumeroAlcance
                    AND x.CodigoBeneficio = g.CodigoBeneficio AND x.Motivo IS NOT NULL) m)
  FROM g
)
SELECT TOP 36
  Fila,
  Reclamo = CONCAT(NumeroReclamo, CASE WHEN NumeroAlcance > 0 THEN CONCAT('-', NumeroAlcance) END),
  Estado, Concepto, Medico, Rol,
  Cantidad = CONVERT(decimal(9,2), Cantidad),
  Presentado = CONVERT(decimal(12,2), Presentado),
  ArancelSaludsa = CONVERT(decimal(12,2), ArancelSaludsa),
  Cubierto = CONVERT(decimal(12,2), Cubierto),
  NoCubierto = CONVERT(decimal(12,2), NoCubierto),
  Deducible = CONVERT(decimal(12,2), Deducible),
  Copago = CONVERT(decimal(12,2), Copago),
  PctCubreSuPlan = CASE WHEN Cubierto - Deducible > 0 THEN CONVERT(decimal(5,1), 100.0 - 100.0 * Copago / (Cubierto - Deducible)) END,
  PagaSaludsa = CONVERT(decimal(12,2), PagaSaludsa),
  GastoAdmFee = CONVERT(decimal(12,2), GastoAdmFee),
  LeCorrespondeAUsted = CONVERT(decimal(12,2), LeCorrespondeAUsted),
  MotivoNoCubierto = Motivo
FROM filas
ORDER BY Orden1, Orden2, NumeroReclamo, NumeroAlcance, OrdenTipo, Orden3
OPTION (RECOMPILE)