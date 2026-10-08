-- ============================================================
-- REQ-046i (PROD db-nexus-aud) — Limpieza tras las re-ingestas con procedencia.
--
-- Contexto: la re-ingesta anterior duplicó anexos porque el dedup exigía que el
-- "Version" extraído por el modelo coincidiera, y el modelo devuelve un Version
-- distinto en cada pasada ("None" vs "Anexo No.2"). Quedaron dos filas por plan:
-- una vieja SIN procedencia (Pagina NULL) y una nueva CON procedencia. Además el
-- modelo escribía como CodigoProducto un código de registro ("025-010-0117") en
-- vez del producto (IND/ONC/COR).
--
-- Este script deja el estado que ya produce el código corregido de AnexoIngestService,
-- de forma NO destructiva (reversible):
--   1) UN solo anexo ACTIVO por (ContratoId, CodigoPlan): se conserva el que TIENE
--      procedencia y es el más reciente; los demás se DESACTIVAN (IsActive=0), no se
--      borran. El selector del auditor ya filtra por IsActive=1, así desaparecen del
--      caso pero los datos quedan (se pueden reactivar si hiciera falta).
--   2) CodigoProducto derivado del TIPO del contrato base (IND / ONC / COR).
--
-- Idempotente y transaccional. Solo corre en db-nexus-aud. Dentro del alcance
-- autorizado de cargar los anexos en db-nexus-aud (corrige los duplicados que esa
-- carga generó). No borra filas.
-- ============================================================
IF DB_NAME() <> N'db-nexus-aud'
BEGIN
    RAISERROR('Req046i solo permitido en db-nexus-aud. Abortado.', 16, 1);
    RETURN;
END;
SET NOCOUNT ON; SET XACT_ABORT ON;

BEGIN TRAN;

-- ── 1) Ranking: por (ContratoId, CodigoPlan) el mejor anexo = con procedencia y más nuevo
;WITH cob AS (
    SELECT a.Id, a.ContratoId, a.CodigoPlan, a.CreatedDate,
           conPag = (SELECT COUNT(*) FROM dbo.AnexoCobertura x
                     WHERE x.AnexoId = a.Id AND x.Pagina IS NOT NULL)
    FROM dbo.Anexo a
    WHERE a.IsActive = 1
),
rk AS (
    SELECT Id,
           rn = ROW_NUMBER() OVER (
                   PARTITION BY ContratoId, CodigoPlan
                   ORDER BY CASE WHEN conPag > 0 THEN 1 ELSE 0 END DESC,
                            CreatedDate DESC, Id DESC)
    FROM cob
)
UPDATE a SET a.IsActive = 0, a.ModifiedDate = SYSUTCDATETIME()
  FROM dbo.Anexo a
  JOIN rk ON rk.Id = a.Id
 WHERE rk.rn > 1;

PRINT CONCAT('Anexos duplicados desactivados: ', @@ROWCOUNT);

-- ── 2) CodigoProducto normalizado desde el tipo del contrato base (solo activos)
UPDATE a
   SET a.CodigoProducto =
        CASE
          WHEN LOWER(c.Tipo) LIKE '%oncolog%' OR LOWER(c.Tipo) LIKE '%oncocare%' THEN 'ONC'
          WHEN LOWER(c.Tipo) LIKE '%corporativ%'                                  THEN 'COR'
          WHEN LOWER(c.Tipo) LIKE '%individual%' OR LOWER(c.Tipo) LIKE '%tradicional%'
            OR LOWER(c.Tipo) LIKE '%optimus%'                                     THEN 'IND'
          ELSE a.CodigoProducto
        END
  FROM dbo.Anexo a
  JOIN dbo.AnexoContrato c ON c.Id = a.ContratoId
 WHERE a.IsActive = 1;

PRINT CONCAT('CodigoProducto normalizados (activos): ', @@ROWCOUNT);

-- ── 3) Verificación: no debe quedar más de un anexo activo por (contrato, plan)
SELECT ContratoId, CodigoPlan, COUNT(*) AS n
  FROM dbo.Anexo WHERE IsActive = 1
 GROUP BY ContratoId, CodigoPlan HAVING COUNT(*) > 1;

SELECT c.Tipo, a.CodigoProducto, COUNT(*) AS anexosActivos
  FROM dbo.Anexo a LEFT JOIN dbo.AnexoContrato c ON c.Id = a.ContratoId
 WHERE a.IsActive = 1
 GROUP BY c.Tipo, a.CodigoProducto ORDER BY c.Tipo;

COMMIT;
