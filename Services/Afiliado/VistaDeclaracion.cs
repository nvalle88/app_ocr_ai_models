using System.Globalization;
using System.Text;

namespace app_ocr_ai_models.Services.Afiliado;

// =============================================================================
// La declaración de salud como se muestra y como la recibe el modelo, venga de las tablas (formulario digital, desde jul-2025)
// o del PDF del ticket de visación (formulario viejo). Se muestra por PERSONA, como Contratos: una tarjeta cada una, el paciente
// primero, con sus «sí» y el resto de sus respuestas dichas (nunca se esconde a nadie: una declaración llegó a tener 10).
// Medido el 23-oct-2026 en 300 tickets: casi todo es «no» (solo el 20 % y el 3 % de las respuestas son «sí»), y «en blanco»
// (23–27 %) no es «no»: se dice aparte.
// =============================================================================

public sealed class CeldaVista
{
    public ClaseRespuesta Clase { get; set; }
    public string? Detalle { get; set; }
}

public sealed class FilaVista
{
    /// <summary>«1»…«6» o «A»…«H» del formulario viejo (null en las tablas). Las A–H son los síntomas de la lista.</summary>
    public string? Clave { get; set; }
    public bool EsSintomaDeLaLista => Clave is { Length: 1 } c && c[0] is >= 'A' and <= 'H';
    public string Corta { get; set; } = "";
    public string Texto { get; set; } = "";
    /// <summary>Una por persona, en el orden de <see cref="VistaDeclaracion.Personas"/>.</summary>
    public List<CeldaVista> Celdas { get; set; } = new();
    /// <summary>Texto de la pregunta que no se pudo atribuir a nadie.</summary>
    public string? SinDueno { get; set; }
}

public sealed class PersonaVista
{
    /// <summary>El nombre como se lee («Luis Alberto Mora Vega»); null si no se sabe.</summary>
    public string? Nombre { get; set; }
    /// <summary>«Titular», «Cónyuge», «Hijo»…</summary>
    public string Parentesco { get; set; } = "Beneficiario";
    public bool EsPaciente { get; set; }
    /// <summary>El número de persona en Armonix (solo de las tablas): para su visación.</summary>
    public int? Persona { get; set; }

    public string Iniciales
    {
        get
        {
            var p = (Nombre ?? Parentesco).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return p.Length == 0 ? "?" : p.Length == 1 ? p[0][..1].ToUpperInvariant() : $"{char.ToUpperInvariant(p[0][0])}{char.ToUpperInvariant(p[Math.Min(2, p.Length - 1)][0])}";
        }
    }
}

public sealed class VistaDeclaracion
{
    /// <summary>tablas | pdf.</summary>
    public string Fuente { get; set; } = "tablas";
    public DateTime? Fecha { get; set; }
    public string? Tipo { get; set; }
    /// <summary>Todas las personas de la declaración, el paciente primero.</summary>
    public List<PersonaVista> Personas { get; set; } = new();
    public List<FilaVista> Filas { get; set; } = new();
    public bool PacienteEncontrado { get; set; }
    /// <summary>El PDF trae la lista de enfermedades con casillas, que no se lee: está en el documento.</summary>
    public bool TieneListaDeCasillas { get; set; }

    /// <summary>Lo que respondió la persona <paramref name="i"/> a cada pregunta, con la pregunta.</summary>
    public IEnumerable<(FilaVista Fila, CeldaVista Celda)> RespuestasDe(int i) => Filas.Select(f => (f, f.Celdas[i]));
    public List<FilaVista> ConClase(int i, ClaseRespuesta c) => Filas.Where(f => f.Celdas[i].Clase == c).ToList();
    public int SiDe(int i) => Filas.Count(f => f.Celdas[i].Clase == ClaseRespuesta.Si);
    /// <summary>En cuántas preguntas dijo «sí» el paciente (0 si no está).</summary>
    public int PacienteSi => PacienteEncontrado ? SiDe(0) : 0;
    public bool AlguienDeclaro => Filas.Any(f => f.SinDueno != null || f.Celdas.Any(c => c.Clase == ClaseRespuesta.Si));
    /// <summary>
    /// El paciente no escribió nada: ni un «sí» ni un «no», todo el detalle en blanco. No es lo mismo que «no declaró nada»: si
    /// marcó Sí o No en las casillas no se lee del PDF, está en el documento.
    /// </summary>
    public bool PacienteEnBlanco => PacienteEncontrado && Filas.Count > 0
        && Filas.All(f => f.Celdas[0].Clase is ClaseRespuesta.EnBlanco or ClaseRespuesta.SinRespuesta);
    /// <summary>Lo que dice la declaración del paciente, en una frase corta («declaró en 2 preguntas: …», «detalle en blanco»).</summary>
    public string ResumenPaciente => !PacienteEncontrado ? "el paciente no está en esta declaración"
        : PacienteSi > 0 ? $"declaró en {PacienteSi} pregunta{(PacienteSi == 1 ? "" : "s")}: {Nombrar(ConClase(0, ClaseRespuesta.Si))}"
        : PacienteEnBlanco ? "dejó el detalle en blanco en todas las preguntas"
        : "no declaró nada";
    /// <summary>Los que declararon algo, sin el paciente.</summary>
    public List<PersonaVista> OtrosQueDeclararon => Personas.Where((p, i) => !p.EsPaciente && SiDe(i) > 0).ToList();

