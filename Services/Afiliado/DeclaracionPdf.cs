using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;

namespace app_ocr_ai_models.Services.Afiliado;

// =============================================================================
// La declaración de salud en PDF del ticket de visación de Zendesk, leída del texto del propio PDF (son digitales: sin OCR ni
// servicios que cobran). Medido el 23-oct-2026 en 300 tickets de 2022 a 2026:
//   · Formulario VIEJO (hasta fines de 2025), dos PDF: «Declaración de Preexistencias» (6 preguntas) e «Información Médica de
//     Importancia» (11: 1, 2, A–H y 3). Cada pregunta trae «DETALLE:» con el nombre de cada beneficiario y su respuesta; la
//     cabecera del primero lista a los beneficiarios con su parentesco. Así se sabe qué contestó cada uno: 95 % y 89 % de los
//     PDF quedan con todas sus respuestas atribuidas.
//   · Formulario NUEVO (desde fines de 2025): el mismo que está en las tablas (DeclaracionSaludService); no se relee.
//   · La lista de enfermedades con casillas («¿Cuál de las siguientes enfermedades…?») NO se lee: las marcas no son texto.
// =============================================================================

public enum ClaseRespuesta { Si, No, EnBlanco, SinRespuesta }

public sealed class RespuestaDeclarada
{
    public ClaseRespuesta Clase { get; set; }
    public string? Detalle { get; set; }
}

public sealed class PersonaDeclarada
{
    public string Nombre { get; set; } = "";
    public string? Parentesco { get; set; }
}

public sealed class PreguntaDeclarada
{
    /// <summary>«1»…«6» o «A»…«H», como en el formulario.</summary>
    public string Clave { get; set; } = "";
    public string Texto { get; set; } = "";
    /// <summary>El nombre corto para la pantalla («Hospitalizado»).</summary>
    public string Corta { get; set; } = "";
    /// <summary>preexistencias | informacion: de qué PDF sale.</summary>
    public string Documento { get; set; } = "";
    /// <summary>Una por persona, en el orden de <see cref="DeclaracionPdf.Personas"/>.</summary>
    public List<RespuestaDeclarada> Respuestas { get; set; } = new();
    /// <summary>Texto de la pregunta que no se pudo atribuir a nadie (se muestra tal cual).</summary>
    public string? SinDueno { get; set; }
}

public sealed class DeclaracionPdf
{
    public List<PersonaDeclarada> Personas { get; set; } = new();
    public List<PreguntaDeclarada> Preguntas { get; set; } = new();
    /// <summary>Trae la lista de enfermedades con casillas (sus marcas solo se ven en el documento).</summary>
    public bool TieneListaDeCasillas { get; set; }
    public bool Vacia => Preguntas.Count == 0;
}

/// <summary>Una línea del PDF rehecha por la altura de sus palabras, con su hoja.</summary>
public sealed record LineaPdf(int Hoja, string Texto);

public static class LectorDeclaracionPdf
{
    private static readonly TimeSpan Reloj = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Las líneas del PDF: las palabras de cada hoja agrupadas por su renglón (misma altura, ±2,5 pt) y de izquierda a derecha.
    /// Así una fila de tabla («NOMBRE … NO») queda en una sola línea. Vacío si el PDF no trae texto (escaneado) o no abre.
    /// </summary>
    public static List<LineaPdf> Lineas(byte[] pdf)
    {
        var res = new List<LineaPdf>();
        try
        {
            using var doc = PdfDocument.Open(pdf);
            foreach (var hoja in doc.GetPages())
            {
                var palabras = hoja.GetWords().OrderByDescending(w => w.BoundingBox.Bottom).ThenBy(w => w.BoundingBox.Left).ToList();
                var renglon = new List<UglyToad.PdfPig.Content.Word>();
                double? y = null;
                void Cerrar()
                {
                    var t = Traducir(string.Join(" ", renglon.OrderBy(x => x.BoundingBox.Left).Select(x => x.Text))).Trim();
                    if (t.Length > 0) res.Add(new LineaPdf(hoja.Number, t));
                }
                foreach (var w in palabras)
                {
                    if (y is double yy && Math.Abs(w.BoundingBox.Bottom - yy) <= 2.5) { renglon.Add(w); continue; }
                    if (renglon.Count > 0) Cerrar();
                    renglon = new List<UglyToad.PdfPig.Content.Word> { w };
                    y = w.BoundingBox.Bottom;
                }
                if (renglon.Count > 0) Cerrar();
            }
        }
        catch (Exception)
        {
            return new List<LineaPdf>();   // un PDF dañado o cifrado: se muestra, no se lee
        }
        return res;
    }

