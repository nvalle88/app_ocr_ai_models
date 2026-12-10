using System.Data;
using System.Globalization;
using System.Text;
using app_ocr_ai_models.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.Auditoria;

/// <summary>Una fila de la página del historial: solo lo que se pinta (25 por página).</summary>
public sealed class FilaCasoAuditoria
{
    public Guid CaseCode { get; set; }
    public DateTime StartDate { get; set; }
    public string? Sobre { get; set; }
    public string? Titular { get; set; }
    public string? PacienteNombre { get; set; }
    public string? PacienteRelacion { get; set; }
    public string? Auditor { get; set; }
    public int Documentos { get; set; }
    public bool TieneAuditoria { get; set; }
    public string? Resolucion { get; set; }
    public string? Riesgo { get; set; }
    /// <summary>sindictamen | sinrevisar | faltasup | revisado.</summary>
    public string EstadoRevision { get; set; } = "sindictamen";
    public int Revisiones { get; set; }
    public int Discrepan { get; set; }
    public bool RequiereSupervisor { get; set; }
    public bool TieneSupervisor { get; set; }
    public string? VeredictoFinal { get; set; }
}

/// <summary>
/// Los números de la barra de filtros: cada opción cuenta con los DEMÁS filtros puestos. Una fila con EsTotal = 1 y, debajo,
/// una por auditor (DelAuditor: sus casos con los demás filtros).
/// </summary>
public sealed class ConteoHistorial
{
    public int EsTotal { get; set; }
    public string? Auditor { get; set; }
    public int Aprobado { get; set; }
    public int PagoParcial { get; set; }
    public int Negado { get; set; }
    public int Devolucion { get; set; }
    public int Escalar { get; set; }
    public int SinDictamen { get; set; }
    public int RiesgoAlto { get; set; }
    public int SinDocumentos { get; set; }
    public int ConFalla { get; set; }
    public int Todos { get; set; }
    public int SinRevisar { get; set; }
    public int FaltaSupervisor { get; set; }
    public int ConDiscrepancia { get; set; }
    public int Revisados { get; set; }
    public int Total { get; set; }
    public int ConDictamen { get; set; }
    public int DelAuditor { get; set; }

    public int DeResolucion(string clave) => clave switch
    {
        "aprobado" => Aprobado, "pagoparcial" => PagoParcial, "negado" => Negado,
        "devolucion" => Devolucion, "escalar" => Escalar, "sindictamen" => SinDictamen, _ => 0
    };
}

/// <summary>Lo que el auditor eligió en la barra del historial.</summary>
public sealed record FiltrosHistorial(string? Q, DateTime? Desde, DateTime? Hasta, string? Resolucion, string? Auditor,
                                      bool RiesgoAlto, bool SinDocumentos, bool ConFalla, string? Rev = null);

/// <summary>
/// El historial de Auditoría de Casos, filtrado, contado y paginado EN LA BASE: viajan la fila de conteos y las 25 filas de
/// la página, no el índice entero. Dos consultas de solo lectura, parametrizadas, sobre tipos sin mapear (EF no les hace
/// seguimiento). Lo que hace el SQL, en orden:
///   1. los casos que el usuario ve: con «ver todos», todos; si no, aquellos cuyo dueño es él — el último a quien se
///      reasignó o, si no, quien lo cargó (la misma regla de <see cref="Seguridad.AccesoCasos.DuenoAsync"/>);
///   2. uno por sobre (el más reciente);
///   3. la búsqueda: la CÉDULA del titular o del paciente (exacta, con o sin el cero inicial: la base de Saludsa guarda
///      cédulas de 9 dígitos), el sobre (entero o parte), el contrato, o el nombre del paciente o del titular — sin
///      mayúsculas ni tildes; y el rango de fechas en hora de Ecuador;
///   4. los filtros (resolución, auditor, riesgo alto, sin documentos, consulta que falló, revisión). El estado de la
///      revisión repite en SQL la regla de <see cref="Calidad.ResumenRevision.Calcular"/>.
/// No busca entre los demás beneficiarios del contrato: la cédula de un hijo trae SUS casos, no los de sus hermanos.
/// </summary>
public static class FiltroHistorialCasos
{
    public static readonly (string Clave, string Nombre)[] Resoluciones =
    {
        ("aprobado", "Aprobado"), ("pagoparcial", "Pago parcial"), ("negado", "Negado"),
        ("devolucion", "Devolución"), ("escalar", "Escalar"), ("sindictamen", "Sin dictamen"),
    };

