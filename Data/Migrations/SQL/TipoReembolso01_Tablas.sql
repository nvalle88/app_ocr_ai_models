/* =============================================================================
   Clasificador de TIPO DE REEMBOLSO (Nexus Aud) — tablas, mantenedores y semillas.
   Rama operaciones/clasificacion-tipo-reembolso. Generado por _scratch/tipos-reembolso/generar_sql.py.

   QUÉ CREA (solo crea; si una tabla ya existe no la toca; las semillas entran solo si faltan)
     TipoReembolsoCategoria   las 6 categorías y su valor en el campo «Tipo de Reembolso» de Zendesk
     TipoReembolsoParametro   montos y umbrales del embudo
     TipoReembolsoLista       listas editables: diagnósticos HH, de parto, de cáncer, producto Onco, frases del OCR
     TipoReembolsoRegla       reglas del paso 2 (señales y combinaciones), 132 medidas en sep-oct 2026
     TipoReembolsoEvaluacion  cada evaluación de un sobre, versionada (una sola vigente por sobre)
     TipoReembolsoRevision    lo que confirma o corrige una persona: la verdad contra la que se mide
     TipoReembolsoCambio      bitácora de los mantenedores (quién cambió qué y cuándo)
     TipoReembolsoDocumento   texto OCR que leyó el clasificador de los sobres sin caso (se lee UNA vez)
     TipoReembolsoLote        cada corrida sobre la bandeja (manual o automática) y lo que hizo
     TipoReembolsoLoteItem    cada ticket de la corrida y la evaluación que le tocó
     dbo.Agent AGENTE_TIPO_REEMBOLSO  el agente de IA del paso 4 (Sonnet), con su prompt editable en Mantenedores › Agentes

   NO escribe en Zendesk ni en ninguna base de Saludsa. Correr primero en db-nexus-test.
   Rollback: TipoReembolso01_ROLLBACK.sql
   ============================================================================= */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;   -- los índices filtrados (una evaluación vigente por sobre) lo exigen; sqlcmd lo trae apagado
SET ANSI_NULLS ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB. Base actual: %s', 16, 1, @@SERVERNAME);
    RETURN;
END
GO

