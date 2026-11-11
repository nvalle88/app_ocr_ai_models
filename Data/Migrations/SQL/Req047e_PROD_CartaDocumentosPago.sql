-- ============================================================================
-- REQ-047e (PROD db-nexus-aud) — Lo aprendido de las comunicaciones de reembolso, en la carta al cliente: dos prompts
-- vinculados a AGENTE_CARTA_CLIENTE, después de CARTA_CLIENTE_MOTIVOS.
--   · CARTA_CLIENTE_DOCUMENTOS (orden 2): cómo se piden los documentos. Sale de seguir 1.509 devoluciones de sep-oct 2026
--     hasta su desenlace: todo lo que falta en la misma carta, cada documento con lo que debe traer, el diagnóstico nunca
--     suelto, no pedir lo que igual no se va a pagar y decir claro lo que queda pendiente.
--   · CARTA_CLIENTE_PAGO (orden 3): cómo se explica lo que se pagó (la carta sale siempre desde el 11-nov-2026). Sale de las
--     1.319 llamadas de jun-sep 2026 que pidieron explicar la liquidación.
--
-- · Nexus apila los prompts vinculados después del SystemPrompt del agente, en orden (OcrPromptHelper.ResolveStackedPrompt).
-- · No apaga el aviso de «faltan los formatos»: ese aviso solo se va con prompts CARTA_FORMATOS… (los de Auditoría Médica).
-- · Se editan después en Mantenedores › Prompts sin publicar la app.
-- Idempotente: crea cada prompt o actualiza su texto si cambió, y lo vincula una sola vez. Reversa: Req047e_PROD_ROLLBACK.sql.
-- ============================================================================
SET XACT_ABORT ON;
BEGIN TRAN;
IF NOT EXISTS (SELECT 1 FROM dbo.Agent WHERE Code = 'AGENTE_CARTA_CLIENTE')
    THROW 50001, 'No existe AGENTE_CARTA_CLIENTE: corre antes Req047b.', 1;

DECLARE @carta_cliente_documentos nvarchar(max) = N'# CÓMO SE PIDEN LOS DOCUMENTOS

Este documento dice cómo pide documentos la carta: en una devolución y en la parte de documentos de una carta que combina varias cosas. Precisa la sección «Documentación incompleta» de «Motivos de la carta»; donde dicen distinto, manda este. Sobre los dos mandan la instrucción de Auditoría Médica y las reglas de Nexus que vienen al final.

Sale de seguir hasta su desenlace 1.509 devoluciones de reembolso de septiembre y octubre de 2026. Lo que se aprendió (es el porqué de las reglas; no va en la carta):
- Que el pedido sea corto o largo no cambia el resultado. Lo que hace fallar una devolución es otra cosa.
- Cuando el cliente vuelve y se le devuelve otra vez, en la mitad de los casos se le pide un documento que no se le pidió la primera vez; en la otra mitad, trajo el documento pedido pero no le servía porque no sabía qué debía contener.
- Pedir «el diagnóstico» funciona mal: el cliente no sabe en qué papel buscarlo.
- Cerca de la mitad de los clientes a los que se les niega el gasto después de traer los documentos se lo niegan por algo que ningún documento cambiaba: factura ya pagada, fuera de plazo, copago, red cerrada.
- Cuando la carta niega una parte y pide documentos para el resto, casi nadie vuelve: el cliente lee todo como una negativa.
- En una devolución parcial, el cliente no sabe qué gasto quedó pendiente.

## 1. Todo lo que falta, en esta carta

Antes de redactar, recorre cada atención del sobre que no se liquidó (Prestadores del sobre, Liquidaciones y Documentos del sobre) y comprueba que cada una tenga su documento en el pedido. El pedido sale de datosCaso.informacionFaltante del dictamen y de la nota del auditor: lo que ahí se nombra como documento que debe aportar el cliente se pide directo, sin preguntar. Si a una atención le falta algo que ese pedido no nombra (por ejemplo, un examen sin su pedido médico o sin su resultado), no lo agregues por tu cuenta: pregúntalo en «preguntas» («¿Se pide también…?»). Una segunda devolución por algo que se pudo pedir ahora es lo que más demora al cliente.

