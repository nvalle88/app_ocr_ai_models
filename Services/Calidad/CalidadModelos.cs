using System.Globalization;
using System.Text;

namespace app_ocr_ai_models.Services.Calidad;

// ============================================================
// REQ-046w — La revisión humana de los dictámenes de Auditoría de Casos.
//   Cada dictamen generado queda como VERSIÓN (regenerar ya no borra el anterior); cada
//   persona deja SU revisión de una versión —sección por sección y su veredicto— durante el
//   caso o después; las respuestas del «Pregúntale al caso» se revisan igual. Con eso se
//   mide dónde se equivoca la IA (tablero) y se arma un conjunto de casos de control para
//   probar un cambio de prompt o de modelo antes de publicarlo.
//   Tablas en la base de Identity (DefaultConnection): script Req046w_CalidadDictamenes.sql.
// ============================================================

/// <summary>Un dictamen tal como lo generó la IA. La nota «AuditoriaCasos» del caso sigue siendo la vigente.</summary>
public sealed class DictamenVersion
{
    public int Id { get; set; }
    public Guid CaseCode { get; set; }
    /// <summary>1, 2, 3… por caso; la mayor es la vigente.</summary>
    public int Numero { get; set; }
    /// <summary>La ejecución del modelo (StepExecution): de ahí sale la entrada exacta para los casos de control.</summary>
    public long? ExecutionId { get; set; }
    public string Json { get; set; } = string.Empty;
    public string? Resolucion { get; set; }
    public string? Confianza { get; set; }
    public string? RiesgoLegal { get; set; }
    public string? Agente { get; set; }
    /// <summary>Huella del prompt y del modelo con que se generó: dos dictámenes con la misma huella salieron del mismo prompt.</summary>
    public string? PromptHuella { get; set; }
    /// <summary>JSON con los códigos de las herramientas que fallaron por razones técnicas al generarlo.</summary>
    public string? HerramientasConFalla { get; set; }
    public string? GeneradoPor { get; set; }
    public DateTime FechaHora { get; set; }
}

/// <summary>La revisión de UNA persona sobre UNA versión del dictamen (la puede corregir después).</summary>
public sealed class RevisionDictamen
{
    public int Id { get; set; }
    public int VersionId { get; set; }
    public Guid CaseCode { get; set; }
    public string Usuario { get; set; } = string.Empty;
    public string? Nombre { get; set; }
    /// <summary>Quien la hizo podía ver y reasignar todos los casos: su revisión vale como visto bueno.</summary>
    public bool EsSupervisor { get; set; }
    public string? VeredictoIa { get; set; }
    public string Veredicto { get; set; } = string.Empty;
    public bool Discrepa { get; set; }
    public string? Comentario { get; set; }
    public DateTime FechaHora { get; set; }
    public DateTime? Modificado { get; set; }
    public List<RevisionSeccion> Secciones { get; set; } = new();
}

public sealed class RevisionSeccion
{
    public int Id { get; set; }
    public int RevisionId { get; set; }
    public string Seccion { get; set; } = string.Empty;
    public bool Acuerdo { get; set; }
    /// <summary>Por qué se corrige: uno o varios códigos del catálogo, separados por comas (puede fallar en varias cosas).</summary>
    public string? Motivos { get; set; }
    /// <summary>Lo correcto, en palabras del revisor.</summary>
    public string? Correccion { get; set; }
}

/// <summary>«Esta cita no dice eso»: una persona marcó una cita del dictamen como falsa.</summary>
public sealed class RevisionCita
{
    public int Id { get; set; }
    public Guid CaseCode { get; set; }
    public int VersionId { get; set; }
    public string Usuario { get; set; } = string.Empty;
    /// <summary>Firma de la cita (hoja + texto citado + rótulo), resumida: identifica la cita dentro de la versión.</summary>
    public string Clave { get; set; } = string.Empty;
    public string? Etiqueta { get; set; }
    public int? Pagina { get; set; }
    public string? Texto { get; set; }
    public string? Nota { get; set; }
    public DateTime FechaHora { get; set; }
}

