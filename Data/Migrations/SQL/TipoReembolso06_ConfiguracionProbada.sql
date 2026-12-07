/* =====================================================================================================================
   TipoReembolso06_ConfiguracionProbada.sql — la configuración del clasificador tal como quedó PROBADA en pruebas
   (db-nexus-test, 06-12-2026), para que producción clasifique igual.

   Generado (no se edita a mano) por _scratch/tipos-reembolso/publicar/generar_06.py, que solo LEE db-nexus-test.
   Va después de TipoReembolso01..05. Idempotente: se puede correr dos veces y queda igual.

   Qué deja:
     · Los 6 tipos con su configuración (con qué decide cada uno: documentos, IA; umbrales).
     · 139 valores de listas (diagnósticos, frases del OCR, productos): agrega los que faltan y deja igual
       si están prendidos, su tipo y si deciden solos.
     · 147 reglas con su medición y si están prendidas.
     · Los parámetros del motor (CAMPO_ZENDESK_SOBRE, CODIGO_ZENDESK_TIPO, FECHAS_MAX_DIAS, IA_CONFIANZA_MINIMA, IA_MAX_CARACTERES, IA_MAX_LOTE, MONTO_ALTO, MONTO_ATE_HOS, MONTO_ZONA, OCR_MAX_LOTE, PRECISION_MINIMA, VERSION_REGLAS, VISTA_BANDEJA).
     · Las 2 versiones del prompt de la IA y la vigente (v2) como prompt del agente
       AGENTE_TIPO_REEMBOLSO.
   Qué NO toca: la revisión automática (AUTO_*) y la escritura en Zendesk (ZD_*) siguen APAGADAS como las dejan
   01..05; se prenden desde la pantalla. No borra nada.
   ===================================================================================================================== */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR(N'Este script es solo para db-nexus-test, db-nexus-aud o LocalDB.', 16, 1);
    SET NOEXEC ON;
END
GO
IF OBJECT_ID(N'dbo.TipoReembolsoPrompt', N'U') IS NULL OR COL_LENGTH(N'dbo.TipoReembolsoEvaluacion', N'Confianza') IS NULL
BEGIN
    RAISERROR(N'Faltan TipoReembolso01..05: córrelos antes.', 16, 1);
    SET NOEXEC ON;
END
GO
BEGIN TRANSACTION;
DECLARE @quien nvarchar(256) = N'script TipoReembolso06', @nuevo nvarchar(256) = N'script TipoReembolso06 (nuevo)', @ahora datetime2 = SYSUTCDATETIME();

-- Tipos
UPDATE dbo.TipoReembolsoCategoria SET Nombre = N'Ambulatorio', ValorZendesk = N'ambulatorio', Orden = 1, Activa = 1,
       Descripcion = N'Consultas, exámenes, imágenes, medicinas, terapias o procedimientos menores sin ingreso a un hospital o clínica.', DefinicionIa = N'Consultas, exámenes, imágenes, medicinas, terapias o procedimientos menores SIN ingreso a un hospital o clínica.',
       DecideConDocumentos = 0, DecideConIa = 1, IaConfianzaMinima = 0.7500, PrecisionMinima = 0.8000,
       ModificadoPor = @quien, Modificado = @ahora
 WHERE Codigo = N'AMBULATORIO'
   AND (Nombre <> N'Ambulatorio' OR ISNULL(ValorZendesk, N'') <> ISNULL(N'ambulatorio', N'') OR Orden <> 1 OR Activa <> 1
        OR ISNULL(Descripcion, N'') <> ISNULL(N'Consultas, exámenes, imágenes, medicinas, terapias o procedimientos menores sin ingreso a un hospital o clínica.', N'') OR ISNULL(DefinicionIa, N'') <> ISNULL(N'Consultas, exámenes, imágenes, medicinas, terapias o procedimientos menores SIN ingreso a un hospital o clínica.', N'')
        OR DecideConDocumentos <> 0 OR DecideConIa <> 1
        OR ISNULL(IaConfianzaMinima, -1) <> ISNULL(0.7500, -1) OR ISNULL(PrecisionMinima, -1) <> ISNULL(0.8000, -1));
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoCategoria WHERE Codigo = N'AMBULATORIO')
    INSERT dbo.TipoReembolsoCategoria (Codigo, Nombre, ValorZendesk, Orden, Activa, Descripcion, DefinicionIa, DecideConDocumentos, DecideConIa, IaConfianzaMinima, PrecisionMinima, ModificadoPor, Modificado)
    VALUES (N'AMBULATORIO', N'Ambulatorio', N'ambulatorio', 1, 1, N'Consultas, exámenes, imágenes, medicinas, terapias o procedimientos menores sin ingreso a un hospital o clínica.', N'Consultas, exámenes, imágenes, medicinas, terapias o procedimientos menores SIN ingreso a un hospital o clínica.', 0, 1, 0.7500, 0.8000, @quien, @ahora);
UPDATE dbo.TipoReembolsoCategoria SET Nombre = N'Hospitalario', ValorZendesk = N'hospitalario', Orden = 2, Activa = 1,
       Descripcion = N'Hubo internación y el paciente pasó al menos una noche. Incluye partos y cesáreas.', DefinicionIa = N'Hubo internación y el paciente pasó al menos una noche (ingreso y alta en días distintos). Incluye partos y cesáreas.',
       DecideConDocumentos = 0, DecideConIa = 1, IaConfianzaMinima = 0.7500, PrecisionMinima = 0.8000,
       ModificadoPor = @quien, Modificado = @ahora
 WHERE Codigo = N'HOSPITALARIO'
   AND (Nombre <> N'Hospitalario' OR ISNULL(ValorZendesk, N'') <> ISNULL(N'hospitalario', N'') OR Orden <> 2 OR Activa <> 1
        OR ISNULL(Descripcion, N'') <> ISNULL(N'Hubo internación y el paciente pasó al menos una noche. Incluye partos y cesáreas.', N'') OR ISNULL(DefinicionIa, N'') <> ISNULL(N'Hubo internación y el paciente pasó al menos una noche (ingreso y alta en días distintos). Incluye partos y cesáreas.', N'')
        OR DecideConDocumentos <> 0 OR DecideConIa <> 1
        OR ISNULL(IaConfianzaMinima, -1) <> ISNULL(0.7500, -1) OR ISNULL(PrecisionMinima, -1) <> ISNULL(0.8000, -1));
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoCategoria WHERE Codigo = N'HOSPITALARIO')
    INSERT dbo.TipoReembolsoCategoria (Codigo, Nombre, ValorZendesk, Orden, Activa, Descripcion, DefinicionIa, DecideConDocumentos, DecideConIa, IaConfianzaMinima, PrecisionMinima, ModificadoPor, Modificado)
    VALUES (N'HOSPITALARIO', N'Hospitalario', N'hospitalario', 2, 1, N'Hubo internación y el paciente pasó al menos una noche. Incluye partos y cesáreas.', N'Hubo internación y el paciente pasó al menos una noche (ingreso y alta en días distintos). Incluye partos y cesáreas.', 0, 1, 0.7500, 0.8000, @quien, @ahora);