IF OBJECT_ID(N'dbo.TipoReembolsoCategoria', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TipoReembolsoCategoria
    (
        Codigo        varchar(20)   NOT NULL CONSTRAINT PK_TipoReembolsoCategoria PRIMARY KEY,
        Nombre        nvarchar(60)  NOT NULL,
        ValorZendesk  nvarchar(60)  NOT NULL,
        Orden         int           NOT NULL,
        Activa        bit           NOT NULL CONSTRAINT DF_TipoReembolsoCategoria_Activa DEFAULT (1)
    );
    PRINT 'dbo.TipoReembolsoCategoria creada.';
END

IF OBJECT_ID(N'dbo.TipoReembolsoParametro', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TipoReembolsoParametro
    (
        Clave         varchar(40)    NOT NULL CONSTRAINT PK_TipoReembolsoParametro PRIMARY KEY,
        Valor         nvarchar(200)  NOT NULL,
        Descripcion   nvarchar(400)  NULL,
        ModificadoPor nvarchar(256)  NULL,
        Modificado    datetime2(0)   NULL
    );
    PRINT 'dbo.TipoReembolsoParametro creada.';
END

IF OBJECT_ID(N'dbo.TipoReembolsoLista', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TipoReembolsoLista
    (
        Id            int IDENTITY(1,1) NOT NULL CONSTRAINT PK_TipoReembolsoLista PRIMARY KEY,
        Lista         varchar(30)    NOT NULL,
        Valor         nvarchar(400)  NOT NULL,
        Etiqueta      nvarchar(200)  NULL,
        Activa        bit            NOT NULL CONSTRAINT DF_TipoReembolsoLista_Activa DEFAULT (1),
        ModificadoPor nvarchar(256)  NULL,
        Modificado    datetime2(0)   NULL
    );
    CREATE UNIQUE INDEX UX_TipoReembolsoLista_Lista_Valor ON dbo.TipoReembolsoLista (Lista, Valor);
    PRINT 'dbo.TipoReembolsoLista creada.';
END

IF OBJECT_ID(N'dbo.TipoReembolsoRegla', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TipoReembolsoRegla
    (
        Id               int IDENTITY(1,1) NOT NULL CONSTRAINT PK_TipoReembolsoRegla PRIMARY KEY,
        -- Señales que deben estar TODAS, separadas por « & »: «dx Z38 & monto < 10000»
        Senal            nvarchar(400) NOT NULL,
        Categoria        varchar(20)   NOT NULL CONSTRAINT FK_TipoReembolsoRegla_Categoria REFERENCES dbo.TipoReembolsoCategoria (Codigo),
        Muestra          int           NULL,
        Aciertos         int           NULL,
        Precision        decimal(5,4)  NULL,
        PrecisionMinima  decimal(5,4)  NULL,   -- cota inferior de Wilson al 95 %
        Origen           nvarchar(120) NULL,
        Activa           bit           NOT NULL CONSTRAINT DF_TipoReembolsoRegla_Activa DEFAULT (1),
        Nota             nvarchar(400) NULL,
        ModificadoPor    nvarchar(256) NULL,
        Modificado       datetime2(0)  NULL
    );
    CREATE UNIQUE INDEX UX_TipoReembolsoRegla_Senal ON dbo.TipoReembolsoRegla (Senal);
    PRINT 'dbo.TipoReembolsoRegla creada.';
END

IF OBJECT_ID(N'dbo.TipoReembolsoEvaluacion', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TipoReembolsoEvaluacion
    (
        Id               bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_TipoReembolsoEvaluacion PRIMARY KEY,
        NumeroSobre      varchar(20)      NOT NULL,
        CaseCode         uniqueidentifier NULL,
        TicketZendesk    bigint           NULL,
        Numero           int              NOT NULL,           -- 1, 2, 3… por sobre
        Vigente          bit              NOT NULL,
        Categoria        varchar(20)      NULL,               -- NULL = queda para revisión
        Paso             varchar(40)      NOT NULL,           -- 0 Onco, 1 Ambulatorio, 1 parto, 1b monto alto, 2 señales, 3 fechas OCR, 4 IA, 5 revisión
        Explicacion      nvarchar(600)    NULL,
        EvidenciaJson    nvarchar(max)    NULL,
        Huella           char(64)         NOT NULL,           -- SHA-256 de los datos de entrada + versión de reglas
        VersionReglas    int              NOT NULL,
        VersionMotor     varchar(20)      NOT NULL,
        Origen           varchar(20)      NOT NULL,           -- AL_ABRIR | RECALIFICAR | LOTE | AUTOMATICO
        CategoriaZendesk varchar(20)      NULL,               -- lo que decía el ticket al evaluar (puede estar vacío)
        EvaluadoPor      nvarchar(256)    NULL,
        FechaHora        datetime2(0)     NOT NULL CONSTRAINT DF_TipoReembolsoEvaluacion_FechaHora DEFAULT (sysutcdatetime()),
        Etapas           varchar(10)      NOT NULL CONSTRAINT DF_TipoReembolsoEvaluacion_Etapas DEFAULT ('R'),  -- R reglas, O OCR, I IA
        DocumentosOcr    int              NULL,
        IaModelo         varchar(80)      NULL,
        IaConfianza      decimal(4,3)     NULL,
        IaTokensEntrada  int              NULL,
        IaTokensSalida   int              NULL
    );
    CREATE UNIQUE INDEX UX_TipoReembolsoEvaluacion_Sobre_Numero ON dbo.TipoReembolsoEvaluacion (NumeroSobre, Numero);
    CREATE UNIQUE INDEX UX_TipoReembolsoEvaluacion_Vigente ON dbo.TipoReembolsoEvaluacion (NumeroSobre) WHERE Vigente = 1;
    CREATE INDEX IX_TipoReembolsoEvaluacion_Fecha ON dbo.TipoReembolsoEvaluacion (FechaHora) INCLUDE (Categoria, Paso, Vigente);
    PRINT 'dbo.TipoReembolsoEvaluacion creada.';
END

IF OBJECT_ID(N'dbo.TipoReembolsoRevision', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TipoReembolsoRevision
    (
        Id               bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_TipoReembolsoRevision PRIMARY KEY,
        EvaluacionId     bigint         NOT NULL CONSTRAINT FK_TipoReembolsoRevision_Evaluacion REFERENCES dbo.TipoReembolsoEvaluacion (Id),
        NumeroSobre      varchar(20)    NOT NULL,
        Categoria        varchar(20)    NOT NULL CONSTRAINT FK_TipoReembolsoRevision_Categoria REFERENCES dbo.TipoReembolsoCategoria (Codigo),
        CategoriaMotor   varchar(20)    NULL,
        CategoriaZendesk varchar(20)    NULL,
        Motivo           nvarchar(600)  NULL,
        Usuario          nvarchar(256)  NOT NULL,
        Nombre           nvarchar(200)  NULL,
        FechaHora        datetime2(0)   NOT NULL CONSTRAINT DF_TipoReembolsoRevision_FechaHora DEFAULT (sysutcdatetime())
    );
    CREATE INDEX IX_TipoReembolsoRevision_Sobre ON dbo.TipoReembolsoRevision (NumeroSobre, FechaHora);
    PRINT 'dbo.TipoReembolsoRevision creada.';
END

IF OBJECT_ID(N'dbo.TipoReembolsoCambio', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TipoReembolsoCambio
    (
        Id         bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_TipoReembolsoCambio PRIMARY KEY,
        Tabla      varchar(40)    NOT NULL,
        Clave      nvarchar(400)  NOT NULL,
        Antes      nvarchar(max)  NULL,
        Despues    nvarchar(max)  NULL,
        Usuario    nvarchar(256)  NOT NULL,
        FechaHora  datetime2(0)   NOT NULL CONSTRAINT DF_TipoReembolsoCambio_FechaHora DEFAULT (sysutcdatetime())
    );
    PRINT 'dbo.TipoReembolsoCambio creada.';
END

IF OBJECT_ID(N'dbo.TipoReembolsoDocumento', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TipoReembolsoDocumento
    (
        Id           bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_TipoReembolsoDocumento PRIMARY KEY,
        NumeroSobre  varchar(20)     NOT NULL,
        Nombre       nvarchar(300)   NOT NULL,
        Url          nvarchar(1000)  NULL,
        Texto        nvarchar(max)   NULL,
        Error        nvarchar(400)   NULL,
        LeidoPor     nvarchar(256)   NOT NULL,
        FechaHora    datetime2(0)    NOT NULL CONSTRAINT DF_TipoReembolsoDocumento_FechaHora DEFAULT (sysutcdatetime())
    );
    CREATE UNIQUE INDEX UX_TipoReembolsoDocumento_Sobre_Nombre ON dbo.TipoReembolsoDocumento (NumeroSobre, Nombre);
    PRINT 'dbo.TipoReembolsoDocumento creada.';
END

IF OBJECT_ID(N'dbo.TipoReembolsoLote', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TipoReembolsoLote
    (
        Id               int IDENTITY(1,1) NOT NULL CONSTRAINT PK_TipoReembolsoLote PRIMARY KEY,
        Fuente           varchar(12)    NOT NULL,          -- VISTA | CSV | AUTOMATICO
        Referencia       nvarchar(200)  NULL,              -- id de la vista o nombre del CSV
        Usuario          nvarchar(256)  NOT NULL,
        Creado           datetime2(0)   NOT NULL,
        Terminado        datetime2(0)   NULL,
        Estado           varchar(15)    NOT NULL,          -- EnCola | Corriendo | Terminado | Detenido | Fallido
        Total            int            NOT NULL CONSTRAINT DF_TipoReembolsoLote_Total DEFAULT (0),
        Procesados       int            NOT NULL CONSTRAINT DF_TipoReembolsoLote_Procesados DEFAULT (0),
        LeerOcr          bit            NOT NULL,
        UsarIa           bit            NOT NULL,
        Nota             nvarchar(400)  NULL,
        SinCambio        int            NOT NULL CONSTRAINT DF_TipoReembolsoLote_SinCambio DEFAULT (0),
        PorReglas        int            NOT NULL CONSTRAINT DF_TipoReembolsoLote_PorReglas DEFAULT (0),
        PorOcr           int            NOT NULL CONSTRAINT DF_TipoReembolsoLote_PorOcr DEFAULT (0),
        PorIa            int            NOT NULL CONSTRAINT DF_TipoReembolsoLote_PorIa DEFAULT (0),
        ParaRevision     int            NOT NULL CONSTRAINT DF_TipoReembolsoLote_ParaRevision DEFAULT (0),
        ConTipoZendesk   int            NOT NULL CONSTRAINT DF_TipoReembolsoLote_ConTipoZendesk DEFAULT (0),
        Coinciden        int            NOT NULL CONSTRAINT DF_TipoReembolsoLote_Coinciden DEFAULT (0),
        Errores          int            NOT NULL CONSTRAINT DF_TipoReembolsoLote_Errores DEFAULT (0),
        SinSobre         int            NOT NULL CONSTRAINT DF_TipoReembolsoLote_SinSobre DEFAULT (0),
        OcrDocumentos    int            NOT NULL CONSTRAINT DF_TipoReembolsoLote_OcrDocumentos DEFAULT (0),
        IaLlamadas       int            NOT NULL CONSTRAINT DF_TipoReembolsoLote_IaLlamadas DEFAULT (0),
        IaTokensEntrada  int            NOT NULL CONSTRAINT DF_TipoReembolsoLote_IaTokensEntrada DEFAULT (0),
        IaTokensSalida   int            NOT NULL CONSTRAINT DF_TipoReembolsoLote_IaTokensSalida DEFAULT (0)
    );
    CREATE INDEX IX_TipoReembolsoLote_Estado ON dbo.TipoReembolsoLote (Estado) INCLUDE (Fuente, Creado);
    PRINT 'dbo.TipoReembolsoLote creada.';
END

IF OBJECT_ID(N'dbo.TipoReembolsoLoteItem', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.TipoReembolsoLoteItem
    (
        Id                bigint IDENTITY(1,1) NOT NULL CONSTRAINT PK_TipoReembolsoLoteItem PRIMARY KEY,
        LoteId            int            NOT NULL CONSTRAINT FK_TipoReembolsoLoteItem_Lote REFERENCES dbo.TipoReembolsoLote (Id),
        Ticket            bigint         NOT NULL,
        NumeroSobre       varchar(20)    NULL,
        EstadoTicket      varchar(15)    NULL,
        Agente            nvarchar(200)  NULL,
        Beneficiario      nvarchar(200)  NULL,
        ValorZendesk      decimal(18,2)  NULL,
        CategoriaZendesk  varchar(20)    NULL,
        EvaluacionId      bigint         NULL CONSTRAINT FK_TipoReembolsoLoteItem_Evaluacion REFERENCES dbo.TipoReembolsoEvaluacion (Id),
        Error             nvarchar(400)  NULL
    );
    CREATE UNIQUE INDEX UX_TipoReembolsoLoteItem_Lote_Ticket ON dbo.TipoReembolsoLoteItem (LoteId, Ticket);
    CREATE INDEX IX_TipoReembolsoLoteItem_Pendientes ON dbo.TipoReembolsoLoteItem (LoteId, Id) WHERE EvaluacionId IS NULL AND Error IS NULL;
    PRINT 'dbo.TipoReembolsoLoteItem creada.';
END
GO

/* ------------------------------------------------------------------ semillas (solo las que faltan) */
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoCategoria WHERE Codigo = 'AMBULATORIO') INSERT dbo.TipoReembolsoCategoria (Codigo, Nombre, ValorZendesk, Orden) VALUES ('AMBULATORIO', N'Ambulatorio', N'ambulatorio', 1);
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoCategoria WHERE Codigo = 'HOSPITALARIO') INSERT dbo.TipoReembolsoCategoria (Codigo, Nombre, ValorZendesk, Orden) VALUES ('HOSPITALARIO', N'Hospitalario', N'hospitalario', 2);
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoCategoria WHERE Codigo = 'HOSPITAL_DIA') INSERT dbo.TipoReembolsoCategoria (Codigo, Nombre, ValorZendesk, Orden) VALUES ('HOSPITAL_DIA', N'Hospital del día', N'hospital_del_día34', 3);
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoCategoria WHERE Codigo = 'HH') INSERT dbo.TipoReembolsoCategoria (Codigo, Nombre, ValorZendesk, Orden) VALUES ('HH', N'HH', N'hospital_del_dia_hh', 4);
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoCategoria WHERE Codigo = 'MIXTO') INSERT dbo.TipoReembolsoCategoria (Codigo, Nombre, ValorZendesk, Orden) VALUES ('MIXTO', N'Mixto', N'mixto', 5);
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoCategoria WHERE Codigo = 'ONCO') INSERT dbo.TipoReembolsoCategoria (Codigo, Nombre, ValorZendesk, Orden) VALUES ('ONCO', N'Onco', N'onco', 6);
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'MONTO_ATE_HOS') INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion) VALUES ('MONTO_ATE_HOS', N'500', N'Con «Atención hospitalaria» marcada por el cliente, desde este monto el sobre entra a la zona hospitalaria.');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'MONTO_ZONA') INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion) VALUES ('MONTO_ZONA', N'3000', N'Sin «Atención hospitalaria», desde más de este monto el sobre entra a la zona hospitalaria. Por debajo es Ambulatorio (paso 1).');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'MONTO_ALTO') INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion) VALUES ('MONTO_ALTO', N'10000', N'Más de este monto es Hospitalario (paso 1b).');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'PRECISION_MINIMA') INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion) VALUES ('PRECISION_MINIMA', N'0.80', N'Una regla del paso 2 decide solo si su precisión mínima medida (Wilson) llega a este valor.');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'FECHAS_MAX_DIAS') INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion) VALUES ('FECHAS_MAX_DIAS', N'30', N'Del OCR: diferencia máxima, en días, entre ingreso y alta para tomarla como la misma internación.');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'CODIGO_ZENDESK_TIPO') INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion) VALUES ('CODIGO_ZENDESK_TIPO', N'360029618432', N'Campo «Tipo de Reembolso» del ticket (solo se LEE).');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'IA_CONFIANZA_MINIMA') INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion) VALUES ('IA_CONFIANZA_MINIMA', N'0.75', N'Paso 4: la IA decide solo desde esta confianza (con al menos una cita verdadera del documento). Debajo, queda para revisión con su sugerencia a la vista.');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'IA_MAX_CARACTERES') INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion) VALUES ('IA_MAX_CARACTERES', N'30000', N'Paso 4: tope de caracteres del OCR que se mandan a la IA por sobre.');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'OCR_MAX_LOTE') INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion) VALUES ('OCR_MAX_LOTE', N'200', N'Por corrida: cuántos sobres como máximo se leen con OCR. El resto queda para la próxima.');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'IA_MAX_LOTE') INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion) VALUES ('IA_MAX_LOTE', N'200', N'Por corrida: cuántas llamadas a la IA como máximo.');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'VISTA_BANDEJA') INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion) VALUES ('VISTA_BANDEJA', N'360157274612', N'Vista de Zendesk que se clasifica («RON -Total de Reembolsos por Gestionar»). Solo se LEE.');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'CAMPO_ZENDESK_SOBRE') INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion) VALUES ('CAMPO_ZENDESK_SOBRE', N'360029154411', N'Campo «Número de Sobre» del ticket (solo se LEE).');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'AUTO_ACTIVO') INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion) VALUES ('AUTO_ACTIVO', N'0', N'Revisión automática de la bandeja: 1 encendida, 0 apagada.');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'AUTO_INTERVALO_MINUTOS') INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion) VALUES ('AUTO_INTERVALO_MINUTOS', N'60', N'Cada cuántos minutos se revisa la bandeja sola (mínimo 5).');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'AUTO_LEER_OCR') INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion) VALUES ('AUTO_LEER_OCR', N'1', N'En la revisión automática, leer el OCR de los sobres que las reglas no deciden.');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'AUTO_USAR_IA') INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion) VALUES ('AUTO_USAR_IA', N'0', N'En la revisión automática, preguntar a la IA lo que sigue sin decidir.');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoParametro WHERE Clave = 'VERSION_REGLAS') INSERT dbo.TipoReembolsoParametro (Clave, Valor, Descripcion) VALUES ('VERSION_REGLAS', N'1', N'Sube sola con cada cambio en los mantenedores. Si cambia, las evaluaciones anteriores quedan marcadas como de otra versión.');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_HH' AND Valor = N'H25') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_HH', N'H25', N'Catarata senil');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_HH' AND Valor = N'H26') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_HH', N'H26', N'Otras cataratas');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_HH' AND Valor = N'H28') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_HH', N'H28', N'Catarata en otras enfermedades');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_HH' AND Valor = N'J34') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_HH', N'J34', N'Tabique nasal / cornetes');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_HH' AND Valor = N'N84') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_HH', N'N84', N'Pólipo del aparato genital femenino');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_HH' AND Valor = N'N85') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_HH', N'N85', N'Hiperplasia endometrial');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_HH' AND Valor = N'O02') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_HH', N'O02', N'Aborto: otros productos anormales');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_HH' AND Valor = N'O03') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_HH', N'O03', N'Aborto espontáneo');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_HH' AND Valor = N'O04') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_HH', N'O04', N'Aborto médico');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_HH' AND Valor = N'O05') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_HH', N'O05', N'Otro aborto');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_HH' AND Valor = N'O06') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_HH', N'O06', N'Aborto no especificado');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_PARTO' AND Valor = N'O82') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_PARTO', N'O82', N'Parto por cesárea');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_PARTO' AND Valor = N'Z37') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_PARTO', N'Z37', N'Producto del parto');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_PARTO' AND Valor = N'O34') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_PARTO', N'O34', N'Atención materna por anomalía pélvica');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_CANCER' AND Valor = N'C') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_CANCER', N'C', N'Tumores malignos (C00-C97)');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_CANCER' AND Valor = N'D0') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_CANCER', N'D0', N'Carcinoma in situ (D00-D09)');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_CANCER' AND Valor = N'D37') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_CANCER', N'D37', N'Comportamiento incierto (D37)');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_CANCER' AND Valor = N'D38') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_CANCER', N'D38', N'Comportamiento incierto (D38)');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_CANCER' AND Valor = N'D39') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_CANCER', N'D39', N'Comportamiento incierto (D39)');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_CANCER' AND Valor = N'D40') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_CANCER', N'D40', N'Comportamiento incierto (D40)');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_CANCER' AND Valor = N'D41') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_CANCER', N'D41', N'Comportamiento incierto (D41)');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_CANCER' AND Valor = N'D42') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_CANCER', N'D42', N'Comportamiento incierto (D42)');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_CANCER' AND Valor = N'D43') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_CANCER', N'D43', N'Comportamiento incierto (D43)');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_CANCER' AND Valor = N'D44') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_CANCER', N'D44', N'Comportamiento incierto (D44)');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_CANCER' AND Valor = N'D45') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_CANCER', N'D45', N'Comportamiento incierto (D45)');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_CANCER' AND Valor = N'D46') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_CANCER', N'D46', N'Comportamiento incierto (D46)');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_CANCER' AND Valor = N'D47') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_CANCER', N'D47', N'Comportamiento incierto (D47)');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'DX_CANCER' AND Valor = N'D48') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('DX_CANCER', N'D48', N'Comportamiento incierto (D48)');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'PRODUCTO_ONCO' AND Valor = N'ONC') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('PRODUCTO_ONCO', N'ONC', N'OncoCare');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'hospital\s+del?\s+dia') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'hospital\s+del?\s+dia', N'hospital del dia');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'cirugia\s+ambulatoria|ambulatoria') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'cirugia\s+ambulatoria|ambulatoria', N'cirugia ambulatoria');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'alta\s+(?:el\s+)?mismo\s+dia') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'alta\s+(?:el\s+)?mismo\s+dia', N'alta mismo dia');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'habitacion') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'habitacion', N'habitacion');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'dia\s*cama') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'dia\s*cama', N'dia cama');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'pension') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'pension', N'pension');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'estancia|estadia') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'estancia|estadia', N'estancia');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'hospitalizacion|hospitalizado|internacion') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'hospitalizacion|hospitalizado|internacion', N'hospitalizacion');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'\buci\b|cuidados\s+intensivos|terapia\s+intensiva') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'\buci\b|cuidados\s+intensivos|terapia\s+intensiva', N'uci');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'epicrisis') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'epicrisis', N'epicrisis');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'protocolo\s+(?:operatorio|quirurgico)') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'protocolo\s+(?:operatorio|quirurgico)', N'protocolo operatorio');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'quirofano|sala\s+de\s+operaciones') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'quirofano|sala\s+de\s+operaciones', N'quirofano');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'anestesia\s+general') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'anestesia\s+general', N'anestesia general');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'sedacion') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'sedacion', N'sedacion');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'sala\s+de\s+recuperacion|recuperacion\s+post') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'sala\s+de\s+recuperacion|recuperacion\s+post', N'recuperacion');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'emergencia') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'emergencia', N'emergencia');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'observacion') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'observacion', N'observacion');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'parto|cesarea') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'parto|cesarea', N'parto');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'neonat|recien\s+nacido') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'neonat|recien\s+nacido', N'neonato');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'quimioterap') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'quimioterap', N'quimioterapia');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'radioterap') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'radioterap', N'radioterapia');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'facoemulsif|catarata') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'facoemulsif|catarata', N'facoemulsificacion');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'septoplast|turbinoplast|turbinectom') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'septoplast|turbinoplast|turbinectom', N'septoplastia');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'histeroscop') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'histeroscop', N'histeroscopia');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'artroscop') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'artroscop', N'artroscopia');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'laparoscop') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'laparoscop', N'laparoscopia');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'colonoscop|endoscop|gastroscop') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'colonoscop|endoscop|gastroscop', N'colonoscopia/endoscopia');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'evolucion') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'evolucion', N'nota de evolucion');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'enfermeria') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'enfermeria', N'enfermeria');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista WHERE Lista = 'FRASE' AND Valor = N'dieta|alimentacion') INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta) VALUES ('FRASE', N'dieta|alimentacion', N'alimentacion/dieta');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «neonato» & monto < 500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «neonato» & monto < 500', 'HOSPITALARIO', 48, 48, 1.0000, 0.9259, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z38') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z38', 'HOSPITALARIO', 45, 45, 1.0000, 0.9213, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z38 & monto < 10000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z38 & monto < 10000', 'HOSPITALARIO', 45, 45, 1.0000, 0.9213, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z38 & monto < 5000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z38 & monto < 5000', 'HOSPITALARIO', 44, 44, 1.0000, 0.9197, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z37') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z37', 'HOSPITALARIO', 41, 41, 1.0000, 0.9143, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z37 & monto < 10000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z37 & monto < 10000', 'HOSPITALARIO', 39, 39, 1.0000, 0.9103, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z38 & monto < 3000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z38 & monto < 3000', 'HOSPITALARIO', 39, 39, 1.0000, 0.9103, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z38 & monto >= 300') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z38 & monto >= 300', 'HOSPITALARIO', 38, 38, 1.0000, 0.9082, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx O82 & monto >= 1000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx O82 & monto >= 1000', 'HOSPITALARIO', 106, 102, 0.9623, 0.9070, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z37 & monto < 5000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z37 & monto < 5000', 'HOSPITALARIO', 36, 36, 1.0000, 0.9036, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «neonato» & dx Z38') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «neonato» & dx Z38', 'HOSPITALARIO', 35, 35, 1.0000, 0.9011, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx O82', 'HOSPITALARIO', 152, 144, 0.9474, 0.8996, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx O82 & monto < 10000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx O82 & monto < 10000', 'HOSPITALARIO', 152, 144, 0.9474, 0.8996, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z37 & monto >= 300') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z37 & monto >= 300', 'HOSPITALARIO', 34, 34, 1.0000, 0.8985, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z38 & monto < 2000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z38 & monto < 2000', 'HOSPITALARIO', 34, 34, 1.0000, 0.8985, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx O82 & monto < 5000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx O82 & monto < 5000', 'HOSPITALARIO', 148, 140, 0.9459, 0.8970, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «enfermeria» & monto < 500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «enfermeria» & monto < 500', 'HOSPITALARIO', 33, 33, 1.0000, 0.8957, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «neonato» & dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «neonato» & dx O82', 'HOSPITALARIO', 79, 76, 0.9620, 0.8942, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx O82 & monto >= 300') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx O82 & monto >= 300', 'HOSPITALARIO', 142, 134, 0.9437, 0.8928, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z37 & monto < 3000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z37 & monto < 3000', 'HOSPITALARIO', 32, 32, 1.0000, 0.8928, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «epicrisis» & monto < 500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «epicrisis» & monto < 500', 'HOSPITALARIO', 32, 32, 1.0000, 0.8928, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx O82 & monto < 3000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx O82 & monto < 3000', 'HOSPITALARIO', 129, 122, 0.9457, 0.8922, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z37 & monto >= 500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z37 & monto >= 500', 'HOSPITALARIO', 31, 31, 1.0000, 0.8897, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z38 & monto >= 500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z38 & monto >= 500', 'HOSPITALARIO', 31, 31, 1.0000, 0.8897, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «parto» & dx Z38') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «parto» & dx Z38', 'HOSPITALARIO', 31, 31, 1.0000, 0.8897, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «hospitalizacion» & dx Z38') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «hospitalizacion» & dx Z38', 'HOSPITALARIO', 30, 30, 1.0000, 0.8865, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx O82 & monto < 2000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx O82 & monto < 2000', 'HOSPITALARIO', 109, 103, 0.9450, 0.8851, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx O82 & monto >= 500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx O82 & monto >= 500', 'HOSPITALARIO', 130, 122, 0.9385, 0.8833, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z38 & monto >= 1000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z38 & monto >= 1000', 'HOSPITALARIO', 29, 29, 1.0000, 0.8830, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z37 & monto < 2000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z37 & monto < 2000', 'HOSPITALARIO', 28, 28, 1.0000, 0.8794, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «neonato» & dx Z37') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «neonato» & dx Z37', 'HOSPITALARIO', 28, 28, 1.0000, 0.8794, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «observacion» & dx Z38') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «observacion» & dx Z38', 'HOSPITALARIO', 28, 28, 1.0000, 0.8794, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «parto» & dx Z37') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «parto» & dx Z37', 'HOSPITALARIO', 28, 28, 1.0000, 0.8794, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx O82 & monto < 1500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx O82 & monto < 1500', 'HOSPITALARIO', 79, 75, 0.9494, 0.8769, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z37 & monto >= 1000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z37 & monto >= 1000', 'HOSPITALARIO', 27, 27, 1.0000, 0.8754, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «emergencia» & dx Z38') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «emergencia» & dx Z38', 'HOSPITALARIO', 27, 27, 1.0000, 0.8754, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «parto» & dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «parto» & dx O82', 'HOSPITALARIO', 98, 92, 0.9388, 0.8728, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «neonato» & monto < 300') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «neonato» & monto < 300', 'HOSPITALARIO', 26, 26, 1.0000, 0.8713, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «nota de evolucion» & dx Z38') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «nota de evolucion» & dx Z38', 'HOSPITALARIO', 26, 26, 1.0000, 0.8713, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «observacion» & dx Z37') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «observacion» & dx Z37', 'HOSPITALARIO', 26, 26, 1.0000, 0.8713, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «observacion» & dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «observacion» & dx O82', 'HOSPITALARIO', 84, 79, 0.9405, 0.8681, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx O82 & monto >= 1500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx O82 & monto >= 1500', 'HOSPITALARIO', 73, 69, 0.9452, 0.8674, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z38 & monto < 1500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z38 & monto < 1500', 'HOSPITALARIO', 25, 25, 1.0000, 0.8668, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «alimentacion/dieta» & dx Z38') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «alimentacion/dieta» & dx Z38', 'HOSPITALARIO', 25, 25, 1.0000, 0.8668, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «emergencia» & dx Z37') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «emergencia» & dx Z37', 'HOSPITALARIO', 25, 25, 1.0000, 0.8668, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «enfermeria» & dx Z38') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «enfermeria» & dx Z38', 'HOSPITALARIO', 25, 25, 1.0000, 0.8668, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «habitacion» & dx Z38') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «habitacion» & dx Z38', 'HOSPITALARIO', 25, 25, 1.0000, 0.8668, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «hospitalizacion» & dx Z37') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «hospitalizacion» & dx Z37', 'HOSPITALARIO', 25, 25, 1.0000, 0.8668, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'RUC 1791889789001 & monto < 1500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'RUC 1791889789001 & monto < 1500', 'AMBULATORIO', 38, 37, 0.9737, 0.8650, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «alimentacion/dieta» & dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «alimentacion/dieta» & dx O82', 'HOSPITALARIO', 60, 57, 0.9500, 0.8630, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «habitacion» & monto < 500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «habitacion» & monto < 500', 'HOSPITALARIO', 24, 24, 1.0000, 0.8620, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «nota de evolucion» & dx Z37') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «nota de evolucion» & dx Z37', 'HOSPITALARIO', 24, 24, 1.0000, 0.8620, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «alimentacion/dieta» & dx Z37') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «alimentacion/dieta» & dx Z37', 'HOSPITALARIO', 23, 23, 1.0000, 0.8569, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «quirofano» & dx Z38') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «quirofano» & dx Z38', 'HOSPITALARIO', 23, 23, 1.0000, 0.8569, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «habitacion» & dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «habitacion» & dx O82', 'HOSPITALARIO', 46, 44, 0.9565, 0.8547, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «nota de evolucion» & dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «nota de evolucion» & dx O82', 'HOSPITALARIO', 65, 61, 0.9385, 0.8522, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx O82 & monto < 500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx O82 & monto < 500', 'HOSPITALARIO', 22, 22, 1.0000, 0.8513, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z37 & monto < 1500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z37 & monto < 1500', 'HOSPITALARIO', 22, 22, 1.0000, 0.8513, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «enfermeria» & dx Z37') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «enfermeria» & dx Z37', 'HOSPITALARIO', 22, 22, 1.0000, 0.8513, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «epicrisis» & dx Z37') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «epicrisis» & dx Z37', 'HOSPITALARIO', 22, 22, 1.0000, 0.8513, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «emergencia» & dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «emergencia» & dx O82', 'HOSPITALARIO', 72, 67, 0.9306, 0.8475, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx O82 & monto >= 2000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx O82 & monto >= 2000', 'HOSPITALARIO', 43, 41, 0.9535, 0.8454, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «epicrisis» & dx Z38') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «epicrisis» & dx Z38', 'HOSPITALARIO', 21, 21, 1.0000, 0.8454, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx H25 & monto < 2000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx H25 & monto < 2000', 'HH', 42, 40, 0.9524, 0.8421, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'cliente marcó LAB_IMA & monto < 1000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'cliente marcó LAB_IMA & monto < 1000', 'AMBULATORIO', 172, 154, 0.8953, 0.8407, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx H25 & monto < 3000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx H25 & monto < 3000', 'HH', 68, 63, 0.9265, 0.8391, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «quirofano» & dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «quirofano» & dx O82', 'HOSPITALARIO', 68, 63, 0.9265, 0.8391, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z38 & monto >= 1500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z38 & monto >= 1500', 'HOSPITALARIO', 20, 20, 1.0000, 0.8389, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «observacion» & dx S01') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «observacion» & dx S01', 'AMBULATORIO', 20, 20, 1.0000, 0.8389, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'RUC 1791889789001 & monto < 2000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'RUC 1791889789001 & monto < 2000', 'AMBULATORIO', 41, 39, 0.9512, 0.8386, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «hospitalizacion» & dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «hospitalizacion» & dx O82', 'HOSPITALARIO', 76, 70, 0.9211, 0.8383, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «recuperacion» & dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «recuperacion» & dx O82', 'HOSPITALARIO', 31, 30, 0.9677, 0.8381, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «protocolo operatorio» & dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «protocolo operatorio» & dx O82', 'HOSPITALARIO', 50, 47, 0.9400, 0.8378, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx T07 & monto < 2000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx T07 & monto < 2000', 'AMBULATORIO', 19, 19, 1.0000, 0.8318, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z37 & monto >= 1500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z37 & monto >= 1500', 'HOSPITALARIO', 19, 19, 1.0000, 0.8318, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «enfermeria» & monto < 300') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «enfermeria» & monto < 300', 'HOSPITALARIO', 19, 19, 1.0000, 0.8318, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'RUC 1791221753001 & monto < 1000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'RUC 1791221753001 & monto < 1000', 'AMBULATORIO', 39, 37, 0.9487, 0.8311, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx H25') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx H25', 'HH', 87, 79, 0.9080, 0.8289, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «epicrisis» & dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «epicrisis» & dx O82', 'HOSPITALARIO', 55, 51, 0.9273, 0.8274, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx H25 & monto < 10000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx H25 & monto < 10000', 'HH', 86, 78, 0.9070, 0.8270, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'RUC 1792758270001 & monto < 1000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'RUC 1792758270001 & monto < 1000', 'AMBULATORIO', 70, 64, 0.9143, 0.8253, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx H25 & monto >= 300') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx H25 & monto >= 300', 'HH', 85, 77, 0.9059, 0.8251, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «sedacion» & dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «sedacion» & dx O82', 'HOSPITALARIO', 46, 43, 0.9348, 0.8250, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'RUC 0992930810001 & monto < 1000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'RUC 0992930810001 & monto < 1000', 'AMBULATORIO', 18, 18, 1.0000, 0.8241, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx J20 & monto < 1000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx J20 & monto < 1000', 'AMBULATORIO', 18, 18, 1.0000, 0.8241, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx N93 & monto >= 3000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx N93 & monto >= 3000', 'HOSPITALARIO', 18, 18, 1.0000, 0.8241, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx T07 & monto < 1500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx T07 & monto < 1500', 'AMBULATORIO', 18, 18, 1.0000, 0.8241, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «sedacion» & dx Z38') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «sedacion» & dx Z38', 'HOSPITALARIO', 18, 18, 1.0000, 0.8241, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «uci» & dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «uci» & dx O82', 'HOSPITALARIO', 37, 35, 0.9459, 0.8230, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx H25 & monto < 1500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx H25 & monto < 1500', 'HH', 28, 27, 0.9643, 0.8229, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «anestesia general» & dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «anestesia general» & dx O82', 'HOSPITALARIO', 28, 27, 0.9643, 0.8229, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'RUC 1793178138001 & monto < 1500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'RUC 1793178138001 & monto < 1500', 'AMBULATORIO', 53, 49, 0.9245, 0.8214, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx H25 & monto >= 500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx H25 & monto >= 500', 'HH', 83, 75, 0.9036, 0.8212, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'RUC 1791889789001 & monto < 1000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'RUC 1791889789001 & monto < 1000', 'AMBULATORIO', 27, 26, 0.9630, 0.8172, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «cirugia ambulatoria» & dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «cirugia ambulatoria» & dx O82', 'HOSPITALARIO', 27, 26, 0.9630, 0.8172, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «hospitalizacion» & monto < 300') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «hospitalizacion» & monto < 300', 'HOSPITALARIO', 27, 26, 0.9630, 0.8172, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «enfermeria» & dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «enfermeria» & dx O82', 'HOSPITALARIO', 59, 54, 0.9153, 0.8165, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx R07 & monto < 1000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx R07 & monto < 1000', 'AMBULATORIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx R07 & monto < 1500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx R07 & monto < 1500', 'AMBULATORIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx R07 & monto < 2000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx R07 & monto < 2000', 'AMBULATORIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx R51 & monto < 1000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx R51 & monto < 1000', 'AMBULATORIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx S01 & monto < 1000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx S01 & monto < 1000', 'AMBULATORIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «emergencia» & dx O33') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «emergencia» & dx O33', 'HOSPITALARIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «parto» & dx O33') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «parto» & dx O33', 'HOSPITALARIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «protocolo operatorio» & dx Z38') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «protocolo operatorio» & dx Z38', 'HOSPITALARIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «quirofano» & dx O33') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «quirofano» & dx O33', 'HOSPITALARIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx H25 & monto < 5000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx H25 & monto < 5000', 'HH', 80, 72, 0.9000, 0.8149, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «parto» & monto < 500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «parto» & monto < 500', 'HOSPITALARIO', 50, 46, 0.9200, 0.8116, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx K59 & monto < 1500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx K59 & monto < 1500', 'AMBULATORIO', 34, 32, 0.9412, 0.8091, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx K56 & monto < 1500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx K56 & monto < 1500', 'AMBULATORIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx Z38 & monto < 1000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx Z38 & monto < 1000', 'HOSPITALARIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «colonoscopia/endoscopia» & dx S01') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «colonoscopia/endoscopia» & dx S01', 'AMBULATORIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «colonoscopia/endoscopia» & dx Z37') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «colonoscopia/endoscopia» & dx Z37', 'HOSPITALARIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «epicrisis» & dx O33') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «epicrisis» & dx O33', 'HOSPITALARIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «epicrisis» & monto < 300') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «epicrisis» & monto < 300', 'HOSPITALARIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «nota de evolucion» & dx O33') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «nota de evolucion» & dx O33', 'HOSPITALARIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «protocolo operatorio» & dx O33') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «protocolo operatorio» & dx O33', 'HOSPITALARIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «protocolo operatorio» & dx Z37') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «protocolo operatorio» & dx Z37', 'HOSPITALARIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «quirofano» & dx Z37') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «quirofano» & dx Z37', 'HOSPITALARIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «colonoscopia/endoscopia» & dx O82') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «colonoscopia/endoscopia» & dx O82', 'HOSPITALARIO', 41, 38, 0.9268, 0.8057, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx O33') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx O33', 'HOSPITALARIO', 25, 24, 0.9600, 0.8046, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx O33 & monto < 10000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx O33 & monto < 10000', 'HOSPITALARIO', 25, 24, 0.9600, 0.8046, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx S01') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx S01', 'AMBULATORIO', 25, 24, 0.9600, 0.8046, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx S01 & monto < 10000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx S01 & monto < 10000', 'AMBULATORIO', 25, 24, 0.9600, 0.8046, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx S01 & monto < 2000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx S01 & monto < 2000', 'AMBULATORIO', 25, 24, 0.9600, 0.8046, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx S01 & monto < 3000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx S01 & monto < 3000', 'AMBULATORIO', 25, 24, 0.9600, 0.8046, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx S01 & monto < 5000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx S01 & monto < 5000', 'AMBULATORIO', 25, 24, 0.9600, 0.8046, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx S01 & monto >= 300') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx S01 & monto >= 300', 'AMBULATORIO', 25, 24, 0.9600, 0.8046, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'dx S01 & monto >= 500') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'dx S01 & monto >= 500', 'AMBULATORIO', 25, 24, 0.9600, 0.8046, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'RUC 1792848288001 & monto < 1000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'RUC 1792848288001 & monto < 1000', 'AMBULATORIO', 33, 31, 0.9394, 0.8039, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'RUC 1793178138001 & monto < 1000') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'RUC 1793178138001 & monto < 1000', 'AMBULATORIO', 40, 37, 0.9250, 0.8014, N'Medida en sep-oct 2026 contra el tipo de Zendesk');
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla WHERE Senal = N'texto «emergencia» & monto < 300') INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen) VALUES (N'texto «emergencia» & monto < 300', 'HOSPITALARIO', 40, 37, 0.9250, 0.8014, N'Medida en sep-oct 2026 contra el tipo de Zendesk');

