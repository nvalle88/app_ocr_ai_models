using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace app_ocr_ai_models.Services.TipoReembolso;

// =============================================================================
// Motor del embudo de TIPO DE REEMBOLSO. Puro: no lee bases ni llama a nadie, así se prueba con datos fijos.
// Es el mismo embudo medido en _scratch/tipos-reembolso/embudo6.py (aprende en sep-oct, prueba en 1-15 nov 2026):
//   0  Onco            producto Onco (OncoCare) + diagnóstico de cáncer
//   1  Ambulatorio     fuera de la zona hospitalaria: sin «Atención hospitalaria» ≥ MONTO_ATE_HOS y monto ≤ MONTO_ZONA
//                      (rescate: con diagnóstico de parto es Hospitalario)
//   1b Monto alto      más de MONTO_ALTO → Hospitalario
//   2  Señales         reglas de la tabla (datos del sobre + texto OCR); decide si todas las que se cumplen votan lo mismo
//   3  Fechas del OCR  ingreso y alta en días distintos, eventos clínicos en días seguidos o días de estancia → Hospitalario;
//                      ingreso y alta el mismo día → HH (diagnóstico de la lista HH) o Hospital del día
//   5  Revisión        lo demás no lo decide el motor (la IA, paso 4, se agrega después)
// Cada tipo dice hasta dónde llega (TipoReembolsoCategoria): una regla o una frase que lee el documento vota por un tipo
// solo si ese tipo decide con documentos; una regla aprendida, solo si acertó lo que pide su tipo; y las listas por tipo
// (diagnósticos, productos, frases que deciden solas) votan como una regla más. Sin tipos cargados (pruebas), todo vale.
// Las señales se escriben igual que en Python («dx Z38», «texto «epicrisis»», «monto < 500») para que las reglas medidas
// allá sirvan tal cual aquí, y para que el mantenedor las lea como frases.
// =============================================================================