    // Algunos PDF del formulario viejo traen lo IMPRESO (preguntas, cabecera) con una fuente que guarda el número de cada letra
    // dentro de la fuente y no la letra: «&RQWUDWR\x03GH» es «Contrato de». Es el orden estándar de las fuentes TrueType
    // (Macintosh): el 3 es el espacio, del 3 al 97 son los ASCII corridos en 29, y del 98 en adelante las letras con tilde. Lo
    // que escribe el cliente (nombres, respuestas) viene normal en el mismo PDF. Medido el 28-oct-2026: 2 de 196 PDF.
    private const string MacDesde98 =
        "ÄÅÇÉÑÖÜáàâäãåçéèêëíìîïñóòôöõúùûü†°¢£§•¶ß®©™´¨≠ÆØ∞±≤≥¥µ∂∑∏π∫ªºΩæø¿¡¬√ƒ≈∆«»… ÀÃÕŒœ–—“”‘’÷◊ÿŸ⁄¤‹›ﬁﬂ‡·‚„‰ÂÊÁËÈÍÎÏÌÓÔÒÚÛÙ";

    /// <summary>
    /// Lo escrito con esa fuente, traducido a letras. Se traduce palabra por palabra, solo la que trae el espacio de la fuente
    /// (el carácter 3, que un texto normal nunca trae): en el mismo renglón puede ir una pregunta impresa con la fuente corrida y
    /// el nombre que escribió el cliente, normal, que no se toca.
    /// </summary>
    public static string Traducir(string linea)
    {
        if (linea.IndexOf('') < 0) return linea;
        var palabras = linea.Split(' ');
        for (var i = 0; i < palabras.Length; i++)
        {
            if (palabras[i].IndexOf('') < 0) continue;
            var sb = new StringBuilder(palabras[i].Length);
            foreach (var ch in palabras[i])
            {
                int c = ch;
                sb.Append(c >= 3 && c <= 97 ? (char)(c + 29)
                        : c >= 98 && c - 98 < MacDesde98.Length ? MacDesde98[c - 98]
                        : ch);
            }
            palabras[i] = sb.ToString();
        }
        return string.Join(' ', palabras);
    }

    /// <summary>
    /// El texto no se puede leer (otra fuente sin tabla de letras): demasiados caracteres que no son letras, números ni la
    /// puntuación de un formulario. Entonces el PDF se muestra pero no se lee.
    /// </summary>
    public static bool Ilegible(string texto)
    {
        if (texto.Length < 200) return false;
        var raros = texto.Count(ch => char.IsControl(ch) && ch != '\n' || ch >= '' && ch <= '' || ch == '�'
                                      || !(char.IsLetterOrDigit(ch) || char.IsWhiteSpace(ch) || "¿?¡!.,;:()-/%°ºª«»\"'_#&+*=@$".IndexOf(ch) >= 0)
                                      || char.IsLetter(ch) && ch > 'ɏ');
        return raros > texto.Length * 0.08;
    }

