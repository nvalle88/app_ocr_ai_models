-- ============================================================
-- REQ-046n (PROD db-nexus-aud) — La tool consultar_ticket_sobre del chat cliente
-- fallaba SIEMPRE en producción: "Invalid column name 'FechaSla'".
--
-- Su consulta (bdd_MessageBroker.dbo.Sobre) saca el número de ticket del sobre y,
-- además, dos columnas de plazo (PlazoHasta, VencioElPlazo) calculadas con FechaSla.
-- FechaSla existe en el broker de PRUEBAS pero NO en el de producción (medido el
-- 29-sep-2026): SQL Server rechaza la consulta entera y el ticket —que sí existe—
-- nunca vuelve; consultar_atencion_ticket (Zendesk) nunca llega a correr.
--
-- Se quita SOLO ese fragmento, con REPLACE sobre la consulta guardada, para respetar
-- los cambios posteriores de Req040b/Req041a. Idempotente: si ya no está, no hace nada.
-- El plazo se puede volver a agregar el día que FechaSla llegue al broker de producción.
-- ============================================================
IF DB_NAME() <> N'db-nexus-aud'
BEGIN
    RAISERROR('Req046n solo permitido en db-nexus-aud. Abortado.', 16, 1);
    RETURN;
END;
SET NOCOUNT ON;

DECLARE @fragmento nvarchar(400) =
    N', PlazoHasta = CONVERT(varchar(16), s.FechaSla, 120), VencioElPlazo = CASE WHEN s.FechaSla IS NULL THEN NULL WHEN s.FechaSla < GETDATE() THEN ''SI'' ELSE ''no'' END';

SELECT Antes_ConFechaSla = COUNT(*) FROM dbo.OPAITool
 WHERE Code = 'consultar_ticket_sobre' AND BindingConfig LIKE N'%FechaSla%';

UPDATE dbo.OPAITool
   SET BindingConfig = REPLACE(CONVERT(nvarchar(max), BindingConfig), @fragmento, N'')
 WHERE Code = 'consultar_ticket_sobre'
   AND CHARINDEX(@fragmento, CONVERT(nvarchar(max), BindingConfig)) > 0;

SELECT Despues_ConFechaSla = COUNT(*) FROM dbo.OPAITool
 WHERE Code = 'consultar_ticket_sobre' AND BindingConfig LIKE N'%FechaSla%';