/// <summary>La revisión de una respuesta del «Pregúntale al caso», por persona.</summary>
public sealed class RevisionRespuesta
{
    public int Id { get; set; }
    public Guid CaseCode { get; set; }
    /// <summary>Posición del turno en la nota «ChatCaso» del caso (0, 1, 2…; solo se agregan al final).</summary>
    public int Turno { get; set; }
    public string Usuario { get; set; } = string.Empty;
    public string? Nombre { get; set; }
    public string? Pregunta { get; set; }
    public string? Respuesta { get; set; }
    public bool Correcta { get; set; }
    /// <summary>Qué está mal: uno o varios códigos del catálogo, separados por comas.</summary>
    public string? Motivos { get; set; }
    public string? Comentario { get; set; }
    public DateTime FechaHora { get; set; }
    public DateTime? Modificado { get; set; }
}

/// <summary>Un caso cuyo veredicto correcto ya fijó una persona: sirve para probar un prompt o un modelo nuevo.</summary>
public sealed class CasoControl
{
    public int Id { get; set; }
    public Guid CaseCode { get; set; }
    public int VersionId { get; set; }
    public int RevisionId { get; set; }
    public string? NumeroSobre { get; set; }
    public string VeredictoEsperado { get; set; } = string.Empty;
    /// <summary>Por qué ese es el veredicto (lo que corrigió el revisor), para leerlo junto al resultado.</summary>
    public string? Notas { get; set; }
    public string AgregadoPor { get; set; } = string.Empty;
    public DateTime FechaHora { get; set; }
    public bool Activo { get; set; } = true;
}

/// <summary>Una prueba del agente sobre los casos de control.</summary>
public sealed class CorridaControl
{
    public int Id { get; set; }
    public DateTime FechaHora { get; set; }
    public string Usuario { get; set; } = string.Empty;
    public string? Agente { get; set; }
    public string? PromptHuella { get; set; }
    /// <summary>Null = el prompt vigente del agente; con texto = un prompt candidato que todavía no está publicado.</summary>
    public string? PromptCandidato { get; set; }
    /// <summary>Null = el modelo del agente; con texto = otro modelo a probar sobre los casos de control.</summary>
    public string? ModeloCandidato { get; set; }
    public string? Nota { get; set; }
    public int Total { get; set; }
    public int Hechos { get; set; }
    public int Coinciden { get; set; }
    public string Estado { get; set; } = EstadosCorrida.EnCola;
    public DateTime? Terminada { get; set; }
    public List<CorridaControlCaso> Casos { get; set; } = new();
}

public sealed class CorridaControlCaso
{
    public int Id { get; set; }
    public int CorridaId { get; set; }
    public int CasoControlId { get; set; }
    public Guid CaseCode { get; set; }
    public string? NumeroSobre { get; set; }
    public string VeredictoEsperado { get; set; } = string.Empty;
    public string? VeredictoObtenido { get; set; }
    public bool Coincide { get; set; }
    public string? Json { get; set; }
    public string? Error { get; set; }
    public int? Segundos { get; set; }
    public long? ExecutionId { get; set; }
}

public static class EstadosCorrida
{
    public const string EnCola = "En cola";
    public const string Corriendo = "Corriendo";
    public const string Terminada = "Terminada";
    public const string Interrumpida = "Interrumpida";
}

/// <summary>Un elemento de una lista de opciones (código guardado + texto que se ve).</summary>
public sealed record Opcion(string Codigo, string Nombre);

/// <summary>Los catálogos de la revisión: secciones, veredictos y motivos.</summary>
public static class CatalogoRevision
{
    /// <summary>Las 6 secciones del dictamen (las del JSON del agente).</summary>
    public static readonly IReadOnlyList<Opcion> Secciones = new[]
    {
        new Opcion("datosCaso",           "Lo reclamado"),
        new Opcion("analisisClinico",     "Análisis clínico"),
        new Opcion("analisisContractual", "Análisis contractual"),
        new Opcion("alertasFraude",       "Alertas de fraude"),
        new Opcion("recomendacion",       "Recomendación"),
        new Opcion("bloqueRedactor",      "Bloque para redactor"),
    };

    public static readonly IReadOnlyList<string> Veredictos = new[]
    {
        "Aprobado", "Pago parcial", "Negado", "Devolución para solicitar documentación", "Escalar"
    };

