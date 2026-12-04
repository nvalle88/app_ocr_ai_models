using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace app_ocr_ai_models.Services.TipoReembolso;

// =============================================================================
// Paso 4 del embudo: la IA propia de Nexus, solo para lo que las reglas y las fechas del OCR no decidieron.
//   · Recibe los datos del sobre, lo que ya vio el motor y los trozos del OCR que hablan de la atención
//     (epicrisis, ingreso, alta, protocolo, evolución), con tope de caracteres.
//   · Responde un JSON con categoría, confianza, razón y citas literales del documento.
//   · Onco no se le ofrece: lo decide el paso 0 (producto + diagnóstico), no la lectura de un documento.
//   · Las citas se comprueban contra el texto: la que no está, se descarta; sin ninguna verdadera la confianza
//     baja a 0,5. Si la confianza no llega al mínimo (IA_CONFIANZA_MINIMA), NO decide: queda para revisión con la
//     sugerencia a la vista.
// El prompt vive en dbo.Agent.SystemPrompt (AGENTE_TIPO_REEMBOLSO, Mantenedores › Agentes); el de aquí es el de
// respaldo mientras esa fila no exista o no tenga prompt.
// =============================================================================

public sealed class EvidenciaIa
{
    /// <summary>Lo que propuso la IA (puede ser NINGUNA).</summary>
    public string? Categoria { get; set; }
    public decimal Confianza { get; set; }
    public string? Razon { get; set; }
    public List<string> Citas { get; set; } = new();
    /// <summary>Si alcanzó la confianza mínima y decidió.</summary>
    public bool Decidio { get; set; }
    public string? Error { get; set; }
}

public static class IaTipoReembolso
{
    public const string AgenteCode = "AGENTE_TIPO_REEMBOLSO";
    public const string Ninguna = "NINGUNA";

    /// <summary>Lo que se le puede responder. Onco queda fuera a propósito.</summary>
    public static readonly string[] Opciones =
        { MotorTipoReembolso.Ambulatorio, MotorTipoReembolso.Hospitalario, MotorTipoReembolso.HospitalDia, MotorTipoReembolso.HH, MotorTipoReembolso.Mixto };

    public const string PromptPorDefecto =
@"Eres auditor de reembolsos médicos de una aseguradora de salud en Ecuador. Tu tarea es una sola: decir de qué TIPO es
un sobre de reembolso, leyendo sus datos y el texto OCR de sus documentos.

Tipos posibles:
- AMBULATORIO: consultas, exámenes, imágenes, medicinas, terapias o procedimientos menores SIN ingreso a un hospital o clínica.
- HOSPITALARIO: hubo internación y el paciente pasó al menos una noche (ingreso y alta en días distintos). Incluye partos y cesáreas.
- HOSPITAL_DIA: ingreso y alta el MISMO día en un hospital o clínica, por una cirugía o procedimiento (sin pernoctar).
- HH: hospital del día de la lista HH (catarata, tabique o cornetes, pólipo o hiperplasia endometrial, aborto). Úsalo solo
  si es hospital del día Y el mensaje dice que el diagnóstico está en la lista HH.
- MIXTO: el sobre junta gastos de una internación u hospital del día con gastos ambulatorios que NO tienen que ver con ella.
- NINGUNA: si con lo que hay no se puede saber.

Reglas:
- Decide por lo que dicen los documentos (epicrisis, hoja de ingreso y alta, protocolo operatorio, factura del hospital
  con días de habitación), no por el monto solo.
- Una factura de clínica sin fechas de ingreso y alta no basta para decir HOSPITALARIO.
- Cada cita debe ser texto LITERAL copiado del documento, de máximo 160 caracteres. Sin citas, la confianza no pasa de 0.5.
- No inventes datos que no están.

Responde SOLO con este JSON, sin texto antes ni después:
{""categoria"":""AMBULATORIO|HOSPITALARIO|HOSPITAL_DIA|HH|MIXTO|NINGUNA"",""confianza"":0.0,""razon"":""una o dos frases"",""citas"":[""...""]}";

