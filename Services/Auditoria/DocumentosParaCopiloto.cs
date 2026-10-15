using System.Text;
using app_ocr_ai_models.Services.Documents;

namespace app_ocr_ai_models.Services.Auditoria;

/// <summary>Una hoja de un documento del sobre, con su texto OCR.</summary>
public sealed record HojaDocumento(int DataFileId, string Nombre, int Pagina, string Texto);

/// <summary>
/// Los documentos del sobre tal como los lee el copiloto («Pregúntale al caso»).
///
/// Antes cada documento se cortaba a sus primeros 4.000 caracteres: medido el 15-oct-2026, el 75 % del texto de los
/// documentos de Auditoría nunca le llegaba (181 de 878 documentos cortados, en 60 de 118 casos). Y como solo veía un
/// pedazo, aceptaba lo que el auditor afirmaba («es un triaje 3») y llegó a decir que «los documentos lo respaldan».
///
/// Ahora: (1) los términos de la pregunta se buscan en el texto COMPLETO de todas las hojas y se le dice dónde aparece
/// cada uno y cuáles NO aparecen en ningún documento; (2) si todo cabe en el presupuesto, van todas las hojas, con su
/// número de página; si no, el comienzo de cada documento y las hojas donde aparecen los términos de la pregunta.
/// </summary>
public static class DocumentosParaCopiloto
{
    /// <summary>Caracteres de documentos por pregunta (~15 mil tokens). El 80 % de los casos cabe entero.</summary>
    public const int Presupuesto = 60_000;
    private const int MaxPorHoja = 8_000;
    private const int InicioDeDocumento = 1_500;
    private const int MaxTerminos = 12;

    // Palabras que no sirven para buscar: las de cualquier frase y las que están en todo documento de un reembolso.
    private static readonly HashSet<string> Vacias = new(StringComparer.Ordinal)
    {
        "ESTE", "ESTA", "ESTOS", "ESTAS", "ESTO", "ESE", "ESA", "ESOS", "ESAS", "ESO", "AQUEL", "AQUELLA", "PARA", "POR", "CON", "SIN",
        "COMO", "PERO", "PORQUE", "PORQUÉ", "CUAL", "CUALES", "DONDE", "CUANDO", "CUANTO", "CUANTOS", "SOBRE", "ENTRE", "SEGUN", "DESDE",
        "HASTA", "HACIA", "TIENE", "TIENEN", "TENIA", "TENER", "PUEDE", "PUEDEN", "PODRIA", "DEBE", "DEBEN", "DEBERIA", "SERIA", "ESTAR",
        "ESTABA", "SIDO", "FUERON", "HABER", "HABIA", "HACE", "HACER", "HIZO", "SOLO", "TAMBIEN", "MENOS", "MUCHO", "MUY", "TODO", "TODOS",
        "TODAS", "TODA", "CADA", "OTRO", "OTRA", "OTROS", "OTRAS", "UNOS", "UNAS", "ELLA", "ELLOS", "ELLAS", "NOSOTROS", "USTED", "AQUI",
        "ALLI", "ALLA", "AHORA", "ANTES", "DESPUES", "LUEGO", "BIEN", "SINO", "AUNQUE", "MISMO", "MISMA", "SIEMPRE", "NUNCA", "NADA",
        "ALGO", "ALGUN", "ALGUNA", "ALGUNO", "ALGUNOS", "NINGUN", "NINGUNA", "QUIEN", "QUIENES", "DIME", "INDICA", "INDICAS", "DICES",
        "DICE", "SEGUN", "MANERA", "FORMA", "CASO", "CASOS", "PACIENTE", "AFILIADO", "COBERTURA", "CONTRATO", "PLAN", "ANEXO",
        "DOCUMENTO", "DOCUMENTOS", "SOBRE", "REEMBOLSO", "DECISION", "SUSTENTAR", "VERIFICAR", "CORRESPONDE", "PREGUNTA",
        "RESPUESTA", "EXPLICA", "EXPLICAR", "QUIERO", "NECESITO", "PUEDES", "FAVOR", "GRACIAS", "ENTONCES", "ESTAN", "SEAN",
    };

    /// <summary>
    /// Lo que se busca de la pregunta: palabras de 5 letras o más (o códigos con letras y dígitos, o números de 3 dígitos o
    /// más), normalizadas como el visor, sin repetidas y sin las palabras vacías.
    /// </summary>
    public static List<string> TerminosDe(string? pregunta)
    {
        var norm = CitasDocumentoService.Norm(pregunta);
        var vistos = new HashSet<string>(StringComparer.Ordinal);
        var salida = new List<string>();
        foreach (var t in norm.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var letras = t.Count(char.IsLetter);
            var digitos = t.Count(char.IsDigit);
            var sirve = (letras > 0 && digitos > 0 && t.Length >= 3) || (letras == 0 && digitos >= 3) || (digitos == 0 && t.Length >= 5);
            if (!sirve || Vacias.Contains(t) || !vistos.Add(t)) continue;
            salida.Add(t);
        }
        return salida;
    }