    /// <summary>
    /// QUÉ estuvo mal, en las cosas concretas de una auditoría de reembolso: el deducible, la
    /// carencia, el contrato… No «dato incorrecto»: eso no dice qué dato, y sin saberlo no se puede
    /// corregir el prompt ni la herramienta que lo trajo. El código se guarda; el nombre se ve.
    /// Lo que pasó con ese dato (otro valor, no lo aplicó, lo inventó) va en «lo correcto».
    /// </summary>
    public static readonly IReadOnlyList<Opcion> Motivos = new[]
    {
        new Opcion("paciente",       "Paciente o beneficiario"),
        new Opcion("contrato",       "Contrato o su vigencia"),
        new Opcion("plan",           "Plan o anexo"),
        new Opcion("cobertura",      "Si está cubierto o no"),
        new Opcion("porcentaje",     "Porcentaje de cobertura"),
        new Opcion("tope",           "Tope o monto máximo"),
        new Opcion("deducible",      "Deducible"),
        new Opcion("copago",         "Copago"),
        new Opcion("carencia",       "Carencia"),
        new Opcion("preexistencia",  "Preexistencia"),
        new Opcion("exclusion",      "Exclusión"),
        new Opcion("prestador",      "Prestador o convenio (red)"),
        new Opcion("diagnostico",    "Diagnóstico (CIE-10)"),
        new Opcion("prestacion",     "Procedimiento, medicamento o examen"),
        new Opcion("pertinencia",    "Pertinencia médica"),
        new Opcion("monto",          "Monto reclamado o cálculo"),
        new Opcion("factura",        "Factura (número, SRI o valor)"),
        new Opcion("fecha",          "Fecha de la atención"),
        new Opcion("doble_pago",     "Ya pagado o factura repetida"),
        new Opcion("alerta_falsa",   "Alerta de fraude que no aplica"),
        new Opcion("alerta_omitida", "No vio una alerta que sí hay"),
        new Opcion("documentos",     "Documentos: no leyó uno, o pidió uno que ya estaba"),
        new Opcion("cita",           "La cita no dice eso"),
        new Opcion("redaccion",      "Redacción para el afiliado"),
        new Opcion("no_responde",    "No responde lo que se preguntó"),
        new Opcion("otro",           "Otra cosa"),
    };

    /// <summary>El tema de cada motivo: la lista se muestra agrupada, no como 25 casillas sueltas.</summary>
    private static readonly IReadOnlyDictionary<string, string> Grupo = new Dictionary<string, string>
    {
        ["paciente"] = "Contrato y plan", ["contrato"] = "Contrato y plan", ["plan"] = "Contrato y plan", ["prestador"] = "Contrato y plan",
        ["cobertura"] = "Cobertura y valores", ["porcentaje"] = "Cobertura y valores", ["tope"] = "Cobertura y valores",
        ["deducible"] = "Cobertura y valores", ["copago"] = "Cobertura y valores", ["monto"] = "Cobertura y valores",
        ["carencia"] = "Carencias, preexistencias y exclusiones", ["preexistencia"] = "Carencias, preexistencias y exclusiones",
        ["exclusion"] = "Carencias, preexistencias y exclusiones",
        ["diagnostico"] = "Clínico", ["prestacion"] = "Clínico", ["pertinencia"] = "Clínico",
        ["factura"] = "Factura y documentos", ["fecha"] = "Factura y documentos", ["doble_pago"] = "Factura y documentos",
        ["documentos"] = "Factura y documentos",
        ["alerta_falsa"] = "Fraude", ["alerta_omitida"] = "Fraude",
        ["cita"] = "Fuente, redacción y otros", ["redaccion"] = "Fuente, redacción y otros",
        ["no_responde"] = "Fuente, redacción y otros", ["otro"] = "Fuente, redacción y otros",
    };

    public static string GrupoDe(string codigo) => Grupo.TryGetValue(codigo, out var g) ? g : "Fuente, redacción y otros";

