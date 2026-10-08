/* =============================================================================
   REQ-046q - Chat del cliente: la barra de la carta suma lo presentado, y la
              columna de la tabla por factura se llama "Reembolsado"
   -----------------------------------------------------------------------------
   Probado de punta a punta con NA-2979944 (presentado 100, no cubierto 65,
   copago 10,50, copago de servicio 3,38, recibe 21,12). Dos defectos, los dos
   de la plantilla de REQ-046p, no del modelo:

   1) La barra decia md-seg-reembolso = ReembolsadoPorSaludsa. Ese valor todavia
      incluye el copago de servicio, que tiene su propio tramo: la barra salia
      24,50 + 10,50 + 65 + 3,38 = 103,38 sobre 100. El ejemplo de la plantilla
      tenia el mismo error (296,93 + 127,18 + 44,11 + 2,88 = 471,10 sobre 468,22).
      El tramo azul es TotalARecibir; asi los tramos suman el TotalPresentado.

   2) La tabla por factura pedia la columna "Valor a recibir (Pagado)", y el
      modelo la titulo RECIBE con 24,50 mientras arriba decia que recibe 21,12.
      Medido en produccion (reclamos NA- liquidados, ultimos 30 dias): de 17.850
      reclamos con copago de servicio, en 17.839 (99,9 %) las lineas (Lr04
      ValorPagado) suman el BONIFICADO de la cabecera y en NINGUNO el pagado. El
      copago de servicio se descuenta una sola vez, del total. La columna es
      "Reembolsado".

   Solo reemplaza texto del prompt de AGENTE_CHAT_CLIENTE, y solo si cada
   fragmento viejo esta UNA vez y el nuevo aun no esta. Idempotente.
   ============================================================================= */
IF DB_NAME() NOT IN ('db-nexus-test', 'db-nexus-aud')
BEGIN
    DECLARE @actual sysname = DB_NAME();
    RAISERROR('Migracion para db-nexus-test o db-nexus-aud. Base actual: %s', 16, 1, @actual);
    RETURN;
END
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @ejemploViejo nvarchar(200) = N'<span class="md-seg-reembolso">296,93</span>';
DECLARE @ejemploNuevo nvarchar(200) = N'<span class="md-seg-reembolso">294,05</span>';

DECLARE @tramoViejo nvarchar(200) = N'md-seg-reembolso = ReembolsadoPorSaludsa;';
DECLARE @tramoNuevo nvarchar(400) = N'md-seg-reembolso = TotalARecibir (lo que llega a su cuenta; NO ReembolsadoPorSaludsa, que todavia incluye el copago de servicio y lo contaria dos veces). Los tramos suman el TotalPresentado;';

DECLARE @columnaVieja nvarchar(200) = N'Copago y Valor a recibir (Pagado).';
DECLARE @columnaNueva nvarchar(600) = N'Copago y Reembolsado (el Pagado de la fila). Esa columna NO se llama "Recibe" ni "Valor a recibir": el copago de servicio se descuenta una sola vez del total, no por linea, asi que la columna suma el ReembolsadoPorSaludsa y no lo que recibe.';

BEGIN TRAN;

UPDATE dbo.Agent
   SET SystemPrompt = REPLACE(REPLACE(REPLACE(SystemPrompt,
                          @ejemploViejo, @ejemploNuevo),
                          @tramoViejo,   @tramoNuevo),
                          @columnaVieja, @columnaNueva),
       ModifiedDate = SYSUTCDATETIME()
 WHERE Code = N'AGENTE_CHAT_CLIENTE'
   AND (LEN(SystemPrompt) - LEN(REPLACE(SystemPrompt, @ejemploViejo, N''))) / LEN(@ejemploViejo) = 1
   AND (LEN(SystemPrompt) - LEN(REPLACE(SystemPrompt, @tramoViejo,   N''))) / LEN(@tramoViejo)   = 1
   AND (LEN(SystemPrompt) - LEN(REPLACE(SystemPrompt, @columnaVieja, N''))) / LEN(@columnaVieja) = 1
   AND CHARINDEX(@tramoNuevo, SystemPrompt) = 0;

IF @@ROWCOUNT NOT IN (0, 1)
BEGIN
    ROLLBACK;
    RAISERROR('Se iba a cambiar mas de un agente: se deshace.', 16, 1);
    RETURN;
END

COMMIT;

/* Verificacion */
SELECT Code, LEN(SystemPrompt) AS LargoDelPrompt,
       TramoCorregido   = CASE WHEN CHARINDEX(@tramoNuevo,   SystemPrompt) > 0 THEN 'si' ELSE 'NO' END,
       EjemploCorregido = CASE WHEN CHARINDEX(@ejemploNuevo, SystemPrompt) > 0 THEN 'si' ELSE 'NO' END,
       ColumnaCorregida = CASE WHEN CHARINDEX(@columnaNueva, SystemPrompt) > 0 THEN 'si' ELSE 'NO' END,
       QuedanViejos     = CASE WHEN CHARINDEX(@tramoViejo, SystemPrompt) + CHARINDEX(@ejemploViejo, SystemPrompt)
                                  + CHARINDEX(@columnaVieja, SystemPrompt) > 0 THEN 'SI' ELSE 'no' END
  FROM dbo.Agent
 WHERE Code = N'AGENTE_CHAT_CLIENTE';