UPDATE dbo.TipoReembolsoCategoria SET Nombre = N'Hospital del día', ValorZendesk = N'hospital_del_día34', Orden = 3, Activa = 1,
       Descripcion = N'Ingreso y alta el mismo día en un hospital o clínica, por una cirugía o procedimiento, sin pasar la noche.', DefinicionIa = N'Ingreso y alta el MISMO día en un hospital o clínica, por una cirugía o procedimiento (sin pernoctar).',
       DecideConDocumentos = 0, DecideConIa = 1, IaConfianzaMinima = 0.7500, PrecisionMinima = 0.8000,
       ModificadoPor = @quien, Modificado = @ahora
 WHERE Codigo = N'HOSPITAL_DIA'
   AND (Nombre <> N'Hospital del día' OR ISNULL(ValorZendesk, N'') <> ISNULL(N'hospital_del_día34', N'') OR Orden <> 3 OR Activa <> 1
        OR ISNULL(Descripcion, N'') <> ISNULL(N'Ingreso y alta el mismo día en un hospital o clínica, por una cirugía o procedimiento, sin pasar la noche.', N'') OR ISNULL(DefinicionIa, N'') <> ISNULL(N'Ingreso y alta el MISMO día en un hospital o clínica, por una cirugía o procedimiento (sin pernoctar).', N'')
        OR DecideConDocumentos <> 0 OR DecideConIa <> 1
        OR ISNULL(IaConfianzaMinima, -1) <> ISNULL(0.7500, -1) OR ISNULL(PrecisionMinima, -1) <> ISNULL(0.8000, -1));
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoCategoria WHERE Codigo = N'HOSPITAL_DIA')
    INSERT dbo.TipoReembolsoCategoria (Codigo, Nombre, ValorZendesk, Orden, Activa, Descripcion, DefinicionIa, DecideConDocumentos, DecideConIa, IaConfianzaMinima, PrecisionMinima, ModificadoPor, Modificado)
    VALUES (N'HOSPITAL_DIA', N'Hospital del día', N'hospital_del_día34', 3, 1, N'Ingreso y alta el mismo día en un hospital o clínica, por una cirugía o procedimiento, sin pasar la noche.', N'Ingreso y alta el MISMO día en un hospital o clínica, por una cirugía o procedimiento (sin pernoctar).', 0, 1, 0.7500, 0.8000, @quien, @ahora);
UPDATE dbo.TipoReembolsoCategoria SET Nombre = N'HH', ValorZendesk = N'hospital_del_dia_hh', Orden = 4, Activa = 1,
       Descripcion = N'Hospital del día con un diagnóstico de la lista HH: catarata, tabique o cornetes, pólipo o hiperplasia endometrial, aborto.', DefinicionIa = N'Hospital del día con diagnóstico de la lista HH (catarata, tabique o cornetes, pólipo o hiperplasia endometrial, aborto). Solo si es hospital del día Y el mensaje dice que el diagnóstico está en la lista HH.',
       DecideConDocumentos = 0, DecideConIa = 1, IaConfianzaMinima = 0.7500, PrecisionMinima = 0.8000,
       ModificadoPor = @quien, Modificado = @ahora
 WHERE Codigo = N'HH'
   AND (Nombre <> N'HH' OR ISNULL(ValorZendesk, N'') <> ISNULL(N'hospital_del_dia_hh', N'') OR Orden <> 4 OR Activa <> 1
        OR ISNULL(Descripcion, N'') <> ISNULL(N'Hospital del día con un diagnóstico de la lista HH: catarata, tabique o cornetes, pólipo o hiperplasia endometrial, aborto.', N'') OR ISNULL(DefinicionIa, N'') <> ISNULL(N'Hospital del día con diagnóstico de la lista HH (catarata, tabique o cornetes, pólipo o hiperplasia endometrial, aborto). Solo si es hospital del día Y el mensaje dice que el diagnóstico está en la lista HH.', N'')
        OR DecideConDocumentos <> 0 OR DecideConIa <> 1
        OR ISNULL(IaConfianzaMinima, -1) <> ISNULL(0.7500, -1) OR ISNULL(PrecisionMinima, -1) <> ISNULL(0.8000, -1));
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoCategoria WHERE Codigo = N'HH')
    INSERT dbo.TipoReembolsoCategoria (Codigo, Nombre, ValorZendesk, Orden, Activa, Descripcion, DefinicionIa, DecideConDocumentos, DecideConIa, IaConfianzaMinima, PrecisionMinima, ModificadoPor, Modificado)
    VALUES (N'HH', N'HH', N'hospital_del_dia_hh', 4, 1, N'Hospital del día con un diagnóstico de la lista HH: catarata, tabique o cornetes, pólipo o hiperplasia endometrial, aborto.', N'Hospital del día con diagnóstico de la lista HH (catarata, tabique o cornetes, pólipo o hiperplasia endometrial, aborto). Solo si es hospital del día Y el mensaje dice que el diagnóstico está en la lista HH.', 0, 1, 0.7500, 0.8000, @quien, @ahora);
UPDATE dbo.TipoReembolsoCategoria SET Nombre = N'Mixto', ValorZendesk = N'mixto', Orden = 5, Activa = 1,
       Descripcion = N'El sobre junta gastos de una internación u hospital del día con gastos ambulatorios que no tienen que ver con ella.', DefinicionIa = N'El sobre junta gastos de una internación u hospital del día con gastos ambulatorios que NO tienen que ver con ella.',
       DecideConDocumentos = 0, DecideConIa = 1, IaConfianzaMinima = 0.7500, PrecisionMinima = 0.8000,
       ModificadoPor = @quien, Modificado = @ahora
 WHERE Codigo = N'MIXTO'
   AND (Nombre <> N'Mixto' OR ISNULL(ValorZendesk, N'') <> ISNULL(N'mixto', N'') OR Orden <> 5 OR Activa <> 1
        OR ISNULL(Descripcion, N'') <> ISNULL(N'El sobre junta gastos de una internación u hospital del día con gastos ambulatorios que no tienen que ver con ella.', N'') OR ISNULL(DefinicionIa, N'') <> ISNULL(N'El sobre junta gastos de una internación u hospital del día con gastos ambulatorios que NO tienen que ver con ella.', N'')
        OR DecideConDocumentos <> 0 OR DecideConIa <> 1
        OR ISNULL(IaConfianzaMinima, -1) <> ISNULL(0.7500, -1) OR ISNULL(PrecisionMinima, -1) <> ISNULL(0.8000, -1));
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoCategoria WHERE Codigo = N'MIXTO')
    INSERT dbo.TipoReembolsoCategoria (Codigo, Nombre, ValorZendesk, Orden, Activa, Descripcion, DefinicionIa, DecideConDocumentos, DecideConIa, IaConfianzaMinima, PrecisionMinima, ModificadoPor, Modificado)
    VALUES (N'MIXTO', N'Mixto', N'mixto', 5, 1, N'El sobre junta gastos de una internación u hospital del día con gastos ambulatorios que no tienen que ver con ella.', N'El sobre junta gastos de una internación u hospital del día con gastos ambulatorios que NO tienen que ver con ella.', 0, 1, 0.7500, 0.8000, @quien, @ahora);
