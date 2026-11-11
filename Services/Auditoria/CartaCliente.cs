using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using app_ocr_ai_models.Services.Afiliado;
using app_ocr_ai_models.Services.Calidad;
using app_ocr_ai_models.Services.Documents;

namespace app_ocr_ai_models.Services.Auditoria;

// =============================================================================
// Carta al cliente (cartas complejas de Auditoría Médica – Reembolsos). Cuando la resolución es Negar o Pago parcial,
// el auditor pide la carta desde el caso: Nexus arma el bloque del caso (Armonix, dictamen, revisión, contratos del
// paciente y documentos) y el modelo redacta con la instrucción de Freda Minarrieta (InstruccionCarta). Nexus no envía
// nada: el auditor la copia y la pega en Zendesk.
//
// Cada versión queda en la nota «CartaCliente» del caso (un arreglo, como el chat en «ChatCaso»): quién la pidió, con
// qué datos, lo que se corrigió, lo que se preguntó y si se copió. Sin tablas nuevas.
// =============================================================================

/// <summary>Una versión de la carta, tal como queda en la nota del caso.</summary>
public sealed class CartaVersion
{
    public int Numero { get; set; }
    public DateTime Fecha { get; set; }
    public string? Usuario { get; set; }
    public string? Nombre { get; set; }
    /// <summary>primera (primera comunicación de la decisión) | revision (respuesta a una solicitud de revisión).</summary>
    public string Tipo { get; set; } = CartaCliente.Primera;
    /// <summary>La resolución que comunica («Negado», «Pago parcial») y de dónde salió («tu revisión», «el dictamen»).</summary>
    public string? Resolucion { get; set; }
    public string? FuenteResolucion { get; set; }
    /// <summary>En un caso escalado, lo que marcó el auditor (Comunica.Codigo: «P,N,D»); null en los demás.</summary>
    public string? Comunica { get; set; }
    public string? FirmaNombre { get; set; }
    public string? FirmaArea { get; set; }
    public string? Nota { get; set; }
    public List<RespuestaAuditor> Respuestas { get; set; } = new();
    public List<CorreccionCarta> Correcciones { get; set; } = new();
    public List<PreguntaCarta> Preguntas { get; set; } = new();
    /// <summary>Lo que el modelo avisa y no es una pregunta (no hay patrón validado, una cláusula sin verificar).</summary>
    public List<string> Avisos { get; set; } = new();
    /// <summary>Lo que Nexus encontró en la carta contra las reglas fijas (fecha en números, un código CIE-10, un monto).</summary>
    public List<string> Reglas { get; set; } = new();
    /// <summary>Cada cita entre comillas de la carta y si está, literal, en los documentos del sobre.</summary>
    public List<CitaCarta> Citas { get; set; } = new();
    public string Carta { get; set; } = "";
    /// <summary>La respuesta del modelo no vino en el formato pedido: la carta es el texto tal cual.</summary>
    public bool SinFormato { get; set; }
    public long? EjecucionId { get; set; }
    /// <summary>El dictamen con que se redactó (CreatedAt.Ticks de su nota): si se regeneró después, la carta es de otro. Va como
    /// texto: un número de 18 cifras pierde las últimas en JavaScript y toda carta parecería de otro dictamen.</summary>
    [System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.WriteAsString | System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString)]
    public long DictamenTicks { get; set; }
    public string? Instruccion { get; set; }
    public DateTime? Copiada { get; set; }
}

public sealed class CorreccionCarta
{
    public string? Antes { get; set; }
    public string? Despues { get; set; }
    public string? Porque { get; set; }
}

public sealed class PreguntaCarta
{
    public string? Pregunta { get; set; }
    public string? Porque { get; set; }
    public List<string> Opciones { get; set; } = new();
}

public sealed class RespuestaAuditor
{
    public string? Pregunta { get; set; }
    public string? Respuesta { get; set; }
}

/// <summary>Una cita entre comillas de la carta. <see cref="Crudo"/> es el trozo exacto de la carta (con sus comillas).</summary>
public sealed class CitaCarta
{
    public string Texto { get; set; } = "";
    public string Crudo { get; set; } = "";
    public bool Encontrada { get; set; }
    public int? DataFileId { get; set; }
    public string? Archivo { get; set; }
    public int? Pagina { get; set; }
    /// <summary>Lo que se resalta en el visor (normalizado como el visor).</summary>
    public string? Evidencia { get; set; }
}

