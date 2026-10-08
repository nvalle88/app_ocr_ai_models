-- ============================================================
-- REQ-046o · Elimina de db-nexus-aud el caso de Auditoría del sobre NA-2964202, para volver a
-- importarlo desde cero ("Auditar este sobre").
--
-- SOLO db-nexus-aud: no toca M-Files, el broker, Zendesk ni las bases de Saludsa. Los PDF del caso
-- en el blob quedan (sin referencia). IRREVERSIBLE.
--
-- Medido antes de redactarlo (30-sep-2026): 1 caso · 4 notas · 4 documentos · 17 hojas OCR ·
-- 1 ejecución (dictamen) con 12 llamadas a herramientas = 39 filas. Sin filas en Usage, CaseReview,
-- FinalResponseResult ni en las tablas Documento* (esas además borran en cascada con el documento).
-- ============================================================
SET XACT_ABORT ON;
SET NOCOUNT ON;

IF DB_NAME() <> 'db-nexus-aud'
BEGIN
    RAISERROR('Este script es solo para db-nexus-aud: no se borra nada.', 16, 1);
    RETURN;
END;

DECLARE @caso uniqueidentifier = 'F053548D-C668-4B86-A0F9-2FB31C4D2EA4';

-- Guarda: el caso existe, es de Auditoría y es el de NA-2964202.
IF NOT EXISTS (SELECT 1
               FROM ProcessCase c
               JOIN Notes n ON n.CaseCode = c.CaseCode AND n.Title = 'ContextoSobre'
               WHERE c.CaseCode = @caso
                 AND c.DefinitionCode = 'AUDITORIA_MEDICINA'
                 AND n.Detail LIKE '%"numeroSobre":"NA-2964202"%')
BEGIN
    RAISERROR('El caso no es el de NA-2964202 o ya no existe: no se borra nada.', 16, 1);
    RETURN;
END;

DECLARE @r TABLE (Tabla varchar(40), Filas int);

BEGIN TRAN;

    -- de las hojas hacia el caso (orden de las llaves foráneas)
    DELETE ti FROM ToolInvocation ti
    JOIN StepExecution se ON se.ExecutionId = ti.ExecutionId
    WHERE se.CaseCode = @caso;                                           INSERT @r VALUES ('ToolInvocation', @@ROWCOUNT);

    DELETE u FROM Usage u
    JOIN StepExecution se ON se.ExecutionId = u.StepExecutionId
    WHERE se.CaseCode = @caso;                                           INSERT @r VALUES ('Usage', @@ROWCOUNT);

    DELETE FROM StepExecution WHERE CaseCode = @caso;                    INSERT @r VALUES ('StepExecution', @@ROWCOUNT);

    DELETE p FROM DataFilePage p
    JOIN DataFile f ON f.Id = p.DataFileId
    WHERE f.CaseCode = @caso;                                            INSERT @r VALUES ('DataFilePage', @@ROWCOUNT);

    DELETE FROM DataFile            WHERE CaseCode = @caso;              INSERT @r VALUES ('DataFile', @@ROWCOUNT);
    DELETE FROM Notes               WHERE CaseCode = @caso;              INSERT @r VALUES ('Notes', @@ROWCOUNT);
    DELETE FROM CaseReview          WHERE CaseCode = @caso;              INSERT @r VALUES ('CaseReview', @@ROWCOUNT);
    DELETE FROM FinalResponseResult WHERE CaseCode = @caso;              INSERT @r VALUES ('FinalResponseResult', @@ROWCOUNT);
    DELETE FROM ProcessCase         WHERE CaseCode = @caso;              INSERT @r VALUES ('ProcessCase', @@ROWCOUNT);

    -- Se borró exactamente UN caso y no le quedó nada colgado; si no, se deshace todo.
    IF (SELECT Filas FROM @r WHERE Tabla = 'ProcessCase') <> 1
       OR EXISTS (SELECT 1 FROM DataFile WHERE CaseCode = @caso)
       OR EXISTS (SELECT 1 FROM Notes WHERE CaseCode = @caso)
       OR EXISTS (SELECT 1 FROM StepExecution WHERE CaseCode = @caso)
    BEGIN
        ROLLBACK;
        RAISERROR('La verificación falló: se deshizo todo, no se borró nada.', 16, 1);
        RETURN;
    END;

COMMIT;

-- Lo borrado (esperado: ToolInvocation 12 · StepExecution 1 · DataFilePage 17 · DataFile 4 ·
-- Notes 4 · ProcessCase 1; el resto 0).
SELECT Tabla, Filas FROM @r;
