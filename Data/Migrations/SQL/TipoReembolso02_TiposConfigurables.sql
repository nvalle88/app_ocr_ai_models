/* =============================================================================
   Clasificador de TIPO DE REEMBOLSO — cada tipo con su propio embudo (Nexus Aud).
   Rama operaciones/clasificacion-tipo-reembolso. Va DESPUÉS de TipoReembolso01_Tablas.sql.

   QUÉ CAMBIA (solo agrega; si la columna o el índice ya existe no lo toca)
     TipoReembolsoCategoria  cada tipo guarda hasta dónde llega: si decide con lo leído en los documentos, si decide
                             con la IA, la confianza mínima de la IA, el acierto mínimo de sus reglas aprendidas, qué
                             es (para las personas) y cómo se le explica a la IA. Así un tipo nuevo se configura
                             entero desde la pantalla, sin publicar.
     TipoReembolsoLista      cada valor dice a qué tipo apunta (Categoria) y si decide solo (Decide):
                               DX        diagnóstico o inicio de código que dice el tipo
                               PRODUCTO  producto que dice el tipo
                               FRASE     frase del documento; con Decide=1 dice el tipo, con Decide=0 solo sirve
                                         para armar reglas
                             Las listas de siempre (DX_HH, DX_PARTO, DX_CANCER, PRODUCTO_ONCO) quedan con su tipo.
     Índices                 para la bandeja del revisor: el último ticket de cada sobre y la revisión de cada sobre.

   Los umbrales que eran de todos (PRECISION_MINIMA, IA_CONFIANZA_MINIMA) pasan a cada tipo con el valor de hoy.
   «Decide con documentos» y «Decide con IA» empiezan APAGADOS en todos los tipos: leer documentos sube los archivos
   del sobre al blob de producción, así que se prende tipo por tipo, a propósito.

   NO escribe en Zendesk ni en ninguna base de Saludsa. Correr primero en db-nexus-test.
   Rollback: TipoReembolso02_ROLLBACK.sql
   ============================================================================= */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB. Base actual: %s', 16, 1, @@SERVERNAME);
    RETURN;
END
GO

IF COL_LENGTH(N'dbo.TipoReembolsoCategoria', N'DecideConDocumentos') IS NULL
BEGIN
    ALTER TABLE dbo.TipoReembolsoCategoria ADD
        Descripcion          nvarchar(400)  NULL,
        DefinicionIa         nvarchar(1000) NULL,
        DecideConDocumentos  bit            NOT NULL CONSTRAINT DF_TipoReembolsoCategoria_Docs DEFAULT (0),
        DecideConIa          bit            NOT NULL CONSTRAINT DF_TipoReembolsoCategoria_Ia DEFAULT (0),
        IaConfianzaMinima    decimal(5,4)   NULL,
        PrecisionMinima      decimal(5,4)   NULL,
        ModificadoPor        nvarchar(256)  NULL,
        Modificado           datetime2(0)   NULL;
    PRINT 'TipoReembolsoCategoria: columnas del embudo por tipo agregadas.';
END
GO

IF COL_LENGTH(N'dbo.TipoReembolsoLista', N'Categoria') IS NULL
BEGIN
    ALTER TABLE dbo.TipoReembolsoLista ADD
        Categoria  varchar(20)  NULL CONSTRAINT FK_TipoReembolsoLista_Categoria REFERENCES dbo.TipoReembolsoCategoria (Codigo),
        Decide     bit          NOT NULL CONSTRAINT DF_TipoReembolsoLista_Decide DEFAULT (0);
    PRINT 'TipoReembolsoLista: tipo y «decide» agregados.';
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_TipoReembolsoLoteItem_Sobre' AND object_id = OBJECT_ID(N'dbo.TipoReembolsoLoteItem'))
    CREATE INDEX IX_TipoReembolsoLoteItem_Sobre ON dbo.TipoReembolsoLoteItem (NumeroSobre, Id DESC)
        INCLUDE (Ticket, Beneficiario, Agente, EstadoTicket, ValorZendesk, CategoriaZendesk);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_TipoReembolsoEvaluacion_Vigentes' AND object_id = OBJECT_ID(N'dbo.TipoReembolsoEvaluacion'))
    CREATE INDEX IX_TipoReembolsoEvaluacion_Vigentes ON dbo.TipoReembolsoEvaluacion (FechaHora DESC)
        INCLUDE (NumeroSobre, Categoria, Paso, CategoriaZendesk) WHERE Vigente = 1;