/// <summary>Lo que Nexus le pasa al modelo, ya armado en texto por quien llama.</summary>
public sealed record EntradaCarta(
    string? NumeroSobre, string Resolucion, string FuenteResolucion, string Tipo,
    string FirmaNombre, string FirmaArea, string? Nota,
    IReadOnlyList<RespuestaAuditor> Respuestas, CartaVersion? Anterior,
    string? Ficha, string? Dictamen, string? Revision, string? Contratos, string? Antecedentes, string? Vinculo,
    string? Prestadores, string? Liquidaciones, string? Historial, string Documentos,
    // El dictamen escalaba el caso y la resolución la eligió el auditor: el dictamen que lee el modelo dice «Escalar».
    bool DictamenEscalaba = false,
    // La decisión, cuando combina varias cosas (Comunica.Decision); null = el nombre de la resolución.
    string? Decision = null);

/// <summary>Lo que devolvió el modelo, leído.</summary>
public sealed record RespuestaCarta(List<CorreccionCarta> Correcciones, List<PreguntaCarta> Preguntas, List<string> Avisos, string Carta, bool SinFormato);

/// <summary>
/// Lo que comunica la carta de un caso escalado. Son tres cosas que se pueden dar juntas, como en las macros de Zendesk
/// (M1 a M4 y las combinadas): se pagó una parte, se niega (todo o una parte) y se piden documentos. Medido el 10-nov-2026 en
/// 143 comunicaciones de casos de Nexus: 16 (11 %) mezclan decisiones y 39 (27 %) llevan dos o más motivos.
/// </summary>
public readonly record struct Comunica(bool Paga, bool Niega, bool Documentos)
{
    /// <summary>Hay algo marcado. Desde el 11-nov-2026 la carta sale siempre, también para explicar lo que se pagó: de junio a
    /// septiembre, 1.319 llamadas pidieron que se les explique la liquidación, cuatro veces las que preguntaron por una negativa.</summary>
    public bool LlevaCarta => Paga || Niega || Documentos;

    /// <summary>Como viaja y se guarda: «P», «N», «D» separadas por comas.</summary>
    public string Codigo => string.Join(",", new[] { Paga ? "P" : null, Niega ? "N" : null, Documentos ? "D" : null }.Where(x => x != null));

    /// <summary>La resolución de siempre que le corresponde: si faltan documentos manda la devolución; si no, pagar una parte
    /// y negar otra es un pago parcial; negar sin pagar, una negativa; solo pagar, la liquidación («Aprobado»).</summary>
    public string Resolucion => Documentos ? CartaCliente.Devolucion : Niega ? (Paga ? "Pago parcial" : "Negado") : "Aprobado";

    /// <summary>La frase de la decisión para el modelo cuando se combinan varias cosas, con el arranque de la macro que le
    /// corresponde (M2, MC1), y la de la liquidación (M13a). Null si basta el nombre de la resolución.</summary>
    public string? Decision => (Paga, Niega, Documentos) switch
    {
        (true, false, false) => "Liquidación: se pagó, todo o una parte, y no se niega nada. Decisión: «…ha sido liquidada de acuerdo con las " +
                                "condiciones de cobertura de su plan. Adjuntamos la liquidación correspondiente para su revisión.» No es una negativa: " +
                                "no hables de exclusiones ni de lo que no tiene cobertura",
        (true, false, true) => "Devolución parcial: una parte se liquidó y el resto queda pendiente porque faltan documentos. Decisión: «…fue liquidada " +
                               "parcialmente. Adjuntamos el soporte de liquidación correspondiente.» y, enseguida, que las facturas restantes no pudieron " +
                               "liquidarse porque la documentación está incompleta. No es una negativa",
        (false, true, true) => "Negativa de una parte y documentos pendientes para el resto. Decisión: «…no pudo ser liquidada.» Después, un párrafo " +
                               "con lo que no tiene cobertura y su sustento, y al final los documentos que faltan para el resto",
        (true, true, true)  => "Liquidación parcial, con una parte negada y documentos pendientes para el resto. Decisión: «…fue liquidada parcialmente. " +
                               "Adjuntamos el soporte de liquidación correspondiente.» Después, un párrafo con lo que no tiene cobertura y su sustento, y " +
                               "al final los documentos que faltan para el resto",
        _ => null
    };

    /// <summary>Lee el código («P,N,D») o, de una versión guardada antes, el nombre de la resolución. Null si no dice nada.</summary>
    public static Comunica? Leer(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return null;
        var partes = texto.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (partes.Length > 0 && partes.All(x => x is "P" or "N" or "D"))
            return new Comunica(partes.Contains("P"), partes.Contains("N"), partes.Contains("D"));
        return CatalogoRevision.Canonico(texto) switch
        {
            "Negado" => new Comunica(false, true, false),
            "Pago parcial" => new Comunica(true, true, false),
            CartaCliente.Devolucion => new Comunica(false, false, true),
            "Aprobado" => new Comunica(true, false, false),
            _ => null
        };
    }
}