    /// <summary>
    /// La frase que el copiloto cita de un documento, lista para <see cref="CitasDocumentoService.Resolver"/>: el resolvedor
    /// solo toma como cita literal lo que va entre comillas, y el copiloto la entrega sin ellas (sin esto, de «Paciente
    /// femenina de 45 años… dolor a nivel de región lumbar» solo quedaba el código M54.5, que no alcanza).
    /// </summary>
    public static string ReferenciaDeCita(string? frase)
    {
        var limpia = new string((frase ?? "").Where(ch => ch is not ('"' or '\'' or '“' or '”' or '‘' or '’' or '«' or '»')).ToArray()).Trim();
        return limpia.Length == 0 ? "" : "«" + limpia + "»";
    }

    /// <summary>La sección de documentos del mensaje al copiloto.</summary>
    public static string Armar(IReadOnlyList<HojaDocumento> hojas, string? pregunta, int presupuesto = Presupuesto)
    {
        var sb = new StringBuilder();
        if (hojas.Count == 0) { sb.AppendLine("## Documentos del sobre").AppendLine("(el sobre no tiene documentos leídos)"); return sb.ToString(); }

        var normas = hojas.Select(h => " " + CitasDocumentoService.Norm(h.Texto) + " ").ToList();
        var terminos = TerminosDe(pregunta);
        // Dónde aparece cada término (en todas las hojas, sin recortar). Los que menos aparecen dicen más: van primero.
        var presencia = terminos
            .Select(t => (Termino: t, Hojas: Enumerable.Range(0, hojas.Count).Where(i => normas[i].Contains(" " + t + " ", StringComparison.Ordinal)).ToList()))
            .OrderBy(x => x.Hojas.Count).Take(MaxTerminos).ToList();
        if (presencia.Count > 0)
        {
            sb.AppendLine("## Términos de la pregunta buscados en el texto COMPLETO de todos los documentos");
            foreach (var (termino, donde) in presencia)
            {
                if (donde.Count == 0) { sb.AppendLine($"- «{termino}»: NO aparece en ningún documento del sobre."); continue; }
                var lugares = donde.Take(4).Select(i => $"{hojas[i].Nombre} pág. {hojas[i].Pagina}");
                sb.AppendLine($"- «{termino}»: aparece en {donde.Count} hoja(s): {string.Join("; ", lugares)}{(donde.Count > 4 ? "…" : "")}");
            }
            sb.AppendLine();
        }

        var total = hojas.Sum(h => Math.Min(h.Texto.Length, MaxPorHoja));
        var incluir = new bool[hojas.Count];
        var recortar = new int[hojas.Count];
        if (total <= presupuesto)
        {
            for (var i = 0; i < hojas.Count; i++) { incluir[i] = true; recortar[i] = MaxPorHoja; }
            sb.AppendLine($"## Documentos del sobre (OCR, completos: {hojas.Select(h => h.DataFileId).Distinct().Count()} documento(s), {hojas.Count} hoja(s))");
        }
        else
        {
            // No cabe todo: el comienzo de cada documento (para saber qué es) y las hojas donde aparecen los términos.
            var usado = 0;
            foreach (var g in Enumerable.Range(0, hojas.Count).GroupBy(i => hojas[i].DataFileId))
            {
                var primera = g.OrderBy(i => hojas[i].Pagina).First();
                incluir[primera] = true; recortar[primera] = InicioDeDocumento;
                usado += Math.Min(hojas[primera].Texto.Length, InicioDeDocumento);
            }
            var peso = presencia.Where(p => p.Hojas.Count > 0).ToDictionary(p => p.Termino, p => 1.0 / p.Hojas.Count);
            var orden = Enumerable.Range(0, hojas.Count)
                .Select(i => (i, puntos: peso.Sum(kv => normas[i].Contains(" " + kv.Key + " ", StringComparison.Ordinal) ? kv.Value : 0)))
                .Where(x => x.puntos > 0).OrderByDescending(x => x.puntos).ThenBy(x => x.i).Select(x => x.i);
            foreach (var i in orden)
            {
                var largo = Math.Min(hojas[i].Texto.Length, MaxPorHoja);
                var extra = incluir[i] ? largo - Math.Min(hojas[i].Texto.Length, recortar[i]) : largo;
                if (usado + extra > presupuesto) continue;
                incluir[i] = true; recortar[i] = MaxPorHoja; usado += extra;
            }
            sb.AppendLine($"## Documentos del sobre (OCR). El sobre tiene {hojas.Count} hojas y no caben todas: van el comienzo de cada documento y, completas, las hojas donde aparecen los términos de la pregunta. Si necesitas una hoja que no está, dilo.");
        }
        for (var i = 0; i < hojas.Count; i++)
        {
            if (!incluir[i]) continue;
            var h = hojas[i];
            var texto = string.IsNullOrWhiteSpace(h.Texto) ? "(sin texto OCR)" : h.Texto.Length > recortar[i] ? h.Texto[..recortar[i]] + " […]" : h.Texto;
            sb.AppendLine($"### {h.Nombre} — pág. {h.Pagina}").AppendLine(texto);
        }
        return sb.ToString();
    }
}