    private static readonly Regex RxUtil = new(
        @"epicrisis|ingreso|\balta\b|egreso|hospitaliz|internaci|protocolo|quirurg|cirug|habitaci|estancia|evoluci|pernocta|hospital del d|anestesi|emergencia",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    /// <summary>El mensaje para la IA: datos del sobre, lo que ya vio el motor y el OCR recortado a lo que sirve.</summary>
    public static string ArmarMensaje(DatosSobreTipo s, ResultadoTipo motor, ConfiguracionTipoReembolso c, int maxCaracteres)
    {
        var es = CultureInfo.GetCultureInfo("es-EC");
        var sb = new StringBuilder();
        sb.AppendLine($"Sobre {s.NumeroSobre}" + (s.FechaSobre is DateTime f ? $", presentado el {f:yyyy-MM-dd}" : "") + ".");
        sb.AppendLine($"Valor presentado: {s.Valor.ToString("N2", es)} USD.");
        sb.AppendLine("Lo que marcó el cliente: " + (s.Categorias.Count == 0 ? "nada" : string.Join(", ", s.Categorias.OrderBy(x => x, StringComparer.Ordinal))) + ".");
        sb.AppendLine("Diagnósticos: " + (s.Diagnosticos.Count == 0 ? "ninguno" : string.Join(", ", s.Diagnosticos.OrderBy(x => x, StringComparer.Ordinal))) + ".");
        var hh = s.Diagnosticos.Where(c.DxHH.Contains).OrderBy(x => x, StringComparer.Ordinal).ToList();
        sb.AppendLine(hh.Count > 0 ? $"Diagnóstico en la lista HH: sí ({string.Join(", ", hh)})." : "Diagnóstico en la lista HH: no.");
        if (s.Marcas.Count > 0) sb.AppendLine("Marcas del sobre: " + string.Join(", ", s.Marcas.OrderBy(x => x, StringComparer.Ordinal)) + ".");
        if (motor.Evidencia.Fechas is { } fe && (fe.Ingresos.Count > 0 || fe.Altas.Count > 0))
            sb.AppendLine($"Fechas que encontró el lector automático — ingresos: {string.Join(", ", fe.Ingresos)}; altas: {string.Join(", ", fe.Altas)}.");
        sb.AppendLine($"Por qué no decidieron las reglas: {motor.Explicacion}");
        sb.AppendLine();
        sb.AppendLine("Texto OCR de los documentos (recortado a las partes que hablan de la atención):");

        var resto = Math.Max(2000, maxCaracteres);
        var docs = s.Documentos.Where(d => !string.IsNullOrWhiteSpace(d.Texto))
                    .Select(d => (d.Nombre, Texto: Recortar(d.Texto), Util: RxUtil.Matches(d.Texto).Count))
                    .OrderByDescending(d => d.Util).ThenBy(d => d.Nombre, StringComparer.Ordinal).ToList();
        if (docs.Count == 0) sb.AppendLine("(ningún documento tiene texto)");
        var porDoc = docs.Count == 0 ? 0 : Math.Max(1500, resto / docs.Count);
        var puestos = 0;
        foreach (var d in docs)
        {
            if (resto <= 200) { sb.AppendLine($"[faltan {docs.Count - puestos} documento(s) que no entran]"); break; }
            var tope = Math.Min(porDoc, resto);
            var t = d.Texto.Length <= tope ? d.Texto : d.Texto[..tope] + " […]";
            sb.AppendLine($"=== {d.Nombre} ===");
            sb.AppendLine(t);
            resto -= t.Length;
            puestos++;
        }
        return sb.ToString();
    }

    /// <summary>Del texto, la cabecera y los renglones que hablan de ingreso, alta o cirugía (con uno antes y dos después).</summary>
    public static string Recortar(string texto)
    {
        var lineas = texto.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var tomar = new SortedSet<int>(Enumerable.Range(0, Math.Min(12, lineas.Length)));
        for (var i = 0; i < lineas.Length; i++)
            if (RxUtil.IsMatch(lineas[i]))
                for (var k = Math.Max(0, i - 1); k <= Math.Min(lineas.Length - 1, i + 2); k++) tomar.Add(k);
        if (tomar.Count >= lineas.Length) return string.Join("\n", lineas);
        var sb = new StringBuilder(); var prev = -1;
        foreach (var k in tomar) { if (prev >= 0 && k != prev + 1) sb.AppendLine("…"); sb.AppendLine(lineas[k]); prev = k; }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Lee la respuesta. Tolera texto alrededor del JSON y bloques ```json. Null si no hay JSON válido.</summary>
    public static EvidenciaIa? Interpretar(string? respuesta)
    {
        if (string.IsNullOrWhiteSpace(respuesta)) return null;
        var a = respuesta.IndexOf('{'); var b = respuesta.LastIndexOf('}');
        if (a < 0 || b <= a) return null;
        try
        {
            using var doc = JsonDocument.Parse(respuesta[a..(b + 1)]);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            var cat = r.TryGetProperty("categoria", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString()?.Trim().ToUpperInvariant() : null;
            if (cat is "HOSPITAL DEL DIA" or "HOSPITAL_DEL_DIA" or "HOSPITAL DEL DÍA") cat = MotorTipoReembolso.HospitalDia;
            if (cat is null || !(Opciones.Contains(cat) || cat == Ninguna)) cat = Ninguna;
            decimal conf = 0;
            if (r.TryGetProperty("confianza", out var cf))
                conf = cf.ValueKind == JsonValueKind.Number ? cf.GetDecimal()
                     : cf.ValueKind == JsonValueKind.String && decimal.TryParse(cf.GetString()?.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var x) ? x : 0;
            if (conf > 1) conf /= 100m;
            var ev = new EvidenciaIa
            {
                Categoria = cat, Confianza = Math.Round(Math.Clamp(conf, 0m, 1m), 3),
                Razon = r.TryGetProperty("razon", out var rz) && rz.ValueKind == JsonValueKind.String ? Cortar(rz.GetString(), 400) : null,
            };
            if (r.TryGetProperty("citas", out var ci) && ci.ValueKind == JsonValueKind.Array)
                foreach (var q in ci.EnumerateArray().Take(5))
                    if (q.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(q.GetString())) ev.Citas.Add(Cortar(q.GetString()!.Trim(), 200)!);
            return ev;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Una cita vale solo si aparece en el texto (comparando normalizado). Las que no se copiaron del documento se
    /// descartan, y sin ninguna cita verdadera la confianza queda en 0,5 como máximo: no se decide por algo inventado.
    /// </summary>
    public static void VerificarCitas(EvidenciaIa ev, DatosSobreTipo s)
    {
        static string Compacto(string x) => Regex.Replace(x, @"\s+", " ").Trim();
        var todo = Compacto(string.Join("\n", s.Documentos.Select(d => MotorTipoReembolso.Normalizar(d.Texto))));
        ev.Citas = ev.Citas.Where(c =>
        {
            var n = Compacto(MotorTipoReembolso.Normalizar(c.Replace("[…]", "").Replace("…", "")));
            return n.Length >= 8 && todo.Contains(n, StringComparison.Ordinal);
        }).ToList();
        if (ev.Citas.Count == 0) ev.Confianza = Math.Min(ev.Confianza, 0.5m);
    }

    private static string? Cortar(string? s, int n) => s is null ? null : s.Length <= n ? s : s[..n];
}
