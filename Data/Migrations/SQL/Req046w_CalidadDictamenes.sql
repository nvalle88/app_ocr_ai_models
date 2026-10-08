-- ============================================================
-- REQ-046w — Revisión humana de los dictámenes de Auditoría de Casos.
--   Versiones del dictamen (regenerar ya no borra el anterior), la revisión de cada persona
--   sección por sección, las citas marcadas como falsas, la revisión de las respuestas del
--   «Pregúntale al caso» y los casos de control con sus corridas.
--   Base: la de Identity (DefaultConnection). Solo CREA; si una tabla ya existe, no la toca.
--   Lo único que agrega fuera de sus tablas: la funcionalidad CALIDAD al rol Supervisor
--   (si el rol existe y aún no la tiene).
-- ============================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF OBJECT_ID(N'dbo.DictamenVersion', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.DictamenVersion
    (
        Id                   int IDENTITY(1,1) NOT NULL CONSTRAINT PK_DictamenVersion PRIMARY KEY,
        CaseCode             uniqueidentifier  NOT NULL,
        Numero               int               NOT NULL,
        ExecutionId          bigint            NULL,
        Json                 nvarchar(max)     NOT NULL,
        Resolucion           nvarchar(80)      NULL,
        Confianza            nvarchar(20)      NULL,
        RiesgoLegal          nvarchar(20)      NULL,
        Agente               nvarchar(60)      NULL,
        PromptHuella         nvarchar(64)      NULL,
        HerramientasConFalla nvarchar(max)     NULL,
        GeneradoPor          nvarchar(256)     NULL,
        FechaHora            datetime2(0)      NOT NULL CONSTRAINT DF_DictamenVersion_FechaHora DEFAULT (sysutcdatetime())
    );
    CREATE UNIQUE INDEX UX_DictamenVersion_Caso_Numero ON dbo.DictamenVersion (CaseCode, Numero);
    PRINT 'dbo.DictamenVersion creada.';
END

IF OBJECT_ID(N'dbo.RevisionDictamen', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.RevisionDictamen
    (
        Id           int IDENTITY(1,1) NOT NULL CONSTRAINT PK_RevisionDictamen PRIMARY KEY,
        VersionId    int               NOT NULL CONSTRAINT FK_RevisionDictamen_Version REFERENCES dbo.DictamenVersion (Id),
        CaseCode     uniqueidentifier  NOT NULL,
        Usuario      nvarchar(256)     NOT NULL,
        Nombre       nvarchar(200)     NULL,
        EsSupervisor bit               NOT NULL CONSTRAINT DF_RevisionDictamen_EsSupervisor DEFAULT (0),
        VeredictoIa  nvarchar(80)      NULL,
        Veredicto    nvarchar(80)      NOT NULL,
        Discrepa     bit               NOT NULL CONSTRAINT DF_RevisionDictamen_Discrepa DEFAULT (0),
        Comentario   nvarchar(max)     NULL,
        FechaHora    datetime2(0)      NOT NULL CONSTRAINT DF_RevisionDictamen_FechaHora DEFAULT (sysutcdatetime()),
        Modificado   datetime2(0)      NULL
    );
    CREATE UNIQUE INDEX UX_RevisionDictamen_Version_Usuario ON dbo.RevisionDictamen (VersionId, Usuario);
    CREATE INDEX IX_RevisionDictamen_Caso ON dbo.RevisionDictamen (CaseCode);
    PRINT 'dbo.RevisionDictamen creada.';
END

IF OBJECT_ID(N'dbo.RevisionSeccion', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.RevisionSeccion
    (
        Id          int IDENTITY(1,1) NOT NULL CONSTRAINT PK_RevisionSeccion PRIMARY KEY,
        RevisionId  int               NOT NULL CONSTRAINT FK_RevisionSeccion_Revision REFERENCES dbo.RevisionDictamen (Id) ON DELETE CASCADE,
        Seccion     nvarchar(40)      NOT NULL,
        Acuerdo     bit               NOT NULL,
        Motivos     nvarchar(400)     NULL,   -- uno o varios códigos, separados por comas
        Correccion  nvarchar(max)     NULL
    );
    CREATE UNIQUE INDEX UX_RevisionSeccion_Revision_Seccion ON dbo.RevisionSeccion (RevisionId, Seccion);
    PRINT 'dbo.RevisionSeccion creada.';
END

IF OBJECT_ID(N'dbo.RevisionCita', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.RevisionCita
    (
        Id        int IDENTITY(1,1) NOT NULL CONSTRAINT PK_RevisionCita PRIMARY KEY,
        CaseCode  uniqueidentifier  NOT NULL,
        VersionId int               NOT NULL CONSTRAINT FK_RevisionCita_Version REFERENCES dbo.DictamenVersion (Id),
        Usuario   nvarchar(256)     NOT NULL,
        Clave     nvarchar(64)      NOT NULL,
        Etiqueta  nvarchar(300)     NULL,
        Pagina    int               NULL,
        Texto     nvarchar(1000)    NULL,
        Nota      nvarchar(1000)    NULL,
        FechaHora datetime2(0)      NOT NULL CONSTRAINT DF_RevisionCita_FechaHora DEFAULT (sysutcdatetime())
    );
    CREATE UNIQUE INDEX UX_RevisionCita_Version_Usuario_Clave ON dbo.RevisionCita (VersionId, Usuario, Clave);
    CREATE INDEX IX_RevisionCita_Caso ON dbo.RevisionCita (CaseCode);
    PRINT 'dbo.RevisionCita creada.';
END

IF OBJECT_ID(N'dbo.RevisionRespuesta', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.RevisionRespuesta
    (
        Id         int IDENTITY(1,1) NOT NULL CONSTRAINT PK_RevisionRespuesta PRIMARY KEY,
        CaseCode   uniqueidentifier  NOT NULL,
        Turno      int               NOT NULL,
        Usuario    nvarchar(256)     NOT NULL,
        Nombre     nvarchar(200)     NULL,
        Pregunta   nvarchar(max)     NULL,
        Respuesta  nvarchar(max)     NULL,
        Correcta   bit               NOT NULL,
        Motivos    nvarchar(400)     NULL,   -- uno o varios códigos, separados por comas
        Comentario nvarchar(max)     NULL,
        FechaHora  datetime2(0)      NOT NULL CONSTRAINT DF_RevisionRespuesta_FechaHora DEFAULT (sysutcdatetime()),
        Modificado datetime2(0)      NULL
    );
    CREATE UNIQUE INDEX UX_RevisionRespuesta_Caso_Turno_Usuario ON dbo.RevisionRespuesta (CaseCode, Turno, Usuario);
    PRINT 'dbo.RevisionRespuesta creada.';
END

IF OBJECT_ID(N'dbo.CasoControl', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CasoControl
    (
        Id                int IDENTITY(1,1) NOT NULL CONSTRAINT PK_CasoControl PRIMARY KEY,
        CaseCode          uniqueidentifier  NOT NULL,
        VersionId         int               NOT NULL CONSTRAINT FK_CasoControl_Version REFERENCES dbo.DictamenVersion (Id),
        RevisionId        int               NOT NULL CONSTRAINT FK_CasoControl_Revision REFERENCES dbo.RevisionDictamen (Id),
        NumeroSobre       nvarchar(40)      NULL,
        VeredictoEsperado nvarchar(80)      NOT NULL,
        Notas             nvarchar(max)     NULL,
        AgregadoPor       nvarchar(256)     NOT NULL,
        FechaHora         datetime2(0)      NOT NULL CONSTRAINT DF_CasoControl_FechaHora DEFAULT (sysutcdatetime()),
        Activo            bit               NOT NULL CONSTRAINT DF_CasoControl_Activo DEFAULT (1)
    );
    CREATE INDEX IX_CasoControl_Caso ON dbo.CasoControl (CaseCode);
    PRINT 'dbo.CasoControl creada.';
END

IF OBJECT_ID(N'dbo.CorridaControl', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CorridaControl
    (
        Id              int IDENTITY(1,1) NOT NULL CONSTRAINT PK_CorridaControl PRIMARY KEY,
        FechaHora       datetime2(0)      NOT NULL CONSTRAINT DF_CorridaControl_FechaHora DEFAULT (sysutcdatetime()),
        Usuario         nvarchar(256)     NOT NULL,
        Agente          nvarchar(60)      NULL,
        PromptHuella    nvarchar(64)      NULL,
        PromptCandidato nvarchar(max)     NULL,
        Nota            nvarchar(500)     NULL,
        Total           int               NOT NULL CONSTRAINT DF_CorridaControl_Total DEFAULT (0),
        Hechos          int               NOT NULL CONSTRAINT DF_CorridaControl_Hechos DEFAULT (0),
        Coinciden       int               NOT NULL CONSTRAINT DF_CorridaControl_Coinciden DEFAULT (0),
        Estado          nvarchar(20)      NOT NULL,
        Terminada       datetime2(0)      NULL
    );
    PRINT 'dbo.CorridaControl creada.';
END

IF OBJECT_ID(N'dbo.CorridaControlCaso', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.CorridaControlCaso
    (
        Id                int IDENTITY(1,1) NOT NULL CONSTRAINT PK_CorridaControlCaso PRIMARY KEY,
        CorridaId         int               NOT NULL CONSTRAINT FK_CorridaControlCaso_Corrida REFERENCES dbo.CorridaControl (Id) ON DELETE CASCADE,
        CasoControlId     int               NOT NULL,
        CaseCode          uniqueidentifier  NOT NULL,
        NumeroSobre       nvarchar(40)      NULL,
        VeredictoEsperado nvarchar(80)      NOT NULL,
        VeredictoObtenido nvarchar(80)      NULL,
        Coincide          bit               NOT NULL CONSTRAINT DF_CorridaControlCaso_Coincide DEFAULT (0),
        Json              nvarchar(max)     NULL,
        Error             nvarchar(1000)    NULL,
        Segundos          int               NULL,
        ExecutionId       bigint            NULL
    );
    CREATE INDEX IX_CorridaControlCaso_Corrida ON dbo.CorridaControlCaso (CorridaId);
    PRINT 'dbo.CorridaControlCaso creada.';
END

-- El rol Supervisor ve el tablero de calidad y los casos de control.
DECLARE @supervisor nvarchar(450) = (SELECT Id FROM dbo.AspNetRoles WHERE NormalizedName = N'SUPERVISOR');
IF @supervisor IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM dbo.AspNetRoleClaims
                   WHERE RoleId = @supervisor AND ClaimType = N'nexus:funcionalidad' AND ClaimValue = N'CALIDAD')
BEGIN
    INSERT INTO dbo.AspNetRoleClaims (RoleId, ClaimType, ClaimValue) VALUES (@supervisor, N'nexus:funcionalidad', N'CALIDAD');
    PRINT 'Supervisor: funcionalidad CALIDAD agregada.';
END

SELECT Tabla = t.name, Filas = SUM(p.rows)
FROM sys.tables t JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0, 1)
WHERE t.name IN (N'DictamenVersion', N'RevisionDictamen', N'RevisionSeccion', N'RevisionCita', N'RevisionRespuesta',
                 N'CasoControl', N'CorridaControl', N'CorridaControlCaso')
GROUP BY t.name ORDER BY t.name;
