-- ============================================================
-- REQ-046y — Verificación de prestadores: lo consultado al SRI, ARCSA, ACESS y a nuestra base
--   se guarda con su fecha y se vuelve a pedir solo cuando vence (un prestador sirve para todos
--   los sobres que lo traigan). Base: la de Identity (DefaultConnection), como las de calidad.
--   Solo CREA; si la tabla ya existe, no la toca.
-- ============================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF OBJECT_ID(N'dbo.VerificacionPrestador', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.VerificacionPrestador
    (
        Id           int IDENTITY(1,1) NOT NULL CONSTRAINT PK_VerificacionPrestador PRIMARY KEY,
        Fuente       nvarchar(20)      NOT NULL,   -- sri · sri_est · nuestra · arcsa · acess
        Clave        nvarchar(40)      NOT NULL,   -- RUC, RUC|establecimientos o cédula
        Json         nvarchar(max)     NULL,       -- lo que respondió la fuente; NULL si nunca respondió
        Ok           bit               NOT NULL CONSTRAINT DF_VerificacionPrestador_Ok DEFAULT (0),
        Error        nvarchar(400)     NULL,       -- la última falla (se conserva el Json bueno anterior)
        ConsultadoEn datetime2(0)      NOT NULL,
        VenceEn      datetime2(0)      NOT NULL
    );
    CREATE UNIQUE INDEX UX_VerificacionPrestador_Fuente_Clave ON dbo.VerificacionPrestador (Fuente, Clave);
    PRINT 'dbo.VerificacionPrestador creada.';
END
ELSE PRINT 'dbo.VerificacionPrestador ya existía.';
