using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace app_ocr_ai_models.Services.TipoReembolso;

// =============================================================================
// Paso 4: la IA propia de Nexus, solo para lo que los documentos no decidieron con reglas. Una llamada por sobre.
//   · Recibe el número y la fecha del sobre, el producto del contrato, lo que encontraron las reglas tipo por tipo y los
//     documentos: primero las FACTURAS COMPLETAS; del resto, los trozos que hablan de la atención (epicrisis, ingreso,
//     alta, protocolo, evolución). Con tope de caracteres: lo que no entra se avisa (EvidenciaIa.NoEntraron).
//   · NO recibe lo que el cliente llenó en el App (atención hospitalaria, monto, diagnóstico): eso no decide.
//   · Responde un JSON con categoría, confianza, razón y citas literales del documento.
//   · Solo se le ofrecen los tipos que deciden con IA (TipoReembolsoCategoria.DecideConIa), cada uno con su definición;
//     y decide solo si llega a la confianza mínima de ESE tipo.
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
    /// <summary>Documentos que no entraron (o entraron cortados) en el tope de caracteres.</summary>
    public List<string> NoEntraron { get; set; } = new();
}

/// <summary>Lo que se le manda a la IA y lo que no entró en el tope.</summary>
public sealed record MensajeIa(string Texto, List<string> NoEntraron);

public static class IaTipoReembolso
{
    public const string AgenteCode = "AGENTE_TIPO_REEMBOLSO";
    public const string Ninguna = "NINGUNA";

    /// <summary>El prompt guardado (Mantenedores › Agentes) o el de respaldo, con los tipos permitidos en {TIPOS}.</summary>
    public static string Prompt(string? guardado, IReadOnlyList<ConfiguracionTipoReembolso.TipoEmbudo> permitidos)
    {
        var p = string.IsNullOrWhiteSpace(guardado) ? PromptPorDefecto : guardado!;
        return p.Contains("{TIPOS}", StringComparison.Ordinal) ? p.Replace("{TIPOS}", ListaTipos(permitidos)) : p;
    }

    public static string ListaTipos(IReadOnlyList<ConfiguracionTipoReembolso.TipoEmbudo> permitidos)
    {
        var sb = new StringBuilder();
        foreach (var t in permitidos) sb.AppendLine($"- {t.Codigo}: {t.DefinicionIa ?? t.Nombre}");
        sb.Append($"- {Ninguna}: si con lo que hay no se puede saber, o si es de un tipo que no está en esta lista.");
        return sb.ToString();
    }

    public const string PromptPorDefecto =
@"Eres auditor de reembolsos médicos de una aseguradora de salud en Ecuador. Tu tarea es una sola: decir de qué TIPO es
un sobre de reembolso, leyendo sus datos y el texto OCR de sus documentos.

Tipos posibles (solo estos):
{TIPOS}

Reglas:
- Decide por lo que dicen los documentos (factura y lo que cobra, epicrisis, hoja de ingreso y alta, protocolo operatorio).
- Te pasamos lo que encontraron las reglas en los documentos, tipo por tipo: es una guía; si el documento dice otra cosa,
  manda el documento.
- Una factura de clínica sin fechas de ingreso y alta no basta para decir HOSPITALARIO.
- Una epicrisis de otra fecha (de una internación anterior) no hace hospitalario un control ambulatorio.
- Cada cita debe ser texto LITERAL copiado del documento, de máximo 160 caracteres. Sin citas, la confianza no pasa de 0.5.
- No inventes datos que no están.

Responde SOLO con este JSON, sin texto antes ni después:
{""categoria"":""CODIGO_DEL_TIPO o NINGUNA"",""confianza"":0.0,""razon"":""una o dos frases"",""citas"":[""...""]}";

