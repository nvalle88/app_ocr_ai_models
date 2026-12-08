-- ============================================================
-- Atención al cliente — LAS ATENCIONES (REQ pendiente de número).
--   Una atención = un asesor atendiendo a una persona: empieza cuando elige el ticket de Zendesk de la llamada (o «sin
--   ticket»), queda abierta mientras trabaja y termina cuando la cierra. Si cambia de ticket, la atención es la misma y el
--   cambio queda en su historial (AtencionTicket).
--   Esquema propio «atencion», para no mezclarse con las tablas de Auditoría (dbo).
--   Base: la de Identity (DefaultConnection) — en producción db-nexus-aud; en local, LocalDB. Solo CREA; si ya existe, no la toca.
--   Ejecutar en producción: el DBA, con su ventana. Rollback: AtencionCliente01_ROLLBACK.sql.
-- ============================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;   -- el índice filtrado lo exige
SET ANSI_NULLS ON;

IF SCHEMA_ID(N'atencion') IS NULL
    EXEC (N'CREATE SCHEMA atencion AUTHORIZATION dbo');

IF OBJECT_ID(N'atencion.Atencion', N'U') IS NULL
BEGIN
    CREATE TABLE atencion.Atencion
    (
        Id         bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_Atencion PRIMARY KEY,
        Usuario    nvarchar(256)  NOT NULL,                -- el asesor (usuario de Nexus)
        Persona    int            NOT NULL,                -- Cl03Personas.PersonaNumero en Armonix
        Nombre     nvarchar(200)  NULL,                    -- cómo se llamaba al atenderla (para la lista, sin ir a Armonix)
        Documento  varchar(20)    NULL,
        Contrato   int            NULL,                    -- el contrato que mostraba la ficha al iniciar
        Ticket     bigint         NULL,                    -- el ticket de Zendesk que se atiende ahora; NULL = sin ticket
        Estado     varchar(12)    NOT NULL CONSTRAINT DF_Atencion_Estado DEFAULT ('abierta'),   -- abierta | cerrada | vencida
        Inicio     datetime2(0)   NOT NULL CONSTRAINT DF_Atencion_Inicio DEFAULT (sysutcdatetime()),
        Fin        datetime2(0)   NULL,
        CONSTRAINT CK_Atencion_Estado CHECK (Estado IN ('abierta', 'cerrada', 'vencida'))
    );
    -- Las del asesor (su lista y su atención abierta con una persona) y quién más atiende un ticket.
    CREATE INDEX IX_Atencion_Usuario ON atencion.Atencion (Usuario, Inicio DESC) INCLUDE (Persona, Ticket, Estado, Nombre, Documento);
    CREATE INDEX IX_Atencion_Ticket ON atencion.Atencion (Ticket) INCLUDE (Usuario, Estado, Inicio) WHERE Ticket IS NOT NULL;
END;

IF OBJECT_ID(N'atencion.AtencionTicket', N'U') IS NULL
BEGIN
    -- El historial de tickets de la atención: con qué ticket empezó y cada cambio (Hasta = cuando se dejó).
    CREATE TABLE atencion.AtencionTicket
    (
        Id          bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_AtencionTicket PRIMARY KEY,
        AtencionId  bigint         NOT NULL CONSTRAINT FK_AtencionTicket_Atencion REFERENCES atencion.Atencion (Id),
        Ticket      bigint         NULL,                   -- NULL = sin ticket
        Desde       datetime2(0)   NOT NULL CONSTRAINT DF_AtencionTicket_Desde DEFAULT (sysutcdatetime()),
        Hasta       datetime2(0)   NULL
    );
    CREATE INDEX IX_AtencionTicket_Atencion ON atencion.AtencionTicket (AtencionId, Desde);
END;

-- Verificación: las dos tablas y sus filas.
SELECT s.name AS Esquema, t.name AS Tabla, SUM(p.rows) AS Filas
FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0, 1)
WHERE s.name = N'atencion'
GROUP BY s.name, t.name;
