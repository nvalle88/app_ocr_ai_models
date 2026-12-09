using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace app_ocr_ai_models.Services.TipoReembolso;

// =============================================================================
// Motor del TIPO DE REEMBOLSO. Puro: no lee bases ni llama a nadie, así se prueba con datos fijos.
// Decide con DOS análisis que no se borran entre sí (Néstor, 8-dic-2026):
//   · el de los DOCUMENTOS (AnalisisPorTipo.Analizar): qué es cada documento, qué cobra cada factura, las fechas de
//     ingreso y alta, los diagnósticos escritos; un análisis por tipo;
//   · el del CLIENTE (AnalisisPorTipo.AnalizarCliente): el tipo que dice su diagnóstico, si es uno de los que casi
//     siempre fueron de ese tipo en lo aprendido, y lo que puso de otro tipo que Ambulatorio.
// AnalisisPorTipo.Elegir los junta. El cliente solo nunca decide un sobre sin texto de documentos.
//   3  Documentos   los documentos confirman uno solo y el cliente no dice otro; o los documentos dudan y el cliente
//                   desempata (paso «3 documentos y cliente»)
//   4  IA           si los documentos no alcanzan (lo agrega TipoReembolsoService)
//   5  Revisión     si la IA tampoco decide, con la sugerencia a la vista
// Las señales se siguen escribiendo igual que en Python («dx Z38», «texto «epicrisis»») para mostrarlas y para que las
// reglas guardadas se lean como frases.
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
    /// <summary>Las facturas electrónicas del sobre, del repositorio de comprobantes (las claves salen del texto de los
    /// documentos). Vacío = no se buscaron o no hay.</summary>
    public List<FacturaElectronica> Facturas { get; set; } = new();
    /// <summary>Si el paciente tuvo antes un sobre que el agente cerró como Oncológico: true sí, false no, null no se sabe.
    /// Sin saberlo, un diagnóstico de cáncer o un producto oncológico no deja pasar el sobre a Ambulatorio.</summary>
    public bool? OncoAntes { get; set; }
}

