-- ============================================================
-- Atención al cliente — LO QUE SE ANALIZÓ EN CADA ATENCIÓN (REQ pendiente de número). Requiere AtencionCliente01.
--   Foto     — lo que mostraba cada parte de la ficha en ese momento (datos en JSON compacto): el historial del análisis y la
--              caché para reabrir rápido. Retención propuesta: 90 días (la borra un trabajo aparte; aquí no se borra nada).
--   Resumen  — cada resumen con IA: qué dijo, con qué modelo, cuántos tokens y qué fuentes no respondieron.
--   Evento   — lo que hizo el asesor en la atención: abrió un cajón, vio un documento, buscó en el tarifario…
--   Esquema «atencion». Base: la de Identity (DefaultConnection). Solo CREA; si ya existe, no la toca.
-- ============================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;

IF SCHEMA_ID(N'atencion') IS NULL
    EXEC (N'CREATE SCHEMA atencion AUTHORIZATION dbo');

IF OBJECT_ID(N'atencion.Foto', N'U') IS NULL
BEGIN
    CREATE TABLE atencion.Foto
    (
        Id          bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_Foto PRIMARY KEY,
        AtencionId  bigint         NULL CONSTRAINT FK_Foto_Atencion REFERENCES atencion.Atencion (Id),
        Usuario     nvarchar(256)  NOT NULL,
        Persona     int            NOT NULL,
        Contrato    int            NULL,
        Parte       varchar(40)    NOT NULL,              -- Reembolsos, Autorizaciones, Pagos, FichaPlan, Ticket…
        Estado      varchar(10)    NOT NULL,              -- ok | falla | vacia
        DuracionMs  int            NULL,
        Datos       nvarchar(max)  NULL,                  -- JSON compacto de lo que se mostró (sin documentos)
        Fecha       datetime2(0)   NOT NULL CONSTRAINT DF_Foto_Fecha DEFAULT (sysutcdatetime()),
        CONSTRAINT CK_Foto_Estado CHECK (Estado IN ('ok', 'falla', 'vacia'))
    );
    CREATE INDEX IX_Foto_Persona ON atencion.Foto (Persona, Parte, Fecha DESC) INCLUDE (Contrato, Estado);
    CREATE INDEX IX_Foto_Atencion ON atencion.Foto (AtencionId) WHERE AtencionId IS NOT NULL;
END;

IF OBJECT_ID(N'atencion.Resumen', N'U') IS NULL
BEGIN
    CREATE TABLE atencion.Resumen
    (
        Id             bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_Resumen PRIMARY KEY,
        AtencionId     bigint         NULL CONSTRAINT FK_Resumen_Atencion REFERENCES atencion.Atencion (Id),
        Usuario        nvarchar(256)  NOT NULL,
        Persona        int            NOT NULL,
        Contrato       int            NULL,
        Modelo         varchar(80)    NULL,
        TokensEntrada  int            NULL,
        TokensSalida   int            NULL,
        Temas          nvarchar(max)  NULL,               -- JSON: [{tono, titulo, texto, cajon}]
        Decirle        nvarchar(max)  NULL,
        SinLeer        nvarchar(400)  NULL,               -- las fuentes que no respondieron al armarlo
        Fecha          datetime2(0)   NOT NULL CONSTRAINT DF_Resumen_Fecha DEFAULT (sysutcdatetime())
    );
    CREATE INDEX IX_Resumen_Persona ON atencion.Resumen (Persona, Contrato, Fecha DESC);
    CREATE INDEX IX_Resumen_Usuario ON atencion.Resumen (Usuario, Fecha DESC) INCLUDE (TokensEntrada, TokensSalida);
END;

IF OBJECT_ID(N'atencion.Evento', N'U') IS NULL
BEGIN
    CREATE TABLE atencion.Evento
    (
        Id          bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_Evento PRIMARY KEY,
        AtencionId  bigint         NULL CONSTRAINT FK_Evento_Atencion REFERENCES atencion.Atencion (Id),
        Usuario     nvarchar(256)  NOT NULL,
        Persona     int            NULL,
        Tipo        varchar(40)    NOT NULL,              -- abrir_cajon | ver_documento | buscar_tarifario | buscar_red | …
        Detalle     nvarchar(1000) NULL,
        Fecha       datetime2(0)   NOT NULL CONSTRAINT DF_Evento_Fecha DEFAULT (sysutcdatetime())
    );
    CREATE INDEX IX_Evento_Atencion ON atencion.Evento (AtencionId, Fecha) WHERE AtencionId IS NOT NULL;
    CREATE INDEX IX_Evento_Usuario ON atencion.Evento (Usuario, Fecha DESC);
END;

SELECT s.name AS Esquema, t.name AS Tabla, SUM(p.rows) AS Filas
FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0, 1)
WHERE s.name = N'atencion'
GROUP BY s.name, t.name;