UPDATE dbo.TipoReembolsoCategoria SET Nombre = N'Onco', ValorZendesk = N'onco', Orden = 6, Activa = 1,
       Descripcion = N'Tratamiento oncológico: producto oncológico del cliente con diagnóstico de cáncer.', DefinicionIa = N'Tratamiento de cáncer (quimioterapia, radioterapia, medicación oncológica) de un cliente con producto oncológico.',
       DecideConDocumentos = 0, DecideConIa = 0, IaConfianzaMinima = 0.7500, PrecisionMinima = 0.8000,
       ModificadoPor = @quien, Modificado = @ahora
 WHERE Codigo = N'ONCO'
   AND (Nombre <> N'Onco' OR ISNULL(ValorZendesk, N'') <> ISNULL(N'onco', N'') OR Orden <> 6 OR Activa <> 1
        OR ISNULL(Descripcion, N'') <> ISNULL(N'Tratamiento oncológico: producto oncológico del cliente con diagnóstico de cáncer.', N'') OR ISNULL(DefinicionIa, N'') <> ISNULL(N'Tratamiento de cáncer (quimioterapia, radioterapia, medicación oncológica) de un cliente con producto oncológico.', N'')
        OR DecideConDocumentos <> 0 OR DecideConIa <> 0
        OR ISNULL(IaConfianzaMinima, -1) <> ISNULL(0.7500, -1) OR ISNULL(PrecisionMinima, -1) <> ISNULL(0.8000, -1));
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoCategoria WHERE Codigo = N'ONCO')
    INSERT dbo.TipoReembolsoCategoria (Codigo, Nombre, ValorZendesk, Orden, Activa, Descripcion, DefinicionIa, DecideConDocumentos, DecideConIa, IaConfianzaMinima, PrecisionMinima, ModificadoPor, Modificado)
    VALUES (N'ONCO', N'Onco', N'onco', 6, 1, N'Tratamiento oncológico: producto oncológico del cliente con diagnóstico de cáncer.', N'Tratamiento de cáncer (quimioterapia, radioterapia, medicación oncológica) de un cliente con producto oncológico.', 0, 0, 0.7500, 0.8000, @quien, @ahora);