/// <summary>Parámetros, listas y reglas vigentes (lo que editan los mantenedores).</summary>
public sealed class ConfiguracionTipoReembolso
{
    public int VersionReglas { get; set; } = 1;
    public decimal MontoAteHos { get; set; } = 500m;
    public decimal MontoZona { get; set; } = 3000m;
    /// <summary>Si sale Ambulatorio pero el cliente marcó «Atención hospitalaria» y declaró desde este monto, va a revisión
    /// (MONTO_REVISAR_ATE_HOS). 0 = no se revisa.</summary>
    public decimal MontoRevisarAteHos { get; set; } = 1500m;
    /// <summary>Tipos que van a revisión aunque el motor los decida, con ese tipo como sugerencia (REVISAR_&lt;tipo&gt; = 1).
    /// Vacío por defecto; ArmarConfiguracion pone Hospitalario y HH si la base no dice otra cosa.</summary>
    public HashSet<string> RevisarSiempre { get; set; } = new(StringComparer.Ordinal);
    public decimal MontoAlto { get; set; } = 10000m;
    /// <summary>Si el modelo aprendido decide lo que el motor deja en revisión (paso «3 modelo», MODELO_DECIDE). Apagado
    /// por defecto para las pruebas que arman la configuración a mano; ArmarConfiguracion lo enciende si la base no dice 0.</summary>
    public bool ModeloDecide { get; set; }
    public decimal PrecisionMinima { get; set; } = 0.80m;
    /// <summary>Precisión que debe tener una regla aprendida de un diagnóstico para que el diagnóstico del cliente cuente
    /// en su análisis (CLIENTE_PRECISION).</summary>
    public decimal PrecisionCliente { get; set; } = 0.90m;
    public int FechasMaxDias { get; set; } = 30;
    /// <summary>Días antes del ingreso y después del alta en que una factura todavía es del mismo evento (DIAS_MISMO_EVENTO).
    /// 7 es propuesta, a validar con Néstor.</summary>
    public int DiasMismoEvento { get; set; } = 7;
    /// <summary>Confianza mínima por defecto para decidir (reglas, documentos e IA), si el tipo no tiene la suya.</summary>
    public decimal ConfianzaMinima { get; set; } = 0.75m;
    /// <summary>% de confianza de cada regla fija (ReglaFija), puesto por nosotros después de medirla. Sin clave = sin medir.</summary>
    public Dictionary<string, decimal> ConfianzaRegla { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Paso 4: tope de caracteres del OCR que se le mandan.</summary>
    public int IaMaxCaracteres { get; set; } = 30000;
    public HashSet<string> DxHH { get; set; } = new(StringComparer.Ordinal);
    public HashSet<string> DxParto { get; set; } = new(StringComparer.Ordinal);
    public List<string> DxCancerPrefijos { get; set; } = new();
    public HashSet<string> ProductosOnco { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Etiqueta → expresión sobre el texto normalizado (minúsculas, sin tildes).</summary>
    public List<(string Etiqueta, Regex Rx)> Frases { get; set; } = new();
    /// <summary>Las frases de la lista de cada tipo (FRASE con categoría): las del HH son sus procedimientos.</summary>
    public Dictionary<string, List<(string Etiqueta, Regex Rx)>> FrasesPorTipo { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Lo que, cobrado en una factura, es internación (lista COBRO_INTERNACION, en Hospitalario). Sin filas en la
    /// base, los de siempre.</summary>
    public List<(string Nombre, Regex Rx)> CobroInternacion { get; set; } = LecturaDocumentos.Internacion.ToList();
    /// <summary>Lo que, cobrado en una factura, es quirófano (lista COBRO_QUIROFANO, en Hospital del día).</summary>
    public List<(string Nombre, Regex Rx)> CobroQuirofano { get; set; } = LecturaDocumentos.Quirofano.ToList();
    public List<ReglaSenal> Reglas { get; set; } = new();
    public Dictionary<string, string> NombreCategoria { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Hasta dónde llega cada tipo activo. Vacío = todo permitido con los umbrales generales (pruebas).</summary>
    public Dictionary<string, TipoEmbudo> Tipos { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Valores de las listas por tipo que deciden solos (DX, PRODUCTO, FRASE con «decide»).</summary>
    public List<VotoLista> Votos { get; set; } = new();

    public sealed record ReglaSenal(int Id, string Senal, string[] Partes, string Categoria, decimal? PrecisionMinima, decimal? Precision);
    public sealed record TipoEmbudo(string Codigo, string Nombre, bool Documentos, bool Ia, decimal ConfianzaMinima, decimal PrecisionMinima, string? DefinicionIa);
    public sealed record VotoLista(int Id, string Lista, string Valor, string Etiqueta, string Categoria);

    /// <summary>El embudo del tipo, o null si el tipo no está activo.</summary>
    public TipoEmbudo? Tipo(string? codigo) =>
        codigo is null ? null
        : Tipos.Count == 0 ? (NombreCategoria.Count == 0 || NombreCategoria.ContainsKey(codigo)
                                ? new TipoEmbudo(codigo, NombreCategoria.GetValueOrDefault(codigo, codigo), true, true, ConfianzaMinima, PrecisionMinima, null) : null)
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
    /// <summary>% de la regla que decidió o, si va a revisión, de la sugerencia (null = sin medir).</summary>
    public decimal? Confianza { get; set; }
    /// <summary>La regla que decidió o que sugiere (ReglaFija, REGLA_id o IA).</summary>
    public string? Regla { get; set; }
    /// <summary>Si va a revisión: el tipo que más confianza tiene, para que la persona lo confirme o lo corrija.</summary>
    public string? Sugerencia { get; set; }
    public EvidenciaTipo Evidencia { get; set; } = new();
}

/// <summary>Lo que dijo una regla del sobre, decidiera o no.</summary>
/// <param name="NoDecide">Por qué no decidió (null = decidió o podía decidir).</param>
public sealed record VotoRegla(string Regla, string Tipo, decimal? Confianza, bool Decide, string? NoDecide, string Paso, string Explicacion);

/// <summary>Las reglas fijas del embudo, cada una con su % de confianza configurable (CONF_ + clave).</summary>
public static class ReglaFija
{
    public const string Prefijo = "CONF_";
    public const string Onco = "ONCO", Parto = "PARTO", AmbMonto = "AMB_MONTO", MontoAlto = "MONTO_ALTO",
                        OcrIngresoAlta = "OCR_INGRESO_ALTA", OcrNotas = "OCR_NOTAS", OcrDias = "OCR_DIAS",
                        OcrMismoDiaHH = "OCR_MISMO_DIA_HH", OcrMismoDia = "OCR_MISMO_DIA", Ia = "IA",
                        AmbCliente = "AMB_CLIENTE", AmbSoloPosible = "AMB_SOLO_POSIBLE", AmbFacturas = "AMB_FACTURAS", AmbXml = "AMB_XML",
                        AmbCancerXml = "AMB_CANCER_XML";
    /// <summary>Los diagnósticos, productos y frases de la lista de un tipo (votan como una sola regla).</summary>
    public static string Lista(string tipo) => "LISTA_" + tipo;
    public static string Aprendida(int id) => "REGLA_" + id;
    /// <summary>Lo que muestran los documentos (el análisis del tipo salió confirmado).</summary>
    public static string Documentos(string tipo) => "DOC_" + tipo;

    /// <summary>(clave, tipo por el que vota, nombre, de dónde sale).</summary>
    public static readonly IReadOnlyList<(string Clave, string Tipo, string Nombre, string Fuente)> Fijas = new[]
    {
        (Onco, MotorTipoReembolso.Onco, "Producto oncológico con diagnóstico de cáncer", "Datos del sobre"),
        (AmbMonto, MotorTipoReembolso.Ambulatorio, "No marcó «Atención hospitalaria» y el monto no pasa del máximo ambulatorio", "Datos del sobre"),
        (Parto, MotorTipoReembolso.Hospitalario, "Diagnóstico de parto con monto bajo", "Datos del sobre"),
        (MontoAlto, MotorTipoReembolso.Hospitalario, "Monto que ya es hospitalario", "Datos del sobre"),
        (OcrIngresoAlta, MotorTipoReembolso.Hospitalario, "Ingreso y alta en días distintos", "Documentos (OCR)"),
        (OcrNotas, MotorTipoReembolso.Hospitalario, "Notas clínicas en días seguidos", "Documentos (OCR)"),
        (OcrDias, MotorTipoReembolso.Hospitalario, "Días de estancia escritos", "Documentos (OCR)"),
        (OcrMismoDiaHH, MotorTipoReembolso.HH, "Ingreso y alta el mismo día, con diagnóstico de la lista HH", "Documentos (OCR)"),
        (OcrMismoDia, MotorTipoReembolso.HospitalDia, "Ingreso y alta el mismo día", "Documentos (OCR)"),
    };

    /// <summary>Nombre legible de cualquier regla (fija, lista, aprendida o IA).</summary>
    public static string Nombre(string regla, IReadOnlyDictionary<string, string>? tipos = null)
    {
        foreach (var f in Fijas) if (f.Clave == regla) return f.Nombre;
        if (regla == Ia) return "La IA leyendo los documentos";
        if (regla == AmbCliente) return "Ni los documentos ni el cliente traen nada de otro tipo";
        if (regla == AmbFacturas) return "Las facturas electrónicas solo cobran cosas de Ambulatorio";
        if (regla == AmbXml) return "El OCR habla de hospital, pero las facturas electrónicas no lo cobran";
        if (regla == AmbCancerXml) return "Hay cáncer en el diagnóstico o en el producto, pero las facturas electrónicas no cobran tratamiento ni hospital";
        if (regla == ModeloTipoReembolso.Regla) return "El modelo aprendido de los sobres ya revisados";
        if (regla == AmbSoloPosible) return "Solo Ambulatorio es posible y el cliente no puso nada hospitalario ni oncológico";
        if (regla.StartsWith("LISTA_", StringComparison.Ordinal))
        {
            var t = regla[6..];
            return "Diagnóstico, producto o frase de la lista de " + (tipos?.GetValueOrDefault(t) ?? t);
        }
        if (regla.StartsWith("REGLA_", StringComparison.Ordinal)) return "Regla aprendida n.º " + regla[6..];
        if (regla.StartsWith("DOC_", StringComparison.Ordinal))
            return "Lo que muestran los documentos (" + (tipos?.GetValueOrDefault(regla[4..]) ?? regla[4..]) + ")";
        return regla;
    }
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
    /// <summary>Lo que dijo cada regla, en el orden del embudo (la primera que puede decidir, decide).</summary>
    public List<VotoRegla> Votos { get; set; } = new();
    /// <summary>Lo que dijo la IA (paso 4), si se le preguntó.</summary>
    public EvidenciaIa? Ia { get; set; }
    /// <summary>Lo que se leyó de cada documento: qué es y, si es factura, qué cobra.</summary>
    public List<LecturaDocumento> Documentos { get; set; } = new();
    /// <summary>Un análisis por tipo: encontrado, no encontrado, en contra y resultado.</summary>
    public List<AnalisisTipo> Analisis { get; set; } = new();
    /// <summary>Lo que dijo el cliente en el App frente a lo que muestran los documentos.</summary>
    public ComparacionApp? Comparacion { get; set; }
    /// <summary>Las facturas electrónicas: quién factura y qué cobra cada renglón.</summary>
    public ResumenFacturas? Facturas { get; set; }
    /// <summary>El análisis de lo que llenó el cliente: el tipo que dice su diagnóstico y lo que puso de otro tipo.</summary>
    public AnalisisCliente? Cliente { get; set; }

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
    public const string VersionMotor = "2026.12.15";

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

        // Señales y reglas guardadas: se anotan para verlas, no deciden.
        var senales = Senales(s, textos, c);
        ev.Senales = senales.OrderBy(x => x, StringComparer.Ordinal).ToList();
        foreach (var regla in c.Reglas)
            if (c.Activo(regla.Categoria) && regla.Partes.All(senales.Contains))
                ev.Reglas.Add(new EvidenciaTipo.ReglaCumplida(regla.Id, regla.Senal, regla.Categoria, regla.Precision));

        // 3 · Documentos: leer cada uno y un análisis por tipo.
        var lectura = AnalisisPorTipo.Leer(s.Documentos, c, s.FechaSobre ?? DateTime.Today);
        ev.Fechas = lectura.Fechas;
        ev.Documentos = lectura.Documentos;
        ev.Analisis = AnalisisPorTipo.Analizar(lectura, s, c);
        ev.Comparacion = AnalisisPorTipo.Comparar(s, lectura, ev.Analisis);
        ev.Cliente = AnalisisPorTipo.AnalizarCliente(s, c);
        ev.Facturas = ResumenFacturas.Armar(s.Facturas, s.Documentos, lectura.Documentos);
        if (textos.Count == 0)
        {
            Fin(r, null, "5 revisión", "El sobre no tiene texto de documentos. Lo que llenó el cliente en el App no basta para decidir.");
            Sugerir(r, c);
            return DecidirConModelo(s, r, c);
        }

        // Se decide con los dos análisis: el de los documentos y el del cliente.
        var (tipo, motivo, decide) = AnalisisPorTipo.Elegir(ev.Analisis, c, ev.Cliente, ev.Facturas);
        if (tipo != null)
        {
            Fin(r, tipo, decide == ReglaFija.Documentos(tipo) ? "3 documentos" : "3 documentos y cliente", motivo);
            r.Regla = decide;
            return r;
        }

        // 3 · Modelo: lo que los documentos y el cliente no alcanzan, lo decide el modelo aprendido (sin IA).
        // 5 · Revisión, si el modelo está apagado (antes pasa por la IA, en TipoReembolsoService).
        Fin(r, null, "5 revisión", motivo);
        Sugerir(r, c);
        return DecidirConModelo(s, r, c);
    }

    private static ResultadoTipo DecidirConModelo(DatosSobreTipo s, ResultadoTipo r, ConfiguracionTipoReembolso c)
    {
        if (!c.ModeloDecide || ModeloTipoReembolso.Decidir(s, r, c) is not { } m) return r;
        var antes = r.Explicacion;
        Fin(r, m.Tipo, "3 modelo", $"{c.NombreCategoria.GetValueOrDefault(m.Tipo, m.Tipo)}: es lo más probable según los sobres ya revisados "
                                  + $"({m.Probabilidad.ToString("P0", CultureInfo.GetCultureInfo("es-EC"))}). Lo que veían los documentos: {Minuscula(antes)}");
        r.Regla = ModeloTipoReembolso.Regla; r.Confianza = Math.Round((decimal)m.Probabilidad, 4); r.Sugerencia = null;
        return r;
    }

    private static string Minuscula(string s) => s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s[1..];

    /// <summary>
    /// Si el sobre va a revisión, el tipo que se sugiere: el de la IA si dijo uno; si no, el que dejan los documentos
    /// (confirmado o probable). En evaluaciones de antes del análisis por tipo, el voto con más confianza.
    /// </summary>
    public static void Sugerir(ResultadoTipo r, ConfiguracionTipoReembolso c)
    {
        if (r.Categoria != null) { r.Sugerencia = null; return; }
        var ia = r.Evidencia.Votos.LastOrDefault(v => v.Regla == ReglaFija.Ia && v.Tipo != IaTipoReembolso.Ninguna && c.Activo(v.Tipo));
        if (ia != null) { r.Sugerencia = ia.Tipo; r.Confianza = ia.Confianza; r.Regla = ia.Regla; return; }
        if (r.Evidencia.Analisis.Count > 0)
        {
            var t = AnalisisPorTipo.Candidato(r.Evidencia.Analisis, c);
            r.Sugerencia = t; r.Confianza = null; r.Regla = t == null ? null : ReglaFija.Documentos(t);
            return;
        }
        var mejor = r.Evidencia.Votos.Where(v => v.Tipo != IaTipoReembolso.Ninguna)
                                     .OrderByDescending(v => v.Confianza ?? -1m).FirstOrDefault();
        r.Sugerencia = mejor?.Tipo; r.Confianza = mejor?.Confianza; r.Regla = mejor?.Regla;
    }

    /// <summary>Una parte de regla que sale del texto de los documentos (no de los datos del sobre).</summary>
    public static bool EsDelDocumento(string parte) => parte.StartsWith("texto «", StringComparison.Ordinal) || parte.StartsWith("RUC ", StringComparison.Ordinal);

    private static ResultadoTipo Fin(ResultadoTipo r, string? categoria, string paso, string explicacion)
    {
        r.Categoria = categoria; r.Paso = paso; r.Explicacion = explicacion;
        return r;
    }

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

    /// <summary>Una fecha dd/mm/aaaa (o con - y .) o aaaa-mm-dd.</summary>
    public const string PatronFecha = F;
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

    /// <summary>Las fechas que captura <paramref name="rx"/> (grupos de PatronFecha) dentro de la ventana, en orden.</summary>
    public static List<DateTime> LeerFechas(Regex rx, string t, DateTime desde, DateTime hasta) => Leer(rx, t, desde, hasta).ToList();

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
          .Append(string.Join(",", s.Marcas.OrderBy(x => x, StringComparer.Ordinal))).Append('|')
          .Append(string.Join(",", s.Facturas.Select(f => f.Clave + ":" + f.Renglones.Count).OrderBy(x => x, StringComparer.Ordinal))).Append('|');
        foreach (var (n, t) in s.Documentos.OrderBy(d => d.Nombre, StringComparer.Ordinal))
            sb.Append(n).Append(':').Append(t?.Length ?? 0).Append(';');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    public static string EvidenciaJson(EvidenciaTipo e) =>
        JsonSerializer.Serialize(e, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
}