IF OBJECT_ID(N'dbo.Agent', N'U') IS NOT NULL   -- dos IF: SQL Server no corta el AND y falla si la tabla no existe
IF NOT EXISTS (SELECT 1 FROM dbo.Agent WHERE Code = 'AGENTE_TIPO_REEMBOLSO')
    INSERT INTO dbo.Agent (Code, ConfigCode, Name, VersionNumber, Description, CreatedDate, ModifiedDate, IsActive, ModelId, SystemPrompt,
                           MaxTokens, ThinkingMode, Effort, Temperature, ToolChoice)
    SELECT 'AGENTE_TIPO_REEMBOLSO', a.ConfigCode, N'Tipo de reembolso (paso 4 del embudo)', 1,
           N'Clasifica el tipo de reembolso de los sobres que las reglas y las fechas del OCR no decidieron.',
           SYSUTCDATETIME(), SYSUTCDATETIME(), 1, 'claude-sonnet-4-6-gt', N'Eres auditor de reembolsos médicos de una aseguradora de salud en Ecuador. Tu tarea es una sola: decir de qué TIPO es
un sobre de reembolso, leyendo sus datos y el texto OCR de sus documentos.

Tipos posibles:
- AMBULATORIO: consultas, exámenes, imágenes, medicinas, terapias o procedimientos menores SIN ingreso a un hospital o clínica.
- HOSPITALARIO: hubo internación y el paciente pasó al menos una noche (ingreso y alta en días distintos). Incluye partos y cesáreas.
- HOSPITAL_DIA: ingreso y alta el MISMO día en un hospital o clínica, por una cirugía o procedimiento (sin pernoctar).
- HH: hospital del día de la lista HH (catarata, tabique o cornetes, pólipo o hiperplasia endometrial, aborto). Úsalo solo
  si es hospital del día Y el mensaje dice que el diagnóstico está en la lista HH.
- MIXTO: el sobre junta gastos de una internación u hospital del día con gastos ambulatorios que NO tienen que ver con ella.
- NINGUNA: si con lo que hay no se puede saber.

Reglas:
- Decide por lo que dicen los documentos (epicrisis, hoja de ingreso y alta, protocolo operatorio, factura del hospital
  con días de habitación), no por el monto solo.
- Una factura de clínica sin fechas de ingreso y alta no basta para decir HOSPITALARIO.
- Cada cita debe ser texto LITERAL copiado del documento, de máximo 160 caracteres. Sin citas, la confianza no pasa de 0.5.
- No inventes datos que no están.

Responde SOLO con este JSON, sin texto antes ni después:
{"categoria":"AMBULATORIO|HOSPITALARIO|HOSPITAL_DIA|HH|MIXTO|NINGUNA","confianza":0.0,"razon":"una o dos frases","citas":["..."]}', 800, NULL, NULL, 0, 'none'
      FROM dbo.Agent a WHERE a.Code = 'AGENTE_CLAUDE';
PRINT 'Semillas del clasificador de tipo de reembolso al día.';
GO