/// <summary>Lo que se sabe del sobre al evaluarlo.</summary>
public sealed class DatosSobreTipo
{
    public string NumeroSobre { get; set; } = "";
    public DateTime? FechaSobre { get; set; }
    public decimal Valor { get; set; }
    /// <summary>Lo que marcó el cliente, ya en código: CON_MED, MED, LAB_CLI, TER, PRO, ATE_HOS, LAB_IMA, BEN_ADI.</summary>
    public HashSet<string> Categorias { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Diagnósticos a 3 caracteres (Z38, H25…).</summary>
    public HashSet<string> Diagnosticos { get; set; } = new(StringComparer.Ordinal);
    public string? Producto { get; set; }
    public HashSet<string> Marcas { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Texto OCR de cada documento (nombre, texto).</summary>
    public List<(string Nombre, string Texto)> Documentos { get; set; } = new();
}

/// <summary>Parámetros, listas y reglas vigentes (lo que editan los mantenedores).</summary>
public sealed class ConfiguracionTipoReembolso
{
    public int VersionReglas { get; set; } = 1;
    public decimal MontoAteHos { get; set; } = 500m;
    public decimal MontoZona { get; set; } = 3000m;
    public decimal MontoAlto { get; set; } = 10000m;
    public decimal PrecisionMinima { get; set; } = 0.80m;
    public int FechasMaxDias { get; set; } = 30;
    /// <summary>Paso 4: la IA decide solo desde esta confianza.</summary>
    public decimal IaConfianzaMinima { get; set; } = 0.75m;
    /// <summary>Paso 4: tope de caracteres del OCR que se le mandan.</summary>
    public int IaMaxCaracteres { get; set; } = 30000;
    public HashSet<string> DxHH { get; set; } = new(StringComparer.Ordinal);
    public HashSet<string> DxParto { get; set; } = new(StringComparer.Ordinal);
    public List<string> DxCancerPrefijos { get; set; } = new();
    public HashSet<string> ProductosOnco { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Etiqueta → expresión sobre el texto normalizado (minúsculas, sin tildes).</summary>
    public List<(string Etiqueta, Regex Rx)> Frases { get; set; } = new();
    public List<ReglaSenal> Reglas { get; set; } = new();
    public Dictionary<string, string> NombreCategoria { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Hasta dónde llega cada tipo activo. Vacío = todo permitido con los umbrales generales (pruebas).</summary>
    public Dictionary<string, TipoEmbudo> Tipos { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Valores de las listas por tipo que deciden solos (DX, PRODUCTO, FRASE con «decide»).</summary>
    public List<VotoLista> Votos { get; set; } = new();

    public sealed record ReglaSenal(int Id, string Senal, string[] Partes, string Categoria, decimal? PrecisionMinima, decimal? Precision);
    public sealed record TipoEmbudo(string Codigo, string Nombre, bool Documentos, bool Ia, decimal IaConfianzaMinima, decimal PrecisionMinima, string? DefinicionIa);
    public sealed record VotoLista(int Id, string Lista, string Valor, string Etiqueta, string Categoria);

    /// <summary>El embudo del tipo, o null si el tipo no está activo.</summary>
    public TipoEmbudo? Tipo(string? codigo) =>
        codigo is null ? null
        : Tipos.Count == 0 ? (NombreCategoria.Count == 0 || NombreCategoria.ContainsKey(codigo)
                                ? new TipoEmbudo(codigo, NombreCategoria.GetValueOrDefault(codigo, codigo), true, true, IaConfianzaMinima, PrecisionMinima, null) : null)
        : Tipos.GetValueOrDefault(codigo);

    public bool Activo(string codigo) => Tipo(codigo) != null;
    public bool ConDocumentos(string codigo) => Tipo(codigo)?.Documentos == true;
}

public sealed class ResultadoTipo
{
    /// <summary>Código de categoría; null = a revisión.</summary>
    public string? Categoria { get; set; }
    public string Paso { get; set; } = "";
    public string Explicacion { get; set; } = "";
    public EvidenciaTipo Evidencia { get; set; } = new();
}

public sealed class EvidenciaTipo
{
    public decimal Valor { get; set; }
    public List<string> Categorias { get; set; } = new();
    public List<string> Diagnosticos { get; set; } = new();
    public string? Producto { get; set; }
    public int DocumentosConTexto { get; set; }
    /// <summary>Reglas del paso 2 que se cumplieron: (id, señal, categoría, precisión).</summary>
    public List<ReglaCumplida> Reglas { get; set; } = new();
    public FechasOcr? Fechas { get; set; }
    public List<string> Senales { get; set; } = new();
    /// <summary>Lo que dijo la IA (paso 4), si se le preguntó.</summary>
    public EvidenciaIa? Ia { get; set; }

    public sealed record ReglaCumplida(int Id, string Senal, string Categoria, decimal? Precision);
}

/// <summary>Lo que dicen las fechas del OCR sobre si el paciente pasó la noche.</summary>
public sealed class FechasOcr
{
    /// <summary>Días desde la primera fecha de ingreso a la última de alta (null si no hay ambas).</summary>
    public int? IngresoAlta { get; set; }
    /// <summary>Tramo más largo de días seguidos con eventos clínicos (evolución, kardex, aplicación…).</summary>
    public int? EventosSeguidos { get; set; }
    /// <summary>Días de estancia escritos («días de hospitalización: 3»).</summary>
    public int? DiasEscritos { get; set; }
    public List<string> Ingresos { get; set; } = new();
    public List<string> Altas { get; set; } = new();
    /// <summary>Documento donde se leyó cada fecha de ingreso o alta.</summary>
    public List<string> Documentos { get; set; } = new();
}

public static class MotorTipoReembolso
{
    public const string VersionMotor = "2026.12.1";

    public const string Ambulatorio = "AMBULATORIO", Hospitalario = "HOSPITALARIO", HospitalDia = "HOSPITAL_DIA",
                        HH = "HH", Mixto = "MIXTO", Onco = "ONCO";

    private static readonly TimeSpan Tope = TimeSpan.FromSeconds(2);
    private const RegexOptions Op = RegexOptions.CultureInvariant | RegexOptions.Compiled;

    private static readonly int[] Bins = { 100, 300, 500, 1000, 1500, 2000, 3000, 5000, 7500, 10000, 20000 };
    private static readonly int[] Cortes = { 300, 500, 1000, 1500, 2000, 3000, 5000, 10000 };

    public static ResultadoTipo Evaluar(DatosSobreTipo s, ConfiguracionTipoReembolso c)
    {
        var textos = s.Documentos.Where(d => !string.IsNullOrWhiteSpace(d.Texto)).Select(d => (d.Nombre, Texto: Normalizar(d.Texto))).ToList();
        var r = new ResultadoTipo();
        var ev = r.Evidencia;
        ev.Valor = s.Valor; ev.Categorias = s.Categorias.OrderBy(x => x, StringComparer.Ordinal).ToList();
        ev.Diagnosticos = s.Diagnosticos.OrderBy(x => x, StringComparer.Ordinal).ToList();
        ev.Producto = s.Producto; ev.DocumentosConTexto = textos.Count;

        var dxCancer = s.Diagnosticos.Where(d => c.DxCancerPrefijos.Any(p => d.StartsWith(p, StringComparison.Ordinal))).ToList();

        // 0 · Onco
        if (c.Activo(Onco) && !string.IsNullOrEmpty(s.Producto) && c.ProductosOnco.Contains(s.Producto) && dxCancer.Count > 0)
            return Fin(r, Onco, "0 Onco", $"Producto {s.Producto} y diagnóstico de cáncer ({string.Join(", ", dxCancer)}).");

        // 1 · Ambulatorio fuera de la zona hospitalaria (con rescate de parto)
        var ateHos = s.Categorias.Contains("ATE_HOS");
        var enZona = (ateHos && s.Valor >= c.MontoAteHos) || s.Valor > c.MontoZona;
        if (!enZona && c.Activo(Ambulatorio))
        {
            var parto = s.Diagnosticos.Where(c.DxParto.Contains).ToList();
            if (parto.Count > 0 && c.Activo(Hospitalario))
                return Fin(r, Hospitalario, "1 parto", $"Diagnóstico de parto ({string.Join(", ", parto)}), aunque el monto es bajo o no marcó «Atención hospitalaria».");
            return Fin(r, Ambulatorio, "1 Ambulatorio",
                ateHos ? $"Marcó «Atención hospitalaria» pero el monto ({Monto(s.Valor)}) es menor a {Monto(c.MontoAteHos)}."
                       : $"No marcó «Atención hospitalaria» y el monto ({Monto(s.Valor)}) no pasa de {Monto(c.MontoZona)}.");
        }

        // 1b · Monto alto
        if (s.Valor > c.MontoAlto && c.Activo(Hospitalario))
            return Fin(r, Hospitalario, "1b monto alto", $"El monto ({Monto(s.Valor)}) pasa de {Monto(c.MontoAlto)}.");

        // 2 · Señales
        var senales = Senales(s, textos, c);
        ev.Senales = senales.OrderBy(x => x, StringComparer.Ordinal).ToList();
        foreach (var regla in c.Reglas)
        {
            if (c.Tipo(regla.Categoria) is not { } tipo) continue;                              // tipo apagado
            if (regla.PrecisionMinima is decimal pm && pm < tipo.PrecisionMinima) continue;    // medida por debajo de lo que pide su tipo
            if (!tipo.Documentos && regla.Partes.Any(EsDelDocumento)) continue;                // su tipo no decide con documentos
            if (regla.Partes.All(senales.Contains))
                ev.Reglas.Add(new EvidenciaTipo.ReglaCumplida(regla.Id, regla.Senal, regla.Categoria, regla.Precision));
        }
        // Listas por tipo: un diagnóstico, un producto o una frase que dice el tipo por sí solo.
        foreach (var v in c.Votos)
        {
            if (c.Tipo(v.Categoria) is not { } tipo) continue;
            string? cumple = v.Lista switch
            {
                "DX" => s.Diagnosticos.FirstOrDefault(d => d.StartsWith(v.Valor, StringComparison.Ordinal)) is string d
                        ? (v.Valor.Length >= 3 ? "dx " + d : "dx empieza con " + v.Valor) : null,
                "PRODUCTO" => string.Equals(s.Producto, v.Valor, StringComparison.OrdinalIgnoreCase) ? "producto " + s.Producto : null,
                "FRASE" => tipo.Documentos && senales.Contains("texto «" + v.Etiqueta + "»") ? "texto «" + v.Etiqueta + "»" : null,
                _ => null,
            };
            if (cumple != null && !ev.Reglas.Any(x => x.Senal == cumple && x.Categoria == v.Categoria))
                ev.Reglas.Add(new EvidenciaTipo.ReglaCumplida(-v.Id, cumple, v.Categoria, null));
        }
        var votos = ev.Reglas.Select(x => x.Categoria).Distinct().ToList();
        if (votos.Count == 1)
        {
            var mejor = ev.Reglas.OrderByDescending(x => x.Precision ?? 0).First();
            var otras = ev.Reglas.Count - 1;
            return Fin(r, votos[0], "2 señales",
                $"«{mejor.Senal}»" + (mejor.Precision is decimal p ? $" acertó {p:P0} de las veces" : "") +
                (otras > 0 ? $"; y {otras} señal{(otras == 1 ? "" : "es")} más dice{(otras == 1 ? "" : "n")} lo mismo." : "."));
        }

        // 3 · Fechas del OCR: solo para los tipos que deciden con documentos.
        var f = Fechas(textos, s.FechaSobre ?? DateTime.Today, c.FechasMaxDias);
        ev.Fechas = f;
        if (((f.IngresoAlta ?? 0) >= 1 || (f.EventosSeguidos ?? 0) >= 1 || (f.DiasEscritos ?? 0) >= 1) && c.ConDocumentos(Hospitalario))
        {
            var por = (f.IngresoAlta ?? 0) >= 1 ? $"ingreso y alta con {f.IngresoAlta} día(s) de diferencia"
                    : (f.EventosSeguidos ?? 0) >= 1 ? $"notas clínicas en {f.EventosSeguidos + 1} días seguidos"
                    : $"{f.DiasEscritos} día(s) de estancia escritos";
            return Fin(r, Hospitalario, "3 fechas OCR", $"Pasó al menos una noche: {por}." + Conflicto(votos, c));
        }
        if (f.IngresoAlta == 0)
        {
            var hh = s.Diagnosticos.Where(c.DxHH.Contains).ToList();
            if (hh.Count > 0 && c.ConDocumentos(HH))
                return Fin(r, HH, "3 fechas OCR", $"Ingreso y alta el mismo día, con diagnóstico de la lista HH ({string.Join(", ", hh)})." + Conflicto(votos, c));
            if (hh.Count == 0 && c.ConDocumentos(HospitalDia))
                return Fin(r, HospitalDia, "3 fechas OCR", "Ingreso y alta el mismo día." + Conflicto(votos, c));
        }

        // 5 · Revisión
        var motivo = votos.Count > 1 ? "Las señales se contradicen" + Conflicto(votos, c)
                   : textos.Count == 0 ? "El sobre no tiene texto OCR y los datos del sobre no alcanzan."
                   : "Ni los datos del sobre ni el texto OCR alcanzan para decidir.";
        return Fin(r, null, "5 revisión", motivo);
    }

    /// <summary>Una parte de regla que sale del texto de los documentos (no de los datos del sobre).</summary>
    public static bool EsDelDocumento(string parte) => parte.StartsWith("texto «", StringComparison.Ordinal) || parte.StartsWith("RUC ", StringComparison.Ordinal);

    private static string Conflicto(List<string> votos, ConfiguracionTipoReembolso c) =>
        votos.Count > 1 ? " (" + string.Join(" vs ", votos.Select(v => c.NombreCategoria.GetValueOrDefault(v, v))) + ")" : "";

    private static ResultadoTipo Fin(ResultadoTipo r, string? categoria, string paso, string explicacion)
    {
        r.Categoria = categoria; r.Paso = paso; r.Explicacion = explicacion;
        return r;
    }

    private static string Monto(decimal v) => v.ToString("N2", CultureInfo.GetCultureInfo("es-EC"));

    // ------------------------------------------------------------------ señales (mismo texto que senales.py / embudo6.py)

    public static HashSet<string> Senales(DatosSobreTipo s, IReadOnlyList<(string Nombre, string Texto)> textosNormalizados, ConfiguracionTipoReembolso c)
    {
        var o = new HashSet<string>(StringComparer.Ordinal);
        var v = s.Valor;
        var bin = Bins.FirstOrDefault(x => v < x);
        o.Add("valor " + (bin > 0 ? "<" + bin : ">=20000"));
        foreach (var cat in s.Categorias) o.Add("cliente marcó " + cat);
        o.Add(s.Categorias.Count > 0 ? "categorías marcadas: " + string.Join("+", s.Categorias.OrderBy(x => x, StringComparer.Ordinal)) : "sin categoría");
        foreach (var d in s.Diagnosticos) { o.Add("dx " + d); o.Add("dx grupo " + d[..1]); }
        if (s.Diagnosticos.Any(c.DxHH.Contains)) o.Add("dx en lista HH");
        if (s.Diagnosticos.Any(d => c.DxCancerPrefijos.Any(p => d.StartsWith(p, StringComparison.Ordinal)))) o.Add("dx cáncer");
        foreach (var m in s.Marcas) o.Add("marca " + m);
        if (!string.IsNullOrEmpty(s.Producto)) o.Add("producto " + s.Producto);
        foreach (var k in Cortes) o.Add(v >= k ? $"monto >= {k}" : $"monto < {k}");
        foreach (var (_, t) in textosNormalizados)
        {
            foreach (var (etiqueta, rx) in c.Frases)
                if (!o.Contains($"texto «{etiqueta}»") && Buscar(rx, t)) o.Add($"texto «{etiqueta}»");
            var cabecera = t.Length > 4000 ? t[..4000] : t;   // el emisor va en la cabecera de la factura
            foreach (Match m in RxRuc.Matches(cabecera)) o.Add("RUC " + m.Groups[1].Value);
        }
        return o;
    }

    private static bool Buscar(Regex rx, string t)
    {
        try { return rx.IsMatch(t); } catch (RegexMatchTimeoutException) { return false; }
    }

    private static readonly Regex RxRuc = new(@"(?<!\d)(\d{10}001)(?!\d)", Op, Tope);

    /// <summary>Igual que modelo2.norm: minúsculas, sin tildes y solo ASCII.</summary>
    public static string Normalizar(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var d = s.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
            if (ch < 128) sb.Append(ch);
        return sb.ToString();
    }

    // ------------------------------------------------------------------ fechas del OCR (fechas_ocr.py)

    private const string F = @"(?:(?<d>\d{1,2})\s*[/\-.]\s*(?<m>\d{1,2})\s*[/\-.]\s*(?<y>\d{2,4})|(?<Y>\d{4})-(?<M>\d{2})-(?<D>\d{2}))";
    private const string Ing = @"(?:fecha\s*(?:y\s*hora\s*)?(?:de\s*)?(?:ingreso|admision|internacion|hospitalizacion)|f\.?\s*(?:fecha\s*)?ing(?:reso)?\.?|fec\.?\s*(?:adm|ing)\w*|ingreso\s*(?:fec\w*)?|admision|hospitaliza(?:do|da|cion)\s*desde)";
    private const string Alt = @"(?:fecha\s*(?:y\s*hora\s*)?(?:de\s*)?(?:alta|egreso|salida)|f\.?\s*(?:alta|egreso)\.?|fec\.?\s*(?:alt|egr)\w*|egreso\s*(?:fec\w*)?|alta\s*(?:clinica|medica|hospitalaria)?)";
    private static readonly Regex RxIng = new(Ing + @"\s*[:.\-]?\s*[^\d\n]{0,20}?" + F, Op, Tope);
    private static readonly Regex RxAlt = new(Alt + @"\s*[:.\-]?\s*[^\d\n]{0,20}?" + F, Op, Tope);
    private static readonly Regex RxEvento = new(@"(?:evolucion|aplicacion|administr|kardex|signos\s+vitales|hora\s+de\s+orden|indicaciones|medicacion|enfermeria|balance\s+hidrico|control\s+de)[^\n]{0,60}?" + F, Op, Tope);
    private static readonly Regex RxDias = new(@"(?:dias?\s*(?:de\s*)?(?:hospitalizacion|estancia|estadia|internacion|cama)|estancia\s*(?:hospitalaria)?)\s*[:=]?\s*(?<n>\d{1,2})\b", Op, Tope);

    public static FechasOcr Fechas(IReadOnlyList<(string Nombre, string Texto)> textosNormalizados, DateTime referencia, int maxDias)
    {
        var desde = referencia.Date.AddMonths(-18); var hasta = referencia.Date.AddDays(1);
        var ing = new List<(DateTime F, string Doc)>(); var alt = new List<(DateTime F, string Doc)>();
        var eventos = new HashSet<DateTime>(); var dias = new List<int>();
        foreach (var (nombre, t) in textosNormalizados)
        {
            foreach (var x in Leer(RxIng, t, desde, hasta)) ing.Add((x, nombre));
            foreach (var x in Leer(RxAlt, t, desde, hasta)) alt.Add((x, nombre));
            foreach (var x in Leer(RxEvento, t, desde, hasta)) eventos.Add(x);
            try
            {
                foreach (Match m in RxDias.Matches(t))
                    if (int.TryParse(m.Groups["n"].Value, out var n) && n > 0 && n < 60) dias.Add(n);
            }
            catch (RegexMatchTimeoutException) { }
        }
        var f = new FechasOcr { DiasEscritos = dias.Count > 0 ? dias.Max() : null };
        if (ing.Count > 0 && alt.Count > 0)
        {
            // de la PRIMERA fecha de ingreso a la ÚLTIMA de alta (un sobre trae varias «fecha de ingreso»)
            var pares = (from i in ing.Select(x => x.F).Distinct() from a in alt.Select(x => x.F).Distinct()
                         let dd = (a - i).Days where dd >= 0 && dd <= maxDias select (i, a, dd)).ToList();
            if (pares.Count > 0)
            {
                var p = pares.OrderByDescending(x => x.dd).First();
                f.IngresoAlta = p.dd;
                f.Ingresos.Add(p.i.ToString("yyyy-MM-dd")); f.Altas.Add(p.a.ToString("yyyy-MM-dd"));
                f.Documentos = ing.Where(x => x.F == p.i).Select(x => x.Doc).Concat(alt.Where(x => x.F == p.a).Select(x => x.Doc)).Distinct().ToList();
            }
        }
        if (eventos.Count >= 2)
        {
            var e = eventos.OrderBy(x => x).ToList(); int tramo = 0, mejor = 0;
            for (var k = 1; k < e.Count; k++) { tramo = (e[k] - e[k - 1]).Days == 1 ? tramo + 1 : 0; mejor = Math.Max(mejor, tramo); }
            f.EventosSeguidos = mejor;
        }
        else if (eventos.Count == 1) f.EventosSeguidos = 0;
        return f;
    }

    private static IEnumerable<DateTime> Leer(Regex rx, string t, DateTime desde, DateTime hasta)
    {
        var res = new List<DateTime>();
        try
        {
            foreach (Match m in rx.Matches(t))
            {
                int d, mes, y;
                if (m.Groups["d"].Success) { d = int.Parse(m.Groups["d"].Value); mes = int.Parse(m.Groups["m"].Value); y = int.Parse(m.Groups["y"].Value); if (y < 100) y += 2000; }
                else { y = int.Parse(m.Groups["Y"].Value); mes = int.Parse(m.Groups["M"].Value); d = int.Parse(m.Groups["D"].Value); }
                if (mes < 1 || mes > 12 || d < 1 || y < 1900 || y > 2100 || d > DateTime.DaysInMonth(y, mes)) continue;
                var f = new DateTime(y, mes, d);
                if (f >= desde && f <= hasta) res.Add(f);
            }
        }
        catch (RegexMatchTimeoutException) { }
        return res;
    }

    // ------------------------------------------------------------------ huella: ¿cambió algo desde la última evaluación?

    /// <summary>SHA-256 de lo que entra al motor + versión de reglas y del motor. Si no cambia, el sobre ya está evaluado.</summary>
    public static string Huella(DatosSobreTipo s, int versionReglas)
    {
        var sb = new StringBuilder();
        sb.Append(VersionMotor).Append('|').Append(versionReglas).Append('|')
          .Append(s.Valor.ToString(CultureInfo.InvariantCulture)).Append('|')
          .Append(string.Join(",", s.Categorias.OrderBy(x => x, StringComparer.Ordinal))).Append('|')
          .Append(string.Join(",", s.Diagnosticos.OrderBy(x => x, StringComparer.Ordinal))).Append('|')
          .Append(s.Producto).Append('|')
          .Append(string.Join(",", s.Marcas.OrderBy(x => x, StringComparer.Ordinal))).Append('|');
        foreach (var (n, t) in s.Documentos.OrderBy(d => d.Nombre, StringComparer.Ordinal))
            sb.Append(n).Append(':').Append(t?.Length ?? 0).Append(';');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    public static string EvidenciaJson(EvidenciaTipo e) =>
        JsonSerializer.Serialize(e, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
}