-- Listas: diagnósticos, frases del OCR y productos
DECLARE @l TABLE (Lista varchar(40) NOT NULL, Valor nvarchar(400) NOT NULL, Etiqueta nvarchar(400) NULL, Activa bit NOT NULL, Categoria varchar(20) NULL, Decide bit NOT NULL);
INSERT INTO @l VALUES
  (N'DX', N'D23', N'acierta 79 % en 14 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'E87', N'acierta 77 % en 13 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'G43', N'acierta 92 % en 12 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'G44', N'acierta 77 % en 22 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'H11', N'acierta 94 % en 16 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'I84', N'acierta 78 % en 18 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'J02', N'acierta 77 % en 13 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'J06', N'acierta 76 % en 37 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'J20', N'acierta 68 % en 31 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'J32', N'acierta 74 % en 23 sobres', 0, N'HH', 1),
  (N'DX', N'K31', N'acierta 92 % en 12 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'K42', N'acierta 75 % en 24 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'K43', N'acierta 79 % en 14 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'K52', N'acierta 73 % en 60 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'K56', N'acierta 57 % en 30 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'K58', N'acierta 71 % en 14 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'K59', N'acierta 86 % en 44 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'K62', N'acierta 80 % en 10 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'K80', N'acierta 74 % en 73 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'K81', N'acierta 79 % en 19 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'K92', N'acierta 73 % en 11 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'M47', N'acierta 70 % en 10 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'M51', N'acierta 70 % en 50 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'M65', N'acierta 70 % en 10 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'M79', N'acierta 71 % en 14 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'N28', N'acierta 92 % en 12 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'N40', N'acierta 71 % en 14 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'N93', N'acierta 59 % en 41 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'N94', N'acierta 71 % en 14 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'O', N'acierta 81 % en 260 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'O24', N'acierta 100 % en 11 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'O32', N'acierta 89 % en 18 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'O33', N'acierta 96 % en 25 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'O36', N'acierta 92 % en 13 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'O41', N'acierta 91 % en 11 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'O42', N'acierta 83 % en 12 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'O47', N'acierta 84 % en 19 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'P', N'acierta 88 % en 40 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'P22', N'acierta 92 % en 13 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'R07', N'acierta 81 % en 21 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'R51', N'acierta 81 % en 26 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'S00', N'acierta 93 % en 15 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'S01', N'acierta 96 % en 25 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'S06', N'acierta 75 % en 12 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'S09', N'acierta 70 % en 10 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'S22', N'acierta 93 % en 15 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'S43', N'acierta 79 % en 14 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'S60', N'acierta 90 % en 10 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'S62', N'acierta 88 % en 16 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'T07', N'acierta 70 % en 33 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'W', N'acierta 83 % en 12 sobres', 0, N'AMBULATORIO', 1),
  (N'DX', N'Z00', N'acierta 71 % en 35 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'Z01', N'acierta 70 % en 10 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'Z30', N'acierta 72 % en 32 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'Z32', N'acierta 92 % en 26 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'Z34', N'acierta 79 % en 39 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'Z35', N'acierta 85 % en 40 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'Z38', N'acierta 100 % en 45 sobres', 0, N'HOSPITALARIO', 1),
  (N'DX', N'Z96', N'acierta 73 % en 33 sobres', 0, N'HH', 1),
  (N'DX_CANCER', N'C', N'Tumores malignos (C00-C97)', 1, N'ONCO', 0),
  (N'DX_CANCER', N'D0', N'Carcinoma in situ (D00-D09)', 1, N'ONCO', 0),
  (N'DX_CANCER', N'D37', N'Comportamiento incierto (D37)', 1, N'ONCO', 0),
  (N'DX_CANCER', N'D38', N'Comportamiento incierto (D38)', 1, N'ONCO', 0),
  (N'DX_CANCER', N'D39', N'Comportamiento incierto (D39)', 1, N'ONCO', 0),
  (N'DX_CANCER', N'D40', N'Comportamiento incierto (D40)', 1, N'ONCO', 0),
  (N'DX_CANCER', N'D41', N'Comportamiento incierto (D41)', 1, N'ONCO', 0),
  (N'DX_CANCER', N'D42', N'Comportamiento incierto (D42)', 1, N'ONCO', 0),
  (N'DX_CANCER', N'D43', N'Comportamiento incierto (D43)', 1, N'ONCO', 0),
  (N'DX_CANCER', N'D44', N'Comportamiento incierto (D44)', 1, N'ONCO', 0),
  (N'DX_CANCER', N'D45', N'Comportamiento incierto (D45)', 1, N'ONCO', 0),
  (N'DX_CANCER', N'D46', N'Comportamiento incierto (D46)', 1, N'ONCO', 0),
  (N'DX_CANCER', N'D47', N'Comportamiento incierto (D47)', 1, N'ONCO', 0),
  (N'DX_CANCER', N'D48', N'Comportamiento incierto (D48)', 1, N'ONCO', 0),
  (N'DX_HH', N'H25', N'Catarata senil', 1, N'HH', 0),
  (N'DX_HH', N'H26', N'Otras cataratas', 1, N'HH', 0),
  (N'DX_HH', N'H28', N'Catarata en otras enfermedades', 1, N'HH', 0),
  (N'DX_HH', N'J34', N'Tabique nasal / cornetes', 1, N'HH', 0),
  (N'DX_HH', N'N84', N'Pólipo del aparato genital femenino', 1, N'HH', 0),
  (N'DX_HH', N'N85', N'Hiperplasia endometrial', 1, N'HH', 0),
  (N'DX_HH', N'O02', N'Aborto: otros productos anormales', 1, N'HH', 0),
  (N'DX_HH', N'O03', N'Aborto espontáneo', 1, N'HH', 0),
  (N'DX_HH', N'O04', N'Aborto médico', 1, N'HH', 0),
  (N'DX_HH', N'O05', N'Otro aborto', 1, N'HH', 0),
  (N'DX_HH', N'O06', N'Aborto no especificado', 1, N'HH', 0),
  (N'DX_PARTO', N'O34', N'Atención materna por anomalía pélvica', 1, N'HOSPITALARIO', 0),
  (N'DX_PARTO', N'O80', NULL, 0, N'HOSPITALARIO', 0),
  (N'DX_PARTO', N'O82', N'Parto por cesárea', 1, N'HOSPITALARIO', 0),
  (N'DX_PARTO', N'Z37', N'Producto del parto', 1, N'HOSPITALARIO', 0),
  (N'FRASE', N'\buci\b|cuidados\s+intensivos|terapia\s+intensiva', N'uci', 1, N'HOSPITALARIO', 0),
  (N'FRASE', N'alta\s+(?:el\s+)?mismo\s+dia', N'alta mismo dia', 1, NULL, 0),
  (N'FRASE', N'anestesi', N'anestesia', 1, N'HOSPITAL_DIA', 0),
  (N'FRASE', N'anestesia\s+general', N'anestesia general', 1, NULL, 0),
  (N'FRASE', N'artroscop', N'artroscopia', 1, N'HOSPITALARIO', 0),
  (N'FRASE', N'cirugia\s+ambulatoria|ambulatoria', N'cirugia ambulatoria', 1, NULL, 0),
  (N'FRASE', N'colecistectomia', N'colecistectomia', 1, NULL, 0),
  (N'FRASE', N'colonoscop|endoscop|gastroscop', N'colonoscopia/endoscopia', 1, NULL, 0),
  (N'FRASE', N'consulta\s+medica|consulta\s+externa', N'consulta', 1, NULL, 0),
  (N'FRASE', N'cuidados\s+intensivos|terapia\s+intensiva|unidad\s+cuidados', N'cuidados intensivos (uci)', 1, N'HOSPITALARIO', 0),
  (N'FRASE', N'dia\s*cama', N'dia cama', 1, NULL, 0),
  (N'FRASE', N'dieta|alimentacion', N'alimentacion/dieta', 1, NULL, 0),
  (N'FRASE', N'emergencia', N'emergencia', 1, NULL, 0),
  (N'FRASE', N'endoscopia\s+digestiva|colonoscopia|endoscopia\s+alta', N'endoscopia o colonoscopia', 1, NULL, 0),
  (N'FRASE', N'enfermeria', N'enfermeria', 1, NULL, 0),
  (N'FRASE', N'epicrisis', N'epicrisis', 1, N'HOSPITALARIO', 0),
  (N'FRASE', N'estancia|estadia', N'estancia', 1, N'HOSPITALARIO', 0),
  (N'FRASE', N'evolucion', N'nota de evolucion', 1, NULL, 0),
  (N'FRASE', N'facoemulsif|catarata', N'facoemulsificacion', 1, N'HH', 0),
  (N'FRASE', N'facoemulsificacion|capsulorexis|catarata\s+facoemulsificacion|lente\s+intraocular', N'catarata operada (facoemulsificacion)', 1, N'HH', 0),
  (N'FRASE', N'habitacion', N'habitacion', 1, NULL, 0),
  (N'FRASE', N'hernioplastia|herniorrafia', N'hernia (hernioplastia)', 1, NULL, 0),
  (N'FRASE', N'histeroscop', N'histeroscopia', 1, N'HH', 0),
  (N'FRASE', N'histeroscopia|histeroscopica|polipectomia|aspiracion\s+restos|legrado', N'histeroscopia o legrado', 1, N'HH', 0),
  (N'FRASE', N'histopatolog|anatomopatolog|biopsia', N'patologia', 1, NULL, 0),
  (N'FRASE', N'honorarios', N'honorarios', 1, NULL, 0),
  (N'FRASE', N'hospital\s+del?\s+dia', N'hospital del dia', 1, NULL, 0),
  (N'FRASE', N'hospital\s+del?\s+dia|alta\s+(?:el\s+)?mismo\s+dia|cirugia\s+(?:del\s+dia|ambulatoria)|alta\s+ambulatoria', N'alta el mismo dia', 1, N'HOSPITAL_DIA', 0),
  (N'FRASE', N'hospital\s+del\s+dia|hospital\s+de\s+dia|cirugia\s+ambulatoria', N'hospital dia', 1, N'HOSPITAL_DIA', 0),
  (N'FRASE', N'hospitalizacion|hospitalizado|internacion', N'hospitalizacion', 1, N'HOSPITALARIO', 0),
  (N'FRASE', N'insumos|kardex|dispositivos\s+medicos', N'farmacia hosp', 1, NULL, 0),
  (N'FRASE', N'laparoscop', N'laparoscopia', 1, N'HOSPITALARIO', 0),
  (N'FRASE', N'neonat|recien\s+nacido', N'neonato', 1, N'HOSPITALARIO', 0),
  (N'FRASE', N'observacion', N'observacion', 1, NULL, 0),
  (N'FRASE', N'parto\s+cesarea|histerorrafia|histerotomia|loquios|puerperio|nacido\s+vivo|cesarea\s+segmentaria|cordon\s+umbilical|alumbramiento|episiorrafia', N'parto o cesarea', 1, N'HOSPITALARIO', 0),
  (N'FRASE', N'parto|cesarea', N'parto', 1, N'HOSPITALARIO', 0),
  (N'FRASE', N'pension', N'pension', 1, NULL, 0),
  (N'FRASE', N'protocolo\s+(?:operatorio|quirurgico)', N'protocolo operatorio', 1, N'HOSPITALARIO', 0),
  (N'FRASE', N'quimioterap', N'quimioterapia', 1, NULL, 0),
  (N'FRASE', N'quimioterap|oncolog|radioterap|inmunoterap|ciclo\s+\d', N'quimio', 1, NULL, 0),
  (N'FRASE', N'quirofano|sala\s+de\s+operaciones', N'quirofano', 1, N'HOSPITAL_DIA', 0),
  (N'FRASE', N'radioterap', N'radioterapia', 1, NULL, 0),
  (N'FRASE', N'sala\s+de\s+recuperacion|recuperacion\s+post', N'recuperacion', 1, N'HOSPITALARIO', 0),
  (N'FRASE', N'sedacion', N'sedacion', 1, NULL, 0),
  (N'FRASE', N'septoplast|turbinoplast|turbinectom', N'septoplastia', 1, N'HH', 0),
  (N'FRASE', N'septoplastia|septoplastia\s+turbinoplastia|turbinoplastia|septoplastia\s+turbinectomia', N'septoplastia o turbinoplastia', 1, N'HH', 0),
  (N'PRODUCTO', N'COR', N'acierta 54 % en 535 sobres', 0, N'HOSPITALARIO', 1),
  (N'PRODUCTO', N'IND', N'acierta 46 % en 1412 sobres', 0, N'AMBULATORIO', 1),
  (N'PRODUCTO', N'POO', N'acierta 45 % en 120 sobres', 0, N'HOSPITALARIO', 1),
  (N'PRODUCTO', N'XPR', N'acierta 57 % en 44 sobres', 0, N'AMBULATORIO', 1),
  (N'PRODUCTO_ONCO', N'ONC', N'OncoCare', 1, N'ONCO', 0);
UPDATE t SET Etiqueta = l.Etiqueta, Activa = l.Activa, Categoria = l.Categoria, Decide = l.Decide, ModificadoPor = @quien, Modificado = @ahora
  FROM dbo.TipoReembolsoLista t JOIN @l l ON l.Lista = t.Lista AND l.Valor = t.Valor
 WHERE ISNULL(t.Etiqueta, N'') <> ISNULL(l.Etiqueta, N'') OR t.Activa <> l.Activa OR ISNULL(t.Categoria, '') <> ISNULL(l.Categoria, '') OR t.Decide <> l.Decide;
PRINT CONCAT('Listas cambiadas: ', @@ROWCOUNT);
INSERT dbo.TipoReembolsoLista (Lista, Valor, Etiqueta, Activa, Categoria, Decide, ModificadoPor, Modificado)
SELECT l.Lista, l.Valor, l.Etiqueta, l.Activa, l.Categoria, l.Decide, @nuevo, @ahora
  FROM @l l WHERE NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoLista t WHERE t.Lista = l.Lista AND t.Valor = l.Valor);