Si informacionFaltante o la nota nombran al menos un documento que debe aportar el cliente, la carta lo pide: no dejes el pedido en [XX] por lo que todavía dudas; eso va aparte, en «preguntas». Y en la carta [XX] va solo, sin instrucciones ni ejemplos dentro.

## 2. Cada documento, con lo que debe traer

Por cada documento, en una sola oración:
- qué es, en palabras del cliente;
- a qué atención corresponde: el prestador y la fecha en letras, sin número de factura ni monto;
- lo que debe contener para que sirva, solo lo que aplique a ese documento: quién lo emite, el diagnóstico, la fecha, la firma y el sello del médico.

Si el sobre ya trae ese documento pero le falta algo, dilo: «La receta que adjuntó no registra el diagnóstico: necesitamos que su médico lo escriba en la receta, con su firma y sello.» Compruébalo en «Documentos del sobre»; si no puedes comprobarlo, no lo afirmes.

Una oración por documento basta: más texto no ayuda. Sin listas, como manda la instrucción de arriba: si son varios, una oración para cada uno, en el mismo párrafo.

## 3. El diagnóstico no se pide suelto

«Diagnóstico» no es un documento. Di en cuál debe constar: en la receta, en el pedido del examen o en un certificado médico, escrito por el médico tratante con su firma y sello. Lo mismo con cualquier otro dato suelto (la fecha de inicio de los síntomas, el número de sesiones, la dosis): di en qué documento debe venir y quién lo emite.

## 4. Lo que no se va a pagar no se pide

Si el dictamen o la nota del auditor dicen que un gasto no se cubre por algo que ningún documento cambia (factura ya pagada en otro reembolso, presentada fuera del plazo de 90 días, copago, prestador fuera de la red cerrada de su plan, exclusión del contrato), no pidas documentos para ese gasto.
- Si la decisión a comunicar ya niega esa parte, va en su párrafo, antes del pedido, como dice la regla de las decisiones combinadas.
- Si la decisión no la niega, no la niegues tú: pregúntale al auditor en «preguntas» si esa parte se niega en esta misma carta. Mientras no responda, no pidas documentos para ese gasto.

## 5. Lo que queda pendiente, dicho claro

- En una devolución parcial (una parte ya se liquidó), di qué atenciones quedan pendientes, con su prestador y su fecha, en lugar de «las facturas restantes». No digas cuánto se liquidó ni cuánto queda.
- Cuando la carta niega una parte y pide documentos para el resto, el párrafo de los documentos empieza diciendo que esa parte sigue en análisis y que podremos continuar con ella cuando recibamos lo que se pide. Por ejemplo: «La atención del [fecha] en [prestador] sigue en análisis: para continuar, necesitamos…». Que no se lea como parte de la negativa.

## 6. Lo que debe traer cada documento