    /// <summary>En qué orden van las tarjetas: el paciente, los que declararon algo y los demás (cada grupo en el orden de la declaración).</summary>
    public IEnumerable<int> OrdenTarjetas => Enumerable.Range(0, Personas.Count)
        .OrderBy(i => Personas[i].EsPaciente ? 0 : SiDe(i) > 0 ? 1 : 2).ThenBy(i => i);

    /// <summary>
    /// Las preguntas nombradas para una frase («en tratamiento, operado y los 8 síntomas de la lista»): los síntomas A–H van
    /// juntos, que uno por uno alargan la frase sin decir más.
    /// </summary>
    public static string Nombrar(IEnumerable<FilaVista> filas)
    {
        var l = filas.ToList();
        var sintomas = l.Count(f => f.EsSintomaDeLaLista);
        // La pregunta 2 del formulario médico es el encabezado de esos síntomas: va con ellos.
        var partes = l.Where(f => !f.EsSintomaDeLaLista && !(sintomas > 0 && f.Corta == "Síntomas de la lista")).Select(f => f.Corta.ToLowerInvariant()).ToList();
        if (sintomas > 0) partes.Add(sintomas == 1 ? "1 síntoma de la lista" : $"los {sintomas} síntomas de la lista");
        return partes.Count <= 1 ? string.Join("", partes) : string.Join(", ", partes.Take(partes.Count - 1)) + " y " + partes[^1];
    }

    /// <summary>Cómo se dice una respuesta que no es «sí».</summary>
    public static string NombreClase(ClaseRespuesta c) => c switch
    {
        ClaseRespuesta.No => "no", ClaseRespuesta.EnBlanco => "en blanco", ClaseRespuesta.Si => "sí", _ => "no se pudo leer"
    };

    // ── Desde las tablas ─────────────────────────────────────────────────────

    /// <summary>Las preguntas del formulario digital, en su orden (SINTOMA solo si alguien la respondió).</summary>
    private static readonly string[] PreguntasTablas = { "PREEXISTENCIA", "EXAMEN_CLINICO_IMAGEN", "ENFERMEDAD", "DISCAPACIDAD", "MEDICACION", "SINTOMA" };

    /// <summary><paramref name="nombres"/>: los beneficiarios del contrato en Armonix por número de persona (las tablas no traen nombres).</summary>
    public static VistaDeclaracion DesdeTablas(FormularioDeclaracion f, int? paciente, IReadOnlyDictionary<int, string>? nombres = null)
    {
        var personas = f.Beneficiarios.OrderBy(b => b.Persona == paciente ? 0 : 1).ToList();
        var v = new VistaDeclaracion
        {
            Fuente = "tablas", Fecha = f.Fecha, Tipo = DeclaracionSaludService.NombreTipo(f.Tipo),
            PacienteEncontrado = personas.Count > 0 && personas[0].Persona == paciente,
            Personas = personas.Select(b => new PersonaVista
            {
                Nombre = nombres != null && nombres.TryGetValue(b.Persona, out var n) ? NombrePersona(n) : null,
                Parentesco = Parentesco(b.Parentesco), EsPaciente = b.Persona == paciente, Persona = b.Persona,
            }).ToList(),
        };
        foreach (var codigo in PreguntasTablas)
        {
            if (codigo == "SINTOMA" && !personas.Any(b => b.Items.Any(i => Igual(i.Pregunta, codigo)))) continue;
            var fila = new FilaVista { Corta = DeclaracionSaludService.NombrePregunta(codigo), Texto = DeclaracionSaludService.NombrePregunta(codigo) };
            foreach (var b in personas)
            {
                var items = b.Items.Where(i => Igual(i.Pregunta, codigo)).ToList();
                fila.Celdas.Add(items.Count == 0 ? new CeldaVista { Clase = ClaseRespuesta.No }
                    : new CeldaVista { Clase = ClaseRespuesta.Si, Detalle = string.Join(" · ", items.Select(i => DeclaracionSaludService.TextoItem(i) + (i.Observaciones != null ? $" («{i.Observaciones}»)" : ""))) });
            }
            v.Filas.Add(fila);
        }
        return v;
    }

    // ── Desde el PDF del ticket ──────────────────────────────────────────────

