-- REQ-046s (PROD db-nexus-aud) — factura_ya_pagada_bd busca por CLAVE DE ACCESO.
-- Antes exigia numero Y clave: el 86 % de las lineas de reclamo (muestra de 20.000) se guardo sin
-- clave, y un duplicado contra ellas salia "no pagada". Ahora el numero se saca de la clave
-- (posiciones 25-39), se busca por el indice del numero y cada fila dice si es la MISMA factura
-- (clave igual) o POSIBLE (reclamo guardado sin clave). Idempotente: solo cambia la version 3.
UPDATE dbo.OPAITool
SET Description   = N'Dice si esta factura ya se reclamo o se pago, contra los reclamos reales de produccion, en TODA la base (cualquier contrato y persona: la factura es unica). Se busca por la CLAVE DE ACCESO del SRI (49 digitos; es el mismo numero de autorizacion): de ella sale el numero de factura. Coincidencia dice si es la MISMA factura (clave igual: duplicado confirmado) o POSIBLE (el reclamo anterior se guardo sin clave: compara prestador y valor). DondeAparece marca si es el mismo contrato.',
    InputSchema   = N'{
  "type": "object",
  "properties": {
    "claveAcceso": {
      "type": "string",
      "description": "Clave de acceso del SRI de la factura, 49 digitos (es el mismo numero de autorizacion). Obligatoria: identifica la factura y de ella sale su numero."
    },
    "numeroFactura": {
      "type": "string",
      "description": "Opcional. Numero de factura 001-100-000000916, solo si difiere del que trae la clave."
    },
    "contratoActual": {
      "type": "string",
      "description": "Contrato que el afiliado esta presentando. INFORMATIVO: no filtra nada. Solo marca si el hallazgo es en ESE mismo contrato -el duplicado mas grave- o en otro."
    }
  },
  "required": [
    "claveAcceso"
  ]
}',
    BindingConfig = N'{
  "connection": "SaludReclamos",
  "maxRows": 20,
  "query": "WITH p AS (SELECT CASE WHEN LEN(@claveAcceso) = 49 THEN SUBSTRING(@claveAcceso, 25, 3) + ''-'' + SUBSTRING(@claveAcceso, 28, 3) + ''-'' + SUBSTRING(@claveAcceso, 31, 9) END AS NumeroDeLaClave) SELECT TOP 20 SUBSTRING(@claveAcceso, 11, 13) AS RucEmisorSegunLaClave, CASE WHEN d.ClaveAcceso = @claveAcceso OR d.NumeroAutorizacion = @claveAcceso THEN ''MISMA FACTURA: la clave de acceso coincide. Duplicado confirmado.'' ELSE ''POSIBLE: mismo numero de factura, pero ese reclamo se guardo SIN clave de acceso. Compara el prestador y el valor con la factura antes de afirmar el duplicado.'' END AS Coincidencia, CASE WHEN @contratoActual IS NULL OR LEN(@contratoActual) = 0 THEN ''No se dijo cual es el contrato en curso'' WHEN d.ContratoNumero = TRY_CAST(@contratoActual AS int) THEN ''MISMO CONTRATO que se esta presentando: esta factura YA entro aqui. Es el duplicado mas grave.'' ELSE ''OTRO contrato. Cuenta igual para el doble pago -la factura es unica-, pero NO tomes de esta fila la region, el producto ni el plan: esos salen de resolver_contrato_por_cedula.'' END AS DondeAparece, d.NumeroReclamo, d.NumeroAlcance, d.Region, d.CodigoProducto, d.ContratoNumero, d.PersonaNumero, MAX(d.NroFacturaPrestador) AS NumeroFactura, MAX(d.NombrePrestador) AS Prestador, MAX(d.FechaIncurrenciaDetalle) AS FechaAtencion, COUNT(*) AS LineasDeEstaFactura, MAX(d.ValorFacturaPrestador) AS ValorFacturaPrestador, MAX(r.EstadoReclamo) AS EstadoReclamo, MAX(r.FechaPresentacionReclamo) AS FechaPresentacion, MAX(r.FechaPagoReclamo) AS FechaPago, MAX(r.MontoPagado) AS MontoPagadoDelReclamo, MAX(CASE WHEN r.EstadoReclamo = 10 AND r.FechaAnulacion IS NULL THEN 1 ELSE 0 END) AS YaPagado, MAX(CASE WHEN r.FechaAnulacion IS NOT NULL THEN 1 ELSE 0 END) AS Anulada FROM p JOIN Salud.dbo.Lr04DetalleReclamo d WITH (NOLOCK) ON d.NroFacturaPrestador IN (p.NumeroDeLaClave, NULLIF(@numeroFactura, '''')) LEFT JOIN Salud.dbo.Lr02Reclamos r WITH (NOLOCK) ON r.NumeroReclamo = d.NumeroReclamo AND r.NumeroAlcance = d.NumeroAlcance WHERE LEN(ISNULL(@claveAcceso, '''')) = 49 AND (d.ClaveAcceso = @claveAcceso OR d.NumeroAutorizacion = @claveAcceso OR (LEN(ISNULL(d.ClaveAcceso, '''')) = 0 AND LEN(ISNULL(d.NumeroAutorizacion, '''')) = 0)) GROUP BY d.NumeroReclamo, d.NumeroAlcance, d.Region, d.CodigoProducto, d.ContratoNumero, d.PersonaNumero, CASE WHEN d.ClaveAcceso = @claveAcceso OR d.NumeroAutorizacion = @claveAcceso THEN ''MISMA FACTURA: la clave de acceso coincide. Duplicado confirmado.'' ELSE ''POSIBLE: mismo numero de factura, pero ese reclamo se guardo SIN clave de acceso. Compara el prestador y el valor con la factura antes de afirmar el duplicado.'' END ORDER BY MIN(CASE WHEN d.ClaveAcceso = @claveAcceso OR d.NumeroAutorizacion = @claveAcceso THEN 0 ELSE 1 END), MAX(r.FechaPagoReclamo) DESC"
}',
    VersionNumber = 4
WHERE Code IN ('factura_ya_pagada_bd', 'cc_factura_ya_pagada_bd') AND VersionNumber = 3;   -- la del chat también, si ya se separó (Req046u)
SELECT Code, VersionNumber, LEN(BindingConfig) AS LargoConsulta FROM dbo.OPAITool WHERE Code IN ('factura_ya_pagada_bd', 'cc_factura_ya_pagada_bd');
