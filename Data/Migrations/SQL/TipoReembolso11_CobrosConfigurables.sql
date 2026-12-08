/* =============================================================================
   Clasificador de TIPO DE REEMBOLSO — lo que cobra la factura, en listas que se cambian desde la pantalla (Nexus Aud).
   Rama operaciones/clasificacion-tipo-reembolso. Va DESPUÉS de TipoReembolso10_IndicePendientes.sql.
   Pedido de Néstor, 8-dic-2026: «pasa los cobros de internación y quirófano a listas configurables».

   QUÉ HACE
     Siembra dos listas en dbo.TipoReembolsoLista con lo que el motor ya usaba (motor 2026.12.8), uno por concepto:
       COBRO_INTERNACION (tipo Hospitalario): habitación, día cama, estancia, hospitalización, pensión, cuidados intensivos.
       COBRO_QUIROFANO  (tipo Hospital del día): quirófano, derecho de sala, anestesia, sedación, recuperación.
     Valor = la expresión que se busca en el texto sin tildes y en minúsculas; Etiqueta = el nombre que se muestra.
     Con esto el motor 2026.12.9 clasifica igual que el 2026.12.8; desde ahí, lo que se apague o agregue en la pantalla
     (Reglas › Hospitalario y Hospital del día) vale desde la próxima corrida.
     Sin estas filas el motor usa los mismos conceptos, así que el orden script/publicación no cambia el resultado.

   Agrega solo los que faltan: no cambia ni prende uno que ya esté (alguien pudo apagarlo desde la pantalla).
   No borra nada. Idempotente. Correr primero en db-nexus-test.
   Rollback: TipoReembolso11_ROLLBACK.sql
   ============================================================================= */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB. Base actual: %s', 16, 1, @@SERVERNAME);
    SET NOEXEC ON;
END
GO
IF COL_LENGTH(N'dbo.TipoReembolsoLista', N'Categoria') IS NULL OR COL_LENGTH(N'dbo.TipoReembolsoLista', N'Decide') IS NULL
BEGIN
    RAISERROR(N'Faltan TipoReembolso01..10: córrelos antes.', 16, 1);
    SET NOEXEC ON;
END
GO
BEGIN TRANSACTION;
DECLARE @l TABLE (Lista varchar(30), Valor nvarchar(400), Etiqueta nvarchar(200), Categoria varchar(30));
INSERT @l VALUES
    ('COBRO_INTERNACION', N'habitacion|\bcuarto\b|\bsuite\b',                                          N'habitación',          'HOSPITALARIO'),
    ('COBRO_INTERNACION', N'dias?\s*cama',                                                            N'día cama',            'HOSPITALARIO'),
    ('COBRO_INTERNACION', N'estancia|estadia',                                                        N'estancia',            'HOSPITALARIO'),
    ('COBRO_INTERNACION', N'hospitalizacion|internacion',                                             N'hospitalización',     'HOSPITALARIO'),
    ('COBRO_INTERNACION', N'\bpension\b',                                                             N'pensión',             'HOSPITALARIO'),
    ('COBRO_INTERNACION', N'cuidados\s+intensivos|terapia\s+intensiva|\bucin?\b|\butim?\b',            N'cuidados intensivos', 'HOSPITALARIO'),
    ('COBRO_QUIROFANO',   N'quirofano|sala\s+de\s+operaciones|centro\s+quirurgico',                   N'quirófano',           'HOSPITAL_DIA'),
    ('COBRO_QUIROFANO',   N'derechos?\s+de\s+sala|uso\s+de\s+sala|sala\s+de\s+(?:cirugia|procedimientos)', N'derecho de sala', 'HOSPITAL_DIA'),
    ('COBRO_QUIROFANO',   N'anestesi',                                                                N'anestesia',           'HOSPITAL_DIA'),
    ('COBRO_QUIROFANO',   N'sedacion',                                                                N'sedación',            'HOSPITAL_DIA'),
    ('COBRO_QUIROFANO',   N'recuperacion',                                                            N'recuperación',        'HOSPITAL_DIA');

INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta, Activa, Categoria, Decide, ModificadoPor, Modificado)
SELECT l.Lista, l.Valor, l.Etiqueta, 1, l.Categoria, 0, N'script TipoReembolso11', SYSUTCDATETIME()
  FROM @l l WHERE NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista t WHERE t.Lista = l.Lista AND t.Valor = l.Valor);
PRINT CONCAT('Cobros agregados: ', @@ROWCOUNT);

SELECT Lista, Etiqueta, Activa, Categoria FROM dbo.TipoReembolsoLista
 WHERE Lista IN ('COBRO_INTERNACION', 'COBRO_QUIROFANO') ORDER BY Lista, Id;
COMMIT TRANSACTION;
GO
SET NOEXEC OFF;
GO
