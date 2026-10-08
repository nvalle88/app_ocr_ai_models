/* =============================================================================
   REQ-046p - El chat del cliente EXPLICA su reembolso, como la carta de liquidacion,
              y con el GLOSARIO de Saludsa
   -----------------------------------------------------------------------------
   Nestor (30-sep-2026) trajo la carta de liquidacion (3 escenarios: copago,
   deducible sin completar, deducible parcial) y el Glosario de 26 terminos: "mas
   o menos como eso tenemos que explicarle al cliente por sus reembolsos".

   Lo que el chat ya tenia: consultar_liquidacion_sobre (servicio) y
   consultar_liquidacion_sobre_bd (cabecera del reclamo, Lr02). Le faltaba:
     - el DETALLE por factura y linea, con el MOTIVO de lo no cubierto;
     - el copago de servicio y el valor sujeto a deduccion ante el SRI;
     - el orden de la carta y las definiciones del glosario.

   Medido en produccion (SQLCORPROD, reembolsos NA-, ultimos 30 dias):
     - 17.862 reclamos con copago de servicio: en el 100 %
         Presentado = Cubierto + NoCubierto
         Cubierto - Deducible - Copago = Bonificado       (lo que reembolsa Saludsa)
         Bonificado - GastoAdministrativo = Pagado          (lo que llega a su cuenta)
       => Valor sujeto a deduccion ante el SRI = Presentado - Pagado
          (la carta: 468,22 - 294,05 = 174,17).
     - 74.865 lineas de detalle (Lr04): DescripcionGastoIncurrido vacia en el 100 %;
       el concepto sale del catalogo Lr05Procedimientos (NombreEspanol), que es
       GENERICO ("SERVICIOS HOSPITALARIOS", "MISCELANEO LABORATORIO"): se explica por
       factura y concepto, NO examen por examen como en el ejemplo de la carta.
     - 23.726 lineas con valor no cubierto; 15.571 (65,6 %) con el motivo escrito en
       Observaciones para el afiliado. El resto: "no quedo registrado el motivo".
     - ValorArancel NO es el arancel en dolares (trae valores como 1.198.800): no se usa.
   Probado con NA-2735345 (9 lineas, cuadran con la cabecera) y NA-2979273 (consulta
   $40: cubre $35, "Su plan reconoce hasta $35.00 por consultas medicas..."; copago
   30 %; copago de servicio $2,88; recibe $21,62; SRI $18,38). Con otro contrato: 0 filas.

   Llave Lr02-Lr04: COMPUESTA de 6 partes (persona, region, producto, contrato,
   reclamo, alcance). Por NumeroReclamo solo, infla x2,85.

   Seguridad: la tool exige el contratoNumero del afiliado (sobre de otro contrato
   = 0 filas) y usa @personas, que rellena el ejecutor con las personas del
   contrato validadas por el guardian anti-IDOR (no lo manda el modelo).

   Idempotente: se puede correr dos veces sin duplicar nada.
   ============================================================================= */
IF DB_NAME() NOT IN ('db-nexus-test', 'db-nexus-aud')
BEGIN
    DECLARE @actual sysname = DB_NAME();
    RAISERROR('Migracion para db-nexus-test o db-nexus-aud. Base actual: %s', 16, 1, @actual);
    RETURN;
END
SET NOCOUNT ON;
SET XACT_ABORT ON;

/* ---------------------------------------------------------------------------
   1) La tool: detalle de la liquidacion por factura y linea (solo lectura)
   --------------------------------------------------------------------------- */
