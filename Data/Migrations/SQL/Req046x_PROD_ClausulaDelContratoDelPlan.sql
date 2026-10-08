-- ============================================================================
-- REQ-046x (PROD db-nexus-aud) — anexo_clausula devuelve las cláusulas del contrato DEL PLAN.
--
-- Causa raíz del caso 8e230106 (5-oct-2026): la carencia citada «pág. 17» era de OTRO contrato. La tool
-- filtraba por TIPO («Individual»), hay cuatro contratos de ese tipo y devolvía las cláusulas de todos sin
-- decir de cuál era cada una (TOP 25 por Id: las del contrato 2 salían primero). Medido en las 76 llamadas
-- del 28-sep al 5-oct: en 19 de las 24 cuyo plan tiene contrato vinculado venían cláusulas de un contrato
-- ajeno; con esta consulta, 0. Además buscaba la frase entera y distinguía tildes: 42 de 76 volvían vacías
-- («hospitalizacion», «carencia hospitalaria»); ahora busca palabra por palabra, sin tildes (35 → 38 con filas).
--
-- · Con codigoPlan de un plan que tiene contrato: solo ese contrato.
-- · Plan sin contrato vinculado (18 de 47 anexos) o sin codigoPlan: por tipo, como antes, pero cada fila
--   dice NombreContrato y VersionContrato.
-- La comparten AGENTE_AUDITOR_CASOS, AGENTE_AUDITOR_MEDICINA y AGENTE_CLAUDE. Sin caché: rige al instante.
-- Idempotente. Reversa: Req046x_PROD_ROLLBACK.sql
-- ============================================================================
SET XACT_ABORT ON;
BEGIN TRAN;
UPDATE dbo.OPAITool SET
  Description   = N'Cláusulas del contrato base DEL PLAN del cliente (título, texto y página) para citar la cláusula exacta. Pasa SIEMPRE el codigoPlan: devuelve solo las del contrato de ese plan. Si el plan no tiene contrato vinculado, trae las del tipoContrato, que pueden ser de varios contratos: cita NombreContrato y VersionContrato y advierte que el del plan no está vinculado. ''texto'' busca palabras sueltas (todas), sin importar tildes.',
  InputSchema   = N'{"type": "object", "properties": {"codigoPlan": {"type": "string", "description": "Código de plan del cliente (el mismo que usas en anexo_coberturas)."}, "tipoContrato": {"type": "string", "description": "Individual, Oncologico… Solo se usa si el plan no tiene contrato base vinculado. Opcional."}, "texto": {"type": "string", "description": "Palabras a buscar en el título o el texto de la cláusula, p. ej. ''carencia hospitalaria''. Opcional."}}, "required": ["codigoPlan"]}',
  BindingConfig = N'{"connection": "DefaultConnection", "maxRows": 25, "query": "SELECT TOP 25 c.Tipo AS TipoContrato, c.Nombre AS NombreContrato, c.Version AS VersionContrato, cl.Ordinal, cl.Numeral, cl.Literal, cl.Titulo, cl.Texto, cl.Pagina, cl.TextoOrigen FROM dbo.AnexoClausula cl JOIN dbo.AnexoContrato c ON c.Id = cl.ContratoId WHERE (cl.ContratoId IN (SELECT a.ContratoId FROM dbo.Anexo a WHERE a.IsActive = 1 AND a.CodigoPlan = @codigoPlan AND a.ContratoId IS NOT NULL) OR (NOT EXISTS (SELECT 1 FROM dbo.Anexo a WHERE a.IsActive = 1 AND a.CodigoPlan = @codigoPlan AND a.ContratoId IS NOT NULL) AND (@tipoContrato IS NULL OR LEN(@tipoContrato) = 0 OR c.Tipo = @tipoContrato))) AND NOT EXISTS (SELECT 1 FROM STRING_SPLIT(ISNULL(@texto, ''''), '' '') w WHERE LEN(w.value) >= 4 AND CHARINDEX(LEFT(w.value, 6) COLLATE Latin1_General_CI_AI, (ISNULL(cl.Titulo, '''') + '' '' + cl.Texto) COLLATE Latin1_General_CI_AI) = 0) ORDER BY cl.Id"}'
WHERE Code = 'anexo_clausula';
IF @@ROWCOUNT <> 1 THROW 50001, 'anexo_clausula no existe o hay más de una fila: no se cambia nada.', 1;
COMMIT;

SELECT Code, CASE WHEN CAST(BindingConfig AS nvarchar(max)) LIKE '%a.CodigoPlan = @codigoPlan%' THEN 'por contrato del plan' ELSE 'SIN CAMBIO' END AS Estado,
       CAST(InputSchema AS nvarchar(max)) AS InputSchema
FROM dbo.OPAITool WHERE Code = 'anexo_clausula';
