/* Los movimientos de UNA autorización (dbo.AuditoriaAutorizacion, por su número): un renglón por campo que cambió en cada
   movimiento, con su valor antes y después, el estado en que quedó y si en ese movimiento se envió la carta por correo.
   Armonix no guarda la fecha de cada movimiento (solo la de creación de la autorización): van en orden. Solo lee. (4-dic-2026) */
DECLARE @n int = TRY_CAST(@numero AS int);
SELECT TOP 600
       a.NumeroMovimiento, a.EstadoId, Estado = LTRIM(RTRIM(ca.Valor)), a.FechaCreacionAutorizacion,
       Carta = CASE WHEN NULLIF(LTRIM(RTRIM(a.IdTrackingMail)), '') IS NOT NULL THEN 1 ELSE 0 END, a.TipoDocumento,
       Campo = JSON_VALUE(nv.value, '$.Name'),
       Antes = LEFT(CAST(JSON_VALUE(o.value, '$.Value') AS nvarchar(4000)), 700),
       Despues = LEFT(CAST(JSON_VALUE(nv.value, '$.Value') AS nvarchar(4000)), 700)
FROM dbo.AuditoriaAutorizacion a WITH (NOLOCK)
LEFT JOIN dbo.Catalogo ca WITH (NOLOCK) ON ca.Tipo = 'ESTADO_AUTORIZACION' AND ca.Id = a.EstadoId
OUTER APPLY OPENJSON(CASE WHEN ISJSON(a.ValorActualizadoCamposModificados) = 1 THEN a.ValorActualizadoCamposModificados END) nv
OUTER APPLY (SELECT TOP 1 x.value FROM OPENJSON(CASE WHEN ISJSON(a.ValorOriginalCamposModificados) = 1 THEN a.ValorOriginalCamposModificados END) x
             WHERE JSON_VALUE(x.value, '$.Name') = JSON_VALUE(nv.value, '$.Name')) o
WHERE @n IS NOT NULL AND a.CodigoCobertura = @n
ORDER BY a.NumeroMovimiento, a.Id, nv.[key];