PRINT CONCAT('Listas agregadas: ', @@ROWCOUNT);

-- Reglas
DECLARE @r TABLE (Senal nvarchar(400) NOT NULL, Categoria varchar(20) NOT NULL, Muestra int NULL, Aciertos int NULL, Precision decimal(9,4) NULL, PrecisionMinima decimal(9,4) NULL, Origen nvarchar(400) NULL, Activa bit NOT NULL, Nota nvarchar(max) NULL);
INSERT INTO @r VALUES
  (N'texto «neonato» & monto < 500', N'HOSPITALARIO', 48, 48, 1.0000, 0.9259, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z38', N'HOSPITALARIO', 45, 45, 1.0000, 0.9213, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z38 & monto < 10000', N'HOSPITALARIO', 45, 45, 1.0000, 0.9213, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z38 & monto < 5000', N'HOSPITALARIO', 44, 44, 1.0000, 0.9197, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z37', N'HOSPITALARIO', 41, 41, 1.0000, 0.9143, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z37 & monto < 10000', N'HOSPITALARIO', 39, 39, 1.0000, 0.9103, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z38 & monto < 3000', N'HOSPITALARIO', 39, 39, 1.0000, 0.9103, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z38 & monto >= 300', N'HOSPITALARIO', 38, 38, 1.0000, 0.9082, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx O82 & monto >= 1000', N'HOSPITALARIO', 106, 102, 0.9623, 0.9070, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z37 & monto < 5000', N'HOSPITALARIO', 36, 36, 1.0000, 0.9036, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «neonato» & dx Z38', N'HOSPITALARIO', 35, 35, 1.0000, 0.9011, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx O82', N'HOSPITALARIO', 152, 144, 0.9474, 0.8996, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx O82 & monto < 10000', N'HOSPITALARIO', 152, 144, 0.9474, 0.8996, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z37 & monto >= 300', N'HOSPITALARIO', 34, 34, 1.0000, 0.8985, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z38 & monto < 2000', N'HOSPITALARIO', 34, 34, 1.0000, 0.8985, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx O82 & monto < 5000', N'HOSPITALARIO', 148, 140, 0.9459, 0.8970, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «enfermeria» & monto < 500', N'HOSPITALARIO', 33, 33, 1.0000, 0.8957, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «neonato» & dx O82', N'HOSPITALARIO', 79, 76, 0.9620, 0.8942, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx O82 & monto >= 300', N'HOSPITALARIO', 142, 134, 0.9437, 0.8928, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z37 & monto < 3000', N'HOSPITALARIO', 32, 32, 1.0000, 0.8928, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «epicrisis» & monto < 500', N'HOSPITALARIO', 32, 32, 1.0000, 0.8928, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx O82 & monto < 3000', N'HOSPITALARIO', 129, 122, 0.9457, 0.8922, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z37 & monto >= 500', N'HOSPITALARIO', 31, 31, 1.0000, 0.8897, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z38 & monto >= 500', N'HOSPITALARIO', 31, 31, 1.0000, 0.8897, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «parto» & dx Z38', N'HOSPITALARIO', 31, 31, 1.0000, 0.8897, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «hospitalizacion» & dx Z38', N'HOSPITALARIO', 30, 30, 1.0000, 0.8865, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx O82 & monto < 2000', N'HOSPITALARIO', 109, 103, 0.9450, 0.8851, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx O82 & monto >= 500', N'HOSPITALARIO', 130, 122, 0.9385, 0.8833, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z38 & monto >= 1000', N'HOSPITALARIO', 29, 29, 1.0000, 0.8830, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z37 & monto < 2000', N'HOSPITALARIO', 28, 28, 1.0000, 0.8794, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «neonato» & dx Z37', N'HOSPITALARIO', 28, 28, 1.0000, 0.8794, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «observacion» & dx Z38', N'HOSPITALARIO', 28, 28, 1.0000, 0.8794, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «parto» & dx Z37', N'HOSPITALARIO', 28, 28, 1.0000, 0.8794, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx O82 & monto < 1500', N'HOSPITALARIO', 79, 75, 0.9494, 0.8769, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z37 & monto >= 1000', N'HOSPITALARIO', 27, 27, 1.0000, 0.8754, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «emergencia» & dx Z38', N'HOSPITALARIO', 27, 27, 1.0000, 0.8754, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «parto» & dx O82', N'HOSPITALARIO', 98, 92, 0.9388, 0.8728, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «neonato» & monto < 300', N'HOSPITALARIO', 26, 26, 1.0000, 0.8713, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «nota de evolucion» & dx Z38', N'HOSPITALARIO', 26, 26, 1.0000, 0.8713, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «observacion» & dx Z37', N'HOSPITALARIO', 26, 26, 1.0000, 0.8713, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «observacion» & dx O82', N'HOSPITALARIO', 84, 79, 0.9405, 0.8681, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx O82 & monto >= 1500', N'HOSPITALARIO', 73, 69, 0.9452, 0.8674, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z38 & monto < 1500', N'HOSPITALARIO', 25, 25, 1.0000, 0.8668, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «alimentacion/dieta» & dx Z38', N'HOSPITALARIO', 25, 25, 1.0000, 0.8668, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «emergencia» & dx Z37', N'HOSPITALARIO', 25, 25, 1.0000, 0.8668, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «enfermeria» & dx Z38', N'HOSPITALARIO', 25, 25, 1.0000, 0.8668, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «habitacion» & dx Z38', N'HOSPITALARIO', 25, 25, 1.0000, 0.8668, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «hospitalizacion» & dx Z37', N'HOSPITALARIO', 25, 25, 1.0000, 0.8668, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'RUC 1791889789001 & monto < 1500', N'AMBULATORIO', 38, 37, 0.9737, 0.8650, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «alimentacion/dieta» & dx O82', N'HOSPITALARIO', 60, 57, 0.9500, 0.8630, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «habitacion» & monto < 500', N'HOSPITALARIO', 24, 24, 1.0000, 0.8620, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «nota de evolucion» & dx Z37', N'HOSPITALARIO', 24, 24, 1.0000, 0.8620, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «alimentacion/dieta» & dx Z37', N'HOSPITALARIO', 23, 23, 1.0000, 0.8569, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «quirofano» & dx Z38', N'HOSPITALARIO', 23, 23, 1.0000, 0.8569, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «habitacion» & dx O82', N'HOSPITALARIO', 46, 44, 0.9565, 0.8547, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «nota de evolucion» & dx O82', N'HOSPITALARIO', 65, 61, 0.9385, 0.8522, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx O82 & monto < 500', N'HOSPITALARIO', 22, 22, 1.0000, 0.8513, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z37 & monto < 1500', N'HOSPITALARIO', 22, 22, 1.0000, 0.8513, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «enfermeria» & dx Z37', N'HOSPITALARIO', 22, 22, 1.0000, 0.8513, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «epicrisis» & dx Z37', N'HOSPITALARIO', 22, 22, 1.0000, 0.8513, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «emergencia» & dx O82', N'HOSPITALARIO', 72, 67, 0.9306, 0.8475, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx O82 & monto >= 2000', N'HOSPITALARIO', 43, 41, 0.9535, 0.8454, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «epicrisis» & dx Z38', N'HOSPITALARIO', 21, 21, 1.0000, 0.8454, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx H25 & monto < 2000', N'HH', 42, 40, 0.9524, 0.8421, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'cliente marcó LAB_IMA & monto < 1000', N'AMBULATORIO', 172, 154, 0.8953, 0.8407, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx H25 & monto < 3000', N'HH', 68, 63, 0.9265, 0.8391, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «quirofano» & dx O82', N'HOSPITALARIO', 68, 63, 0.9265, 0.8391, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z38 & monto >= 1500', N'HOSPITALARIO', 20, 20, 1.0000, 0.8389, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «observacion» & dx S01', N'AMBULATORIO', 20, 20, 1.0000, 0.8389, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'RUC 1791889789001 & monto < 2000', N'AMBULATORIO', 41, 39, 0.9512, 0.8386, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «hospitalizacion» & dx O82', N'HOSPITALARIO', 76, 70, 0.9211, 0.8383, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «recuperacion» & dx O82', N'HOSPITALARIO', 31, 30, 0.9677, 0.8381, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «protocolo operatorio» & dx O82', N'HOSPITALARIO', 50, 47, 0.9400, 0.8378, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx T07 & monto < 2000', N'AMBULATORIO', 19, 19, 1.0000, 0.8318, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z37 & monto >= 1500', N'HOSPITALARIO', 19, 19, 1.0000, 0.8318, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «enfermeria» & monto < 300', N'HOSPITALARIO', 19, 19, 1.0000, 0.8318, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'RUC 1791221753001 & monto < 1000', N'AMBULATORIO', 39, 37, 0.9487, 0.8311, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx H25', N'HH', 87, 79, 0.9080, 0.8289, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «epicrisis» & dx O82', N'HOSPITALARIO', 55, 51, 0.9273, 0.8274, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx H25 & monto < 10000', N'HH', 86, 78, 0.9070, 0.8270, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'RUC 1792758270001 & monto < 1000', N'AMBULATORIO', 70, 64, 0.9143, 0.8253, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx H25 & monto >= 300', N'HH', 85, 77, 0.9059, 0.8251, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «sedacion» & dx O82', N'HOSPITALARIO', 46, 43, 0.9348, 0.8250, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'RUC 0992930810001 & monto < 1000', N'AMBULATORIO', 18, 18, 1.0000, 0.8241, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx J20 & monto < 1000', N'AMBULATORIO', 18, 18, 1.0000, 0.8241, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx N93 & monto >= 3000', N'HOSPITALARIO', 18, 18, 1.0000, 0.8241, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx T07 & monto < 1500', N'AMBULATORIO', 18, 18, 1.0000, 0.8241, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «sedacion» & dx Z38', N'HOSPITALARIO', 18, 18, 1.0000, 0.8241, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «uci» & dx O82', N'HOSPITALARIO', 37, 35, 0.9459, 0.8230, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx H25 & monto < 1500', N'HH', 28, 27, 0.9643, 0.8229, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «anestesia general» & dx O82', N'HOSPITALARIO', 28, 27, 0.9643, 0.8229, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'RUC 1793178138001 & monto < 1500', N'AMBULATORIO', 53, 49, 0.9245, 0.8214, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx H25 & monto >= 500', N'HH', 83, 75, 0.9036, 0.8212, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'RUC 1791889789001 & monto < 1000', N'AMBULATORIO', 27, 26, 0.9630, 0.8172, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «cirugia ambulatoria» & dx O82', N'HOSPITALARIO', 27, 26, 0.9630, 0.8172, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «hospitalizacion» & monto < 300', N'HOSPITALARIO', 27, 26, 0.9630, 0.8172, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «enfermeria» & dx O82', N'HOSPITALARIO', 59, 54, 0.9153, 0.8165, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx R07 & monto < 1000', N'AMBULATORIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx R07 & monto < 1500', N'AMBULATORIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx R07 & monto < 2000', N'AMBULATORIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx R51 & monto < 1000', N'AMBULATORIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx S01 & monto < 1000', N'AMBULATORIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «emergencia» & dx O33', N'HOSPITALARIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «parto» & dx O33', N'HOSPITALARIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «protocolo operatorio» & dx Z38', N'HOSPITALARIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «quirofano» & dx O33', N'HOSPITALARIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx H25 & monto < 5000', N'HH', 80, 72, 0.9000, 0.8149, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «parto» & monto < 500', N'HOSPITALARIO', 50, 46, 0.9200, 0.8116, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx K59 & monto < 1500', N'AMBULATORIO', 34, 32, 0.9412, 0.8091, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx K56 & monto < 1500', N'AMBULATORIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx Z38 & monto < 1000', N'HOSPITALARIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «colonoscopia/endoscopia» & dx S01', N'AMBULATORIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «colonoscopia/endoscopia» & dx Z37', N'HOSPITALARIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «epicrisis» & dx O33', N'HOSPITALARIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «epicrisis» & monto < 300', N'HOSPITALARIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «nota de evolucion» & dx O33', N'HOSPITALARIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «protocolo operatorio» & dx O33', N'HOSPITALARIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «protocolo operatorio» & dx Z37', N'HOSPITALARIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «quirofano» & dx Z37', N'HOSPITALARIO', 16, 16, 1.0000, 0.8064, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «colonoscopia/endoscopia» & dx O82', N'HOSPITALARIO', 41, 38, 0.9268, 0.8057, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx O33', N'HOSPITALARIO', 25, 24, 0.9600, 0.8046, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx O33 & monto < 10000', N'HOSPITALARIO', 25, 24, 0.9600, 0.8046, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx S01', N'AMBULATORIO', 25, 24, 0.9600, 0.8046, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx S01 & monto < 10000', N'AMBULATORIO', 25, 24, 0.9600, 0.8046, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx S01 & monto < 2000', N'AMBULATORIO', 25, 24, 0.9600, 0.8046, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx S01 & monto < 3000', N'AMBULATORIO', 25, 24, 0.9600, 0.8046, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx S01 & monto < 5000', N'AMBULATORIO', 25, 24, 0.9600, 0.8046, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx S01 & monto >= 300', N'AMBULATORIO', 25, 24, 0.9600, 0.8046, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx S01 & monto >= 500', N'AMBULATORIO', 25, 24, 0.9600, 0.8046, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'RUC 1792848288001 & monto < 1000', N'AMBULATORIO', 33, 31, 0.9394, 0.8039, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'RUC 1793178138001 & monto < 1000', N'AMBULATORIO', 40, 37, 0.9250, 0.8014, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «emergencia» & monto < 300', N'HOSPITALARIO', 40, 37, 0.9250, 0.8014, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'cliente marcó ATE_HOS & monto < 500', N'HOSPITALARIO', 136, 124, 0.9118, 0.8521, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 0, N'Dudosa: puede ser el sobre de seguimiento de una hospitalización anterior.'),
  (N'cliente marcó ATE_HOS & monto < 300', N'HOSPITALARIO', 77, 70, 0.9091, 0.8240, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 0, N'Dudosa: puede ser el sobre de seguimiento de una hospitalización anterior.'),
  (N'producto COR & monto < 500', N'HOSPITALARIO', 70, 68, 0.9714, 0.9017, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 0, N'Dudosa: puede ser el sobre de seguimiento de una hospitalización anterior.'),
  (N'producto COR & monto < 300', N'HOSPITALARIO', 36, 34, 0.9444, 0.8186, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 0, N'Dudosa: puede ser el sobre de seguimiento de una hospitalización anterior.'),
  (N'texto «estancia» & dx O82', N'HOSPITALARIO', 20, 20, 1.0000, 0.8389, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «estancia» & monto < 500', N'HOSPITALARIO', 20, 20, 1.0000, 0.8389, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'texto «estancia» & dx Z38', N'HOSPITALARIO', 17, 17, 1.0000, 0.8157, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 1, NULL),
  (N'dx J30 & monto >= 1500', N'HOSPITAL_DIA', 13, 5, 0.3846, 0.1771, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 0, N'Acierto seguro 18 %: no llega al 80 %.'),
  (N'dx J30 & monto >= 1000', N'HOSPITAL_DIA', 15, 5, 0.3333, 0.1518, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 0, N'Acierto seguro 15 %: no llega al 80 %.'),
  (N'dx C50 & monto >= 500', N'HOSPITAL_DIA', 12, 4, 0.3333, 0.1381, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 0, N'Acierto seguro 14 %: no llega al 80 %.'),
  (N'dx C50 & monto >= 300', N'HOSPITAL_DIA', 13, 5, 0.3846, 0.1771, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 0, N'Acierto seguro 18 %: no llega al 80 %.'),
  (N'cliente marcó PRO & monto < 500', N'HOSPITAL_DIA', 14, 11, 0.7857, 0.5241, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 0, N'Acierto seguro 52 %: no llega al 80 %.'),
  (N'dx I10 & monto >= 2000', N'HOSPITAL_DIA', 13, 5, 0.3846, 0.1771, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 0, N'Acierto seguro 18 %: no llega al 80 %.'),
  (N'producto XPR & monto >= 2000', N'MIXTO', 13, 3, 0.2308, 0.0818, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 0, N'Acierto seguro 8 %: no llega al 80 %.'),
  (N'RUC 1791984722001 & monto >= 3000', N'MIXTO', 10, 3, 0.3000, 0.1078, N'Medida en sep-oct 2026 contra el tipo de Zendesk', 0, N'Acierto seguro 11 %: no llega al 80 %.');
UPDATE t SET Categoria = r.Categoria, Muestra = r.Muestra, Aciertos = r.Aciertos, Precision = r.Precision, PrecisionMinima = r.PrecisionMinima,
       Origen = r.Origen, Activa = r.Activa, Nota = r.Nota, ModificadoPor = @quien, Modificado = @ahora
  FROM dbo.TipoReembolsoRegla t JOIN @r r ON r.Senal = t.Senal
 WHERE t.Categoria <> r.Categoria OR ISNULL(t.Muestra, -1) <> ISNULL(r.Muestra, -1) OR ISNULL(t.Aciertos, -1) <> ISNULL(r.Aciertos, -1)
    OR ISNULL(t.Precision, -1) <> ISNULL(r.Precision, -1) OR ISNULL(t.PrecisionMinima, -1) <> ISNULL(r.PrecisionMinima, -1)
    OR ISNULL(t.Origen, N'') <> ISNULL(r.Origen, N'') OR t.Activa <> r.Activa OR ISNULL(t.Nota, N'') <> ISNULL(r.Nota, N'');
PRINT CONCAT('Reglas cambiadas: ', @@ROWCOUNT);
INSERT dbo.TipoReembolsoRegla (Senal, Categoria, Muestra, Aciertos, Precision, PrecisionMinima, Origen, Activa, Nota, ModificadoPor, Modificado)
SELECT r.Senal, r.Categoria, r.Muestra, r.Aciertos, r.Precision, r.PrecisionMinima, r.Origen, r.Activa, r.Nota, @nuevo, @ahora
  FROM @r r WHERE NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoRegla t WHERE t.Senal = r.Senal);
PRINT CONCAT('Reglas agregadas: ', @@ROWCOUNT);

-- Parámetros del motor (ni AUTO_* ni ZD_*: esos se prenden a mano)
UPDATE dbo.TipoReembolsoParametro SET Valor = N'360029154411', ModificadoPor = @quien, Modificado = @ahora WHERE Clave = N'CAMPO_ZENDESK_SOBRE' AND ISNULL(Valor, N'') <> N'360029154411';
UPDATE dbo.TipoReembolsoParametro SET Valor = N'360029618432', ModificadoPor = @quien, Modificado = @ahora WHERE Clave = N'CODIGO_ZENDESK_TIPO' AND ISNULL(Valor, N'') <> N'360029618432';
UPDATE dbo.TipoReembolsoParametro SET Valor = N'30', ModificadoPor = @quien, Modificado = @ahora WHERE Clave = N'FECHAS_MAX_DIAS' AND ISNULL(Valor, N'') <> N'30';
UPDATE dbo.TipoReembolsoParametro SET Valor = N'0.75', ModificadoPor = @quien, Modificado = @ahora WHERE Clave = N'IA_CONFIANZA_MINIMA' AND ISNULL(Valor, N'') <> N'0.75';
UPDATE dbo.TipoReembolsoParametro SET Valor = N'30000', ModificadoPor = @quien, Modificado = @ahora WHERE Clave = N'IA_MAX_CARACTERES' AND ISNULL(Valor, N'') <> N'30000';
UPDATE dbo.TipoReembolsoParametro SET Valor = N'200', ModificadoPor = @quien, Modificado = @ahora WHERE Clave = N'IA_MAX_LOTE' AND ISNULL(Valor, N'') <> N'200';
UPDATE dbo.TipoReembolsoParametro SET Valor = N'10000', ModificadoPor = @quien, Modificado = @ahora WHERE Clave = N'MONTO_ALTO' AND ISNULL(Valor, N'') <> N'10000';
UPDATE dbo.TipoReembolsoParametro SET Valor = N'500', ModificadoPor = @quien, Modificado = @ahora WHERE Clave = N'MONTO_ATE_HOS' AND ISNULL(Valor, N'') <> N'500';
UPDATE dbo.TipoReembolsoParametro SET Valor = N'3000', ModificadoPor = @quien, Modificado = @ahora WHERE Clave = N'MONTO_ZONA' AND ISNULL(Valor, N'') <> N'3000';
UPDATE dbo.TipoReembolsoParametro SET Valor = N'200', ModificadoPor = @quien, Modificado = @ahora WHERE Clave = N'OCR_MAX_LOTE' AND ISNULL(Valor, N'') <> N'200';
UPDATE dbo.TipoReembolsoParametro SET Valor = N'0.80', ModificadoPor = @quien, Modificado = @ahora WHERE Clave = N'PRECISION_MINIMA' AND ISNULL(Valor, N'') <> N'0.80';
UPDATE dbo.TipoReembolsoParametro SET Valor = N'6', ModificadoPor = @quien, Modificado = @ahora WHERE Clave = N'VERSION_REGLAS' AND ISNULL(Valor, N'') <> N'6';
UPDATE dbo.TipoReembolsoParametro SET Valor = N'360157274612', ModificadoPor = @quien, Modificado = @ahora WHERE Clave = N'VISTA_BANDEJA' AND ISNULL(Valor, N'') <> N'360157274612';

-- Prompt de la IA: sus versiones y la vigente como prompt del agente
IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoPrompt)
BEGIN
    INSERT dbo.TipoReembolsoPrompt (Version, Texto, Nota, Vigente, Usuario, FechaHora) VALUES (1, REPLACE(REPLACE(N'Eres auditor de reembolsos médicos de una aseguradora de salud en Ecuador. Tu tarea es una sola: decir de qué TIPO es~CR~~LF~un sobre de reembolso, leyendo sus datos y el texto OCR de sus documentos.~CR~~LF~~CR~~LF~Tipos posibles (solo estos):~CR~~LF~{TIPOS}~CR~~LF~~CR~~LF~Reglas:~CR~~LF~- Decide por lo que dicen los documentos (epicrisis, hoja de ingreso y alta, protocolo operatorio, factura del hospital~CR~~LF~  con días de habitación), no por el monto solo.~CR~~LF~- Una factura de clínica sin fechas de ingreso y alta no basta para decir HOSPITALARIO.~CR~~LF~- Cada cita debe ser texto LITERAL copiado del documento, de máximo 160 caracteres. Sin citas, la confianza no pasa de 0.5.~CR~~LF~- No inventes datos que no están.~CR~~LF~~CR~~LF~Responde SOLO con este JSON, sin texto antes ni después:~CR~~LF~{"categoria":"CODIGO_DEL_TIPO o NINGUNA","confianza":0.0,"razon":"una o dos frases","citas":["..."]}', N'~CR~', NCHAR(13)), N'~LF~', NCHAR(10)), N'El prompt de respaldo de Nexus (el agente no tenía prompt en esta base).', 0, N'yvalle@saludsa.com.ec', '2026-12-05T00:15:57');
    INSERT dbo.TipoReembolsoPrompt (Version, Texto, Nota, Vigente, Usuario, FechaHora) VALUES (2, REPLACE(REPLACE(N'Eres auditor de reembolsos médicos de una aseguradora de salud en Ecuador. Tu tarea es una sola: decir de qué TIPO es~LF~un sobre de reembolso, leyendo sus datos y el texto OCR de sus documentos.~LF~~LF~Tipos posibles (solo estos):~LF~{TIPOS}~LF~~LF~Reglas:~LF~- Decide por lo que dicen los documentos (epicrisis, hoja de ingreso y alta, protocolo operatorio, factura del hospital~LF~  con días de habitación), no por el monto solo.~LF~- Una factura de clínica sin fechas de ingreso y alta no basta para decir HOSPITALARIO.~LF~- Cada cita debe ser texto LITERAL copiado del documento, de máximo 160 caracteres. Sin citas, la confianza no pasa de 0.5.~LF~- No inventes datos que no están.~LF~~LF~Responde SOLO con este JSON, sin texto antes ni después:~LF~{"categoria":"CODIGO_DEL_TIPO o NINGUNA","confianza":0.0,"razon":"una o dos frases","citas":["..."]}', N'~CR~', NCHAR(13)), N'~LF~', NCHAR(10)), N'La lista de tipos sale de la configuración de cada tipo ({TIPOS})', 1, N'yvalle@saludsa.com.ec', '2026-12-05T00:21:14');
