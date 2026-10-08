-- ROLLBACK de REQ-046x: anexo_clausula vuelve EXACTAMENTE a como estaba en producción el 5-oct-2026
-- (valores leídos de db-nexus-aud antes del cambio, incluida su codificación).
SET XACT_ABORT ON;
BEGIN TRAN;
UPDATE dbo.OPAITool SET
  Description   = N'ClÃƒÂ¡usulas del contrato base (ordinal, numeral, literal, tÃƒÂ­tulo, texto) para citar la clÃƒÂ¡usula exacta. Filtra por tipo de contrato o por texto.',
  InputSchema   = N'{"type":"object","properties":{"tipoContrato":{"type":"string","description":"Individual, Tradicional, OptimusPlus, Oncologico... Opcional."},"texto":{"type":"string","description":"Texto o tema a buscar dentro de las clÃƒÂ¡usulas. Opcional."}}}',
  BindingConfig = N'{"connection":"DefaultConnection","maxRows":25,"query":"SELECT TOP 25 c.Tipo AS TipoContrato, cl.Ordinal, cl.Numeral, cl.Literal, cl.Titulo, cl.Texto, cl.Pagina, cl.TextoOrigen FROM dbo.AnexoClausula cl JOIN dbo.AnexoContrato c ON c.Id = cl.ContratoId WHERE (@tipoContrato IS NULL OR LEN(@tipoContrato) = 0 OR c.Tipo = @tipoContrato) AND (@texto IS NULL OR LEN(@texto) = 0 OR CHARINDEX(@texto, cl.Texto) > 0 OR CHARINDEX(@texto, cl.Titulo) > 0) ORDER BY cl.Id"}'
WHERE Code = 'anexo_clausula';
IF @@ROWCOUNT <> 1 THROW 50001, 'anexo_clausula no existe o hay más de una fila: no se cambia nada.', 1;
COMMIT;