    /// <summary>
    /// Otras palabras con que se busca cada motivo en el selector: el auditor escribe «doble» o
    /// «duplicado», no «Ya pagado o factura repetida».
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> Palabras = new Dictionary<string, string>
    {
        ["paciente"] = "beneficiario titular dependiente hijo conyuge persona", ["contrato"] = "vigencia vigente activo cancelado",
        ["plan"] = "anexo producto", ["prestador"] = "convenio red clinica hospital medico farmacia ruc",
        ["cobertura"] = "cubierto cubre no cubierto", ["porcentaje"] = "% reembolso",
        ["tope"] = "limite maximo monto maximo", ["deducible"] = "", ["copago"] = "coaseguro",
        ["carencia"] = "espera dias", ["preexistencia"] = "previa enfermedad previa", ["exclusion"] = "excluido no cubre",
        ["diagnostico"] = "cie cie10 cie-10 enfermedad", ["prestacion"] = "procedimiento medicamento medicina examen cirugia",
        ["pertinencia"] = "justificado justificacion clinico medico", ["monto"] = "valor calculo total liquidacion",
        ["factura"] = "sri numero clave acceso comprobante", ["fecha"] = "dia atencion",
        ["doble_pago"] = "doble pago duplicado duplicada repetido ya pagado pagada", ["alerta_falsa"] = "fraude falsa",
        ["alerta_omitida"] = "fraude omitida no vio", ["documentos"] = "documento receta orden informe falta faltante",
        ["cita"] = "fuente pagina referencia", ["redaccion"] = "texto carta mensaje", ["no_responde"] = "pregunta responde",
        ["otro"] = "otra",
    };

    public static string PalabrasDe(string codigo) => Palabras.TryGetValue(codigo, out var p) ? p : string.Empty;

    /// <summary>Lo que se ofrece en cada sección: solo lo que esa sección afirma.</summary>
    private static readonly IReadOnlyDictionary<string, string[]> PorSeccion = new Dictionary<string, string[]>
    {
        ["datosCaso"]           = new[] { "monto", "factura", "fecha", "diagnostico", "prestacion", "paciente", "documentos", "otro" },
        ["analisisClinico"]     = new[] { "diagnostico", "prestacion", "pertinencia", "documentos", "cita", "otro" },
        ["analisisContractual"] = new[] { "contrato", "plan", "cobertura", "porcentaje", "tope", "deducible", "copago", "carencia",
                                          "preexistencia", "exclusion", "prestador", "cita", "otro" },
        ["alertasFraude"]       = new[] { "alerta_falsa", "alerta_omitida", "doble_pago", "factura", "documentos", "cita", "otro" },
        ["bloqueRedactor"]      = new[] { "redaccion", "cobertura", "porcentaje", "deducible", "copago", "carencia", "exclusion", "monto", "otro" },
    };

    /// <summary>Los motivos que se ofrecen para una sección; el veredicto («recomendacion») ve todos.</summary>
    public static IReadOnlyList<Opcion> MotivosDe(string seccion) =>
        PorSeccion.TryGetValue(seccion, out var cods)
            ? cods.Select(c => Motivos.First(m => m.Codigo == c)).ToList()
            : Motivos.Where(m => m.Codigo != "no_responde").ToList();

    /// <summary>Por qué una respuesta del copiloto no es correcta: qué dato falló, o que no respondió lo preguntado.</summary>
    public static IReadOnlyList<Opcion> MotivosRespuesta => Motivos.Where(m => m.Codigo != "redaccion").ToList();

    public static string NombreSeccion(string? c) => Secciones.FirstOrDefault(s => s.Codigo == c)?.Nombre ?? c ?? "—";
    public static string NombreMotivo(string? c) => Motivos.FirstOrDefault(s => s.Codigo == c)?.Nombre ?? c ?? "—";

    /// <summary>Los códigos guardados («a,b,c») como lista.</summary>
    public static List<string> Codigos(string? motivos) =>
        (motivos ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    /// <summary>Los motivos guardados, en palabras: «Leyó mal un dato · Monto o cálculo equivocado».</summary>
    public static string NombresMotivos(string? motivos)
    {
        var c = Codigos(motivos);
        return c.Count == 0 ? "—" : string.Join(" · ", c.Select(NombreMotivo));
    }

    /// <summary>
    /// Los motivos elegidos, listos para guardar: solo códigos del catálogo (uno que no existe queda
    /// como «otro»), sin repetir, en el orden del catálogo. Null si no se eligió ninguno.
    /// </summary>
    public static string? Unir(IEnumerable<string?>? elegidos, IReadOnlyList<Opcion> catalogo)
    {
        var validos = (elegidos ?? Array.Empty<string?>())
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => catalogo.Any(c => c.Codigo == e!.Trim()) ? e!.Trim() : "otro")
            .Distinct().ToList();
        if (validos.Count == 0) return null;
        return string.Join(",", catalogo.Select(c => c.Codigo).Where(validos.Contains));
    }