GO

-- Semillas: lo que cada tipo es, cómo se le explica a la IA y los umbrales de hoy. Solo si están vacíos.
DECLARE @prec decimal(5,4) = ISNULL(TRY_CAST((SELECT Valor FROM dbo.TipoReembolsoParametro WHERE Clave = 'PRECISION_MINIMA') AS decimal(5,4)), 0.80);
DECLARE @conf decimal(5,4) = ISNULL(TRY_CAST((SELECT Valor FROM dbo.TipoReembolsoParametro WHERE Clave = 'IA_CONFIANZA_MINIMA') AS decimal(5,4)), 0.75);
UPDATE dbo.TipoReembolsoCategoria SET PrecisionMinima = @prec WHERE PrecisionMinima IS NULL;
UPDATE dbo.TipoReembolsoCategoria SET IaConfianzaMinima = @conf WHERE IaConfianzaMinima IS NULL;

UPDATE dbo.TipoReembolsoCategoria SET
    Descripcion = N'Consultas, exámenes, imágenes, medicinas, terapias o procedimientos menores sin ingreso a un hospital o clínica.',
    DefinicionIa = N'Consultas, exámenes, imágenes, medicinas, terapias o procedimientos menores SIN ingreso a un hospital o clínica.'
WHERE Codigo = 'AMBULATORIO' AND Descripcion IS NULL;
UPDATE dbo.TipoReembolsoCategoria SET
    Descripcion = N'Hubo internación y el paciente pasó al menos una noche. Incluye partos y cesáreas.',
    DefinicionIa = N'Hubo internación y el paciente pasó al menos una noche (ingreso y alta en días distintos). Incluye partos y cesáreas.'
WHERE Codigo = 'HOSPITALARIO' AND Descripcion IS NULL;
UPDATE dbo.TipoReembolsoCategoria SET
    Descripcion = N'Ingreso y alta el mismo día en un hospital o clínica, por una cirugía o procedimiento, sin pasar la noche.',
    DefinicionIa = N'Ingreso y alta el MISMO día en un hospital o clínica, por una cirugía o procedimiento (sin pernoctar).'
WHERE Codigo = 'HOSPITAL_DIA' AND Descripcion IS NULL;
UPDATE dbo.TipoReembolsoCategoria SET
    Descripcion = N'Hospital del día con un diagnóstico de la lista HH: catarata, tabique o cornetes, pólipo o hiperplasia endometrial, aborto.',
    DefinicionIa = N'Hospital del día con diagnóstico de la lista HH (catarata, tabique o cornetes, pólipo o hiperplasia endometrial, aborto). Solo si es hospital del día Y el mensaje dice que el diagnóstico está en la lista HH.'
WHERE Codigo = 'HH' AND Descripcion IS NULL;
UPDATE dbo.TipoReembolsoCategoria SET
    Descripcion = N'El sobre junta gastos de una internación u hospital del día con gastos ambulatorios que no tienen que ver con ella.',
    DefinicionIa = N'El sobre junta gastos de una internación u hospital del día con gastos ambulatorios que NO tienen que ver con ella.'
WHERE Codigo = 'MIXTO' AND Descripcion IS NULL;
UPDATE dbo.TipoReembolsoCategoria SET
    Descripcion = N'Tratamiento oncológico: producto oncológico del cliente con diagnóstico de cáncer.',
    DefinicionIa = N'Tratamiento de cáncer (quimioterapia, radioterapia, medicación oncológica) de un cliente con producto oncológico.'
WHERE Codigo = 'ONCO' AND Descripcion IS NULL;

-- Las listas de siempre, con su tipo.
UPDATE dbo.TipoReembolsoLista SET Categoria = 'HH'           WHERE Lista = 'DX_HH'         AND Categoria IS NULL;
UPDATE dbo.TipoReembolsoLista SET Categoria = 'HOSPITALARIO' WHERE Lista = 'DX_PARTO'      AND Categoria IS NULL;
UPDATE dbo.TipoReembolsoLista SET Categoria = 'ONCO'         WHERE Lista IN ('DX_CANCER', 'PRODUCTO_ONCO') AND Categoria IS NULL;
PRINT 'Semillas del embudo por tipo puestas.';
GO