    public static VistaDeclaracion DesdePdf(DeclaracionPdf d, DateTime fecha, string? nombrePaciente)
    {
        var idx = LectorDeclaracionPdf.IndiceDe(d.Personas, nombrePaciente);
        var orden = Enumerable.Range(0, d.Personas.Count).OrderBy(i => i == idx ? 0 : 1).ToList();
        var v = new VistaDeclaracion
        {
            Fuente = "pdf", Fecha = fecha, PacienteEncontrado = idx >= 0, TieneListaDeCasillas = d.TieneListaDeCasillas,
            Personas = orden.Select(i => new PersonaVista
            {
                Nombre = NombrePersona(d.Personas[i].Nombre), Parentesco = Parentesco(d.Personas[i].Parentesco), EsPaciente = i == idx,
            }).ToList(),
        };
        foreach (var p in d.Preguntas)
            v.Filas.Add(new FilaVista
            {
                Clave = p.Clave, Corta = p.Corta, Texto = p.Texto, SinDueno = p.SinDueno,
                Celdas = orden.Select(i => i < p.Respuestas.Count ? new CeldaVista { Clase = p.Respuestas[i].Clase, Detalle = p.Respuestas[i].Detalle }
                                                                  : new CeldaVista { Clase = ClaseRespuesta.SinRespuesta }).ToList(),
            });
        return v;
    }

    // ── Para el modelo ───────────────────────────────────────────────────────

    /// <summary>Lo que respondió el paciente, pregunta por pregunta, y lo que declararon los demás del contrato.</summary>
    public string TextoParaModelo()
    {
        var sb = new StringBuilder();
        if (!PacienteEncontrado)
            sb.AppendLine("- El paciente NO aparece en esta declaración (pudo incluirse después): no afirmes qué declaró.");
        else
        {
            var si = ConClase(0, ClaseRespuesta.Si);
            if (si.Count == 0 && PacienteEnBlanco)
                sb.AppendLine("- El paciente dejó el detalle en blanco en todas las preguntas: no afirmes que no declaró nada (si marcó Sí o No en las casillas, está en el documento).");
            else if (si.Count == 0) sb.AppendLine("- El paciente no declaró nada: no respondió «sí» a ninguna pregunta.");
            else
            {
                sb.AppendLine("- Lo que DECLARÓ el paciente:");
                foreach (var f in si) sb.AppendLine($"  · {f.Corta}: «{f.Celdas[0].Detalle}»");
            }
            var no = ConClase(0, ClaseRespuesta.No);
            var blanco = ConClase(0, ClaseRespuesta.EnBlanco);
            var sinLeer = ConClase(0, ClaseRespuesta.SinRespuesta);
            if (no.Count > 0) sb.AppendLine($"- Respondió «no» a: {Nombrar(no)}.");
            if (blanco.Count > 0) sb.AppendLine($"- Dejó en blanco: {Nombrar(blanco)} (en blanco no es «no»).");
            if (sinLeer.Count > 0) sb.AppendLine($"- No se pudo leer su respuesta a: {Nombrar(sinLeer)} (está en el documento)."); 
        }
        var otros = new List<string>();
        for (var c = PacienteEncontrado ? 1 : 0; c < Personas.Count; c++)
            foreach (var f in ConClase(c, ClaseRespuesta.Si))
                otros.Add($"{Personas[c].Parentesco}{(Personas[c].Nombre != null ? $" ({Personas[c].Nombre})" : "")} — {f.Corta}: «{f.Celdas[c].Detalle}»");
        if (otros.Count > 0) sb.AppendLine("- Lo que declararon los demás del contrato: " + string.Join("; ", otros) + ".");
        foreach (var f in Filas.Where(f => f.SinDueno != null))
            sb.AppendLine($"- {f.Corta}: hay una respuesta que no se pudo atribuir a nadie: «{f.SinDueno}».");
        if (TieneListaDeCasillas)
            sb.AppendLine("- La declaración trae una lista de enfermedades con casillas que no se lee del PDF: si la condición del caso pudo estar marcada ahí, pregúntale al auditor antes de afirmar que no se declaró.");
        return sb.ToString().TrimEnd();
    }

    private static readonly CultureInfo Es = CultureInfo.GetCultureInfo("es-EC");

    private static bool Igual(string? a, string b) => string.Equals((a ?? "").Trim(), b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// «ANA LUCÍA DE LA TORRE» → «Ana Lucía de la Torre». Para personas, todas las palabras van con mayúscula inicial (el formato
    /// de Contratos deja en mayúsculas las de tres letras, como siglas: «ANA», «PAZ»). Lo ya escrito a mano queda como viene.
    /// </summary>
    public static string? NombrePersona(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (s.Any(char.IsLower)) return s;
        var palabras = Es.TextInfo.ToTitleCase(s.ToLower(Es)).Split(' ');
        for (var i = 1; i < palabras.Length; i++)
            if (palabras[i] is "De" or "Del" or "La" or "Las" or "Los" or "Y" or "E") palabras[i] = palabras[i].ToLower(Es);
        return string.Join(' ', palabras);
    }

    /// <summary>«CONYUGE» → «Cónyuge», «HIJO» → «Hijo».</summary>
    public static string Parentesco(string? p)
    {
        var n = LectorDeclaracionPdf.Norm(p ?? "");
        return n switch
        {
            "" => "Beneficiario",
            "CONYUGE" => "Cónyuge",
            "TIO" => "Tío",
            "TIA" => "Tía",
            _ => Es.TextInfo.ToTitleCase(n.ToLower(Es))
        };
    }
}