    /// <summary>
    /// El veredicto en su forma canónica. La IA escribe «Pago parcial», «Negado», «Devolución para
    /// solicitar documentación»…; a veces con otra mayúscula o sin tilde. Comparar el texto crudo
    /// daba por distintos dos veredictos iguales.
    /// </summary>
    public static string? Canonico(string? veredicto)
    {
        var v = SinTildes(veredicto).ToLowerInvariant();
        if (v.Length == 0) return null;
        if (v.Contains("parcial")) return "Pago parcial";
        if (v.Contains("negad") || v.Contains("rechaz")) return "Negado";
        if (v.Contains("devol") || v.Contains("document")) return "Devolución para solicitar documentación";
        if (v.Contains("escal")) return "Escalar";
        if (v.Contains("aprob") || v.Contains("pago total") || v.Contains("cubierto")) return "Aprobado";
        return veredicto!.Trim();
    }

    public static bool MismoVeredicto(string? a, string? b) =>
        string.Equals(Canonico(a), Canonico(b), StringComparison.OrdinalIgnoreCase);

    public static bool EsNegado(string? v) => Canonico(v) == "Negado";

    public static bool EsRiesgoAlto(string? r) => SinTildes(r).Trim().Equals("alto", StringComparison.OrdinalIgnoreCase);

    public static string SinTildes(string? s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var d = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }
}

/// <summary>En qué va la revisión de la versión vigente de un caso.</summary>
public enum EstadoRevision { SinDictamen, SinRevisar, FaltaSupervisor, Cerrado }

/// <summary>Lo que se muestra del estado: chip, conteos y el veredicto que manda.</summary>
public sealed record ResumenRevision(
    EstadoRevision Estado, int Revisiones, int Discrepan, bool RequiereSupervisor, bool TieneSupervisor,
    string? VeredictoFinal)
{
    public static readonly ResumenRevision SinDictamen = new(EstadoRevision.SinDictamen, 0, 0, false, false, null);

    public string Texto => Estado switch
    {
        EstadoRevision.SinDictamen     => "Sin dictamen",
        EstadoRevision.SinRevisar      => "Sin revisar",
        EstadoRevision.FaltaSupervisor => "Falta el visto bueno del supervisor",
        _                              => "Revisado",
    };

    /// <summary>Clase del chip de Studio: ámbar (el de «sugerido»), verde o el gris por defecto.</summary>
    public string Tono => Estado switch
    {
        EstadoRevision.FaltaSupervisor => "is-sugerido",
        EstadoRevision.Cerrado         => "is-ok",
        _                              => "",
    };

    /// <summary>
    /// El estado a partir del dictamen de la IA y de las revisiones de su versión vigente.
    ///  · Sin revisiones: sin revisar.
    ///  · Requiere supervisor si el veredicto de la IA o el de algún revisor es «Negado», o si la IA
    ///    marcó riesgo legal alto. Entonces queda abierto hasta que revise alguien con «ver todos».
    ///  · El veredicto que manda: el del supervisor más reciente; si no hay, el del revisor más reciente.
    /// </summary>
    public static ResumenRevision Calcular(string? veredictoIa, string? riesgoIa,
                                           IReadOnlyList<(bool EsSupervisor, string Veredicto, DateTime Cuando)> revisiones)
    {
        if (revisiones.Count == 0)
            return new(EstadoRevision.SinRevisar, 0, 0,
                       CatalogoRevision.EsNegado(veredictoIa) || CatalogoRevision.EsRiesgoAlto(riesgoIa), false, null);

        var requiere = CatalogoRevision.EsNegado(veredictoIa) || CatalogoRevision.EsRiesgoAlto(riesgoIa)
                       || revisiones.Any(r => CatalogoRevision.EsNegado(r.Veredicto));
        var tieneSup = revisiones.Any(r => r.EsSupervisor);
        var discrepan = revisiones.Count(r => !CatalogoRevision.MismoVeredicto(r.Veredicto, veredictoIa));
        var manda = revisiones.Where(r => r.EsSupervisor).OrderByDescending(r => r.Cuando).FirstOrDefault();
        if (manda == default) manda = revisiones.OrderByDescending(r => r.Cuando).First();
        var estado = requiere && !tieneSup ? EstadoRevision.FaltaSupervisor : EstadoRevision.Cerrado;
        return new(estado, revisiones.Count, discrepan, requiere, tieneSup, manda.Veredicto);
    }
}
