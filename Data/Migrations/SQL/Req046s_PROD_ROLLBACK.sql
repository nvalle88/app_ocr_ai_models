-- ROLLBACK de REQ-046s: deja factura_ya_pagada_bd como estaba (version 3).
UPDATE dbo.OPAITool
SET Description   = N'Dice si esta factura ya se reclamo o ya se pago, contra los reclamos reales de produccion. Busca en TODA la base: no se limita al contrato que se presenta ni exige que sea la misma persona, porque la factura es unica y pagarla dos veces es pagarla dos veces. Pide el numero para buscar rapido y la clave de acceso para acertar. Marca en DondeAparece si el hallazgo es en el mismo contrato -lo mas grave- o en otro.',
    InputSchema   = N'{
  "type": "object",
  "properties": {
    "numeroFactura": {
      "type": "string",
      "description": "Numero de factura con el formato del prestador, p.ej. 001-100-000000916. Obligatorio: es lo que permite usar el indice."
    },
    "claveAcceso": {
      "type": "string",
      "description": "Clave de acceso del SRI, 49 digitos. Es lo que identifica la factura de verdad."
    },
    "contratoActual": {
      "type": "string",
      "description": "Contrato que el afiliado esta presentando. INFORMATIVO: no filtra nada. Solo sirve para marcar si el hallazgo es en ESE mismo contrato -el duplicado mas grave- o en otro. La factura es unica: si ya se pago en cualquier contrato y a cualquier persona, no se vuelve a pagar."
    }
  },
  "required": [
    "numeroFactura",
    "claveAcceso"
  ]
}',
    BindingConfig = N'{
  "connection": "SaludReclamos",
  "maxRows": 20,
  "query": "SELECT TOP 20 CASE WHEN @contratoActual IS NULL OR LEN(@contratoActual) = 0 THEN ''No se dijo cual es el contrato en curso'' WHEN d.ContratoNumero = TRY_CAST(@contratoActual AS int) THEN ''MISMO CONTRATO que se esta presentando: esta factura YA entro aqui. Es el duplicado mas grave.'' ELSE ''OTRO contrato. Cuenta igual para el doble pago -la factura es unica-, pero NO tomes de esta fila la region, el producto ni el plan: esos salen de resolver_contrato_por_cedula.'' END AS DondeAparece, d.NumeroReclamo, d.NumeroAlcance, d.Region, d.CodigoProducto, d.ContratoNumero, d.PersonaNumero, COUNT(*) AS LineasDeEstaFactura, MAX(d.ValorFacturaPrestador) AS ValorFacturaPrestador, MAX(r.EstadoReclamo) AS EstadoReclamo, MAX(r.FechaPresentacionReclamo) AS FechaPresentacion, MAX(r.FechaPagoReclamo) AS FechaPago, MAX(r.MontoPagado) AS MontoPagadoDelReclamo, MAX(CASE WHEN r.EstadoReclamo = 10 AND r.FechaAnulacion IS NULL THEN 1 ELSE 0 END) AS YaPagado, MAX(CASE WHEN r.FechaAnulacion IS NOT NULL THEN 1 ELSE 0 END) AS Anulada FROM Salud.dbo.Lr04DetalleReclamo d WITH (NOLOCK) LEFT JOIN Salud.dbo.Lr02Reclamos r WITH (NOLOCK) ON r.NumeroReclamo = d.NumeroReclamo AND r.NumeroAlcance = d.NumeroAlcance WHERE (LEN(ISNULL(@numeroFactura,'''')) > 0 OR LEN(ISNULL(@claveAcceso,'''')) > 0) AND (@numeroFactura IS NULL OR LEN(@numeroFactura) = 0 OR d.NroFacturaPrestador = @numeroFactura) AND (@claveAcceso IS NULL OR LEN(@claveAcceso) = 0 OR d.ClaveAcceso = @claveAcceso OR d.NumeroAutorizacion = @claveAcceso) GROUP BY d.NumeroReclamo, d.NumeroAlcance, d.Region, d.CodigoProducto, d.ContratoNumero, d.PersonaNumero ORDER BY MAX(r.FechaPagoReclamo) DESC"
}',
    VersionNumber = 3
WHERE Code IN ('factura_ya_pagada_bd', 'cc_factura_ya_pagada_bd') AND VersionNumber = 4;