DECLARE @query nvarchar(max) = N'SELECT TOP 80 r.NumeroSobre, Reclamo = r.NumeroReclamo, Factura = d.NroFacturaPrestador, Prestador = d.NombrePrestador, Concepto = ISNULL(NULLIF(LTRIM(RTRIM(d.DescripcionGastoIncurrido)), ''''), p.NombreEspanol), Presentado = CONVERT(decimal(12,2), d.ValorPresentado), Cubierto = CONVERT(decimal(12,2), d.ValorCubierto), NoCubierto = CONVERT(decimal(12,2), d.ValorNoCubierto), Deducible = CONVERT(decimal(12,2), d.ValorDeducible), Copago = CONVERT(decimal(12,2), d.ValorCopago), Pagado = CONVERT(decimal(12,2), d.ValorPagado), MotivoNoCubierto = CASE WHEN d.ValorNoCubierto > 0 THEN ISNULL(NULLIF(CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(d.Observaciones, '''')))) IN (''copago'', ''deducible'') THEN '''' ELSE LTRIM(RTRIM(ISNULL(d.Observaciones, ''''))) END, ''''), ''no quedo registrado el motivo'') END, TotalPresentado = CONVERT(decimal(12,2), r.MontoPresentado), TotalCubierto = CONVERT(decimal(12,2), r.MontoCubierto), TotalNoCubierto = CONVERT(decimal(12,2), r.MontoNoCubierto), TotalDeducible = CONVERT(decimal(12,2), r.MontoDeducible), TotalCopago = CONVERT(decimal(12,2), r.MontoCopago), PorcentajeCopago = CASE WHEN r.MontoCubierto - r.MontoDeducible > 0 THEN CONVERT(decimal(5,1), 100.0 * r.MontoCopago / (r.MontoCubierto - r.MontoDeducible)) END, ReembolsadoPorSaludsa = CONVERT(decimal(12,2), r.MontoBonificado), CopagoDeServicio = CONVERT(decimal(12,2), r.MontoGastoAdministrativo), TotalARecibir = CONVERT(decimal(12,2), r.MontoPagado), ValorSujetoDeduccionSRI = CONVERT(decimal(12,2), r.MontoPresentado - r.MontoPagado), FechaLiquidacion = CONVERT(varchar(10), r.FechaLiquidacionReclamo, 23), FechaPago = CONVERT(varchar(10), r.FechaPagoReclamo, 23), EstadoReclamo = CASE r.EstadoReclamo WHEN 10 THEN ''liquidado y pagado'' WHEN 27 THEN ''pagado'' WHEN 61 THEN ''aprobado, en cola de pago'' ELSE ''en proceso'' END, ComoSeLee = ''Cada fila es una linea de una factura. Cabecera (se repite en cada fila): TotalPresentado - TotalNoCubierto = TotalCubierto; TotalCubierto - TotalDeducible - TotalCopago = ReembolsadoPorSaludsa; ReembolsadoPorSaludsa - CopagoDeServicio = TotalARecibir (lo que llega a su cuenta). ValorSujetoDeduccionSRI = lo que asumio el afiliado (presentado - recibido). MotivoNoCubierto es el motivo tal como lo registro el liquidador.'' FROM Salud.dbo.Lr02Reclamos r WITH (NOLOCK) JOIN Salud.dbo.Lr04DetalleReclamo d WITH (NOLOCK) ON d.PersonaNumero = r.PersonaNumero AND d.Region = r.Region AND d.CodigoProducto = r.CodigoProducto AND d.ContratoNumero = r.ContratoNumero AND d.NumeroReclamo = r.NumeroReclamo AND d.NumeroAlcance = r.NumeroAlcance LEFT JOIN Salud.dbo.Lr05Procedimientos p WITH (NOLOCK) ON p.NumeroProcedimiento = d.NumeroProcedimiento WHERE r.NumeroSobre = @numeroSobre AND r.ContratoNumero = TRY_CAST(@contratoNumero AS int) AND (@personas IS NULL OR LEN(@personas) = 0 OR r.PersonaNumero IN (SELECT TRY_CAST(LTRIM(RTRIM(value)) AS int) FROM STRING_SPLIT(@personas, '',''))) ORDER BY r.NumeroReclamo, d.NroFacturaPrestador, d.NumeroLineaDetalle';

DECLARE @binding nvarchar(max) = (SELECT [connection] = N'SaludReclamos', maxRows = 80, query = @query FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);

DECLARE @desc nvarchar(1000) = N'EL DETALLE DE LA LIQUIDACION de un sobre, como la carta: por cada factura y linea, lo presentado, lo cubierto, lo no cubierto CON SU MOTIVO, el deducible, el copago y lo pagado; y en la cabecera el porcentaje de copago, el copago de servicio, el total que llega a su cuenta y el valor sujeto a deduccion ante el SRI. Usala para EXPLICAR un reembolso ya liquidado. Pide el numero de sobre y el contratoNumero del afiliado. Vacia = aun no se liquida (o el sobre no es de su contrato).';

DECLARE @schema nvarchar(max) = N'{
  "type": "object",
  "properties": {
    "numeroSobre":    { "type": "string", "description": "Numero del sobre de reembolso (p. ej. NA-2735345)." },
    "contratoNumero": { "type": "string", "description": "Numero del contrato del afiliado (el ContratoNumero ya resuelto, no el codigo de contrato)." }
  },
  "required": ["numeroSobre", "contratoNumero"]
}';

IF NOT EXISTS (SELECT 1 FROM dbo.OPAITool WHERE Code = N'detalle_liquidacion_bd')
    INSERT dbo.OPAITool (Code, Name, Description, InputSchema, Strict, BindingType, BindingConfig, IsActive, VersionNumber, CreatedDate)
    VALUES (N'detalle_liquidacion_bd', N'detalle_liquidacion_bd', @desc, @schema, 0, N'Sql', @binding, 1, 1, SYSUTCDATETIME());
ELSE
    UPDATE dbo.OPAITool
       SET Description = @desc, InputSchema = @schema, BindingType = N'Sql', BindingConfig = @binding,
           IsActive = 1, VersionNumber = VersionNumber + 1
     WHERE Code = N'detalle_liquidacion_bd';

/* 2) Habilitada SOLO para el chat del cliente. */
INSERT dbo.OPAIModelTool (ModelCode, ToolCode, [Order], IsEnabled)
SELECT N'AGENTE_CHAT_CLIENTE', N'detalle_liquidacion_bd',
       ISNULL((SELECT MAX(mt.[Order]) FROM dbo.OPAIModelTool mt WHERE mt.ModelCode = N'AGENTE_CHAT_CLIENTE'), 0) + 1, 1
 WHERE NOT EXISTS (SELECT 1 FROM dbo.OPAIModelTool mt
                    WHERE mt.ModelCode = N'AGENTE_CHAT_CLIENTE' AND mt.ToolCode = N'detalle_liquidacion_bd');

/* ---------------------------------------------------------------------------
   3) El prompt: como se explica un reembolso + el glosario (antes de "## Una sola pasada")
   --------------------------------------------------------------------------- */
DECLARE @ancla nvarchar(100) = N'## Una sola pasada';
DECLARE @seccion nvarchar(max) = N'## Explicar su reembolso: como la carta de liquidacion
Cuando el afiliado pregunte por que recibio lo que recibio, pida que le expliquen su
reembolso o no entienda un valor, usa `detalle_liquidacion_bd` con el numero de sobre y
el **NUMERO** de su contrato (`Numero` del contrato resuelto, el del carnet; NO el
codigo). Si vuelve vacia, el sobre todavia no se liquida: dilo asi, no como un error.

Explicalo en ESTE orden, que es el de la carta que recibe, y con ESTAS piezas (la
pantalla las dibuja como la carta; escribe solo las clases, sin estilos):

1. **Lo que recibe** (TotalARecibir), en grande, y la barra de en que se fue el presentado.
   En la barra pon el MONTO de cada tramo, sin signo; los tramos en cero no van:
```
<div class="md-recibe">
  <span class="md-rotulo">Recibe</span>
  <span class="md-valor">US$ 294,05</span>
  <span class="md-detalle">Se acreditan en su cuenta el 4 de julio de 2026</span>
</div>
<div class="md-barra">
  <span class="md-seg-reembolso">296,93</span>
  <span class="md-seg-copago">127,18</span>
  <span class="md-seg-deducible">0,00</span>
  <span class="md-seg-nocubierto">44,11</span>
  <span class="md-seg-servicio">2,88</span>
</div>
```
   md-seg-reembolso = ReembolsadoPorSaludsa; md-seg-copago = TotalCopago; md-seg-deducible
   = TotalDeducible; md-seg-nocubierto = TotalNoCubierto; md-seg-servicio = CopagoDeServicio.
   Si trae la cuenta o el banco (de `consultar_detalle_sobre`), ponlo en md-detalle; si no,
   solo la fecha.
2. **El resumen**, como una resta que se entiende (omite las filas en cero, salvo el
   presentado y el total):
```
<div class="md-resumen">
  <div><span class="md-rotulo">Valor presentado</span><span class="md-detalle">Total facturado por su atencion.</span><span class="md-valor">US$ 468,22</span></div>
  <div><span class="md-rotulo">(-) Valor no cubierto</span><span class="md-detalle">Valores fuera de cobertura. Ver el motivo abajo.</span><span class="md-valor">-US$ 44,11</span></div>
  <div><span class="md-rotulo">(-) Deducible</span><span class="md-detalle">Lo que se aplico a su deducible del ano.</span><span class="md-valor">-US$ 0,00</span></div>
  <div><span class="md-rotulo">(-) Su copago (30 %)</span><span class="md-detalle">Porcentaje del valor cubierto que asume usted.</span><span class="md-valor">-US$ 127,18</span></div>
  <div><span class="md-rotulo">(-) Copago de servicio</span><span class="md-detalle">Valor por la gestion de su reembolso.</span><span class="md-valor">-US$ 2,88</span></div>
  <div class="md-total"><span class="md-rotulo">Total a recibir</span><span class="md-valor">US$ 294,05</span></div>
</div>
```
3. **El detalle por factura**: una tabla por factura (prestador y numero de factura) con
   Concepto, Presentado, Cubierto, No cubierto, Copago y Valor a recibir (Pagado). Los
   conceptos vienen agrupados (p. ej. "servicios hospitalarios"): no inventes examenes ni
   medicamentos sueltos que no esten en las filas.
4. **Por que hay valores no cubiertos**: cada uno con su MotivoNoCubierto, tal cual
   (lo escribio el liquidador para el afiliado), dentro de:
```
<div class="md-motivos"><h4 class="md-h">Por que hay valores no cubiertos</h4><ul class="md-lista"><li><strong>Suministros no cubiertos (US$ 34,76)</strong>: gastos no cubiertos por condiciones del plan.</li></ul></div>
```
   Si dice "no quedo registrado el motivo", dilo con esas palabras y ofrece revisarlo por
   su ticket o por el 6020920; no adivines el motivo.
5. **Para su declaracion de impuestos**: el Valor sujeto a deduccion ante el SRI
   (ValorSujetoDeduccionSRI), que es todo lo que asumio en esta liquidacion.

**Antes de escribir un total, comprueba que la resta cuadra**: TotalPresentado -
TotalNoCubierto - TotalDeducible - TotalCopago - CopagoDeServicio = TotalARecibir. Si no
cuadra, no muestres un total que no sale de la herramienta: di que hay una diferencia y
que se revisara.

Los tres casos de siempre:
- **Con copago**: "su plan le cubre el 70 %; el 30 % restante es su copago".
- **Deducible sin completar** (todo lo cubierto fue a deducible y TotalARecibir es 0):
  "esta vez no recibe dinero porque lo cubierto se aplico a su deducible del ano; ese
  valor ya cuenta para completarlo". Con `consultar_deducible_contrato` di cuanto le falta.
- **Deducible parcial**: una parte fue al deducible y sobre el resto se aplico su copago.

El numero del reclamo es su **liquidacion** (N.o); el que empieza con NA es su
**solicitud**. Si pide la carta en PDF, ofrecele el enlace de la carta de liquidacion.

## Glosario: las palabras de su liquidacion
Cuando uses uno de estos terminos, usalo con ESTE significado. Si el afiliado pregunta
que es alguno, responde con esta definicion, en sus palabras y, si puedes, con el valor
de su propia liquidacion como ejemplo.

- **Arancel**: valor maximo que su plan reconoce por cada servicio medico, antes de aplicar deducible y copago.
- **Carencia**: tiempo que debe esperar, desde su ingreso al plan, para acceder a determinadas coberturas.
- **Copago**: parte del gasto cubierto que le corresponde pagar, segun las condiciones de su plan.
- **Copago de servicio**: cobro por gestionar su solicitud de reembolso.
- **Cosmetico**: producto o procedimiento cuyo objetivo principal es mejorar la apariencia, no tratar un problema de salud.
- **Deducible**: monto de los gastos cubiertos que debe asumir antes de que Saludsa empiece a cubrir sus gastos.
- **Exclusiones**: atenciones, enfermedades o gastos que su contrato indica expresamente que no tienen cobertura.
- **Fecha de acreditacion**: dia en que el dinero del reembolso ingresa a su cuenta bancaria.
- **Fecha de liquidacion**: dia en que Saludsa revisa y resuelve su solicitud de reembolso.
- **Homeopatico**: producto o tratamiento de medicina alternativa basado en sustancias preparadas mediante diluciones sucesivas.
- **Liquidacion**: numero con el que Saludsa identifica el calculo de su reembolso. Es distinto del numero de solicitud.
- **Monto maximo establecido**: limite de dinero o de atenciones que cubre su plan para el beneficio y periodo indicados.
- **Natural**: producto elaborado con sustancias de origen natural, como plantas o minerales.
- **Nivel de producto**: condicion de su plan que determina el valor maximo reconocido por cada servicio medico.
- **Nivel del prestador**: nivel asignado al medico o centro de salud que, junto con su plan, determina cuanto se reconoce por su atencion.
- **Preexistencia**: enfermedad o condicion de salud que conocia y tenia diagnostico medico antes de ingresar al plan.
- **Red abierta**: su plan permite atenderse dentro de su red habilitada o con medicos y centros sin convenio, con reembolso segun las condiciones de cobertura para cada red.
- **Red cerrada**: su plan cubre unicamente a los medicos y centros de su red habilitada. Si se atiende fuera de ella, no aplica reembolso.
- **Sin fines curativos**: servicio o producto que no tiene como objetivo principal tratar, controlar o prevenir un problema de salud.
- **Sin pertinencia medica**: gasto que, segun la evaluacion del caso y las guias medicas aplicables, no es necesario o no esta relacionado con la condicion de salud atendida.
- **Solicitud**: numero con el que identifica su tramite en la App y en sus comunicaciones. Empieza con NA.
- **Valor bonificado**: monto aprobado para su reembolso despues de aplicar las condiciones de su plan.
- **Valor cubierto**: valor del gasto que su plan reconoce, antes de aplicar deducible y copago.
- **Valor no cubierto**: parte del gasto presentado que supera el arancel de su plan o corresponde a gastos sin cobertura segun su contrato.
- **Valor presentado**: valor de los gastos facturados que presento para solicitar el reembolso.
- **Valor sujeto a deduccion ante el SRI**: valor de sus gastos de salud que puede usar como gasto deducible en su declaracion de impuesto a la renta.

';

UPDATE dbo.Agent
   SET SystemPrompt = STUFF(SystemPrompt, CHARINDEX(@ancla, SystemPrompt), 0, @seccion),
       ModifiedDate = SYSUTCDATETIME()
 WHERE Code = N'AGENTE_CHAT_CLIENTE'
   AND SystemPrompt IS NOT NULL
   AND CHARINDEX(@ancla, SystemPrompt) > 0
   AND CHARINDEX(N'## Explicar su reembolso', SystemPrompt) = 0;

/* ---------------------------------------------------------------------------
   4) consultar_ticket_sobre (Zendesk del chat): sin la NOTA INTERNA del broker y
      acotada a las personas del afiliado.
      - Devolvia NotaInternaZendesk ("Documentos no recuperados-...", "Reembolso
        completando el sobre-...") al chat del CLIENTE: las notas internas son para la
        auditoria, no para el afiliado. Se cambia por CompletaUnReembolsoAnterior (si/no).
      - Con un numero de sobre cualquiera devolvia ese sobre: el guardian anti-IDOR no
        valida numeros de sobre. Ahora filtra por @personas (lo rellena el ejecutor con
        las personas del contrato). Probado en el broker de produccion: NA-2964202 con
        sus personas = 1 fila; desde otro afiliado = 0 filas.
   --------------------------------------------------------------------------- */
DECLARE @queryTicket nvarchar(max) = N'SELECT TOP 5 s.NumeroSobre, ContratoDelSobre = s.CodigoContrato, PersonaDelSobre = s.NumeroPersonaBeneficiario, Ticket = NULLIF(s.NumeroTicketZendesk, 0), EstadoEnElBroker = s.Estado, Recibido = CONVERT(varchar(16), s.FechaCreacion, 120), UltimoMovimiento = CONVERT(varchar(16), s.FechaActualizacion, 120), CompletaUnReembolsoAnterior = CASE WHEN ISNULL(s.CompletaReembolsoAnterior, 0) = 1 THEN ''si'' ELSE ''no'' END, QueSignifica = CASE WHEN s.NumeroTicketZendesk IS NULL THEN ''Todavia no se creo el ticket de atencion de este sobre.'' ELSE ''Con este numero de ticket se puede ver el detalle de la atencion.'' END FROM dbo.Sobre s WITH (NOLOCK) WHERE (LEN(ISNULL(@numeroSobre,'''')) > 0 OR LEN(ISNULL(@contrato,'''')) > 0) AND (@numeroSobre IS NULL OR LEN(@numeroSobre) = 0 OR s.NumeroSobre = @numeroSobre) AND (@persona IS NULL OR LEN(@persona) = 0 OR s.NumeroPersonaBeneficiario = TRY_CAST(@persona AS int)) AND (@contrato IS NULL OR LEN(@contrato) = 0 OR s.CodigoContrato = TRY_CAST(@contrato AS int) OR LEN(ISNULL(@persona,'''')) > 0 OR LEN(ISNULL(@numeroSobre,'''')) > 0) AND (@personas IS NULL OR LEN(@personas) = 0 OR s.NumeroPersonaBeneficiario IN (SELECT TRY_CAST(LTRIM(RTRIM(value)) AS int) FROM STRING_SPLIT(@personas, '',''))) ORDER BY s.FechaCreacion DESC';

UPDATE dbo.OPAITool
   SET BindingConfig = (SELECT [connection] = N'SaludMessageBroker', maxRows = 5, query = @queryTicket FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
       VersionNumber = VersionNumber + 1
 WHERE Code = N'consultar_ticket_sobre'
   AND CONVERT(nvarchar(max), BindingConfig) NOT LIKE N'%@personas%';

/* 5) Verificacion */
SELECT t.Code, t.BindingType, t.IsActive, t.VersionNumber,
       EsJson = ISJSON(CONVERT(nvarchar(max), t.BindingConfig)),
       Conexion = JSON_VALUE(CONVERT(nvarchar(max), t.BindingConfig), '$.connection'),
       HabilitadaEnChat = CASE WHEN EXISTS (SELECT 1 FROM dbo.OPAIModelTool mt WHERE mt.ModelCode = N'AGENTE_CHAT_CLIENTE' AND mt.ToolCode = t.Code AND mt.IsEnabled = 1) THEN 'si' ELSE 'NO' END
  FROM dbo.OPAITool t
 WHERE t.Code = N'detalle_liquidacion_bd';

SELECT Code, VersionNumber,
       SinNotaInterna = CASE WHEN CONVERT(nvarchar(max), BindingConfig) LIKE N'%NotaInterna%' THEN 'AUN LA DEVUELVE' ELSE 'si' END,
       AcotadaALaPersona = CASE WHEN CONVERT(nvarchar(max), BindingConfig) LIKE N'%@personas%' THEN 'si' ELSE 'NO' END
  FROM dbo.OPAITool
 WHERE Code = N'consultar_ticket_sobre';

SELECT Code, LEN(SystemPrompt) AS LargoDelPrompt,
       TieneExplicar = CASE WHEN CHARINDEX(N'## Explicar su reembolso', SystemPrompt) > 0 THEN 'si' ELSE 'NO' END,
       TieneGlosario = CASE WHEN CHARINDEX(N'## Glosario: las palabras de su liquidacion', SystemPrompt) > 0 THEN 'si' ELSE 'NO' END,
       VecesAncla = (LEN(SystemPrompt) - LEN(REPLACE(SystemPrompt, @ancla, N''))) / LEN(@ancla)
  FROM dbo.Agent
 WHERE Code = N'AGENTE_CHAT_CLIENTE';