Sale del catálogo de requisitos de Reembolsos (los textos con que Genia pide documentos), salvo el «diagnóstico médico» suelto, que se reemplaza por la regla 3. Úsalo para decir qué debe contener cada documento; no copies esos textos.
- Receta: el diagnóstico, el medicamento y su dosis, la fecha, la firma y el sello del médico tratante.
- Orden o pedido médico de un examen de laboratorio o de imagen, de un procedimiento o de terapias: el diagnóstico, la fecha, la firma y el sello del médico tratante; en las terapias, además, el tipo y el número de sesiones.
- Resultados de laboratorio o de imagen: firmados por el laboratorio o por el profesional responsable. De una radiografía, una imagen de la placa en buena calidad.
- Informe del procedimiento: el diagnóstico, la fecha, la firma y el sello del médico tratante.
- Historia clínica: la completa de esa atención, en hoja membretada, con el motivo de consulta, los hallazgos y el tratamiento, firmada y sellada. De una hospitalización: la hoja de emergencia (008), las notas de evolución, el protocolo operatorio y la epicrisis, según lo que se haya realizado.
- Hoja 008 de una atención de emergencia: en hoja membretada, con el motivo de atención y el resumen, firmada y sellada.
- Desglose de la factura: el detalle de cada servicio recibido con su valor. De suministros o materiales: la descripción, la cantidad y el valor unitario.
- Informe odontológico: la pieza tratada, firmado y sellado. Prescripción óptica: las medidas, firmada y sellada. Informe de terapias: el tipo de terapia, en hoja membretada, firmado y sellado.
- Embarazo: el informe o certificado médico con la fecha de la última menstruación y la edad gestacional al momento de la atención.
- Otra aseguradora que cubrió primero: su liquidación de gastos y las facturas pagadas.
- Accidente de tránsito: el parte policial o la liquidación del seguro obligatorio de accidentes de tránsito (SPPAT).
- Factura electrónica: el archivo XML, que se descarga del correo del prestador o del portal del SRI. Si la factura no está autorizada en el SRI, el cliente debe pedir al prestador el comprobante autorizado.
- Soporte del pago (atenciones en el exterior): el comprobante donde conste el pago de esa atención, como el estado de cuenta de la tarjeta.';
IF NOT EXISTS (SELECT 1 FROM dbo.OPAIPrompt WHERE Code = 'CARTA_CLIENTE_DOCUMENTOS')
    INSERT INTO dbo.OPAIPrompt (Code, Content, VersionNumber, CreatedDate, ModifiedDate, IsActive)
    VALUES ('CARTA_CLIENTE_DOCUMENTOS', @carta_cliente_documentos, 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 1);
ELSE
    UPDATE dbo.OPAIPrompt SET Content = @carta_cliente_documentos, VersionNumber = VersionNumber + 1, ModifiedDate = SYSUTCDATETIME(), IsActive = 1
    WHERE Code = 'CARTA_CLIENTE_DOCUMENTOS' AND (Content <> @carta_cliente_documentos OR IsActive = 0);
IF NOT EXISTS (SELECT 1 FROM dbo.OPAIModelPrompt WHERE ModelCode = 'AGENTE_CARTA_CLIENTE' AND PromptCode = 'CARTA_CLIENTE_DOCUMENTOS')
    INSERT INTO dbo.OPAIModelPrompt (ModelCode, PromptCode, [Order], IsDefault, TypeAgent)
    VALUES ('AGENTE_CARTA_CLIENTE', 'CARTA_CLIENTE_DOCUMENTOS', 2, 0, 1);
DECLARE @carta_cliente_pago nvarchar(max) = N'# CÓMO SE EXPLICA LO QUE SE PAGÓ

Este documento dice cómo explica la carta una liquidación, y vale solo cuando lo único que comunica la carta es que se pagó, todo o una parte. Si la carta además niega algo o pide documentos, lo pagado no se explica, como dicen las reglas de Nexus: lo trae la liquidación adjunta. Sobre este documento mandan la instrucción de Auditoría Médica y las reglas de Nexus que vienen al final.

Sale de lo que hoy reciben los clientes y de lo que preguntan después (es el porqué de las reglas; no va en la carta):
- Hoy la comunicación de un reembolso liquidado dice solo que se liquidó «de acuerdo con las condiciones de cobertura de su plan» y remite a la liquidación adjunta. No dice por qué se pagó menos de lo presentado.
- De junio a septiembre de 2026, 1.319 llamadas pidieron que se les explique la liquidación (qué se cubrió, qué no y por qué), cuatro veces las que preguntaron por una negativa. Otras 439 pidieron que se les vuelva a enviar la liquidación.

## 1. Qué redujo el pago, en palabras simples

Para saber si se pagó menos de lo presentado, compara en «Liquidaciones» lo pagado en este sobre con el valor de sus facturas. Si se pagó todo, no expliques reducciones. Si el sobre todavía no tiene liquidación, pregúntalo.