public static class CartaCliente
{
    public const string Nota = "CartaCliente";
    public const string Primera = "primera";
    public const string Revision = "revision";
    public const string AreaPorDefecto = "Auditoría Médica – Reembolsos";
    /// <summary>Así empieza RequestContent en StepExecution: el tablero de consumo la cuenta como carta, no como dictamen.</summary>
    public const string MarcaEjecucion = "[carta-al-cliente]";
    /// <summary>
    /// Código con que empiezan los prompts que Auditoría Médica entrega como fuente de la carta (los «Formatos para cartas
    /// complejas», los casos-referencia, el manual de macros). Solo esos apagan el aviso de que faltan: los demás prompts del
    /// agente (p. ej. CARTA_CLIENTE_MOTIVOS, los motivos de la skill de Reembolsos) son reglas, no sus formatos.
    /// </summary>
    public const string PrefijoFormatos = "CARTA_FORMATOS";

    /// <summary>¿Alguno de los prompts vinculados (código, activo) es uno de los formatos de Auditoría Médica?</summary>
    public static bool TieneFormatos(IEnumerable<(string Codigo, bool Activo)> vinculados) =>
        vinculados.Any(p => p.Activo && p.Codigo.StartsWith(PrefijoFormatos, StringComparison.OrdinalIgnoreCase));

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private static readonly TimeSpan RxTiempo = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Con qué vienen marcadas las casillas «Qué comunica la carta»: lo que dice la resolución que manda (revisión o dictamen); si
    /// escala, lo más frecuente (pedir documentos). Desde el 11-nov-2026 la carta sale siempre y las casillas se ven siempre: en
    /// 331 casos de Nexus (1-oct a 10-nov-2026), lo que el auditor comunicó coincidió con la resolución del dictamen en uno de cada
    /// tres (Devolución: 13 de 73 pidieron documentos; Negado: 26 de 57 negaron).
    /// </summary>
    public static Comunica Sugerida(string? veredicto, bool niegaUnaParte) => CatalogoRevision.Canonico(veredicto) switch
    {
        "Negado" => new Comunica(false, true, false),
        Devolucion => new Comunica(false, false, true),
        "Pago parcial" => new Comunica(true, niegaUnaParte, false),
        "Aprobado" => new Comunica(true, false, false),
        _ => MasProbableAlEscalar()
    };

    /// <summary>¿El dictamen niega algo? Una negativa, o un pago parcial que niega una parte. Si no, negar necesita la nota del
    /// auditor: la carta no tendría de dónde sacar el motivo.</summary>
    public static bool DictamenNiega(string? veredicto, bool niegaUnaParte) => niegaUnaParte || CatalogoRevision.Canonico(veredicto) == "Negado";

    public const string Devolucion = "Devolución para solicitar documentación";

    /// <summary>
    /// ¿La resolución que manda escala el caso? «Escalar» es «no resolver» (prompt del auditor: fraude, queja ante el regulador,
    /// monto alto, excepción, contradicción contrato-anexo, baja confianza): no hay decisión que la carta pueda tomar sola, así
    /// que la elige el auditor. Antes la tarjeta no aparecía: medido el 10-nov-2026, 53 de 303 dictámenes desde el 1-oct
    /// (NA-3001118, «Escalar / Pago parcial con negativa del Dutide»), y la revisión del dictamen, que podía cambiarla, se
    /// había usado 2 veces en total.
    /// </summary>
    public static bool Escala(string? veredicto) => CatalogoRevision.Canonico(veredicto) == "Escalar";

    /// <summary>
    /// La comunicación más probable de un caso escalado, que el auditor puede cambiar. Medido el 10-nov-2026 en los 20
    /// dictámenes «Escalar» cuya comunicación al cliente llevaba carta: 12 fueron devoluciones para pedir documentos, 6
    /// negativas y 2 pagos parciales. Lo que nombra el «Bloque para redactor» («Escalar / Pago parcial con negativa…») acierta
    /// menos que eso (9 de 20; de 5 que decían «Pago parcial», ninguno terminó así), así que no decide: se muestra al lado.
    /// </summary>
    public static Comunica MasProbableAlEscalar() => new(Paga: false, Niega: false, Documentos: true);