    /// <summary>preexistencias | informacion | nuevo | escaneado | ilegible | otro.</summary>
    public static string Forma(IReadOnlyList<LineaPdf> lineas)
    {
        var texto = string.Join("\n", lineas.Select(l => l.Texto));
        if (texto.Length < 200) return "escaneado";
        if (Ilegible(texto)) return "ilegible";
        if (lineas.Any(l => l.Texto.Contains("DETALLE:", StringComparison.Ordinal)))
            return texto.Contains("Declaración de Preexistencias de Titular", StringComparison.OrdinalIgnoreCase) ? "preexistencias"
                 : texto.Contains("consulta médica", StringComparison.OrdinalIgnoreCase) ? "informacion" : "otro";
        return texto.Contains("Formulario de declaración de preexistencias", StringComparison.OrdinalIgnoreCase) ? "nuevo" : "otro";
    }

    public static string TituloDe(string forma) => forma switch
    {
        "preexistencias" => "Declaración de preexistencias",
        "informacion" => "Información médica de importancia",
        "nuevo" => "Formulario de declaración de preexistencias",
        _ => ""
    };

    /// <summary>
    /// La declaración leída de los PDF del formulario viejo del ticket (el de preexistencias trae a los beneficiarios; el de
    /// información médica usa los mismos). <paramref name="nombresDeRespaldo"/>: los beneficiarios del contrato en Armonix, si
    /// ningún PDF trae la cabecera. Null si no hay formulario viejo.
    /// </summary>
    public static DeclaracionPdf? Leer(IReadOnlyList<(string Forma, IReadOnlyList<LineaPdf> Lineas)> documentos, IReadOnlyList<string>? nombresDeRespaldo = null)
    {
        var viejos = documentos.Where(d => d.Forma is "preexistencias" or "informacion" or "otro" && d.Lineas.Any(l => l.Texto.Contains("DETALLE:", StringComparison.Ordinal))).ToList();
        if (viejos.Count == 0) return null;
        // Un ticket puede traer DOS declaraciones (la del contrato y la de una inclusión, o una corregida): cada PDF de
        // preexistencias usa su propia cabecera y el n-ésimo de información médica, la del n-ésimo de preexistencias. Las
        // personas se juntan sin repetirse y cada pregunta queda en una sola fila; si alguien aparece dos veces, manda la
        // declaración posterior (los adjuntos llegan en orden).
        var cabeceras = viejos.Where(d => d.Forma != "informacion").Select(d => Personas(d.Lineas)).Where(p => p.Count > 0).ToList();
        var respaldo = (nombresDeRespaldo ?? Array.Empty<string>()).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => new PersonaDeclarada { Nombre = n.Trim() }).ToList();
        List<PersonaDeclarada> Cabecera(int i) => cabeceras.Count > 0 ? cabeceras[Math.Min(i, cabeceras.Count - 1)] : respaldo;
        var dec = new DeclaracionPdf();
        var filas = new Dictionary<string, PreguntaDeclarada>(StringComparer.Ordinal);
        int nPreex = 0, nInfo = 0;
        foreach (var (forma, lineas) in viejos)
        {
            List<PersonaDeclarada> locales;
            if (forma == "informacion") locales = Cabecera(nInfo++);
            else { var propia = Personas(lineas); locales = propia.Count > 0 ? propia : Cabecera(nPreex); nPreex++; }
            var indices = locales.Select(p => EnLaLista(dec.Personas, p)).ToList();
            var documento = forma == "otro" ? "preexistencias" : forma;
            foreach (var p in Preguntas(lineas, locales, documento))
            {
                var clave = p.Corta + "|" + p.Clave;   // la misma pregunta en dos declaraciones; nunca dos preguntas distintas
                if (!filas.TryGetValue(clave, out var fila))
                {
                    fila = new PreguntaDeclarada { Clave = p.Clave, Texto = p.Texto, Corta = p.Corta, Documento = documento };
                    filas[clave] = fila;
                    dec.Preguntas.Add(fila);
                }
                for (var j = 0; j < locales.Count; j++)
                {
                    var u = indices[j];
                    while (fila.Respuestas.Count <= u) fila.Respuestas.Add(new RespuestaDeclarada { Clase = ClaseRespuesta.SinRespuesta });
                    if (p.Respuestas[j].Clase != ClaseRespuesta.SinRespuesta) fila.Respuestas[u] = p.Respuestas[j];
                }
                if (p.SinDueno != null) fila.SinDueno = fila.SinDueno == null ? p.SinDueno : fila.SinDueno + " · " + p.SinDueno;
            }
            if (lineas.Any(l => Casillas.IsMatch(l.Texto))) dec.TieneListaDeCasillas = true;
        }
        foreach (var f in dec.Preguntas)
            while (f.Respuestas.Count < dec.Personas.Count) f.Respuestas.Add(new RespuestaDeclarada { Clase = ClaseRespuesta.SinRespuesta });
        dec.Preguntas = dec.Preguntas.OrderBy(f => f.Documento == "informacion" ? 1 : 0).ToList();   // como el formulario: preexistencias primero
        return dec;
    }

    /// <summary>El lugar de la persona en la lista (la misma si comparten el nombre); si no está, se agrega al final.</summary>
    private static int EnLaLista(List<PersonaDeclarada> lista, PersonaDeclarada p)
    {
        var clave = string.Join(" ", Palabras(p.Nombre).OrderBy(x => x, StringComparer.Ordinal));
        for (var i = 0; i < lista.Count; i++)
            if (string.Join(" ", Palabras(lista[i].Nombre).OrderBy(x => x, StringComparer.Ordinal)) == clave)
            {
                lista[i].Parentesco ??= p.Parentesco;
                return i;
            }
        lista.Add(new PersonaDeclarada { Nombre = p.Nombre, Parentesco = p.Parentesco });
        return lista.Count - 1;
    }

    private static readonly HashSet<string> Parentescos = new(StringComparer.Ordinal)
    {
        "TITULAR", "CONYUGE", "HIJO", "HIJA", "PADRE", "MADRE", "HERMANO", "HERMANA", "ESPOSA", "ESPOSO", "NIETO", "NIETA", "NIETOS",
        "NUERA", "YERNO", "HIJASTRO", "HIJASTRA", "CONVIVIENTE", "SUEGRO", "SUEGRA", "OTRO", "OTROS", "ABUELO", "ABUELA",
        "SOBRINO", "SOBRINA", "TIO", "TIA"
    };

    /// <summary>La cabecera del PDF de preexistencias: «1 NOMBRE PARENTESCO», o el número, el nombre y el parentesco en renglones.</summary>
    public static List<PersonaDeclarada> Personas(IReadOnlyList<LineaPdf> lineas)
    {
        var res = new List<PersonaDeclarada>();
        var i = Enumerable.Range(0, lineas.Count).FirstOrDefault(k => lineas[k].Texto.StartsWith("Declaración de Preexistencias de Titular", StringComparison.OrdinalIgnoreCase), -1);
        if (i < 0) return res;
        for (var k = i + 1; k < lineas.Count && !lineas[k].Texto.StartsWith("A continuación", StringComparison.OrdinalIgnoreCase); k++)
        {
            var l = lineas[k].Texto;
            var m = Regex.Match(l, @"^(\d{1,2})\s+(.+?)\s+(\S+)$", RegexOptions.None, Reloj);
            if (m.Success && Parentescos.Contains(Norm(m.Groups[3].Value)))
            { res.Add(new PersonaDeclarada { Nombre = m.Groups[2].Value.Trim(), Parentesco = Norm(m.Groups[3].Value) }); continue; }
            if (Regex.IsMatch(l, @"^\d{1,2}$", RegexOptions.None, Reloj) && k + 2 < lineas.Count && Parentescos.Contains(Norm(lineas[k + 2].Texto)))
            { res.Add(new PersonaDeclarada { Nombre = lineas[k + 1].Texto.Trim(), Parentesco = Norm(lineas[k + 2].Texto) }); k += 2; continue; }
            m = Regex.Match(l, @"^(\d{1,2})\s+(.+)$", RegexOptions.None, Reloj);
            if (m.Success && k + 1 < lineas.Count && Parentescos.Contains(Norm(lineas[k + 1].Texto)))
            { res.Add(new PersonaDeclarada { Nombre = m.Groups[2].Value.Trim(), Parentesco = Norm(lineas[k + 1].Texto) }); k += 1; }
        }
        return res;
    }

    // «1 -. ¿…?», «A .- …» y, en las líneas traducidas de la fuente corrida (que pierden el «.-»), «B   Parálisis…».
    private static readonly Regex Pregunta = new(@"^\s*(\d{1,2})\s*[-.]+\s*(\S.*)$|^\s*([A-H])\s*\.\s*-\s*(\S.*)$|^\s*([A-H])\s{2,}(\S.*)$", RegexOptions.Compiled, Reloj);
    private static readonly Regex Fin = new(@"^(El Usuario certifica|Autorizo|AUTORIZACI[OÓ]N PARA ACCEDER|.*expresamente para que|.*Versi[oó]n:|¿?\s*Cu[aá]l de las siguientes enferm)", RegexOptions.Compiled | RegexOptions.IgnoreCase, Reloj);
    private static readonly Regex Casillas = new(@"Cu[aá]l de las siguientes enferm", RegexOptions.Compiled | RegexOptions.IgnoreCase, Reloj);

    /// <summary>Una respuesta que empieza con número («2 DÍAS DE FIEBRE») no es pregunta: la pregunta trae ¿ o ?, es una letra A–H o es «n -.».</summary>
    private static bool EsPregunta(string l)
    {
        var m = Pregunta.Match(l);
        if (!m.Success) return false;
        return l.Contains('¿') || l.Contains('?') || m.Groups[3].Success || m.Groups[5].Success || Regex.IsMatch(l, @"^\s*\d{1,2}\s*-\s*\.", RegexOptions.None, Reloj);
    }

    /// <summary>Una pregunta sin su número («¿Acudió usted…?»): en la fuente corrida el número se pierde al traducir.</summary>
    private static bool EsPreguntaSinNumero(string l) => l.TrimStart().StartsWith('¿') && l.Contains('?') && !Casillas.IsMatch(l);

    /// <summary>Las preguntas del PDF con lo que respondió cada persona.</summary>
    public static List<PreguntaDeclarada> Preguntas(IReadOnlyList<LineaPdf> lineas, IReadOnlyList<PersonaDeclarada> personas, string documento)
    {
        var bloques = new List<(string Clave, StringBuilder Texto, List<string> Detalle)>();
        (string Clave, StringBuilder Texto, List<string> Detalle)? cur = null;
        var enDetalle = false;
        var siguiente = 1;   // el número de la próxima pregunta, para la que llega sin él
        foreach (var linea in lineas)
        {
            var l = linea.Texto;
            var conNumero = EsPregunta(l);
            if (conNumero || EsPreguntaSinNumero(l))
            {
                if (cur is { } c0) bloques.Add(c0);
                var m = Pregunta.Match(l);
                string clave, txt;
                if (conNumero)
                {
                    clave = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[3].Success ? m.Groups[3].Value : m.Groups[5].Value;
                    txt = (m.Groups[2].Success ? m.Groups[2].Value : m.Groups[4].Success ? m.Groups[4].Value : m.Groups[6].Value).Trim();
                    if (int.TryParse(clave, out var nro)) siguiente = nro + 1;
                }
                else { clave = (siguiente++).ToString(CultureInfo.InvariantCulture); txt = l.Trim(); }
                var corte = txt.IndexOf("DETALLE:", StringComparison.Ordinal);
                enDetalle = corte >= 0;
                var detalle = new List<string>();
                if (corte >= 0 && txt[(corte + 8)..].Trim() is { Length: > 0 } resto) detalle.Add(resto);
                cur = (clave, new StringBuilder(corte >= 0 ? txt[..corte].Trim() : txt), detalle);
                continue;
            }
            if (cur is not { } c) continue;
            if (Fin.IsMatch(l)) { bloques.Add(c); cur = null; enDetalle = false; continue; }
            var d = l.IndexOf("DETALLE:", StringComparison.Ordinal);
            if (d >= 0)
            {
                if (!enDetalle && l[..d].Trim() is { Length: > 0 } antes) c.Texto.Append(' ').Append(antes);
                enDetalle = true;
                if (l[(d + 8)..].Trim() is { Length: > 0 } despues) c.Detalle.Add(despues);
                continue;
            }
            if (enDetalle) c.Detalle.Add(l); else c.Texto.Append(' ').Append(l);
        }
        if (cur is { } cf) bloques.Add(cf);

        var nombres = personas.Select(p => p.Nombre).ToList();
        var res = new List<PreguntaDeclarada>();
        foreach (var (clave, texto, detalle) in bloques)
        {
            var r = Repartir(detalle, nombres);
            var p = new PreguntaDeclarada { Clave = clave, Texto = Limpia(texto.ToString()), Documento = documento };
            p.Corta = NombreCorto(clave, p.Texto);
            for (var b = 0; b < personas.Count; b++)
                p.Respuestas.Add(r.TryGetValue(b, out var v) ? new RespuestaDeclarada { Clase = Clase(v), Detalle = Clase(v) == ClaseRespuesta.Si ? v : null }
                                                            : new RespuestaDeclarada { Clase = ClaseRespuesta.SinRespuesta });
            if (r.TryGetValue(-1, out var sinDueno) && Clase(sinDueno) == ClaseRespuesta.Si) p.SinDueno = sinDueno;
            res.Add(p);
        }
        return res;
    }

    /// <summary>
    /// Reparte el texto de un «DETALLE:» entre las personas: cada nombre marca dónde empieza lo suyo, aunque venga partido en dos
    /// renglones con la respuesta en medio («JUAN PÉREZ NO / LÓPEZ»). Clave -1 = lo que no es de nadie.
    /// </summary>
    public static Dictionary<int, string> Repartir(IEnumerable<string> detalle, IReadOnlyList<string> nombres)
    {
        var toks = string.Join(" ", detalle).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var nt = toks.Select(Norm).ToArray();
        var nom = nombres.Select(n => n.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Norm).Where(x => x.Length > 0).ToArray()).ToList();
        var dueno = Enumerable.Repeat(-1, toks.Length).ToArray();
        var esNombre = new bool[toks.Length];
        var i = 0;
        while (i < toks.Length)
        {
            (int B, List<int> Pos)? mejor = null;
            for (var b = 0; b < nom.Count; b++)
            {
                var n = nom[b];
                if (n.Length == 0 || nt[i] != n[0]) continue;
                var pos = new List<int> { i };
                var j = i + 1;
                foreach (var tok in n.Skip(1))
                {
                    var k = j;
                    while (k < toks.Length && k <= j + 3 && nt[k] != tok) k++;
                    if (k < toks.Length && k <= j + 3) { pos.Add(k); j = k + 1; }
                }
                if (pos.Count >= Math.Max(2, n.Length - 1) && (mejor == null || pos.Count > mejor.Value.Pos.Count)) mejor = (b, pos);
            }
            if (mejor is { } m)
            {
                foreach (var p in m.Pos) esNombre[p] = true;
                for (var p = m.Pos[0]; p < toks.Length; p++)
                {
                    if (p > m.Pos[^1] && nom.Any(n => n.Length > 1 && nt[p] == n[0] && p + 1 < toks.Length && n.Contains(nt[p + 1]))) break;
                    dueno[p] = m.B;
                }
                i = m.Pos[^1] + 1;
                continue;
            }
            i++;
        }
        var res = new Dictionary<int, List<string>>();
        for (var p = 0; p < toks.Length; p++)
        {
            // El nombre partido en dos renglones deja su resto («…LÓPEZ») dentro de la respuesta: es del nombre, no de ella.
            if (esNombre[p] || (dueno[p] >= 0 && nom[dueno[p]].Contains(nt[p]))) { if (dueno[p] >= 0 && !res.ContainsKey(dueno[p])) res[dueno[p]] = new(); continue; }
            if (!res.TryGetValue(dueno[p], out var lista)) res[dueno[p]] = lista = new();
            lista.Add(toks[p]);
        }
        return res.ToDictionary(kv => kv.Key, kv => string.Join(" ", kv.Value).Trim(' ', '-'));
    }

    private static readonly Regex No = new(@"^(NO|NINGUNA?|N/?A|NO APLICA|NADA|-|0)(\s+(NO|NINGUNA?|N/?A))*$", RegexOptions.Compiled, Reloj);

    public static ClaseRespuesta Clase(string? respuesta)
    {
        if (respuesta == null) return ClaseRespuesta.SinRespuesta;
        var n = string.Join(" ", respuesta.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Norm).Where(x => x.Length > 0));
        if (n.Length == 0) return ClaseRespuesta.EnBlanco;
        return No.IsMatch(n) ? ClaseRespuesta.No : ClaseRespuesta.Si;
    }

    /// <summary>El nombre corto de la pregunta para la pantalla y el modelo.</summary>
    public static string NombreCorto(string clave, string texto)
    {
        var n = Norm(texto);
        if (clave.Length == 1 && char.IsLetter(clave[0]))
        {
            var t = texto.Trim(' ', '¿', '?', '.');
            return t.Length > 44 ? t[..44].TrimEnd(' ', ',') + "…" : t;
        }
        // De la más específica a la más general: «consulta médica… y tratamientos recibidos» no es «En tratamiento».
        if (n.Contains("CONSULTA MEDICA")) return "Consulta médica (últimos 6 meses)";
        if (n.Contains("TIENE CONOCIMIENTO") || n.Contains("SIGUIENTES DETALLADAS")) return "Síntomas de la lista";
        if (n.Contains("ENTIDAD FINANCIADORA") || n.Contains("OBTENIDO COBERTURA")) return "Cobertura de otra entidad";
        if (n.Contains("DISCAPACIDAD")) return "Discapacidad";
        if (n.Contains("HOSPITALIZADO")) return "Hospitalizado";
        if (n.Contains("OPERADO")) return "Operado";
        if (n.Contains("MEDICACION")) return "Medicación";
        if (n.Contains("DIAGNOSTICADO") || n.Contains("ENFERMEDAD ANTERIOR") || n.Contains("PREVIA AL CONTRATO")) return "Enfermedad o síntomas antes del contrato";
        if (n.Contains("TRATAMIENTO")) return "En tratamiento";
        var c = texto.Trim(' ', '¿', '?', '.');
        return c.Length > 44 ? c[..44].TrimEnd(' ', ',') + "…" : c;
    }

    /// <summary>¿Cuál de las personas es el paciente? Por su nombre en Armonix: comparten al menos 3 palabras (o todas, si tiene menos). -1 si no está.</summary>
    public static int IndiceDe(IReadOnlyList<PersonaDeclarada> personas, string? nombrePaciente)
    {
        if (string.IsNullOrWhiteSpace(nombrePaciente)) return -1;
        var pac = Palabras(nombrePaciente);
        var necesarias = Math.Min(3, pac.Count);
        var mejor = (-1, 0);
        for (var i = 0; i < personas.Count; i++)
        {
            var comunes = Palabras(personas[i].Nombre).Intersect(pac).Count();
            if (comunes >= necesarias && comunes > mejor.Item2) mejor = (i, comunes);
        }
        return mejor.Item1;
    }

    private static HashSet<string> Palabras(string s) =>
        s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(Norm).Where(x => x.Length > 1).ToHashSet(StringComparer.Ordinal);

    private static string Limpia(string s) => Regex.Replace(s, @"\s+", " ", RegexOptions.None, Reloj).Trim();

    /// <summary>Mayúsculas, sin tildes y sin la puntuación de los bordes: para comparar nombres y respuestas.</summary>
    public static string Norm(string t)
    {
        var sb = new StringBuilder();
        foreach (var ch in t.ToUpperInvariant().Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
        return sb.ToString().Trim('.', ',', ';', ':', '(', ')', '-', '*', '«', '»', '"', '\'');
    }
}