END
IF OBJECT_ID(N'dbo.Agent', N'U') IS NOT NULL   -- la LocalDB de prueba no la tiene
BEGIN
    UPDATE dbo.Agent SET SystemPrompt = REPLACE(REPLACE(N'Eres auditor de reembolsos médicos de una aseguradora de salud en Ecuador. Tu tarea es una sola: decir de qué TIPO es~LF~un sobre de reembolso, leyendo sus datos y el texto OCR de sus documentos.~LF~~LF~Tipos posibles (solo estos):~LF~{TIPOS}~LF~~LF~Reglas:~LF~- Decide por lo que dicen los documentos (epicrisis, hoja de ingreso y alta, protocolo operatorio, factura del hospital~LF~  con días de habitación), no por el monto solo.~LF~- Una factura de clínica sin fechas de ingreso y alta no basta para decir HOSPITALARIO.~LF~- Cada cita debe ser texto LITERAL copiado del documento, de máximo 160 caracteres. Sin citas, la confianza no pasa de 0.5.~LF~- No inventes datos que no están.~LF~~LF~Responde SOLO con este JSON, sin texto antes ni después:~LF~{"categoria":"CODIGO_DEL_TIPO o NINGUNA","confianza":0.0,"razon":"una o dos frases","citas":["..."]}', N'~CR~', NCHAR(13)), N'~LF~', NCHAR(10)), ModifiedDate = @ahora
 WHERE Code = 'AGENTE_TIPO_REEMBOLSO' AND ISNULL(SystemPrompt, N'') <> REPLACE(REPLACE(N'Eres auditor de reembolsos médicos de una aseguradora de salud en Ecuador. Tu tarea es una sola: decir de qué TIPO es~LF~un sobre de reembolso, leyendo sus datos y el texto OCR de sus documentos.~LF~~LF~Tipos posibles (solo estos):~LF~{TIPOS}~LF~~LF~Reglas:~LF~- Decide por lo que dicen los documentos (epicrisis, hoja de ingreso y alta, protocolo operatorio, factura del hospital~LF~  con días de habitación), no por el monto solo.~LF~- Una factura de clínica sin fechas de ingreso y alta no basta para decir HOSPITALARIO.~LF~- Cada cita debe ser texto LITERAL copiado del documento, de máximo 160 caracteres. Sin citas, la confianza no pasa de 0.5.~LF~- No inventes datos que no están.~LF~~LF~Responde SOLO con este JSON, sin texto antes ni después:~LF~{"categoria":"CODIGO_DEL_TIPO o NINGUNA","confianza":0.0,"razon":"una o dos frases","citas":["..."]}', N'~CR~', NCHAR(13)), N'~LF~', NCHAR(10));
    PRINT CONCAT('Prompt del agente actualizado: ', @@ROWCOUNT);