    /// <summary>
    /// La resolución con que se redacta la carta: lo que marcó el auditor (<see cref="Comunica"/>). Si no llega nada marcado (una
    /// pantalla abierta antes del 11-nov-2026), lo que dice la resolución que manda; un caso escalado no tiene esa salida. Con
    /// error si no hay nada que comunicar o si se niega algo que el dictamen no niega sin decir por qué. <c>Decision</c> es la
    /// frase para el modelo cuando la comunicación combina varias cosas o es una liquidación; null si basta el nombre.
    /// </summary>
    public static (string? Veredicto, string Fuente, string? Error, string? Decision) ResolucionParaRedactar(
        string? queManda, string fuente, bool niegaUnaParte, string? elegida, string? nota = null)
    {
        var escala = Escala(queManda);
        var sugerida = Sugerida(queManda, niegaUnaParte);
        var marcada = Comunica.Leer(elegida) ?? (escala ? null : sugerida);
        if (marcada is not { LlevaCarta: true } c)
            return (null, fuente, escala ? "Marca qué comunica la carta: el dictamen escala el caso y no lo decide." : "Marca qué comunica la carta.", null);
        if (c.Niega && !DictamenNiega(queManda, niegaUnaParte) && string.IsNullOrWhiteSpace(nota))
            return (null, fuente, "El dictamen no niega nada: escribe en «Nota para la carta» qué se niega y por qué.", null);
        var canonica = CatalogoRevision.Canonico(queManda);
        // Solo pagar: si la resolución era un pago parcial (porcentaje, deducible, copago), sigue siéndolo.
        var veredicto = c == new Comunica(true, false, false) && canonica == "Pago parcial" ? "Pago parcial" : c.Resolucion;
        var deDonde = escala ? $"la decisión del auditor ({fuente} escalaba el caso)"
                    : c == sugerida ? fuente
                    : $"la decisión del auditor ({fuente} decía «{canonica ?? "sin resolución"}»)";
        return (veredicto, deDonde, null, c.Decision);
    }

    /// <summary>
    /// ¿El dictamen niega una parte? Por el contrato: una exclusión o una carencia que aplica, una cobertura no incluida, o un
    /// nexo con una preexistencia («Consecuencia directa», «Factor de riesgo»; no «No aplica» ni «Sin nexo»). O por la
    /// pertinencia: todo lo que no sea «Pertinente» a secas («Pertinente parcialmente», «No pertinente», «No determinable…»).
    /// </summary>
    public static bool NiegaUnaParte(bool? exclusion, bool? carencia, bool? incluido, string? tipoNexo, string? pertinencia = null)
    {
        if (exclusion == true || carencia == true || incluido == false) return true;
        var p = CatalogoRevision.SinTildes(pertinencia).Trim().TrimEnd('.').ToLowerInvariant();
        if (p.Length > 0 && p != "pertinente") return true;
        var n = CatalogoRevision.SinTildes(tipoNexo).Trim().ToLowerInvariant();
        return n.Length > 0 && !n.StartsWith("no aplica") && !n.StartsWith("sin nexo") && !n.StartsWith("ninguno") && !n.StartsWith("no hay");
    }

    /// <summary>
    /// La resolución que se comunica: la revisión de quien está en la sesión manda; si no revisó, la del supervisor (la más
    /// reciente) y si no, la de cualquier otro; sin revisiones, la del dictamen.
    /// </summary>
    public static (string? Veredicto, string Fuente) ResolucionEfectiva(string? delDictamen, RevisionDictamen? mia, IEnumerable<RevisionDictamen>? deLaVigente)
    {
        if (mia != null && !string.IsNullOrWhiteSpace(mia.Veredicto)) return (CatalogoRevision.Canonico(mia.Veredicto), "tu revisión");
        var otra = (deLaVigente ?? Enumerable.Empty<RevisionDictamen>())
            .Where(r => !string.IsNullOrWhiteSpace(r.Veredicto))
            .OrderByDescending(r => r.EsSupervisor).ThenByDescending(r => r.Modificado ?? r.FechaHora).FirstOrDefault();
        if (otra != null) return (CatalogoRevision.Canonico(otra.Veredicto), $"la revisión de {otra.Nombre ?? otra.Usuario}");
        return (CatalogoRevision.Canonico(delDictamen), "el dictamen");
    }