    /// <summary>La búsqueda como la recibe el SQL: el texto, el patrón LIKE (con sus comodines escapados) y la cédula sin
    /// ceros a la izquierda cuando lo escrito tiene forma de cédula (9 o 10 dígitos).</summary>
    public sealed record Busqueda(string? Texto, string? Patron, string? Cedula);

    public static Busqueda PrepararBusqueda(string? q)
    {
        var texto = (q ?? string.Empty).Trim();
        if (texto.Length == 0) return new(null, null, null);
        var cedula = texto.Length is 9 or 10 && texto.All(c => c is >= '0' and <= '9') ? texto.TrimStart('0') : null;
        return new(texto, "%" + EscaparLike(texto) + "%", string.IsNullOrEmpty(cedula) ? null : cedula);
    }

    /// <summary>Lo escrito se busca tal cual: «%», «_» y «[» no son comodines (ESCAPE '\').</summary>
    public static string EscaparLike(string s) =>
        s.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_").Replace("[", @"\[");

    /// <summary>Minúsculas y sin tildes, para comparar lo que se escribe con lo guardado.</summary>
    public static string Normalizar(string? s)
    {
        var d = (s ?? "").Trim().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>Los números de la barra: la fila del total y una por auditor. No los necesita la página para pintarse: la
    /// pantalla los pide aparte, por detrás, después de mostrar los casos (<c>HistorialConteos</c>).</summary>
    public static Task<List<ConteoHistorial>> ContarAsync(OCRDbContext db, string proceso, FiltrosHistorial f, string? soloDe,
                                                          CancellationToken ct = default) =>
        db.Database.SqlQueryRaw<ConteoHistorial>(ConsultaConteos(f), Parametros(proceso, f, soloDe, 0, 0)).ToListAsync(ct);

    /// <summary>
    /// Una página: <paramref name="cuantos"/> casos desde el <paramref name="salto"/>, del más reciente al más viejo. UNA
    /// consulta por clic, que no cuenta: el total llega con los números (<see cref="ContarAsync"/>). Sin filtros que miren el
    /// dictamen (<see cref="BastanLasLlaves"/>), la base elige la página solo con fecha, sobre y dueño, y abre el resto solo
    /// para esas filas.
    /// </summary>
    public static Task<List<FilaCasoAuditoria>> PaginaAsync(OCRDbContext db, string proceso, FiltrosHistorial f, string? soloDe,
                                                           int salto, int cuantos, CancellationToken ct = default) =>
        db.Database.SqlQueryRaw<FilaCasoAuditoria>(ConsultaPagina(f), Parametros(proceso, f, soloDe, salto, cuantos)).ToListAsync(ct);

    /// <summary>El SQL de la página para estos filtros (público para medirlo y probarlo fuera de la app).</summary>
    public static string ConsultaPagina(FiltrosHistorial f) => BastanLasLlaves(f)
        ? Llaves + "\n" + Marcado(ficha: false, legado: false, soloLlaves: true) + "\n" + Elegidas + Salida
        : Marcado(ficha: PrepararBusqueda(f.Q).Texto != null, legado: f.Resolucion != null || f.RiesgoAlto, soloLlaves: false) + "\n" + Filtrado + Salida;

    /// <summary>La página se elige sin abrir el dictamen: solo hay fechas y auditor (ni búsqueda ni filtros de resultado,
    /// riesgo, documentos, fallas o revisión, que se calculan del dictamen de cada caso).</summary>
    public static bool BastanLasLlaves(FiltrosHistorial f) =>
        PrepararBusqueda(f.Q).Texto == null && f.Resolucion == null && !f.RiesgoAlto && !f.SinDocumentos && !f.ConFalla && f.Rev == null;

    /// <summary>El SQL de los conteos para estos filtros.</summary>
    public static string ConsultaConteos(FiltrosHistorial f) =>
        Marcado(ficha: PrepararBusqueda(f.Q).Texto != null, legado: true, soloLlaves: false) + "\n" + Conteos;

    /// <summary>Parámetros nuevos en cada consulta (un SqlParameter no se comparte entre comandos).</summary>
    private static object[] Parametros(string proceso, FiltrosHistorial f, string? soloDe, int salto, int cuantos)
    {
        var b = PrepararBusqueda(f.Q);
        return new object[]
        {
            Texto("@proceso", proceso, 100), Texto("@yo", soloDe, 256),
            Texto("@q", b.Texto, 200), Texto("@patron", b.Patron, 420), Texto("@cedula", b.Cedula, 20),
            Fecha("@desde", f.Desde is { } d ? HoraEcuador.AUtc(d.Date) : null),
            Fecha("@hasta", f.Hasta is { } h ? HoraEcuador.AUtc(h.Date.AddDays(1)) : null),
            Texto("@res", f.Resolucion, 40), Texto("@aud", f.Auditor, 256), Texto("@rev", f.Rev, 40),
            Bit("@alto", f.RiesgoAlto), Bit("@sindocs", f.SinDocumentos), Bit("@falla", f.ConFalla),
            new SqlParameter("@salto", SqlDbType.Int) { Value = salto }, new SqlParameter("@cuantos", SqlDbType.Int) { Value = cuantos },
        };
    }

    private static SqlParameter Texto(string n, string? v, int largo) =>
        new(n, SqlDbType.NVarChar, largo) { Value = v == null ? DBNull.Value : v.Length > largo ? v[..largo] : v };
    private static SqlParameter Fecha(string n, DateTime? v) => new(n, SqlDbType.DateTime2) { Value = v.HasValue ? v.Value : DBNull.Value };
    private static SqlParameter Bit(string n, bool v) => new(n, SqlDbType.Bit) { Value = v };

    // ── El SQL ────────────────────────────────────────────────────────────────────────────────────────────────────
    // La fecha «desde» se aplica AL PRINCIPIO (casos y notas): de cada sobre se muestra su caso más reciente, y si ese es
    // anterior a «desde» el sobre quedaba fuera igual — el resultado no cambia y no se leen los casos viejos. «Hasta» no se
    // puede adelantar: un caso más nuevo fuera del rango es el que manda en su sobre.
    // «casos»: la versión vigente del dictamen (resolución, riesgo, consultas que fallaron) y los documentos, por índice.
    // «notas»/«nota»: Notes no tiene índice por caso, así que se recorre UNA sola vez: de cada caso, la primera ContextoSobre
    // y la última de las demás, con la clave de su ficha y de su dictamen. La ficha (cédulas y nombres) se abre ahí solo si
    // hay búsqueda; si no, después y por su clave, solo para las 25 filas de la página.
    // El dictamen guardado (~17 KB), con la resolución y el riesgo de los casos de antes de las versiones: se abre ahí solo si
    // se filtra por resolución o riesgo, o para los conteos; si no, también solo para las filas de la página.
    // «base»: el dueño (la última reasignación DuenoCaso o quien cargó el sobre: «auditoria-casos|yvalle@saludsa.com.ec» →
    // «yvalle»). «uno»: uno por sobre. «cand»: búsqueda y fechas; la revisión de la versión vigente. «marcado»: si cumple cada
    // filtro (1/0), para contar cada opción con los demás puestos.
    // Con soloLlaves, todo lo de abajo trabaja solo con los casos de la página, ya elegidos en @llaves.
    private static string Marcado(bool ficha, bool legado, bool soloLlaves)
    {
        var enPagina = soloLlaves ? "AND c.CaseCode IN (SELECT k.CaseCode FROM @llaves k)" : "";
        var notaEnPagina = soloLlaves ? "AND pc.CaseCode IN (SELECT k.CaseCode FROM @llaves k)" : "";
        var colFicha = ficha
            ? """
                   CASE WHEN n.Title = N'FichaAfiliado' AND ISJSON(n.Detail) = 1 THEN JSON_VALUE(n.Detail, '$.TitularNombre') END AS TitularNombre,
                   CASE WHEN n.Title = N'FichaAfiliado' AND ISJSON(n.Detail) = 1 THEN JSON_VALUE(n.Detail, '$.TitularCedula') END AS TitularCedula,
                   CASE WHEN n.Title = N'FichaAfiliado' AND ISJSON(n.Detail) = 1 THEN JSON_VALUE(n.Detail, '$.PacienteNombre') END AS PacienteNombre,
                   CASE WHEN n.Title = N'FichaAfiliado' AND ISJSON(n.Detail) = 1 THEN JSON_VALUE(n.Detail, '$.PacienteCedula') END AS PacienteCedula,
                   CASE WHEN n.Title = N'FichaAfiliado' AND ISJSON(n.Detail) = 1 THEN JSON_VALUE(n.Detail, '$.PacienteRelacion') END AS PacienteRelacion,
            """
            : """
                   CAST(NULL AS nvarchar(4000)) AS TitularNombre, CAST(NULL AS nvarchar(4000)) AS TitularCedula,
                   CAST(NULL AS nvarchar(4000)) AS PacienteNombre, CAST(NULL AS nvarchar(4000)) AS PacienteCedula,
                   CAST(NULL AS nvarchar(4000)) AS PacienteRelacion,
            """;
        // El dictamen guardado (legado) se abre por su clave, ya ubicada en «nota»: sin otro recorrido de Notes.
        var joinLegado = legado ? "LEFT JOIN dbo.Notes lg ON lg.NoteId = t.DictamenId AND c.LeerDictamen = 1" : "";
        var resLegado = legado ? "CASE WHEN ISJSON(lg.Detail) = 1 THEN JSON_VALUE(lg.Detail, '$.recomendacion.resolucion') END" : "NULL";
        var riesgoLegado = legado ? "CASE WHEN ISJSON(lg.Detail) = 1 THEN JSON_VALUE(lg.Detail, '$.recomendacion.riesgoLegal.nivel') END" : "NULL";
        return $$"""
            WITH casos AS (
                SELECT c.CaseCode, c.StartDate, v.Id AS VersionId, v.Resolucion AS ResolucionIa, v.RiesgoLegal AS RiesgoIa, v.HerramientasConFalla,
                       CASE WHEN v.Resolucion IS NULL OR v.RiesgoLegal IS NULL THEN 1 ELSE 0 END AS LeerDictamen,
                       (SELECT COUNT(*) FROM dbo.DataFile d WHERE d.CaseCode = c.CaseCode) AS Documentos
                FROM dbo.ProcessCase c
                OUTER APPLY (SELECT TOP 1 x.Id, x.Resolucion, x.RiesgoLegal, x.HerramientasConFalla FROM dbo.DictamenVersion x
                             WHERE x.CaseCode = c.CaseCode ORDER BY x.Numero DESC) v
                WHERE c.DefinitionCode = @proceso AND (@desde IS NULL OR c.StartDate >= @desde) {{enPagina}}
            ), notas AS (
                -- Lo que se usa de cada nota se saca del JSON ANTES de ordenar: el orden no arrastra los documentos enteros.
                SELECT n.CaseCode, n.Title,
                       CASE WHEN n.Title = N'ContextoSobre' AND ISJSON(n.Detail) = 1 THEN JSON_VALUE(n.Detail, '$.numeroSobre') END AS Sobre,
                       CASE WHEN n.Title = N'ContextoSobre' AND ISJSON(n.Detail) = 1 THEN JSON_VALUE(n.Detail, '$.numeroContrato') END AS Contrato,
                       CASE WHEN n.Title = N'ContextoSobre' AND ISJSON(n.Detail) = 1 THEN JSON_VALUE(n.Detail, '$.nombreTitular') END AS TitularCtx,
                       CASE WHEN n.Title = N'ContextoSobre' THEN n.CreatedBy END AS CreadoPor,
            {{colFicha}}
                       CASE WHEN n.Title = N'DuenoCaso' THEN CAST(n.Detail AS nvarchar(4000)) END AS Reasignado,
                       CASE WHEN n.Title = N'AuditoriaCasos' AND n.Detail IS NOT NULL THEN 1 ELSE 0 END AS TieneAuditoria,
                       CASE WHEN n.Title = N'FichaAfiliado' THEN n.NoteId END AS FichaId,
                       CASE WHEN n.Title = N'AuditoriaCasos' THEN n.NoteId END AS DictamenId,
                       ROW_NUMBER() OVER (PARTITION BY n.CaseCode, n.Title
                                          ORDER BY CASE WHEN n.Title = N'ContextoSobre' THEN n.CreatedAt END, n.CreatedAt DESC) AS K
                FROM dbo.Notes n
                JOIN dbo.ProcessCase pc ON pc.CaseCode = n.CaseCode AND pc.DefinitionCode = @proceso
                                       AND (@desde IS NULL OR pc.StartDate >= @desde) {{notaEnPagina}}
                WHERE n.Title IN (N'ContextoSobre', N'FichaAfiliado', N'DuenoCaso', N'AuditoriaCasos')
            ), nota AS (
                SELECT n.CaseCode, MAX(n.Sobre) AS Sobre, MAX(n.Contrato) AS Contrato, MAX(n.TitularCtx) AS TitularCtx,
                       MAX(n.CreadoPor) AS CreadoPor, MAX(n.TitularNombre) AS TitularNombre, MAX(n.TitularCedula) AS TitularCedula,
                       MAX(n.PacienteNombre) AS PacienteNombre, MAX(n.PacienteCedula) AS PacienteCedula,
                       MAX(n.PacienteRelacion) AS PacienteRelacion, MAX(n.Reasignado) AS Reasignado, MAX(n.TieneAuditoria) AS TieneAuditoria,
                       MAX(n.FichaId) AS FichaId, MAX(n.DictamenId) AS DictamenId
                FROM notas n WHERE n.K = 1 GROUP BY n.CaseCode
            ), base AS (
                SELECT c.CaseCode, c.StartDate, t.Sobre, t.Contrato,
                       COALESCE(NULLIF(LTRIM(RTRIM(t.TitularNombre)), N''), t.TitularCtx) AS Titular,
                       t.TitularCedula, t.PacienteNombre, t.PacienteCedula, t.PacienteRelacion,
                       us.Auditor, c.Documentos,
                       CAST(ISNULL(t.TieneAuditoria, 0) AS bit) AS TieneAuditoria,
                       COALESCE(c.ResolucionIa, {{resLegado}}) AS Resolucion, COALESCE(c.RiesgoIa, {{riesgoLegado}}) AS Riesgo,
                       c.HerramientasConFalla, c.VersionId, c.ResolucionIa, c.RiesgoIa, t.FichaId, t.DictamenId, c.LeerDictamen
                FROM casos c
                LEFT JOIN nota t ON t.CaseCode = c.CaseCode
                {{joinLegado}}
                {{Dueno}}
                WHERE @yo IS NULL OR us.Auditor = @yo
            ), uno AS (
                SELECT b.*, ROW_NUMBER() OVER (PARTITION BY COALESCE(b.Sobre, CONVERT(nvarchar(36), b.CaseCode))
                                               ORDER BY b.StartDate DESC, b.CaseCode) AS Orden
                FROM base b
            ), cand AS (
                SELECT u.CaseCode, u.StartDate, u.Sobre, u.Titular, u.PacienteNombre, u.PacienteRelacion, u.Auditor, u.Documentos,
                       u.TieneAuditoria, u.Resolucion, u.Riesgo, u.VersionId, u.ResolucionIa, u.RiesgoIa,
                       u.FichaId, u.DictamenId, u.LeerDictamen,
                       CASE WHEN u.TieneAuditoria = 0 OR NULLIF(r.R, N'') IS NULL THEN 'sindictamen'
                            WHEN r.R LIKE N'aprob%' THEN 'aprobado' WHEN r.R LIKE N'pago%' THEN 'pagoparcial' WHEN r.R LIKE N'neg%' THEN 'negado'
                            WHEN r.R LIKE N'devol%' THEN 'devolucion' WHEN r.R LIKE N'escal%' THEN 'escalar' ELSE 'otra' END AS ClaveRes,
                       CASE WHEN LTRIM(RTRIM(u.Riesgo)) COLLATE Latin1_General_CI_AI = N'alto' THEN 1 ELSE 0 END AS EsAlto,
                       CASE WHEN NULLIF(LTRIM(RTRIM(u.HerramientasConFalla)), N'') IS NOT NULL
                                 AND LTRIM(RTRIM(u.HerramientasConFalla)) NOT IN (N'[]', N'0') THEN 1 ELSE 0 END AS ConFalla,
                       ISNULL(rs.N, 0) AS Revisiones, ISNULL(rs.NDisc, 0) AS Discrepan, CAST(ISNULL(SIGN(rs.NSup), 0) AS bit) AS TieneSupervisor,
                       CAST(CASE WHEN ia.Negado = 1 OR ia.Alto = 1 OR ISNULL(rs.NNeg, 0) > 0 THEN 1 ELSE 0 END AS bit) AS RequiereSupervisor
                FROM uno u
                CROSS APPLY (SELECT LTRIM(RTRIM(u.Resolucion)) COLLATE Latin1_General_CI_AI AS R) r
                CROSS APPLY (SELECT CASE WHEN u.ResolucionIa COLLATE Latin1_General_CI_AI NOT LIKE N'%parcial%'
                                          AND (u.ResolucionIa COLLATE Latin1_General_CI_AI LIKE N'%negad%' OR u.ResolucionIa COLLATE Latin1_General_CI_AI LIKE N'%rechaz%')
                                         THEN 1 ELSE 0 END AS Negado,
                                    CASE WHEN LTRIM(RTRIM(u.RiesgoIa)) COLLATE Latin1_General_CI_AI = N'alto' THEN 1 ELSE 0 END AS Alto) ia
                OUTER APPLY (SELECT COUNT(*) AS N, SUM(CASE WHEN rv.EsSupervisor = 1 THEN 1 ELSE 0 END) AS NSup,
                                    SUM(CASE WHEN rv.Discrepa = 1 THEN 1 ELSE 0 END) AS NDisc,
                                    SUM(CASE WHEN rv.Veredicto COLLATE Latin1_General_CI_AI NOT LIKE N'%parcial%'
                                              AND (rv.Veredicto COLLATE Latin1_General_CI_AI LIKE N'%negad%' OR rv.Veredicto COLLATE Latin1_General_CI_AI LIKE N'%rechaz%')
                                             THEN 1 ELSE 0 END) AS NNeg
                             FROM dbo.RevisionDictamen rv WHERE rv.VersionId = u.VersionId) rs
                WHERE u.Orden = 1
                  AND (@desde IS NULL OR u.StartDate >= @desde) AND (@hasta IS NULL OR u.StartDate < @hasta)
                  AND (@q IS NULL
                       OR (@cedula IS NOT NULL AND (SUBSTRING(u.TitularCedula, PATINDEX(N'%[^0]%', u.TitularCedula + N'.'), 20) = @cedula
                                                 OR SUBSTRING(u.PacienteCedula, PATINDEX(N'%[^0]%', u.PacienteCedula + N'.'), 20) = @cedula))
                       OR u.Sobre COLLATE Latin1_General_CI_AI LIKE @patron ESCAPE N'\'
                       OR LTRIM(RTRIM(u.Contrato)) COLLATE Latin1_General_CI_AI = @q
                       OR u.PacienteNombre COLLATE Latin1_General_CI_AI LIKE @patron ESCAPE N'\'
                       OR u.Titular COLLATE Latin1_General_CI_AI LIKE @patron ESCAPE N'\')
            ), estado AS (
                SELECT c.*,
                       CASE WHEN c.TieneAuditoria = 0 THEN 'sindictamen' WHEN c.Revisiones = 0 THEN 'sinrevisar'
                            WHEN c.RequiereSupervisor = 1 AND c.TieneSupervisor = 0 THEN 'faltasup' ELSE 'revisado' END AS EstadoRevision,
                       CASE WHEN c.TieneAuditoria = 1 AND c.Discrepan > 0 THEN 1 ELSE 0 END AS ConDiscrepancia
                FROM cand c
            ), marcado AS (
                SELECT e.*,
                       CASE WHEN @res IS NULL OR e.ClaveRes = @res THEN 1 ELSE 0 END AS MRes,
                       CASE WHEN @aud IS NULL OR e.Auditor = @aud THEN 1 ELSE 0 END AS MAud,
                       CASE WHEN @alto = 0 OR e.EsAlto = 1 THEN 1 ELSE 0 END AS MAlto,
                       CASE WHEN @sindocs = 0 OR e.Documentos = 0 THEN 1 ELSE 0 END AS MDocs,
                       CASE WHEN @falla = 0 OR e.ConFalla = 1 THEN 1 ELSE 0 END AS MFalla,
                       CASE WHEN @rev IS NULL OR (@rev = 'discrepa' AND e.ConDiscrepancia = 1) OR (@rev <> 'discrepa' AND e.EstadoRevision = @rev)
                            THEN 1 ELSE 0 END AS MRev
                FROM estado e
            )
            """;
    }

    // Cada número: la opción, con todos los DEMÁS filtros puestos. La revisión se cuenta sin su propio filtro.
    private const string Conteos = """
        SELECT CAST(GROUPING(m.Auditor) AS int) AS EsTotal, m.Auditor,
               ISNULL(SUM(CASE WHEN m.ClaveRes = 'aprobado'    THEN m.MAud * m.MAlto * m.MDocs * m.MFalla * m.MRev ELSE 0 END), 0) AS Aprobado,
               ISNULL(SUM(CASE WHEN m.ClaveRes = 'pagoparcial' THEN m.MAud * m.MAlto * m.MDocs * m.MFalla * m.MRev ELSE 0 END), 0) AS PagoParcial,
               ISNULL(SUM(CASE WHEN m.ClaveRes = 'negado'      THEN m.MAud * m.MAlto * m.MDocs * m.MFalla * m.MRev ELSE 0 END), 0) AS Negado,
               ISNULL(SUM(CASE WHEN m.ClaveRes = 'devolucion'  THEN m.MAud * m.MAlto * m.MDocs * m.MFalla * m.MRev ELSE 0 END), 0) AS Devolucion,
               ISNULL(SUM(CASE WHEN m.ClaveRes = 'escalar'     THEN m.MAud * m.MAlto * m.MDocs * m.MFalla * m.MRev ELSE 0 END), 0) AS Escalar,
               ISNULL(SUM(CASE WHEN m.ClaveRes = 'sindictamen' THEN m.MAud * m.MAlto * m.MDocs * m.MFalla * m.MRev ELSE 0 END), 0) AS SinDictamen,
               ISNULL(SUM(m.EsAlto   * m.MRes * m.MAud * m.MDocs * m.MFalla * m.MRev), 0) AS RiesgoAlto,
               ISNULL(SUM(CASE WHEN m.Documentos = 0 THEN m.MRes * m.MAud * m.MAlto * m.MFalla * m.MRev ELSE 0 END), 0) AS SinDocumentos,
               ISNULL(SUM(m.ConFalla * m.MRes * m.MAud * m.MAlto * m.MDocs * m.MRev), 0) AS ConFalla,
               ISNULL(SUM(m.MRes * m.MAud * m.MAlto * m.MDocs * m.MFalla), 0) AS Todos,
               ISNULL(SUM(CASE WHEN m.EstadoRevision = 'sinrevisar' THEN m.MRes * m.MAud * m.MAlto * m.MDocs * m.MFalla ELSE 0 END), 0) AS SinRevisar,
               ISNULL(SUM(CASE WHEN m.EstadoRevision = 'faltasup'   THEN m.MRes * m.MAud * m.MAlto * m.MDocs * m.MFalla ELSE 0 END), 0) AS FaltaSupervisor,
               ISNULL(SUM(m.ConDiscrepancia * m.MRes * m.MAud * m.MAlto * m.MDocs * m.MFalla), 0) AS ConDiscrepancia,
               ISNULL(SUM(CASE WHEN m.EstadoRevision = 'revisado'   THEN m.MRes * m.MAud * m.MAlto * m.MDocs * m.MFalla ELSE 0 END), 0) AS Revisados,
               ISNULL(SUM(m.MRes * m.MAud * m.MAlto * m.MDocs * m.MFalla * m.MRev), 0) AS Total,
               ISNULL(SUM(CAST(m.TieneAuditoria AS int)), 0) AS ConDictamen,
               ISNULL(SUM(m.MRes * m.MAlto * m.MDocs * m.MFalla * m.MRev), 0) AS DelAuditor
        FROM marcado m
        GROUP BY GROUPING SETS ((), (m.Auditor))
        OPTION (RECOMPILE)
        """;

    // RECOMPILE en cada consulta: el plan armado para «7 días» reusado en «Todas» tardaba 4 s en vez de 1,2 s.
    // El dueño del caso: la última reasignación (DuenoCaso) o quien cargó el sobre, sin dominio ni correo (t.Reasignado,
    // t.CreadoPor → us.Auditor).
    private const string Dueno = """
        CROSS APPLY (SELECT COALESCE(NULLIF(LTRIM(RTRIM(t.Reasignado)), N''),
                                     CASE WHEN CHARINDEX(N'|', t.CreadoPor) > 0
                                          THEN RIGHT(t.CreadoPor, CHARINDEX(N'|', REVERSE(t.CreadoPor)) - 1) ELSE t.CreadoPor END) AS U) u1
        CROSS APPLY (SELECT LTRIM(RTRIM(CASE WHEN CHARINDEX(N'\', u1.U) > 0
                                             THEN RIGHT(u1.U, CHARINDEX(N'\', REVERSE(u1.U)) - 1) ELSE u1.U END)) AS U) u2
        CROSS APPLY (SELECT NULLIF(LOWER(CASE WHEN u2.U LIKE N'%@saludsa.com.ec' THEN LEFT(u2.U, LEN(u2.U) - 15) ELSE u2.U END), N'') AS Auditor) us
        """;

    // Las llaves de la página, sin abrir dictámenes ni fichas: de cada caso, su fecha, su sobre (ContextoSobre, ~400 bytes)
    // y su dueño; uno por sobre (el más reciente), las fechas y el auditor, y la base corta la página. Quedan en una
    // variable de tabla (vive en la sesión) para que el resto se calcule una vez y solo para ellas.
    private const string Llaves = $$"""
        SET NOCOUNT ON;
        DECLARE @llaves TABLE (CaseCode uniqueidentifier PRIMARY KEY);
        WITH lc AS (
            SELECT c.CaseCode, c.StartDate FROM dbo.ProcessCase c
            WHERE c.DefinitionCode = @proceso AND (@desde IS NULL OR c.StartDate >= @desde)
        ), ln AS (
            SELECT n.CaseCode,
                   CASE WHEN n.Title = N'ContextoSobre' AND ISJSON(n.Detail) = 1 THEN JSON_VALUE(n.Detail, '$.numeroSobre') END AS Sobre,
                   CASE WHEN n.Title = N'ContextoSobre' THEN n.CreatedBy END AS CreadoPor,
                   CASE WHEN n.Title = N'DuenoCaso' THEN CAST(n.Detail AS nvarchar(4000)) END AS Reasignado,
                   ROW_NUMBER() OVER (PARTITION BY n.CaseCode, n.Title
                                      ORDER BY CASE WHEN n.Title = N'ContextoSobre' THEN n.CreatedAt END, n.CreatedAt DESC) AS K
            FROM dbo.Notes n JOIN lc ON lc.CaseCode = n.CaseCode
            WHERE n.Title IN (N'ContextoSobre', N'DuenoCaso')
        ), lb AS (
            SELECT lc.CaseCode, lc.StartDate, t.Sobre, us.Auditor
            FROM lc
            LEFT JOIN (SELECT x.CaseCode, MAX(x.Sobre) AS Sobre, MAX(x.CreadoPor) AS CreadoPor, MAX(x.Reasignado) AS Reasignado
                       FROM ln x WHERE x.K = 1 GROUP BY x.CaseCode) t ON t.CaseCode = lc.CaseCode
            {{Dueno}}
            WHERE @yo IS NULL OR us.Auditor = @yo
        ), lu AS (
            SELECT b.CaseCode, b.StartDate, b.Auditor,
                   ROW_NUMBER() OVER (PARTITION BY COALESCE(b.Sobre, CONVERT(nvarchar(36), b.CaseCode))
                                      ORDER BY b.StartDate DESC, b.CaseCode) AS Orden
            FROM lb b
        )
        INSERT INTO @llaves (CaseCode)
        SELECT u.CaseCode FROM lu u
        WHERE u.Orden = 1 AND (@hasta IS NULL OR u.StartDate < @hasta) AND (@aud IS NULL OR u.Auditor = @aud)
        ORDER BY u.StartDate DESC, u.CaseCode
        OFFSET @salto ROWS FETCH NEXT @cuantos ROWS ONLY
        OPTION (RECOMPILE);
        """;

    // Las filas de la página ya elegidas por sus llaves.
    private const string Elegidas = """
        , filtrado AS (SELECT m.* FROM marcado m)
        """;

    // Con filtros que miran el dictamen: se marca todo y la base corta la página. Sin contar: el total va con los números.
    private const string Filtrado = """
        , filtrado AS (
            SELECT m.* FROM marcado m
            WHERE m.MRes = 1 AND m.MAud = 1 AND m.MAlto = 1 AND m.MDocs = 1 AND m.MFalla = 1 AND m.MRev = 1
            ORDER BY m.StartDate DESC, m.CaseCode
            OFFSET @salto ROWS FETCH NEXT @cuantos ROWS ONLY
        )
        """;

    // Lo que solo se pinta —la ficha (titular, paciente, relación), el dictamen guardado de los casos sin versión y el último
    // veredicto— se abre SOLO para las filas de la página: cada nota por su clave primaria (FichaId, DictamenId).
    private const string Salida = """
        SELECT p.CaseCode, p.StartDate, p.Sobre,
               COALESCE(NULLIF(LTRIM(RTRIM(CASE WHEN ISJSON(f.Detail) = 1 THEN JSON_VALUE(f.Detail, '$.TitularNombre') END)), N''), p.Titular) AS Titular,
               COALESCE(p.PacienteNombre, CASE WHEN ISJSON(f.Detail) = 1 THEN JSON_VALUE(f.Detail, '$.PacienteNombre') END) AS PacienteNombre,
               COALESCE(p.PacienteRelacion, CASE WHEN ISJSON(f.Detail) = 1 THEN JSON_VALUE(f.Detail, '$.PacienteRelacion') END) AS PacienteRelacion,
               p.Auditor, p.Documentos, p.TieneAuditoria,
               COALESCE(p.ResolucionIa, CASE WHEN ISJSON(l.Detail) = 1 THEN JSON_VALUE(l.Detail, '$.recomendacion.resolucion') END) AS Resolucion,
               COALESCE(p.RiesgoIa, CASE WHEN ISJSON(l.Detail) = 1 THEN JSON_VALUE(l.Detail, '$.recomendacion.riesgoLegal.nivel') END) AS Riesgo,
               p.EstadoRevision, p.Revisiones, p.Discrepan, p.RequiereSupervisor, p.TieneSupervisor, vf.Veredicto AS VeredictoFinal
        FROM filtrado p
        LEFT JOIN dbo.Notes f ON f.NoteId = p.FichaId
        LEFT JOIN dbo.Notes l ON l.NoteId = p.DictamenId AND p.LeerDictamen = 1
        OUTER APPLY (SELECT TOP 1 r.Veredicto FROM dbo.RevisionDictamen r WHERE r.VersionId = p.VersionId
                     ORDER BY r.EsSupervisor DESC, COALESCE(r.Modificado, r.FechaHora) DESC) vf
        ORDER BY p.StartDate DESC, p.CaseCode
        OPTION (RECOMPILE)
        """;
}