END

IF NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoCambio WHERE Usuario = @quien)
    INSERT dbo.TipoReembolsoCambio (Tabla, Clave, Antes, Despues, Usuario, FechaHora)
    VALUES ('TipoReembolsoLista', N'Configuración probada en pruebas', NULL,
            N'6 tipos, 139 valores de listas, 147 reglas, parámetros del motor y prompt v2', @quien, @ahora);
UPDATE dbo.TipoReembolsoParametro SET Valor = CAST(TRY_CAST(Valor AS int) + 1 AS nvarchar(20)), ModificadoPor = @quien, Modificado = @ahora
 WHERE Clave = 'VERSION_REGLAS' AND NOT EXISTS (SELECT 1 FROM dbo.TipoReembolsoCambio WHERE Usuario = @quien AND FechaHora < @ahora);
COMMIT TRANSACTION;

SELECT (SELECT COUNT(*) FROM dbo.TipoReembolsoCategoria WHERE DecideConIa = 1) AS TiposConIa,
       (SELECT COUNT(*) FROM dbo.TipoReembolsoLista) AS Listas, (SELECT COUNT(*) FROM dbo.TipoReembolsoRegla) AS Reglas,
       (SELECT COUNT(*) FROM dbo.TipoReembolsoRegla WHERE Activa = 1) AS ReglasPrendidas,
       (SELECT MAX(Version) FROM dbo.TipoReembolsoPrompt WHERE Vigente = 1) AS PromptVigente,
       (SELECT Valor FROM dbo.TipoReembolsoParametro WHERE Clave = 'ZD_ESCRIBIR') AS EscribeEnZendesk,
       (SELECT Valor FROM dbo.TipoReembolsoParametro WHERE Clave = 'AUTO_ACTIVO') AS RevisionAutomatica;
GO
SET NOEXEC OFF;
GO