    private static readonly Regex RxUtil = new(
        @"epicrisis|ingreso|\balta\b|egreso|hospitaliz|internaci|protocolo|quirurg|cirug|habitaci|estancia|evoluci|pernocta|hospital del d|anestesi|emergencia",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    /// <summary>El mensaje para la IA (sin el aviso de lo que no entró).</summary>
    public static string ArmarMensaje(DatosSobreTipo s, ResultadoTipo motor, ConfiguracionTipoReembolso c, int maxCaracteres,
                                      IReadOnlyList<ConfiguracionTipoReembolso.TipoEmbudo>? permitidos = null) =>
        ArmarMensajeConAviso(s, motor, c, maxCaracteres, permitidos).Texto;

    /// <summary>
    /// El mensaje para la IA: el sobre, el producto del contrato, lo que encontraron las reglas tipo por tipo y los
    /// documentos, con las facturas completas primero. Lo que llenó el cliente en el App no va. Lo que no entra en
    /// <paramref name="maxCaracteres"/> queda en NoEntraron.
    /// </summary>
    public static MensajeIa ArmarMensajeConAviso(DatosSobreTipo s, ResultadoTipo motor, ConfiguracionTipoReembolso c, int maxCaracteres,
                                                 IReadOnlyList<ConfiguracionTipoReembolso.TipoEmbudo>? permitidos = null)
    {
        var sb = new StringBuilder();
        var noEntraron = new List<string>();
        sb.AppendLine($"Sobre {s.NumeroSobre}" + (s.FechaSobre is DateTime f ? $", presentado el {f:yyyy-MM-dd}" : "") + ".");
        if (!string.IsNullOrEmpty(s.Producto)) sb.AppendLine($"Producto del contrato: {s.Producto}.");
        if (s.Marcas.Count > 0) sb.AppendLine("Marcas del sobre: " + string.Join(", ", s.Marcas.OrderBy(x => x, StringComparer.Ordinal)) + ".");
        if (motor.Evidencia.Fechas is { } fe && (fe.Ingresos.Count > 0 || fe.Altas.Count > 0))
            sb.AppendLine($"Fechas que encontró el lector automático — ingresos: {string.Join(", ", fe.Ingresos)}; altas: {string.Join(", ", fe.Altas)}.");
        if (motor.Evidencia.Analisis.Count > 0)
        {
            static string Txt(Hallazgo h) => h.Documento == null ? h.Que : $"{h.Que} ({h.Documento})";
            sb.AppendLine("Lo que encontraron las reglas en los documentos, tipo por tipo:");
            foreach (var a in motor.Evidencia.Analisis.Where(a => c.Activo(a.Tipo)))
            {
                var partes = new List<string>();
                var enc = a.Encontrado.Where(h => !h.DelApp).ToList();
                var contra = a.EnContra.Where(h => !h.DelApp).ToList();
                if (enc.Count > 0) partes.Add("encontrado: " + string.Join("; ", enc.Select(Txt)));
                if (a.NoEncontrado.Count > 0) partes.Add("falta: " + string.Join("; ", a.NoEncontrado));
                if (contra.Count > 0) partes.Add("en contra: " + string.Join("; ", contra.Select(Txt)));
                sb.AppendLine($"- {c.NombreCategoria.GetValueOrDefault(a.Tipo, a.Tipo)}: {ResultadoAnalisis.Nombre(a.Resultado)}."
                              + (partes.Count > 0 ? " " + string.Join(". ", partes) + "." : ""));
            }
        }
        // A la IA solo va lo de los documentos: el motivo se vuelve a sacar sin el análisis del cliente.
        var porQue = motor.Evidencia.Analisis.Count > 0 ? AnalisisPorTipo.Elegir(motor.Evidencia.Analisis, c).Motivo : motor.Explicacion;
        sb.AppendLine($"Por qué no decidieron las reglas: {porQue}");
        if (permitidos != null)
            sb.AppendLine("Responde solo con uno de estos tipos (el código) o NINGUNA:").AppendLine(ListaTipos(permitidos));
        sb.AppendLine();
        sb.AppendLine("Documentos. Primero las facturas, completas; del resto, las partes que hablan de la atención:");

        var resto = Math.Max(2000, maxCaracteres);
        var facturas = motor.Evidencia.Documentos.Where(d => d.EsFactura).Select(d => d.Nombre).ToHashSet(StringComparer.Ordinal);
        var conTexto = s.Documentos.Where(d => !string.IsNullOrWhiteSpace(d.Texto)).ToList();
        if (conTexto.Count == 0) sb.AppendLine("(ningún documento tiene texto)");

        foreach (var d in conTexto.Where(d => facturas.Contains(d.Nombre)).OrderBy(d => d.Nombre, StringComparer.Ordinal))
        {
            if (resto <= 200) { noEntraron.Add($"la factura «{d.Nombre}» no entró"); continue; }
            var t = d.Texto.Trim();
            if (t.Length > resto) { t = t[..resto] + " […]"; noEntraron.Add($"la factura «{d.Nombre}» entró cortada"); }
            sb.AppendLine($"=== {d.Nombre} (factura) ===");
            sb.AppendLine(t);
            resto -= t.Length;
        }

        var otros = conTexto.Where(d => !facturas.Contains(d.Nombre))
                            .Select(d => (d.Nombre, Texto: Recortar(d.Texto), Util: RxUtil.Matches(d.Texto).Count))
                            .OrderByDescending(d => d.Util).ThenBy(d => d.Nombre, StringComparer.Ordinal).ToList();
        var porDoc = otros.Count == 0 ? 0 : Math.Max(1500, resto / otros.Count);
        foreach (var d in otros)
        {
            if (resto <= 200) { noEntraron.Add($"«{d.Nombre}» no entró"); continue; }
            var tope = Math.Min(porDoc, resto);
            var t = d.Texto;
            if (t.Length > tope) { t = t[..tope] + " […]"; noEntraron.Add($"«{d.Nombre}» entró cortado"); }
            sb.AppendLine($"=== {d.Nombre} ===");
            sb.AppendLine(t);
            resto -= t.Length;
        }
        if (noEntraron.Count > 0) sb.AppendLine($"[Por el tope de caracteres: {string.Join("; ", noEntraron)}.]");
        return new MensajeIa(sb.ToString(), noEntraron);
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
    public static EvidenciaIa? Interpretar(string? respuesta, IReadOnlyList<ConfiguracionTipoReembolso.TipoEmbudo>? permitidos = null)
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
            // Acepta el código o el nombre de un tipo permitido; cualquier otra cosa es NINGUNA.
            var validos = permitidos?.ToList() ?? new List<ConfiguracionTipoReembolso.TipoEmbudo>();
            var hallado = validos.FirstOrDefault(t => t.Codigo == cat)
                          ?? validos.FirstOrDefault(t => string.Equals(MotorTipoReembolso.Normalizar(t.Nombre), MotorTipoReembolso.Normalizar(cat), StringComparison.Ordinal));
            cat = hallado?.Codigo ?? (permitidos == null && cat is MotorTipoReembolso.Ambulatorio or MotorTipoReembolso.Hospitalario
                                          or MotorTipoReembolso.HospitalDia or MotorTipoReembolso.HH or MotorTipoReembolso.Mixto ? cat : Ninguna);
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