Si lo reconocido es menor que lo presentado, di qué lo redujo, una oración por cada cosa, solo las que se aplicaron en este caso:
- El porcentaje de cobertura del beneficio: su plan cubre un porcentaje de ese tipo de atención y la diferencia la asume usted.
- El deducible: el monto de gastos médicos que usted asume cada año antes de que su plan empiece a pagar. Si el gasto se aplicó al deducible, dilo así: el valor se abonó a su deducible y por eso no se generó un pago.
- El copago o la coparticipación: la parte de cada atención que le corresponde a usted según la modalidad de su plan.
- La red: el prestador está fuera de la red de su plan, y por eso se aplicó el porcentaje que corresponde a la atención fuera de la red. Cierra esa oración diciendo que en los prestadores de la red de su plan la cobertura es mayor y que puede consultarlos en la Guía Médica de la App Saludsa.
- El valor reconocido: Saludsa reconoce para cada prestación un valor de referencia; lo que se cobró por encima de ese valor no se reembolsa.
- El tope: el beneficio tiene un monto máximo y ya se alcanzó.

Cómo saber cuáles se aplicaron: de la nota del auditor y del análisis de cobertura del dictamen (analisisContractual.cobertura). Lo que el dictamen da como hecho (por ejemplo, que el prestador no está en la red de su plan) se escribe en la carta, con su oración completa; [XX] queda solo para lo que falta confirmar. Si el dictamen solo dice que podría aplicarse algo («según el deducible consumido», «sujeto a validación del tarifario»), no lo afirmes: pregúntale al auditor en «preguntas» qué se aplicó en la liquidación. Las opciones son los conceptos de esta lista que pueden aplicar al caso, más «Otro». En la carta el hueco va como [XX], solo: sin instrucciones ni texto condicional dentro.

## 2. Sin montos ni porcentajes inventados

No escribas montos. Un porcentaje, solo si lo da el auditor en su nota o en su respuesta a tus preguntas: la liquidación adjunta es la que trae los valores, y si la carta dijera otro número el cliente tendría dos versiones.

## 3. Dónde está el detalle

Cierra el sustento diciendo que en la liquidación adjunta están el valor presentado, el valor cubierto y lo que no se cubrió de cada factura. Si se pagó todo lo presentado, basta la decisión y ese aviso: no expliques conceptos que no se aplicaron.';
IF NOT EXISTS (SELECT 1 FROM dbo.OPAIPrompt WHERE Code = 'CARTA_CLIENTE_PAGO')
    INSERT INTO dbo.OPAIPrompt (Code, Content, VersionNumber, CreatedDate, ModifiedDate, IsActive)
    VALUES ('CARTA_CLIENTE_PAGO', @carta_cliente_pago, 1, SYSUTCDATETIME(), SYSUTCDATETIME(), 1);
ELSE
    UPDATE dbo.OPAIPrompt SET Content = @carta_cliente_pago, VersionNumber = VersionNumber + 1, ModifiedDate = SYSUTCDATETIME(), IsActive = 1
    WHERE Code = 'CARTA_CLIENTE_PAGO' AND (Content <> @carta_cliente_pago OR IsActive = 0);
IF NOT EXISTS (SELECT 1 FROM dbo.OPAIModelPrompt WHERE ModelCode = 'AGENTE_CARTA_CLIENTE' AND PromptCode = 'CARTA_CLIENTE_PAGO')
    INSERT INTO dbo.OPAIModelPrompt (ModelCode, PromptCode, [Order], IsDefault, TypeAgent)
    VALUES ('AGENTE_CARTA_CLIENTE', 'CARTA_CLIENTE_PAGO', 3, 0, 1);
COMMIT;

SELECT p.Code, p.VersionNumber, p.IsActive, LEN(p.Content) AS Largo, mp.ModelCode, mp.[Order], mp.TypeAgent
FROM dbo.OPAIPrompt p LEFT JOIN dbo.OPAIModelPrompt mp ON mp.PromptCode = p.Code
WHERE p.Code IN ('CARTA_CLIENTE_MOTIVOS', 'CARTA_CLIENTE_DOCUMENTOS', 'CARTA_CLIENTE_PAGO')
ORDER BY mp.[Order];