    /// <summary>Las versiones guardadas en la nota del caso (vacío si no hay o si la nota está dañada).</summary>
    public static List<CartaVersion> Leer(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<List<CartaVersion>>(json, Json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    /// <summary>Agrega una versión con el número que le toca y devuelve la lista lista para guardar.</summary>
    public static string Agregar(List<CartaVersion> versiones, CartaVersion nueva)
    {
        nueva.Numero = versiones.Count == 0 ? 1 : versiones.Max(v => v.Numero) + 1;
        versiones.Add(nueva);
        return JsonSerializer.Serialize(versiones);
    }

    /// <summary>Marca como copiada una versión. False si no existe.</summary>
    public static bool MarcarCopiada(List<CartaVersion> versiones, int numero, DateTime cuando)
    {
        var v = versiones.FirstOrDefault(x => x.Numero == numero);
        if (v == null) return false;
        v.Copiada = cuando;
        return true;
    }

    // ── El mensaje al modelo ─────────────────────────────────────────────────

    public static string NombreTipo(string? tipo) => tipo == Revision
        ? "Respuesta a una solicitud de revisión del cliente (Paso 3, B)"
        : "Primera comunicación de la decisión (Paso 3, A)";

    public static string NombreDecision(string? resolucion) => CatalogoRevision.Canonico(resolucion) switch
    {
        "Pago parcial" => "Cobertura parcial (Pago parcial)",
        "Devolución para solicitar documentación" => "Devolución para solicitar documentación (la documentación está incompleta: no es una negativa)",
        "Aprobado" => "Liquidación (se pagó y no se niega nada: no es una negativa)",
        _ => "Negativa total (Negado)"
    };

    /// <summary>El bloque del caso que lee el modelo, en el orden del «Bloque para redactor» que propuso Auditoría Médica.</summary>
    public static string ArmarMensaje(EntradaCarta e)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## Lo que eligió el auditor");
        sb.AppendLine($"- Tipo de comunicación: {NombreTipo(e.Tipo)}");
        sb.AppendLine($"- Decisión a comunicar: {e.Decision ?? NombreDecision(e.Resolucion)} — la resolución sale de {e.FuenteResolucion}");
        if (e.DictamenEscalaba)
            sb.AppendLine("- El dictamen recomendaba escalar el caso y el auditor ya lo resolvió: comunica su decisión, aunque el dictamen diga " +
                          "«Escalar». No menciones el escalamiento ni áreas o revisiones internas.");
        sb.AppendLine($"- Número de solicitud de reembolso: {(string.IsNullOrWhiteSpace(e.NumeroSobre) ? "[XX]" : e.NumeroSobre)}");
        sb.AppendLine($"- Firma: {e.FirmaNombre} · {e.FirmaArea}");
        sb.AppendLine($"- Nota del auditor para la carta: {(string.IsNullOrWhiteSpace(e.Nota) ? "(sin nota)" : e.Nota.Trim())}");
        sb.AppendLine();

        var respondidas = e.Respuestas.Where(r => !string.IsNullOrWhiteSpace(r.Respuesta)).ToList();
        if (respondidas.Count > 0)
        {
            sb.AppendLine("## Respuestas del auditor a tus preguntas anteriores (no las repitas)");
            foreach (var r in respondidas) sb.AppendLine($"- {r.Pregunta?.Trim()} → {r.Respuesta!.Trim()}");
            sb.AppendLine();
        }
        if (e.Anterior != null && !string.IsNullOrWhiteSpace(e.Anterior.Carta))
        {
            sb.AppendLine($"## Carta anterior (versión {e.Anterior.Numero}): aplica el Paso 6, conserva lo que funciona");
            sb.AppendLine(e.Anterior.Carta.Trim()).AppendLine();
        }

        void Seccion(string titulo, string? texto)
        {
            if (string.IsNullOrWhiteSpace(texto)) return;
            sb.AppendLine(titulo).AppendLine(texto.TrimEnd()).AppendLine();
        }
        Seccion("## Datos del caso (Armonix: es la verdad)", e.Ficha);
        Seccion("## Dictamen de Nexus (JSON). Su «bloqueRedactor» y su análisis son lo que ingresó el auditor (Paso 2)", e.Dictamen);
        Seccion("## Revisión del auditor sobre el dictamen (manda sobre el dictamen)", e.Revision);
        Seccion("## Contratos del paciente en Armonix (para el contrato anterior y la continuidad de cobertura)", e.Contratos);
        Seccion("## Antecedentes en Armonix: reclamos del paciente con el mismo diagnóstico antes de entrar al contrato del caso", e.Antecedentes);
        Seccion("## Sobre anterior y atención en Zendesk", e.Vinculo);
        Seccion("## Prestadores del sobre", e.Prestadores);
        Seccion("## Liquidaciones del sobre en Armonix (DATOS INTERNOS: montos y números no van en la carta)", e.Liquidaciones);
        Seccion("## Historial del paciente en Armonix, 12 meses (DATOS INTERNOS: sirve para antecedentes y solicitudes anteriores)", e.Historial);
        sb.Append(e.Documentos);
        return sb.ToString();
    }

    /// <summary>Los contratos de salud del paciente, para el modelo: cuál es el del caso, desde y hasta cuándo, y los huecos.</summary>
    public static string? TextoContratos(RecorridoContratos? r)
    {
        if (r == null || r.Filas.Count == 0) return null;
        var salud = r.Filas.Where(f => f.Clase == "salud").OrderByDescending(f => f.Desde).ToList();
        if (salud.Count == 0) return null;
        static string F(DateTime d) => d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        foreach (var f in salud)
        {
            sb.Append($"- {f.NombreDelPlan} ({f.TipoDePlan}), contrato N.° {f.C.Numero}: {f.PapelEnFrase}, desde el {F(f.Desde)}");
            sb.Append(f.Hasta is DateTime h ? $" hasta el {F(h)}" : " y sigue");
            sb.Append($" · {f.EstadoPaciente}");
            if (f.ComoTermino is string t && t != f.EstadoPaciente) sb.Append($" ({t})");
            if (f.C.ContratoAnterior is int ca && ca > 0) sb.Append($" · Armonix registra como contrato anterior el N.° {ca}");
            if (f.EsDelCaso) sb.Append(" · ES EL CONTRATO DEL CASO");
            sb.AppendLine();
        }
        var cuando = r.ReferenciaEsAtencion ? $"el día de la atención ({F(r.Referencia)})" : "hoy";
        sb.AppendLine(r.SinInterrupcionDesde is DateTime si
            ? $"- Cobertura de salud sin interrupción desde el {F(si)} hasta {cuando}."
            : $"- {char.ToUpper(cuando[0])}{cuando[1..]} no tenía cobertura de salud.");
        if (r.UltimoHueco is { } hueco)
            sb.AppendLine($"- Último periodo sin cobertura de salud: del {F(hueco.Desde)} al {F(hueco.Hasta)} (un contrato anterior a ese hueco no tiene continuidad con el actual).");
        return sb.ToString();
    }

    // ── La respuesta del modelo ──────────────────────────────────────────────

    private sealed class SalidaModelo
    {
        public List<CorreccionCarta>? Correcciones { get; set; }
        public List<PreguntaCarta>? Preguntas { get; set; }
        public List<string>? Avisos { get; set; }
        public string? Carta { get; set; }
    }

    /// <summary>
    /// Lee el JSON del modelo. Si no vino en el formato pedido, la carta es el texto (sin las vallas de código); si se cortó a
    /// mitad del JSON, se rescata lo que alcanzó a escribir de la carta.
    /// </summary>
    public static RespuestaCarta Parsear(string? texto)
    {
        texto = (texto ?? "").Trim();
        var json = JsonDe(texto);
        if (json != null)
        {
            try
            {
                var s = JsonSerializer.Deserialize<SalidaModelo>(json, Json);
                if (s != null && !string.IsNullOrWhiteSpace(s.Carta))
                    return new RespuestaCarta(
                        (s.Correcciones ?? new()).Where(c => !string.IsNullOrWhiteSpace(c.Antes) || !string.IsNullOrWhiteSpace(c.Despues)).ToList(),
                        (s.Preguntas ?? new()).Where(p => !string.IsNullOrWhiteSpace(p.Pregunta))
                            .Select(p => { p.Opciones = (p.Opciones ?? new()).Where(o => !string.IsNullOrWhiteSpace(o)).Take(4).ToList(); return p; }).ToList(),
                        (s.Avisos ?? new()).Where(a => !string.IsNullOrWhiteSpace(a)).ToList(),
                        Limpiar(s.Carta), false);
            }
            catch (JsonException) { /* cae al rescate */ }
        }
        var rescatada = RescatarCarta(texto);
        if (rescatada != null)
            return new RespuestaCarta(new(), new(), new() { "La respuesta del modelo se cortó: revisa que la carta esté completa." }, Limpiar(rescatada), true);
        var sinVallas = Regex.Replace(texto, @"^```\w*\s*|\s*```$", "", RegexOptions.None, RxTiempo);
        return new RespuestaCarta(new(), new(), new() { "La respuesta del modelo no vino en el formato esperado: revisa la carta completa." }, Limpiar(sinVallas), true);
    }

    /// <summary>Saltos de línea uniformes y sin espacios al final de cada renglón.</summary>
    private static string Limpiar(string carta) =>
        string.Join("\n", carta.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(l => l.TrimEnd())).Trim();

    /// <summary>El primer objeto JSON completo del texto, o null.</summary>
    private static string? JsonDe(string texto)
    {
        var start = texto.IndexOf('{');
        if (start < 0) return null;
        int depth = 0; var inStr = false; var escape = false;
        for (var i = start; i < texto.Length; i++)
        {
            var c = texto[i];
            if (inStr)
            {
                if (escape) escape = false;
                else if (c == '\\') escape = true;
                else if (c == '"') inStr = false;
                continue;
            }
            if (c == '"') inStr = true;
            else if (c == '{') depth++;
            else if (c == '}' && --depth == 0) return texto.Substring(start, i - start + 1);
        }
        return null;
    }

    /// <summary>El texto del campo «carta» de un JSON cortado (sin cerrar).</summary>
    private static string? RescatarCarta(string texto)
    {
        var m = Regex.Match(texto, "\"carta\"\\s*:\\s*\"", RegexOptions.None, RxTiempo);
        if (!m.Success) return null;
        var sb = new StringBuilder();
        for (var i = m.Index + m.Length; i < texto.Length; i++)
        {
            var ch = texto[i];
            if (ch == '"') break;
            if (ch == '\\' && i + 1 < texto.Length)
            {
                var n = texto[++i];
                if (n == 'n') sb.Append('\n');
                else if (n == 't') sb.Append(' ');
                else if (n == 'r') { }
                else if (n == 'u' && i + 4 < texto.Length && int.TryParse(texto.AsSpan(i + 1, 4), NumberStyles.HexNumber, null, out var cp))
                { sb.Append((char)cp); i += 4; }
                else sb.Append(n);
                continue;
            }
            sb.Append(ch);
        }
        var r = sb.ToString().Trim();
        return r.Length == 0 ? null : r;
    }

    // ── Lo que Nexus revisa en la carta antes de mostrarla ───────────────────

    // Una cita entre comillas: rectas, tipográficas o angulares. Hasta 600 caracteres: más es un párrafo, no una cita.
    private static readonly Regex RxCita = new("\"([^\"\\n]{2,600})\"|“([^”\\n]{2,600})”|«([^»\\n]{2,600})»", RegexOptions.Compiled, RxTiempo);
    private static readonly Regex RxPuntos = new(@"\.{3}|…", RegexOptions.Compiled, RxTiempo);

    /// <summary>Lo que la carta pone entre comillas sin ser una cita de un documento: el nombre de una sección de la App que
    /// trae el texto fijo del cierre. No se busca en los documentos ni se avisa.</summary>
    private static readonly HashSet<string> NoSonCitas = new(StringComparer.OrdinalIgnoreCase) { "Solicitudes Devueltas" };

    /// <summary>
    /// Cada cita entre comillas de la carta, buscada LITERAL en el texto de los documentos del sobre (normalizado como el
    /// visor: sin tildes ni puntuación). Una cita con «…» vale si todos sus trozos están en la misma hoja. La que no aparece se
    /// avisa: la instrucción exige citas literales, nunca paráfrasis.
    /// </summary>
    public static List<CitaCarta> VerificarCitas(string? carta, IReadOnlyList<PaginaDoc> paginas)
    {
        var res = new List<CitaCarta>();
        if (string.IsNullOrWhiteSpace(carta)) return res;
        foreach (Match m in RxCita.Matches(carta))
        {
            var texto = (m.Groups[1].Success ? m.Groups[1] : m.Groups[2].Success ? m.Groups[2] : m.Groups[3]).Value.Trim();
            if (texto.Length == 0 || NoSonCitas.Contains(texto) || res.Any(c => c.Crudo == m.Value)) continue;
            var trozos = RxPuntos.Split(texto).Select(CitasDocumentoService.Norm).Where(t => t.Length > 0).ToList();
            var cita = new CitaCarta { Texto = texto, Crudo = m.Value };
            if (trozos.Count > 0)
            {
                var hoja = paginas.FirstOrDefault(p => trozos.All(t => p.Norm.Contains(" " + t + " ", StringComparison.Ordinal)));
                if (hoja != null)
                {
                    cita.Encontrada = true;
                    cita.DataFileId = hoja.DataFileId;
                    cita.Archivo = hoja.Nombre;
                    cita.Pagina = hoja.Pagina;
                    cita.Evidencia = trozos.OrderByDescending(t => t.Length).First();
                }
            }
            res.Add(cita);
        }
        return res;
    }

    private static readonly Regex RxFechaNumeros = new(@"\b\d{1,2}[/-]\d{1,2}[/-]\d{2,4}\b|\b\d{4}-\d{2}-\d{2}\b", RegexOptions.Compiled, RxTiempo);
    private static readonly Regex RxCie10 = new(@"\b[A-TV-Z]\d{2}(?:\.\d{1,2})?\b", RegexOptions.Compiled, RxTiempo);
    private static readonly Regex RxMonto = new(@"(?:US\$|USD|\$)\s?\d|\b\d{1,3}(?:[.,]\d{3})*[.,]\d{2}\b", RegexOptions.Compiled, RxTiempo);
    private static readonly Regex RxProhibidas = new(@"\b(errores|error|procesad[oa]s?|procesó)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase, RxTiempo);
    private static readonly Regex RxAcusatorias = new(@"\b(esto confirma|esto demuestra|queda demostrado|se demuestra|queda comprobado)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase, RxTiempo);

    /// <summary>
    /// Las reglas fijas de la instrucción que se pueden comprobar sin leer la carta: saludo, fechas en letras, sin códigos
    /// CIE-10 ni montos, sin «error» ni «procesado», sin frases acusatorias, la cláusula bien escrita, los canales y los datos
    /// por completar. Lo que encuentra se le muestra al auditor; la carta no se cambia.
    /// </summary>
    public static List<string> RevisarReglas(string? carta)
    {
        var avisos = new List<string>();
        if (string.IsNullOrWhiteSpace(carta)) return avisos;
        var saludo = carta.TrimStart().Split('\n')[0].Trim();
        if (Regex.IsMatch(saludo, @"^Estimad[oa]\s*,", RegexOptions.None, RxTiempo))
            avisos.Add("El saludo lleva coma después de «Estimado» o «Estimada»: va sin coma.");
        if (Regex.IsMatch(saludo, @"\b(señor|señora|sr\.|sra\.)", RegexOptions.IgnoreCase, RxTiempo))
            avisos.Add("El saludo dice «señor» o «señora»: va solo el nombre completo.");
        if (saludo.StartsWith("Estimad", StringComparison.OrdinalIgnoreCase) && !saludo.EndsWith(':'))
            avisos.Add("El saludo termina con dos puntos.");

        // Hasta tres de cada cosa, sin repetir: «01/02/2026», «3/4/2025».
        void Todas(Regex rx, Func<string, string> aviso, bool minusculas = false)
        {
            var vistos = rx.Matches(carta).Select(m => minusculas ? m.Value.Trim().ToLowerInvariant() : m.Value.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(3).ToList();
            if (vistos.Count > 0) avisos.Add(aviso(string.Join(", ", vistos.Select(v => $"«{v}»"))));
        }
        Todas(RxFechaNumeros, v => $"Hay fechas en números ({v}): en la carta van en letras.");
        Todas(RxCie10, v => $"Aparece un código ({v}): los códigos CIE-10 y CPT no van en la carta.");
        Todas(RxMonto, v => $"Aparece un monto ({v}): los montos no van en el cuerpo de la carta.");
        Todas(RxProhibidas, v => $"La carta usa {v}: no se usan con el cliente.", minusculas: true);
        Todas(RxAcusatorias, v => $"Frase acusatoria ({v}): usa conectores de fecha → hecho.", minusculas: true);
        if (Regex.IsMatch(carta, @"\bPrexistencia", RegexOptions.IgnoreCase, RxTiempo))
            avisos.Add("«Prexistencias» está mal escrito: es «Preexistencias».");
        if (!carta.Contains("099 037 6254") || !carta.Contains("602 0920"))
            avisos.Add("Faltan los canales de atención (WhatsApp 099 037 6254 y PBX 602 0920).");
        // También «[XX: …]» o «[XX — …]»: el modelo a veces deja dentro lo que falta decidir, y eso no puede llegar al cliente.
        if (Regex.IsMatch(carta, @"\[\s*XX\b", RegexOptions.IgnoreCase, RxTiempo))
            avisos.Add("Quedan datos por completar ([XX]).");
        return avisos;
    }

    /// <summary>«VALLE RABELO NESTOR» → «Valle Rabelo Nestor»: el nombre del ingreso, en minúsculas con inicial mayúscula. El orden
    /// natural y las tildes los propone el modelo en sus correcciones (no se adivinan aquí).</summary>
    public static string? NombrePropio(string? nombre)
    {
        if (string.IsNullOrWhiteSpace(nombre)) return null;
        var es = CultureInfo.GetCultureInfo("es-EC");
        return es.TextInfo.ToTitleCase(Regex.Replace(nombre.Trim(), @"\s+", " ", RegexOptions.None, RxTiempo).ToLower(es));
    }

    /// <summary>Una fecha de Armonix (yyyy-MM-dd) como la lee el auditor (dd/MM/yyyy); lo que no se reconoce, tal cual.</summary>
    public static string? Fecha(string? valor)
    {
        if (string.IsNullOrWhiteSpace(valor)) return null;
        return DateTime.TryParseExact(valor.Trim(), new[] { "yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss", "dd/MM/yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString("dd/MM/yyyy") : valor.Trim();
    }
}
