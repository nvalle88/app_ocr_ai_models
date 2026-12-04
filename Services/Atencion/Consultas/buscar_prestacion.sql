/* Copia de la consulta de la herramienta «buscar_prestacion» del chat del cliente (Req046r), leída de db-nexus-aud (OPAITool) el 3-dic-2026. Si cambia allá, se vuelve a copiar. */
WITH ent AS (
  /* El texto como lo dice el afiliado, con las palabras de la calle traducidas a las del catalogo. */
  SELECT t = REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(
               N' ' + LOWER(TRANSLATE(CAST(ISNULL(@texto, N'') AS nvarchar(400)) COLLATE SQL_Latin1_General_CP1_CI_AI, N',.;:()/-_%[]"', N'             ')) + N' ',
               N' hemograma completo ', N' biometria hematica '), N' hemograma ', N' biometria hematica '),
               N' examen de sangre ', N' biometria hematica '), N' examenes de sangre ', N' biometria hematica '), N' analisis de sangre ', N' biometria hematica '),
               N' examen de orina ', N' emo '), N' examen general de orina ', N' emo '), N' orina completo ', N' emo '),
               N' examen de heces ', N' coproparasitario '), N' rayos x ', N' rx '), N' tac ', N' tomografia '),
               N' ekg ', N' electrocardiograma '), N' ecg ', N' electrocardiograma '), N' eco ', N' ecografia ')
),
pal AS (
  SELECT DISTINCT w = LTRIM(RTRIM(value)) FROM ent CROSS APPLY STRING_SPLIT(ent.t, N' ')
  WHERE LEN(LTRIM(RTRIM(value))) >= 1
    AND LTRIM(RTRIM(value)) NOT IN (N'de', N'del', N'la', N'las', N'el', N'los', N'en', N'y', N'o', N'a', N'e', N'u', N'al', N'con', N'sin', N'para', N'por',
        N'un', N'una', N'unos', N'unas', N'mi', N'me', N'se', N'su', N'examen', N'examenes', N'prueba', N'pruebas', N'analisis', N'estudio',
        N'hacer', N'hacerme', N'realizar', N'cuanto', N'cubre', N'cuesta', N'costo', N'precio', N'tengo', N'que', N'ambas', N'ambos')
),
/* La raiz: sin la s final, y las palabras largas recortadas (abdominal y abdomen, lipidico y lipido, rodilla y rodillas). */
raiz AS (
  SELECT w, r = CASE WHEN LEN(w1) >= 8 THEN LEFT(w1, LEN(w1) - 3) WHEN LEN(w1) = 7 THEN LEFT(w1, 5) ELSE w1 END
  FROM (SELECT w, w1 = CASE WHEN LEN(w) >= 4 AND RIGHT(w, 1) = N's' THEN LEFT(w, LEN(w) - 1) ELSE w END FROM pal) x
),
alt AS (
  SELECT w, p = r FROM raiz
  UNION
  SELECT r.w, s.p FROM raiz r JOIN (VALUES
    (N'ecogra', N'eco'), (N'ultrason', N'eco'), (N'tomogra', N'tac'), (N'escan', N'tomogra'), (N'escan', N'tac'),
    (N'resonan', N'rmi'), (N'radiogr', N'rx'), (N'rayo', N'rx'), (N'placa', N'rx'), (N'hece', N'copro'), (N'sangr', N'biomet')
  ) s(r, p) ON s.r = r.r
),
total AS (SELECT n = COUNT(DISTINCT w) FROM raiz),
/* Cada raiz se busca al principio de una palabra del catalogo, y las de hasta 3 letras como palabra entera: EMO no es HEMOCULTIVO. */
hits AS (
  SELECT p.NumeroProcedimiento, Coinciden = COUNT(DISTINCT a.w)
  FROM Salud.dbo.Lr05Procedimientos p WITH (NOLOCK)
  JOIN alt a ON N' ' + p.NombreEspanol + N' ' LIKE CASE WHEN LEN(a.p) <= 3 THEN N'%[^a-z0-9]' + a.p + N'[^a-z0-9]%' ELSE N'%[^a-z0-9]' + a.p + N'%' END
  WHERE p.Estado = 0 AND (p.FechaFin IS NULL OR p.FechaFin < '19000101' OR p.FechaFin >= CAST(GETDATE() AS date))
  GROUP BY p.NumeroProcedimiento
),
mejor AS (
  SELECT p.NumeroProcedimiento, p.CodigoHarvard, Nombre = LTRIM(RTRIM(p.NombreEspanol)), Ben = UPPER(LTRIM(RTRIM(p.CodigoBeneficio))), h.Coinciden,
         Orden = ROW_NUMBER() OVER (ORDER BY CASE WHEN p.Ranking = 1 THEN 0 ELSE 1 END,
           CASE WHEN UPPER(LTRIM(RTRIM(p.CodigoBeneficio))) IN ('A003', 'A004', 'A005', 'A002', 'AH03') THEN 0
                WHEN p.CodigoBeneficio LIKE 'A%' AND UPPER(LTRIM(RTRIM(p.CodigoBeneficio))) NOT IN ('A044', 'A046', 'A092') THEN 1
                WHEN p.CodigoBeneficio LIKE 'H%' THEN 2 ELSE 3 END,
           CASE WHEN p.NombreEspanol LIKE N'%paquete%' OR p.NombreEspanol LIKE N'%promocion%' OR p.NombreEspanol LIKE N'%tarifa cero%' THEN 1 ELSE 0 END,
           LEN(LTRIM(RTRIM(p.NombreEspanol))), p.NumeroProcedimiento)
  FROM hits h JOIN Salud.dbo.Lr05Procedimientos p WITH (NOLOCK) ON p.NumeroProcedimiento = h.NumeroProcedimiento
  WHERE h.Coinciden = (SELECT MAX(Coinciden) FROM hits) AND (SELECT n FROM total) > 0
)
SELECT TOP 8
  m.NumeroProcedimiento,
  CodigoProcedimiento = m.CodigoHarvard,
  Prestacion = LEFT(m.Nombre, 90),
  CodigoBeneficio = m.Ben,
  Beneficio = CASE m.Ben WHEN 'A002' THEN 'Consulta medica' WHEN 'A003' THEN 'Laboratorio clinico' WHEN 'A004' THEN 'Imagen'
                         WHEN 'A005' THEN 'Procedimientos de diagnostico' WHEN 'A010' THEN 'Medicinas' WHEN 'A011' THEN 'Medicinas genericas'
                         WHEN 'H001' THEN 'Honorarios medicos' WHEN 'H012' THEN 'Servicios hospitalarios'
                         ELSE LTRIM(RTRIM(ISNULL(cb.NombreBeneficio, m.Ben))) END,
  Coincide = CASE WHEN m.Coinciden = t.n THEN 'todas las palabras'
                  ELSE 'parcial, no aparece: ' + ISNULL((SELECT STRING_AGG(r.w, N', ') FROM raiz r
                         WHERE NOT EXISTS (SELECT 1 FROM alt a WHERE a.w = r.w
                           AND N' ' + m.Nombre + N' ' LIKE CASE WHEN LEN(a.p) <= 3 THEN N'%[^a-z0-9]' + a.p + N'[^a-z0-9]%' ELSE N'%[^a-z0-9]' + a.p + N'%' END)), N'') END
FROM mejor m CROSS JOIN total t
LEFT JOIN Salud.dbo.Pr07CatalogoBeneficios cb WITH (NOLOCK) ON cb.CodigoBeneficio = m.Ben
WHERE m.Orden <= 8
ORDER BY m.Orden