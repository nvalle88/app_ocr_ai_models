-- ============================================================
-- REQ-046v — Bitácora de seguridad de Nexus.
--   Quién entró (o a quién se rechazó y por qué), quién dio de alta, cambió roles,
--   desactivó cuentas o reasignó casos. Nunca guarda contraseñas.
--   Base: la de Identity (DefaultConnection). Solo crea la tabla y su índice;
--   idempotente: si ya existe, no hace nada.
-- ============================================================
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF OBJECT_ID(N'dbo.BitacoraSeguridad', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.BitacoraSeguridad
    (
        Id          int IDENTITY(1,1) NOT NULL CONSTRAINT PK_BitacoraSeguridad PRIMARY KEY,
        FechaHora   datetime2(0)      NOT NULL CONSTRAINT DF_BitacoraSeguridad_FechaHora DEFAULT (sysutcdatetime()),
        Usuario     nvarchar(256)     NOT NULL,
        Accion      nvarchar(60)      NOT NULL,
        Entidad     nvarchar(60)      NOT NULL,
        Clave       nvarchar(256)     NULL,
        Detalle     nvarchar(max)     NULL,
        DireccionIp nvarchar(64)      NULL
    );
    CREATE INDEX IX_BitacoraSeguridad_FechaHora ON dbo.BitacoraSeguridad (FechaHora DESC);
    CREATE INDEX IX_BitacoraSeguridad_Usuario_Accion ON dbo.BitacoraSeguridad (Usuario, Accion) INCLUDE (FechaHora);
    PRINT 'Tabla dbo.BitacoraSeguridad creada.';
END
ELSE
    PRINT 'dbo.BitacoraSeguridad ya existía: no se tocó.';

SELECT COUNT(*) AS Filas FROM dbo.BitacoraSeguridad;
