/* Copia de la consulta de la herramienta «porcentaje_por_beneficio» del chat del cliente (Req046r), leída de db-nexus-aud (OPAITool) el 3-dic-2026. Si cambia allá, se vuelve a copiar. */
WITH base AS (
  SELECT PlanPedido = LTRIM(RTRIM(ISNULL(@codigoPlan, ''))),
         Prod = UPPER(LTRIM(RTRIM(ISNULL(@codigoProducto, '')))),
         VerPedida = TRY_CAST(NULLIF(LTRIM(RTRIM(ISNULL(@versionPlan, ''))), '') AS int),
         Que = LOWER(LTRIM(RTRIM(ISNULL(CAST(@que AS nvarchar(400)), N'')))),
         Todo = LOWER(ISNULL(CAST(@situacion AS nvarchar(400)), N'') + N' ' + ISNULL(CAST(@que AS nvarchar(400)), N'')),
         Tipo = CASE WHEN LOWER(ISNULL(@tipoCobertura, '')) LIKE 'hosp%' THEN 'hospitalario' ELSE 'ambulatorio' END,
         CodList = ',' + UPPER(REPLACE(ISNULL(@codigoBeneficio, ''), ' ', '')) + ','
),
/* Todo lo que se decide con el texto, una sola vez: que pidio y en que situacion. */
par AS (
  SELECT b.*,
    /* La situacion elige la cobertura: emergencia (EME01), maternidad (MAT01) o la general del plan. Un accidente es emergencia. */
    Sit = CASE WHEN b.Todo LIKE N'%emergen%' OR b.Todo LIKE N'%urgen%' OR b.Todo LIKE N'%accident%' THEN 'emergencia'
               WHEN b.Todo LIKE N'%matern%' OR b.Todo LIKE N'%embaraz%' OR b.Todo LIKE N'%prenatal%' THEN 'maternidad' ELSE 'general' END,
    fLab = CASE WHEN b.Que LIKE N'%labora%' OR b.Que LIKE N'%sangre%' OR b.Que LIKE N'%orina%' OR b.Que LIKE N'%hemogra%' OR b.Que LIKE N'%heces%' OR b.Que LIKE N'%examen%' THEN 1 ELSE 0 END,
    fImg = CASE WHEN b.Que LIKE N'%imagen%' OR b.Que LIKE N'%rayos%' OR b.Que LIKE N'%radiogra%' OR b.Que LIKE N'%rx%' OR b.Que LIKE N'%eco%' OR b.Que LIKE N'%resonan%'
                  OR b.Que LIKE N'%tomogra%' OR b.Que LIKE N'%mamogra%' OR b.Que LIKE N'%densitom%' THEN 1 ELSE 0 END,
    fCons = CASE WHEN (b.Que LIKE N'%consulta%' OR b.Que LIKE N'%cita%' OR b.Que LIKE N'%especialista%') AND b.Que NOT LIKE N'%domicil%' THEN 1 ELSE 0 END,
    fDom = CASE WHEN b.Que LIKE N'%domicil%' OR b.Que LIKE N'%visita%' THEN 1 ELSE 0 END,
    fAcc = CASE WHEN b.Todo LIKE N'%accident%' THEN 1 ELSE 0 END,
    fMed = CASE WHEN b.Que LIKE N'%medicina%' OR b.Que LIKE N'%medicamento%' OR b.Que LIKE N'%farmac%' OR b.Que LIKE N'%receta%' OR b.Que LIKE N'%pastilla%' OR b.Que LIKE N'%remedio%' THEN 1 ELSE 0 END,
    fG = CASE WHEN b.Que LIKE N'%generic%' THEN 1 ELSE 0 END,
    fM = CASE WHEN b.Que LIKE N'%marca%' OR b.Que LIKE N'%comercial%' THEN 1 ELSE 0 END,
    fC = CASE WHEN b.Que LIKE N'%continu%' OR b.Que LIKE N'%cronic%' THEN 1 ELSE 0 END,
    /* Pide generica y no marca: si el plan no tiene beneficio de generica, el de medicinas (A010) es el suyo. */
    fResp = CASE WHEN (b.Que LIKE N'%generic%' AND b.Que NOT LIKE N'%marca%')
                   OR ((CHARINDEX(',A011,', b.CodList) + CHARINDEX(',A096,', b.CodList) + CHARINDEX(',A098,', b.CodList)) > 0
                       AND (CHARINDEX(',A010,', b.CodList) + CHARINDEX(',A097,', b.CodList) + CHARINDEX(',A099,', b.CodList)) = 0) THEN 1 ELSE 0 END,
    /* La version: la del contrato, si no vino, la del contrato activo de sus personas, si tampoco, la mas alta del plan. */
    V = COALESCE(b.VerPedida,
          (SELECT TOP 1 c.VersionPlan FROM Salud.dbo.Cl04Contratos c WITH (NOLOCK)
           WHERE c.CodigoPlan = b.PlanPedido AND c.CodigoProducto = b.Prod AND c.CodigoEstadoContrato = 1 AND LEN(ISNULL(@personas, '')) > 0
             AND c.PersonaNumero IN (SELECT TRY_CAST(LTRIM(RTRIM(value)) AS int) FROM STRING_SPLIT(@personas, ','))),
          (SELECT MAX(x.VersionPlan) FROM Salud.dbo.Pr05Beneficios x WITH (NOLOCK) WHERE x.CodigoPlan = b.PlanPedido AND x.CodigoProducto = b.Prod)),
    ComoVersion = CASE WHEN b.VerPedida IS NOT NULL THEN 'version ' + CONVERT(varchar(6), b.VerPedida) + ' (la de su contrato)'
                       WHEN EXISTS (SELECT 1 FROM Salud.dbo.Cl04Contratos c WITH (NOLOCK)
                                    WHERE c.CodigoPlan = b.PlanPedido AND c.CodigoProducto = b.Prod AND c.CodigoEstadoContrato = 1 AND LEN(ISNULL(@personas, '')) > 0
                                      AND c.PersonaNumero IN (SELECT TRY_CAST(LTRIM(RTRIM(value)) AS int) FROM STRING_SPLIT(@personas, ',')))
                         THEN 'la version de su contrato activo'
                       ELSE 'la version mas reciente del plan: no se paso la version, CONFIRMALA' END
  FROM base b
),
/* Lo que se pidio: los codigos que vienen de buscar_medicina o buscar_prestacion, y las palabras del afiliado. */
pedidos AS (
  SELECT Cod = UPPER(LTRIM(RTRIM(value))), Origen = 'codigo' FROM STRING_SPLIT(ISNULL(@codigoBeneficio, ''), ',')
  WHERE LEN(LTRIM(RTRIM(value))) BETWEEN 3 AND 10
  UNION ALL
  SELECT v.Cod, 'palabra' FROM par p CROSS JOIN (VALUES
      ('A002', 'cons', 0, 0, 0), ('A003', 'lab', 0, 0, 0), ('A004', 'img', 0, 0, 0), ('A012', 'dom', 0, 0, 0), ('A017', 'acc', 0, 0, 0),
      /* Medicinas: G generica, M marca, C uso continuo. En los planes nuevos el credito en farmacia usa A096, A098 y A099, y el reembolso A010 y A011. */
      ('A010', 'med', 0, 1, 1), ('A011', 'med', 1, 0, 1), ('A096', 'med', 1, 1, 0), ('A098', 'med', 1, 0, 1), ('A099', 'med', 0, 1, 1)
    ) v(Cod, Grupo, G, M, C)
  WHERE (v.Grupo = 'cons' AND p.fCons = 1) OR (v.Grupo = 'lab' AND p.fLab = 1) OR (v.Grupo = 'img' AND p.fImg = 1)
     OR (v.Grupo = 'dom' AND p.fDom = 1) OR (v.Grupo = 'acc' AND p.fAcc = 1)
     OR (v.Grupo = 'med' AND (p.fMed + p.fG + p.fM + p.fC) > 0 AND (p.fG = 0 OR v.G = 1) AND (p.fM = 0 OR v.M = 1) AND (p.fC = 0 OR v.C = 1))
  UNION ALL
  SELECT 'A010', 'respaldo' FROM par p WHERE p.fResp = 1
  UNION ALL
  /* Sin nada reconocible: en emergencia o maternidad lo principal de esa cobertura, y sin texto un resumen del plan. */
  SELECT d.Cod, 'resumen' FROM par p CROSS JOIN (VALUES ('A002', 1), ('A003', 1), ('A004', 1), ('A010', 1), ('A011', 1), ('A096', 1), ('A098', 1), ('A099', 1), ('A012', 0), ('A017', 1)) d(Cod, EnEmergencia)
  WHERE LEN(p.CodList) <= 2 AND (p.fLab + p.fImg + p.fCons + p.fDom + p.fAcc + p.fMed + p.fG + p.fM + p.fC) = 0
    AND (p.Sit <> 'general' OR LEN(p.Que) = 0) AND (p.Sit = 'general' OR d.EnEmergencia = 1)
  UNION ALL
  /* Otra palabra (vacunas, audifonos, terapia): se busca en el nombre del beneficio. */
  SELECT cb.CodigoBeneficio, 'nombre' FROM par p CROSS APPLY STRING_SPLIT(p.Que, ' ') w
  JOIN Salud.dbo.Pr07CatalogoBeneficios cb WITH (NOLOCK) ON cb.NombreBeneficio LIKE N'%' + LEFT(LTRIM(RTRIM(w.value)), 6) + N'%'
  WHERE LEN(p.CodList) <= 2 AND (p.fLab + p.fImg + p.fCons + p.fDom + p.fAcc + p.fMed + p.fG + p.fM + p.fC) = 0
    AND p.Sit = 'general' AND LEN(LTRIM(RTRIM(w.value))) >= 5
),
ped AS (SELECT Cod, SoloRespaldo = MIN(CASE WHEN Origen = 'respaldo' THEN 1 ELSE 0 END) FROM pedidos GROUP BY Cod),
filas AS (
  SELECT b.CodigoBeneficio, b.CodigoCobertura, TipoCob = LOWER(b.TipoCobertura), b.PorcentajeConConvenio, b.PorcentajeSinConvenio,
         b.AplicaDeducible, b.AplicaDeducibleRed, b.AplicaCarencia, b.DiasCarenciaBeneficios, b.MontoPorPrestacion, b.CantidadPorPrestacion, b.DiasReclamo,
         Pedido = CASE WHEN pd.Cod IS NULL THEN 0 ELSE 1 END, SoloRespaldo = ISNULL(pd.SoloRespaldo, 0),
         CobPri = CASE b.CodigoCobertura WHEN 'EME01' THEN CASE WHEN p.Sit = 'emergencia' THEN 1 ELSE 9 END
                                         WHEN 'MAT01' THEN CASE WHEN p.Sit = 'maternidad' THEN 1 ELSE 9 END
                                         WHEN 'PER01' THEN 2 WHEN 'INC01' THEN 3 WHEN 'PER01_OC' THEN 4 ELSE 9 END
  FROM par p
  JOIN Salud.dbo.Pr05Beneficios b WITH (NOLOCK) ON b.CodigoPlan = p.PlanPedido AND b.VersionPlan = p.V AND b.CodigoProducto = p.Prod
  LEFT JOIN ped pd ON pd.Cod = b.CodigoBeneficio
  WHERE b.CodigoCobertura IN ('EME01', 'MAT01', 'PER01', 'INC01', 'PER01_OC')
    AND (b.TipoCobertura = p.Tipo OR b.TipoCobertura = 'ambos')
    AND (pd.Cod IS NOT NULL OR b.CodigoBeneficio IN ('A096', 'A011'))
),
/* La cobertura de mas prioridad para cada prestacion, y 'ambos' antes que el tipo concreto, como la liquidacion. */
e1 AS (
  SELECT f.*,
         rn = ROW_NUMBER() OVER (PARTITION BY f.CodigoBeneficio ORDER BY f.CobPri, CASE WHEN f.TipoCob = 'ambos' THEN 0 ELSE 1 END),
         DosValores = CASE WHEN MIN(f.PorcentajeConConvenio) OVER (PARTITION BY f.CodigoBeneficio, f.CodigoCobertura) <> MAX(f.PorcentajeConConvenio) OVER (PARTITION BY f.CodigoBeneficio, f.CodigoCobertura)
                             OR MIN(f.PorcentajeSinConvenio) OVER (PARTITION BY f.CodigoBeneficio, f.CodigoCobertura) <> MAX(f.PorcentajeSinConvenio) OVER (PARTITION BY f.CodigoBeneficio, f.CodigoCobertura)
                           THEN 1 ELSE 0 END,
         EsPlanNuevo = MAX(CASE WHEN f.CodigoBeneficio = 'A096' THEN 1 ELSE 0 END) OVER (),
         TieneGenerica = MAX(CASE WHEN f.CodigoBeneficio = 'A011' THEN 1 ELSE 0 END) OVER ()
  FROM filas f WHERE f.CobPri < 9
),
e2 AS (
  SELECT e.*,
         EsNueva = CASE WHEN e.CodigoBeneficio IN ('A096', 'A097', 'A098', 'A099') THEN 1 ELSE 0 END,
         HayNuevas = MAX(CASE WHEN e.CodigoBeneficio IN ('A096', 'A097', 'A098', 'A099') THEN 1 ELSE 0 END) OVER (),
         HayViejas = MAX(CASE WHEN e.CodigoBeneficio IN ('A010', 'A011') THEN 1 ELSE 0 END) OVER (),
         HayGenerica = MAX(CASE WHEN e.CodigoBeneficio IN ('A011', 'A096', 'A098') AND e.SoloRespaldo = 0 THEN 1 ELSE 0 END) OVER (),
         NConMin = MIN(CASE WHEN e.CodigoBeneficio IN ('A096', 'A097', 'A098', 'A099') THEN e.PorcentajeConConvenio END) OVER (),
         NConMax = MAX(CASE WHEN e.CodigoBeneficio IN ('A096', 'A097', 'A098', 'A099') THEN e.PorcentajeConConvenio END) OVER (),
         NSinMin = MIN(CASE WHEN e.CodigoBeneficio IN ('A096', 'A097', 'A098', 'A099') THEN e.PorcentajeSinConvenio END) OVER (),
         NSinMax = MAX(CASE WHEN e.CodigoBeneficio IN ('A096', 'A097', 'A098', 'A099') THEN e.PorcentajeSinConvenio END) OVER ()
  FROM e1 e WHERE e.rn = 1 AND e.Pedido = 1
),
/* En un plan nuevo la medicina por reembolso (A010, A011) solo se muestra si su porcentaje no es el mismo que el de credito en farmacia. */
salida AS (
  SELECT e.*,
         Con = CASE WHEN e.PorcentajeConConvenio BETWEEN 0 AND 100 THEN e.PorcentajeConConvenio END,
         Sin = CASE WHEN e.PorcentajeSinConvenio BETWEEN 0 AND 100 THEN e.PorcentajeSinConvenio END,
         Via = CASE WHEN e.EsPlanNuevo = 1 AND e.EsNueva = 1 THEN 'credito en farmacia'
                    WHEN e.EsPlanNuevo = 1 AND e.CodigoBeneficio IN ('A010', 'A011') AND e.HayNuevas = 1 THEN 'reembolso' END
  FROM e2 e
  WHERE NOT (e.SoloRespaldo = 1 AND e.HayGenerica = 1)
    AND NOT (e.EsPlanNuevo = 0 AND e.HayViejas = 1 AND e.EsNueva = 1)
    AND NOT (e.EsPlanNuevo = 1 AND e.CodigoBeneficio IN ('A010', 'A011') AND e.HayNuevas = 1
             AND e.NConMin = e.PorcentajeConConvenio AND e.NConMax = e.PorcentajeConConvenio
             AND e.NSinMin = e.PorcentajeSinConvenio AND e.NSinMax = e.PorcentajeSinConvenio)
),
res AS (
  SELECT Orden = CASE s.CodigoBeneficio WHEN 'A002' THEN 1 WHEN 'A003' THEN 2 WHEN 'A004' THEN 3 WHEN 'A011' THEN 4 WHEN 'A010' THEN 5
                   WHEN 'A096' THEN 6 WHEN 'A097' THEN 7 WHEN 'A098' THEN 8 WHEN 'A099' THEN 9 WHEN 'A012' THEN 10 WHEN 'A017' THEN 11 ELSE 20 END,
    Prestacion = CASE s.CodigoBeneficio
                   WHEN 'A002' THEN 'Consulta medica'
                   WHEN 'A003' THEN 'Laboratorio clinico (examenes de sangre, orina, heces)'
                   WHEN 'A004' THEN 'Imagen (rayos X, ecografia, tomografia, resonancia, mamografia)'
                   WHEN 'A010' THEN CASE WHEN s.TieneGenerica = 1 THEN 'Medicinas de marca' ELSE 'Medicinas (genericas y de marca)' END
                   WHEN 'A011' THEN 'Medicinas genericas'
                   WHEN 'A096' THEN 'Medicinas de uso no continuo (genericas o de marca)'
                   WHEN 'A097' THEN 'Medicinas de marca de uso no continuo'
                   WHEN 'A098' THEN 'Medicinas genericas de uso continuo'
                   WHEN 'A099' THEN 'Medicinas de marca de uso continuo'
                   WHEN 'A012' THEN 'Visita medica a domicilio'
                   WHEN 'A017' THEN 'Atencion de emergencia por accidente'
                   ELSE LTRIM(RTRIM(ISNULL(cb.NombreBeneficio, s.CodigoBeneficio))) END,
    s.CodigoBeneficio,
    Cobertura = CASE WHEN s.CodigoCobertura = 'EME01' THEN 'emergencia' WHEN s.CodigoCobertura = 'MAT01' THEN 'maternidad' ELSE 'general del plan' END
                + ' (' + LTRIM(RTRIM(ISNULL(ct.NombreCobertura, s.CodigoCobertura))) + ')',
    Atencion = CASE WHEN s.TipoCob = 'ambos' THEN 'ambulatoria y hospitalaria' WHEN s.TipoCob = 'hospitalario' THEN 'hospitalaria' ELSE 'ambulatoria' END,
    PorcentajeConConvenio = s.Con,
    PorcentajeSinConvenio = s.Sin,
    QueSignifica =
        CASE WHEN s.Con IS NULL OR s.Sin IS NULL THEN 'El porcentaje del plan esta mal cargado para esta prestacion: NO des un numero.'
             WHEN s.Con = 0 AND s.Sin = 0 THEN 'Su plan no cubre esta prestacion (0 %).'
             WHEN s.Sin = 0 THEN 'Con un prestador de su red le cubre el ' + CONVERT(varchar(8), CAST(s.Con AS int)) + ' %. Fuera de su red no se cubre.'
             WHEN s.Con = s.Sin THEN 'Le cubre el ' + CONVERT(varchar(8), CAST(s.Con AS int)) + ' %, con o sin convenio.'
             WHEN s.Con = 0 THEN 'Con prestadores en convenio no se cubre (0 %), sin convenio el ' + CONVERT(varchar(8), CAST(s.Sin AS int)) + ' %. Es raro: confirmalo antes de decirlo.'
             ELSE 'Con un prestador en convenio le cubre el ' + CONVERT(varchar(8), CAST(s.Con AS int)) + ' %, sin convenio el ' + CONVERT(varchar(8), CAST(s.Sin AS int)) + ' %.' END
      + CASE WHEN s.Con IS NULL OR s.Sin IS NULL OR (s.Con = 0 AND s.Sin = 0) THEN ''
             WHEN s.AplicaDeducible = 1 AND s.AplicaDeducibleRed = 0 AND s.EsPlanNuevo = 1 AND s.Sin = 0 THEN ' En su red no se descuenta deducible.'
             WHEN s.AplicaDeducible = 1 AND s.AplicaDeducibleRed = 0 AND s.EsPlanNuevo = 1 THEN ' En su red no se descuenta deducible, fuera de ella primero se descuenta.'
             WHEN s.AplicaDeducible = 1 THEN ' Primero se descuenta su deducible, si aun no lo completa.'
             ELSE ' No se descuenta deducible.' END
      + CASE WHEN s.Con IS NULL OR s.Sin IS NULL OR (s.Con = 0 AND s.Sin = 0) THEN ''
             ELSE CASE WHEN s.MontoPorPrestacion > 0 AND s.MontoPorPrestacion < 9999 THEN ' Tope: hasta US$ ' + CONVERT(varchar(12), CAST(s.MontoPorPrestacion AS decimal(12, 2))) + ' al ano.' ELSE '' END
                + CASE WHEN s.CantidadPorPrestacion > 0 AND s.CantidadPorPrestacion < 99 THEN ' Hasta ' + CONVERT(varchar(6), s.CantidadPorPrestacion) + ' atenciones al ano.' ELSE '' END
                + CASE WHEN s.AplicaCarencia = 1 AND s.DiasCarenciaBeneficios > 0 THEN ' Carencia de ' + CONVERT(varchar(6), s.DiasCarenciaBeneficios) + ' dias desde que entro al plan.' ELSE '' END END
      + CASE WHEN s.Via = 'credito en farmacia' THEN ' Es el de credito en farmacia.' WHEN s.Via = 'reembolso' THEN ' Es el de reembolso.' ELSE '' END,
    Deducible = CASE WHEN s.Con = 0 AND s.Sin = 0 THEN NULL
                     WHEN s.AplicaDeducible = 1 AND s.AplicaDeducibleRed = 0 AND s.EsPlanNuevo = 1 AND s.Sin = 0 THEN 'no'
                     WHEN s.AplicaDeducible = 1 AND s.AplicaDeducibleRed = 0 AND s.EsPlanNuevo = 1 THEN 'solo fuera de su red'
                     WHEN s.AplicaDeducible = 1 THEN 'si' ELSE 'no' END,
    Via = s.Via,
    TopeAnual = CASE WHEN s.Con > 0 AND s.MontoPorPrestacion > 0 AND s.MontoPorPrestacion < 9999 THEN s.MontoPorPrestacion END,
    CarenciaDias = CASE WHEN s.Con > 0 AND s.AplicaCarencia = 1 AND s.DiasCarenciaBeneficios > 0 THEN s.DiasCarenciaBeneficios END,
    DiasParaPresentarReembolso = s.DiasReclamo,
    ComoSeEligio = p.ComoVersion
      + CASE WHEN p.Sit = 'emergencia' AND s.CodigoCobertura <> 'EME01' THEN '. Su plan no tiene valores aparte para emergencia: se aplican los de su cobertura general.'
             WHEN p.Sit = 'maternidad' AND s.CodigoCobertura <> 'MAT01' THEN '. Su plan no tiene valores aparte para maternidad en esta prestacion: se aplican los de su cobertura general.'
             ELSE '' END,
    Alerta = CASE WHEN s.Con IS NULL OR s.Sin IS NULL THEN 'Valor fuera de rango en el plan: escalar, no responder con un numero.'
                  WHEN s.DosValores = 1 THEN 'El plan trae dos valores para esta prestacion, se muestra el que aplica la liquidacion. Dilo como referencia.' END
  FROM salida s CROSS JOIN par p
  LEFT JOIN Salud.dbo.Pr07CatalogoBeneficios cb WITH (NOLOCK) ON cb.CodigoBeneficio = s.CodigoBeneficio
  LEFT JOIN Salud.dbo.Pr10CatalogoCoberturas ct WITH (NOLOCK) ON ct.CodigoCobertura = s.CodigoCobertura
  UNION ALL
  /* Si no hay nada que mostrar, se dice POR QUE, para que no se lea como "no esta cubierto". */
  SELECT 99, NULL, NULL, NULL, NULL, NULL, NULL,
    QueSignifica = CASE
      WHEN p.V IS NULL OR NOT EXISTS (SELECT 1 FROM Salud.dbo.Pr05Beneficios b2 WITH (NOLOCK) WHERE b2.CodigoPlan = p.PlanPedido AND b2.VersionPlan = p.V AND b2.CodigoProducto = p.Prod)
        THEN 'Este plan no tiene porcentajes cargados en la tabla de beneficios. Pasa con productos que no son de gastos medicos (exequial, asistencia, credito ambulatorio). NO des un porcentaje ni digas que no esta cubierto: que lo confirme en el 6020920.'
      WHEN NOT EXISTS (SELECT 1 FROM ped)
        THEN 'No se reconocio la prestacion. Pasa que = laboratorio, imagen, medicina, consulta, domicilio, emergencia o accidente, o usa buscar_prestacion y pasa su CodigoBeneficio.'
      ELSE 'Su plan no lista esta prestacion en su cobertura ' + CASE WHEN p.Tipo = 'hospitalario' THEN 'hospitalaria' ELSE 'ambulatoria' END + ' general. NO digas que no esta cubierta: puede ir por otra via. Que lo confirme en el 6020920.' END,
    NULL, NULL, NULL, NULL, NULL,
    ComoSeEligio = CASE WHEN p.V IS NULL THEN 'no se encontro la version del plan' ELSE p.ComoVersion END,
    Alerta = 'SIN FILAS'
  FROM par p
  WHERE NOT EXISTS (SELECT 1 FROM salida)
)
SELECT TOP 12 Prestacion, CodigoBeneficio, Cobertura, Atencion, PorcentajeConConvenio, PorcentajeSinConvenio, QueSignifica,
       Deducible, Via, TopeAnual, CarenciaDias, DiasParaPresentarReembolso, ComoSeEligio, Alerta
FROM res ORDER BY Orden, CodigoBeneficio