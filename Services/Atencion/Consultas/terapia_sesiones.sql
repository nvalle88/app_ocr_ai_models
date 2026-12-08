/* Las sesiones de UNA terapia (un beneficio) de las personas del cliente, desde el inicio de su año de contrato: un renglón por
   reclamo, con cuántas sesiones presentó, cuántas se le cubrieron, cuánto, en qué estado quedó el reclamo y su grupo
   (Pagada / En trámite / Anulada / Caducada / Otro). Los reclamos agrupadores (201) no se muestran. Solo lee. (4-dic-2026) */
DECLARE @p TABLE (PersonaNumero int PRIMARY KEY);
INSERT INTO @p SELECT DISTINCT TRY_CAST(LTRIM(RTRIM(value)) AS int) FROM STRING_SPLIT(@personas, ',') WHERE TRY_CAST(LTRIM(RTRIM(value)) AS int) > 0;
DECLARE @d date = ISNULL(TRY_CAST(@desde AS date), DATEADD(year, -1, CAST(GETDATE() AS date)));

SELECT TOP 200
       rc.NumeroReclamo, rc.NumeroAlcance, rc.NumeroSobre, rc.EstadoReclamo,
       NombreEstado = LTRIM(RTRIM(e.NombreEstadoContrato)),
       Grupo = CASE WHEN rc.EstadoReclamo IN (10, 43, 6) THEN 'Pagada'
                    WHEN rc.EstadoReclamo IN (3, 22, 30, 103, 32, 27, 98) THEN 'En trámite'
                    WHEN rc.EstadoReclamo = 2 THEN 'Anulada'
                    WHEN rc.EstadoReclamo = 37 THEN 'Caducada'
                    ELSE 'Otro' END,
       Desde = MIN(d.FechaIncurrenciaDetalle), Hasta = MAX(d.FechaIncurrenciaDetalle),
       Presentadas = SUM(d.CantidadPresentada), Cubiertas = SUM(d.CantidadBonificada),
       ValorPresentado = SUM(d.ValorPresentado), ValorCubierto = SUM(d.ValorCubierto),
       rc.FechaLiquidacionReclamo, rc.FechaAnulacion, rc.PersonaNumero
FROM Salud.dbo.Lr04DetalleReclamo d WITH (NOLOCK)
JOIN @p p ON p.PersonaNumero = d.PersonaNumero
JOIN Salud.dbo.Lr02Reclamos rc WITH (NOLOCK) ON rc.PersonaNumero = d.PersonaNumero AND rc.Region = d.Region AND rc.CodigoProducto = d.CodigoProducto
     AND rc.ContratoNumero = d.ContratoNumero AND rc.NumeroReclamo = d.NumeroReclamo AND rc.NumeroAlcance = d.NumeroAlcance
LEFT JOIN Salud.dbo.Cl13EstadoContrato e WITH (NOLOCK) ON e.CodigoEstadoContrato = rc.EstadoReclamo
WHERE d.CodigoBeneficio = @beneficio AND rc.EstadoReclamo <> 201
  AND rc.TipoCobertura IN ('AMBULATORIO', 'AMBOS')
  AND d.FechaIncurrenciaDetalle >= @d AND d.FechaIncurrenciaDetalle <= GETDATE()
GROUP BY rc.NumeroReclamo, rc.NumeroAlcance, rc.NumeroSobre, rc.EstadoReclamo, e.NombreEstadoContrato, rc.FechaLiquidacionReclamo, rc.FechaAnulacion, rc.PersonaNumero
ORDER BY MAX(d.FechaIncurrenciaDetalle) DESC, rc.NumeroReclamo DESC;
