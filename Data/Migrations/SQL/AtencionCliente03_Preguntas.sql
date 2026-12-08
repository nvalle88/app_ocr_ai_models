-- ============================================================
-- Atención al cliente — LAS PREGUNTAS DEL ASESOR A LA IA durante la atención (REQ pendiente de número). Requiere AtencionCliente01.
--   Pregunta — cada pregunta del chat «Pregúntale a Nexus» de la ficha: qué preguntó, qué respondió, en qué cajón se verifica,
--              con qué modelo y cuántos tokens. Al reabrir la atención, la conversación sigue ahí.
--   Esquema «atencion». Base: la de Identity (DefaultConnection). Solo CREA; si ya existe, no la toca.
-- ============================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;

IF SCHEMA_ID(N'atencion') IS NULL
    EXEC (N'CREATE SCHEMA atencion AUTHORIZATION dbo');

IF OBJECT_ID(N'atencion.Pregunta', N'U') IS NULL
BEGIN
    CREATE TABLE atencion.Pregunta
    (
        Id             bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_Pregunta PRIMARY KEY,
        AtencionId     bigint         NULL CONSTRAINT FK_Pregunta_Atencion REFERENCES atencion.Atencion (Id),
        Usuario        nvarchar(256)  NOT NULL,
        Persona        int            NOT NULL,
        Contrato       int            NULL,
        Texto          nvarchar(600)  NOT NULL,              -- lo que preguntó el asesor
        Respuesta      nvarchar(max)  NULL,
        Cajon          varchar(40)    NULL,                  -- dónde se verifica: Reembolsos, Autorizaciones, Pagos…
        Modelo         varchar(80)    NULL,
        TokensEntrada  int            NULL,
        TokensSalida   int            NULL,
        DuracionMs     int            NULL,
        Fecha          datetime2(0)   NOT NULL CONSTRAINT DF_Pregunta_Fecha DEFAULT (sysutcdatetime())
    );
    CREATE INDEX IX_Pregunta_Atencion ON atencion.Pregunta (AtencionId, Fecha) WHERE AtencionId IS NOT NULL;
    CREATE INDEX IX_Pregunta_Persona ON atencion.Pregunta (Persona, Fecha DESC) INCLUDE (Usuario);
END;

SELECT s.name AS Esquema, t.name AS Tabla, SUM(p.rows) AS Filas
FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0, 1)
WHERE s.name = N'atencion'
GROUP BY s.name, t.name;
