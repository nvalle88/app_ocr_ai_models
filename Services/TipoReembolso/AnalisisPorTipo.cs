using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace app_ocr_ai_models.Services.TipoReembolso;

// =============================================================================
// El tipo de reembolso se decide con lo que muestran los DOCUMENTOS del sobre. Lo que el cliente llenó en el App
// (atención hospitalaria, monto, diagnóstico) no decide: se compara y se guarda (Néstor, 6-dic-2026).
//   1. LecturaDocumentos: qué es cada documento (factura, epicrisis, protocolo, evolución, receta, examen) y qué dice
//      (de la factura: fecha de emisión, total, RUC, número, y si cobra internación o quirófano; diagnósticos escritos;
//      parto o cesárea; cáncer y tratamiento oncológico). Reglas sobre el texto, sin IA.
//   2. AnalisisPorTipo: un análisis por tipo, independiente, con lo encontrado, lo que falta y lo que va en contra, y
//      un resultado: Confirmado, Probable o Descartado. Los criterios salen de la definición de cada tipo, no de
//      porcentajes de sobres pasados.
//   3. Elegir: un solo confirmado gana; HH gana sobre Hospital del día; Onco gana sobre los hospitalarios (pendiente de
//      decisión de Néstor). Si puede ser Mixto, si no hay ninguno confirmado o si hay dos, el motor no decide: va a la IA
//      y, si tampoco, a revisión.
// =============================================================================

/// <summary>Qué es un documento del sobre. Un PDF puede traer varios (factura y epicrisis juntas).</summary>
public static class ClaseDocumento
{
    public const string Factura = "FACTURA", Epicrisis = "EPICRISIS", Protocolo = "PROTOCOLO", Evolucion = "EVOLUCION",
                        Receta = "RECETA", Examen = "EXAMEN";

    public static string Nombre(string clase) => clase switch
    {
        Factura => "Factura", Epicrisis => "Epicrisis", Protocolo => "Protocolo operatorio", Evolucion => "Notas de evolución",
        Receta => "Receta", Examen => "Examen", _ => clase,
    };
}

/// <summary>Lo que se leyó de un documento.</summary>
public sealed class LecturaDocumento
{
    public string Nombre { get; set; } = "";
    public List<string> Clases { get; set; } = new();
    public DateTime? FechaFactura { get; set; }
    public decimal? TotalFactura { get; set; }
    public string? Ruc { get; set; }
    public string? NumeroFactura { get; set; }
    /// <summary>La cabecera de la factura es de un hospital, clínica o maternidad.</summary>
    public bool EmisorHospital { get; set; }
    /// <summary>Lo que cobra la factura por internación: habitación, día cama, estancia…</summary>
    public List<string> CobraInternacion { get; set; } = new();
    /// <summary>Lo que cobra la factura por quirófano: derecho de sala, anestesia, sedación, recuperación…</summary>
    public List<string> CobraQuirofano { get; set; } = new();
    /// <summary>Diagnósticos CIE-10 escritos en el documento, a 3 caracteres.</summary>
    public List<string> Diagnosticos { get; set; } = new();
    public bool Parto { get; set; }
    public List<string> Cancer { get; set; } = new();
    public List<string> TratamientoOnco { get; set; } = new();

    [JsonIgnore] public bool EsFactura => Clases.Contains(ClaseDocumento.Factura);
    /// <summary>Factura sin cobro de internación ni de quirófano.</summary>
    [JsonIgnore] public bool EsAmbulatoria => EsFactura && CobraInternacion.Count == 0 && CobraQuirofano.Count == 0;
}

public static class LecturaDocumentos
{
    private static readonly TimeSpan Tope = TimeSpan.FromSeconds(2);
    private const RegexOptions Op = RegexOptions.CultureInvariant | RegexOptions.Compiled;
    private static Regex R(string p) => new(p, Op, Tope);

    // Todo sobre el texto normalizado (minúsculas, sin tildes).
    private static readonly (string Clase, Regex Rx)[] Clases =
    {
        (ClaseDocumento.Factura, R(@"\bfactura\b[\s\S]*?(?:clave\s+de\s+acceso|autorizacion|subtotal|valor\s+total|importe\s+total|total\s+a\s+pagar)|(?:clave\s+de\s+acceso|subtotal)[\s\S]*?\bfactura\b|nota\s+de\s+venta|(?:detalle|desglose)\s+de\s+(?:la\s+)?(?:cuenta|factura|cargos|consumos?|gastos)|estado\s+de\s+cuenta|planilla\s+de\s+(?:cargos|consumos?|hospitalizacion)|liquidacion\s+de\s+(?:cuenta|gastos)|\bsub\s*total\b[\s\S]{0,200}?\biva\b[\s\S]{0,200}?\btotal\b")),
        (ClaseDocumento.Epicrisis, R(@"epicrisis|resumen\s+de\s+(?:alta|egreso)|informe\s+de\s+alta|hoja\s+de\s+alta|egreso\s+hospitalario")),
        (ClaseDocumento.Protocolo, R(@"protocolo\s+(?:operatorio|quirurgico|de\s+(?:cirugia|operacion))|nota\s+(?:post)?operatoria|informe\s+quirurgico|hoja\s+quirurgica|record\s+(?:operatorio|anestesico)|registro\s+anestesico")),
        (ClaseDocumento.Evolucion, R(@"(?:nota|hoja)s?\s+de\s+evolucion|evolucion\s+medica|kardex|notas?\s+de\s+enfermeria")),
        (ClaseDocumento.Receta, R(@"\breceta\b|prescripcion\s+medica")),
        (ClaseDocumento.Examen, R(@"resultados?\s+de\s+laboratorio|laboratorio\s+clinico|hemograma|informe\s+(?:radiologico|ecografico|de\s+imagen)|ecografia|tomografia|resonancia\s+magnetica|rayos\s+x|histopatolog|anatomopatolog")),
    };

    /// <summary>Conceptos que, cobrados en una factura, son internación: los de siempre. Desde 2026.12.9 se cambian en la
    /// lista COBRO_INTERNACION (Hospitalario); estos son los que siembra TipoReembolso11 y los que valen sin esa lista.</summary>
    public static readonly (string Nombre, Regex Rx)[] Internacion =
    {
        ("habitación", R(@"habitacion|\bcuarto\b|\bsuite\b")),
        ("día cama", R(@"dias?\s*cama")),
        ("estancia", R(@"estancia|estadia")),
        ("hospitalización", R(@"hospitalizacion|internacion")),
        ("pensión", R(@"\bpension\b")),
        ("cuidados intensivos", R(@"cuidados\s+intensivos|terapia\s+intensiva|\bucin?\b|\butim?\b")),
    };

    /// <summary>Conceptos que, cobrados en una factura, son quirófano: los de siempre (lista COBRO_QUIROFANO, Hospital del día).</summary>
    public static readonly (string Nombre, Regex Rx)[] Quirofano =
    {
        ("quirófano", R(@"quirofano|sala\s+de\s+operaciones|centro\s+quirurgico")),
        ("derecho de sala", R(@"derechos?\s+de\s+sala|uso\s+de\s+sala|sala\s+de\s+(?:cirugia|procedimientos)")),
        ("anestesia", R(@"anestesi")),
        ("sedación", R(@"sedacion")),
        ("recuperación", R(@"recuperacion")),
    };

    private static readonly Regex RxMontoEnLinea = R(@"(?<![\d.,])\d{1,3}(?:[.,]\d{3})*[.,]\d{2}(?!\d)|(?<![\d.,])\d+[.,]\d{2}(?!\d)");
    // El total con «$» o «USD» delante y con dos o cuatro decimales («12,5000»: así lo imprimen varios sistemas de
    // facturación). Con solo dos decimales, 629 facturas del banco de prueba (8-dic-2026) quedaban sin total.
    private static readonly Regex RxTotal = R(@"(?:valor\s+total|importe\s*total|total\s+a\s+pagar|total\s+factura|total\s+general|\btotal\b)(?:\s*\(?\s*(?:usd|us\$|\$)\s*\)?)?[^\d\n]{0,15}(?:\n[^\d\n]{0,6}){0,2}(?<v>\d{1,3}(?:[.,]\d{3})+[.,]\d{2}(?:\d{2})?|\d+[.,]\d{2}(?:\d{2})?)(?!\d)");
    /// <summary>El total del XML del SRI, cuando el cliente sube el comprobante electrónico.</summary>
    private static readonly Regex RxImporteTotalXml = R(@"<importetotal>\s*(?<v>\d+(?:\.\d{1,6})?)\s*<");
    // Es factura aunque no traiga «factura» con su total: el XML del SRI, la clave de acceso de 49 dígitos, el número de
    // comprobante (001-001-000000123) con el RUC del emisor o una palabra de cobro, o «factura» con RUC y subtotal o IVA.
    // Medido en el banco de prueba (4.435 sobres, 8-dic-2026): 59 documentos más y 19 sobres que salen de «sin factura».
    private static readonly Regex RxXmlSri = R(@"<\s*(?:infofactura|importetotal|totalsinimpuestos)\b|<\s*factura\b");
    private static readonly Regex RxClaveAcceso = R(@"(?<!\d)\d{49}(?!\d)");
    private static readonly Regex RxPalabraCobro = R(@"\bfactura\b|\bsub\s*-?\s*total\b|\biva\b|valor\s+a\s+pagar|recibo\s+de\s+cobro|comprobante\s+de\s+venta");
    private static readonly Regex RxPalabraFactura = R(@"\bfactura\b");
    private static readonly Regex RxSubtotalOIva = R(@"\bsub\s*-?\s*total\b|\biva\b|valor\s+total|total\s+a\s+pagar");
    private static readonly Regex RxEmision = R(@"fecha\s*(?:y\s*hora\s*)?(?:de\s*)?(?:la\s*)?(?:emision|factura)\s*[:.\-]?\s*[^\d\n]{0,20}?" + MotorTipoReembolso.PatronFecha);
    private static readonly Regex RxNumero = R(@"(?<!\d)(\d{3})\s*-\s*(\d{3})\s*-\s*(\d{9})(?!\d)");
    private static readonly Regex RxRuc = R(@"(?<!\d)(\d{10}001)(?!\d)");
    private static readonly Regex RxHospital = R(@"\bhospital\b|\bclinica\b|maternidad|centro\s+quirurgico|sanatorio");
    private static readonly Regex RxLineaDx = R(@"diagnostic|\bcie\b|cie\s*-?\s*10|\bdx\b|impresion\s+diagnostica");
    private static readonly Regex RxCodigo = R(@"(?<![a-z0-9])([a-z]\d{2})(?:\.\d{1,2}|\d)?(?![a-z0-9\-])");
    private static readonly Regex RxCodigoConPunto = R(@"(?<![a-z0-9])([a-z]\d{2})\.\d{1,2}(?![a-z0-9])");
    private static readonly Regex RxParto = R(@"(?<!antecedentes?[\w \t:,]{0,40})(?<!numero\s(?:de\s)?)cesarea(?!s|\s+(?:anterior|previa))|parto\s+(?:normal|eutocico|distocico|vaginal|cefalovaginal|espontaneo|por\s+cesarea|a\s+termino)|atencion\s+del\s+parto|nacido\s+vivo|alumbramiento|histerorrafia|episiorrafia");
    private static readonly Regex RxCancer = R(@"(?<!familiares?[\w \t:,]{0,40})(?:cancer|carcinoma|neoplasia\s+maligna|tumor\s+maligno|linfoma|leucemia|melanoma|sarcoma|mieloma|metastasi)(?![\w \t.,]{0,6}tuberculosis)");
    private static readonly Regex RxTratamientoOnco = R(@"quimioterap|radioterap|inmunoterap|braquiterap|hormonoterap|tratamiento\s+oncologic|terapia\s+oncologica|antineoplasic");

    /// <summary>Lee un documento. <paramref name="referencia"/> es la fecha del sobre: las fechas fuera de los 18 meses
    /// anteriores no se toman (son de otra cosa o están mal leídas).</summary>
    public static LecturaDocumento Leer(string nombre, string? textoOriginal, ConfiguracionTipoReembolso c, DateTime referencia)
    {
        var t = MotorTipoReembolso.Normalizar(textoOriginal);
        var d = new LecturaDocumento { Nombre = nombre };
        if (t.Length == 0) return d;
        foreach (var (clase, rx) in Clases)
            if (Hay(rx, t)) d.Clases.Add(clase);
        if (!d.EsFactura && FacturaPorComprobante(t)) d.Clases.Insert(0, ClaseDocumento.Factura);

        if (d.EsFactura)
        {
            var cabecera = t.Length > 1500 ? t[..1500] : t;
            d.EmisorHospital = Hay(RxHospital, cabecera);
            d.Ruc = Primero(RxRuc, t.Length > 4000 ? t[..4000] : t);
            var n = Coincidencia(RxNumero, t);
            if (n != null) d.NumeroFactura = $"{n.Groups[1].Value}-{n.Groups[2].Value}-{n.Groups[3].Value}";
            d.FechaFactura = MotorTipoReembolso.LeerFechas(RxEmision, t, referencia.Date.AddMonths(-18), referencia.Date.AddDays(1)).Cast<DateTime?>().FirstOrDefault();
            var xml = Todas(RxImporteTotalXml, t)
                .Select(m => decimal.TryParse(m.Groups["v"].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : (decimal?)null)
                .Where(x => x != null).Max();
            d.TotalFactura = xml ?? Todas(RxTotal, t).Select(m => Monto(m.Groups["v"].Value)).Where(x => x != null).Max();
            var lineas = Lineas(t);
            d.CobraInternacion = Cobros(lineas, c.CobroInternacion);
            d.CobraQuirofano = Cobros(lineas, c.CobroQuirofano);
        }

        d.Diagnosticos = Diagnosticos(t);
        d.Parto = Hay(RxParto, t) || d.Diagnosticos.Any(c.DxParto.Contains);
        d.Cancer = Todas(RxCancer, t).Select(m => m.Value).Distinct().ToList();
        d.Cancer.AddRange(d.Diagnosticos.Where(x => c.DxCancerPrefijos.Any(p => x.StartsWith(p, StringComparison.Ordinal))));
        d.TratamientoOnco = Todas(RxTratamientoOnco, t).Select(m => m.Value).Distinct().ToList();
        return d;
    }

    private static bool FacturaPorComprobante(string t)
    {
        if (Hay(RxXmlSri, t) || Hay(RxClaveAcceso, t)) return true;
        var ruc = Hay(RxRuc, t);
        if (Hay(RxNumero, t) && (ruc || Hay(RxPalabraCobro, t))) return true;
        return ruc && Hay(RxPalabraFactura, t) && Hay(RxSubtotalOIva, t);
    }

    /// <summary>«1.234,56», «1,234.56», «430,00», «12,5000» → número. Con dos o cuatro decimales; con otro número de
    /// decimales no es un monto («1.234» es mil doscientos o uno con algo: no se adivina).</summary>
    public static decimal? Monto(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Replace(" ", "");
        var k = s.LastIndexOfAny(new[] { '.', ',' });
        if (k < 0 || (s.Length - k - 1 != 2 && s.Length - k - 1 != 4)) return null;
        var entero = s[..k].Replace(".", "").Replace(",", "");
        return decimal.TryParse(entero + "." + s[(k + 1)..], NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    /// <summary>Un concepto se cobra si está en un renglón con un monto, o con un monto en los dos renglones siguientes
    /// (el OCR suele partir las filas de la tabla).</summary>
    private static List<string> Cobros(string[] lineas, IReadOnlyList<(string Nombre, Regex Rx)> conceptos)
    {
        var o = new List<string>();
        for (var i = 0; i < lineas.Length; i++)
            foreach (var (nombre, rx) in conceptos)
            {
                if (o.Contains(nombre) || !Hay(rx, lineas[i])) continue;
                for (var k = i; k <= Math.Min(lineas.Length - 1, i + 2); k++)
                    if (Hay(RxMontoEnLinea, lineas[k])) { o.Add(nombre); break; }
            }
        return o;
    }

    /// <summary>Códigos CIE-10 en los renglones que hablan de diagnóstico (y el siguiente), y los escritos con punto
    /// (K80.2) en cualquier parte.</summary>
    private static List<string> Diagnosticos(string t)
    {
        var o = new List<string>();
        void Poner(string x) { var u = x.ToUpperInvariant(); if (!o.Contains(u)) o.Add(u); }
        var lineas = Lineas(t);
        for (var i = 0; i < lineas.Length; i++)
            if (Hay(RxLineaDx, lineas[i]))
                for (var k = i; k <= Math.Min(lineas.Length - 1, i + 1); k++)
                    foreach (var m in Todas(RxCodigo, lineas[k])) Poner(m.Groups[1].Value);
        foreach (var m in Todas(RxCodigoConPunto, t)) Poner(m.Groups[1].Value);
        return o;
    }

    private static string[] Lineas(string t) => t.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool Hay(Regex rx, string t)
    {
        try { return rx.IsMatch(t); } catch (RegexMatchTimeoutException) { return false; }
    }

    private static string? Primero(Regex rx, string t) => Coincidencia(rx, t)?.Groups[1].Value;

    private static Match? Coincidencia(Regex rx, string t)
    {
        try { var m = rx.Match(t); return m.Success ? m : null; } catch (RegexMatchTimeoutException) { return null; }
    }

    private static List<Match> Todas(Regex rx, string t)
    {
        try { return rx.Matches(t).ToList(); } catch (RegexMatchTimeoutException) { return new(); }
    }
}

/// <summary>Lo que se encontró y en qué documento (null = de los datos del contrato o de varios documentos).
/// <paramref name="DelApp"/>: habla de lo que llenó el cliente en el App; no se le pasa a la IA.</summary>
public sealed record Hallazgo(string Que, string? Documento, bool DelApp = false);

public static class ResultadoAnalisis
{
    public const string Confirmado = "CONFIRMADO", Probable = "PROBABLE", Descartado = "DESCARTADO";

    public static string Nombre(string r) => r switch
    {
        Confirmado => "Confirmado", Probable => "Probable", Descartado => "Descartado", _ => r,
    };
}

/// <summary>El análisis de un tipo.</summary>
public sealed class AnalisisTipo
{
    public string Tipo { get; set; } = "";
    public string Resultado { get; set; } = ResultadoAnalisis.Descartado;
    public List<Hallazgo> Encontrado { get; set; } = new();
    /// <summary>Lo que pide el tipo y no está en los documentos.</summary>
    public List<string> NoEncontrado { get; set; } = new();
    public List<Hallazgo> EnContra { get; set; } = new();
    /// <summary>Frases de la lista del tipo que aparecen en los documentos. Informan; no cambian el resultado.</summary>
    public List<Hallazgo> Frases { get; set; } = new();
}

/// <summary>
/// El análisis de lo que llenó el cliente en el App, aparte del de los documentos. Uno no borra al otro: el tipo se decide
/// con los dos (ver <see cref="AnalisisPorTipo.Elegir"/>).
/// </summary>
public sealed class AnalisisCliente
{
    /// <summary>El tipo al que apunta un diagnóstico del cliente que casi siempre fue de ese tipo (regla aprendida, medida
    /// contra el agente); null si no puso ninguno así o si los que puso apuntan a tipos distintos.</summary>
    public string? Tipo { get; set; }
    /// <summary>El diagnóstico que lo dice («O82»), la regla aprendida y su precisión.</summary>
    public string? Diagnostico { get; set; }
    public int? Regla { get; set; }
    public decimal? Precision { get; set; }
    /// <summary>Lo que el cliente puso que no es de Ambulatorio: diagnósticos de las listas de los otros tipos, la casilla
    /// de atención hospitalaria, un monto mayor que el máximo de Ambulatorio o un producto oncológico.</summary>
    public List<string> DeOtroTipo { get; set; } = new();
    /// <summary>Marcó «Atención hospitalaria».</summary>
    public bool AtencionHospitalaria { get; set; }
    /// <summary>Lo que declaró en el App.</summary>
    public decimal Valor { get; set; }
    /// <summary>Los diagnósticos que puso que son de la lista de cáncer.</summary>
    public List<string> DxCancer { get; set; } = new();
    /// <summary>El producto del contrato es de la lista de productos oncológicos.</summary>
    public bool ProductoOnco { get; set; }
    /// <summary>Marcó «Gasto oncológico».</summary>
    public bool GastoOncologico { get; set; }
    /// <summary>El paciente tuvo antes un sobre cerrado como Oncológico (null = no se sabe).</summary>
    public bool? OncoAntes { get; set; }
}

/// <summary>Lo que dijo el cliente en el App frente a lo que muestran los documentos. Solo para estadísticas.</summary>
public sealed class ComparacionApp
{
    public bool AtencionApp { get; set; }
    /// <summary>true = los documentos confirman atención hospitalaria u hospital del día; false = confirman ambulatorio;
    /// null = no lo confirman.</summary>
    public bool? AtencionDocumentos { get; set; }
    public bool? AtencionCoincide { get; set; }
    public decimal ValorApp { get; set; }
    /// <summary>Suma de los totales de las facturas (cada factura una vez); null si ninguna trae total.</summary>
    public decimal? ValorDocumentos { get; set; }
    public bool? ValorCoincide { get; set; }
    public List<string> DxApp { get; set; } = new();
    public List<string> DxDocumentos { get; set; } = new();
    public bool? DxCoincide { get; set; }
}

public static class AnalisisPorTipo
{
    /// <summary>Lo que se necesita del sobre para analizar cada tipo, ya leído.</summary>
    public sealed class Lectura
    {
        public List<LecturaDocumento> Documentos { get; init; } = new();
        public FechasOcr Fechas { get; init; } = new();
        public DateTime? Ingreso { get; init; }
        public DateTime? Alta { get; init; }
        /// <summary>Frases de la lista de cada tipo halladas (tipo → (etiqueta, documento)).</summary>
        public Dictionary<string, List<Hallazgo>> Frases { get; init; } = new(StringComparer.Ordinal);
    }

    public static Lectura Leer(IReadOnlyList<(string Nombre, string Texto)> documentos, ConfiguracionTipoReembolso c, DateTime referencia)
    {
        var conTexto = documentos.Where(d => !string.IsNullOrWhiteSpace(d.Texto)).ToList();
        var normal = conTexto.Select(d => (d.Nombre, Texto: MotorTipoReembolso.Normalizar(d.Texto))).ToList();
        var f = MotorTipoReembolso.Fechas(normal, referencia, c.FechasMaxDias);
        static DateTime? Dia(List<string> x) =>
            x.Count > 0 && DateTime.TryParseExact(x[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
        var frases = new Dictionary<string, List<Hallazgo>>(StringComparer.Ordinal);
        foreach (var (tipo, lista) in c.FrasesPorTipo)
            foreach (var (etiqueta, rx) in lista)
                foreach (var (nombre, t) in normal)
                {
                    bool hay;
                    try { hay = rx.IsMatch(t); } catch (RegexMatchTimeoutException) { hay = false; }
                    if (!hay) continue;
                    if (!frases.TryGetValue(tipo, out var l)) frases[tipo] = l = new();
                    if (!l.Any(h => h.Que == etiqueta)) l.Add(new Hallazgo(etiqueta, nombre));
                }
        return new Lectura
        {
            Documentos = conTexto.Select(d => LecturaDocumentos.Leer(d.Nombre, d.Texto, c, referencia)).ToList(),
            Fechas = f, Ingreso = Dia(f.Ingresos), Alta = Dia(f.Altas), Frases = frases,
        };
    }

    private static string D(DateTime f) => f.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
    private static readonly CultureInfo Es = CultureInfo.GetCultureInfo("es-EC");
    private static string Lista(IEnumerable<string> x) => string.Join(", ", x);

    /// <summary>Un análisis por tipo (los seis, activos o no: el que está apagado no se elige).</summary>
    public static List<AnalisisTipo> Analizar(Lectura l, DatosSobreTipo s, ConfiguracionTipoReembolso c)
    {
        var docs = l.Documentos;
        var facturas = docs.Where(d => d.EsFactura).ToList();
        var conInternacion = facturas.Where(d => d.CobraInternacion.Count > 0).ToList();
        var conQuirofano = facturas.Where(d => d.CobraQuirofano.Count > 0).ToList();
        var deHospital = facturas.Where(d => d.EmisorHospital || d.CobraInternacion.Count > 0 || d.CobraQuirofano.Count > 0).ToList();
        var parto = docs.Where(d => d.Parto).ToList();
        var f = l.Fechas;
        var fechasDoc = f.Documentos.Count > 0 ? string.Join(", ", f.Documentos) : null;

        // El evento: de la fecha de ingreso a la de alta; sin ellas, las fechas de las facturas de hospital.
        DateTime? desde = l.Ingreso, hasta = l.Alta;
        if (desde == null || hasta == null)
        {
            var fh = deHospital.Where(d => d.FechaFactura != null).Select(d => d.FechaFactura!.Value).ToList();
            if (fh.Count > 0) { desde = fh.Min(); hasta = fh.Max(); }
        }
        var x = c.DiasMismoEvento;
        bool DelEvento(LecturaDocumento d) => d.FechaFactura is DateTime ff && desde != null && hasta != null
                                              && ff >= desde.Value.AddDays(-x) && ff <= hasta.Value.AddDays(x);
        bool FueraDelEvento(LecturaDocumento d) => d.FechaFactura is DateTime && desde != null && hasta != null && !DelEvento(d);

        // Noches: ingreso y alta en días distintos, notas en días seguidos o días de estancia escritos.
        var noches = new List<Hallazgo>();
        if ((f.IngresoAlta ?? 0) >= 1)
            noches.Add(new($"Ingreso el {D(l.Ingreso!.Value)} y alta el {D(l.Alta!.Value)}: {f.IngresoAlta} noche{(f.IngresoAlta == 1 ? "" : "s")}", fechasDoc));
        if ((f.EventosSeguidos ?? 0) >= 1) noches.Add(new($"Notas clínicas en {f.EventosSeguidos + 1} días seguidos", null));
        if ((f.DiasEscritos ?? 0) >= 1) noches.Add(new($"{f.DiasEscritos} día{(f.DiasEscritos == 1 ? "" : "s")} de estancia escritos", null));
        var noche = noches.Count > 0;
        var mismoDia = f.IngresoAlta == 0 && !noche;

        // Las fechas de internación son de otro evento: hay facturas fechadas, ninguna cobra internación y todas caen
        // fuera de las fechas de ingreso y alta (una epicrisis vieja adjunta a un control).
        var fechadas = facturas.Where(d => d.FechaFactura != null).ToList();
        var otroEvento = noche && l.Ingreso != null && l.Alta != null && conInternacion.Count == 0 && fechadas.Count > 0
                         && fechadas.All(FueraDelEvento);
        var nocheDelEvento = noche && !otroEvento;

        Hallazgo Cobra(LecturaDocumento d, IEnumerable<string> que, string tipo) =>
            new($"La factura{(d.FechaFactura is DateTime ff ? " del " + D(ff) : "")} cobra {tipo}: {Lista(que)}", d.Nombre);

        var res = new List<AnalisisTipo>();
        AnalisisTipo Nuevo(string tipo)
        {
            var a = new AnalisisTipo { Tipo = tipo, Frases = l.Frases.GetValueOrDefault(tipo) ?? new() };
            res.Add(a);
            return a;
        }

        // ---- Hospitalario: al menos una noche y una factura que cobra internación; o parto/cesárea con factura de hospital.
        var h = Nuevo(MotorTipoReembolso.Hospitalario);
        h.Encontrado.AddRange(noches);
        foreach (var d in conInternacion) h.Encontrado.Add(Cobra(d, d.CobraInternacion, "internación"));
        foreach (var d in parto) h.Encontrado.Add(new("Parto o cesárea escrito en el documento", d.Nombre));
        if (parto.Count > 0) foreach (var d in deHospital.Where(d => d.CobraInternacion.Count == 0))
            h.Encontrado.Add(new("Factura de hospital o clínica", d.Nombre));
        if (!noche) h.NoEncontrado.Add("Ingreso y alta en días distintos, notas en días seguidos o días de estancia");
        if (conInternacion.Count == 0) h.NoEncontrado.Add("Una factura que cobre internación (habitación, día cama, estancia)");
        if (otroEvento)
        {
            var ff = fechadas.Min(d => d.FechaFactura!.Value);
            var dias = Math.Abs((ff - (ff > l.Alta!.Value ? l.Alta.Value : l.Ingreso!.Value)).Days);
            h.EnContra.Add(new($"Las fechas de internación son de otro evento: la factura del {D(ff)} está a {dias} días de esa internación y no cobra internación", fechasDoc));
        }
        if (mismoDia) h.EnContra.Add(new("Ingreso y alta el mismo día: no pasó la noche", fechasDoc));
        h.Resultado = (nocheDelEvento && conInternacion.Count > 0) || (parto.Count > 0 && deHospital.Count > 0) ? ResultadoAnalisis.Confirmado
                    : h.EnContra.Count > 0 ? ResultadoAnalisis.Descartado
                    : noche || conInternacion.Count > 0 || parto.Count > 0 ? ResultadoAnalisis.Probable
                    : ResultadoAnalisis.Descartado;

        // ---- Hospital del día: ingreso y alta el mismo día y una factura que cobra quirófano. Se descarta si hay una noche.
        // Con eso queda probable, no confirmado: en los 474 sobres medidos contra el agente (8-dic-2026), los 5 que el
        // motor confirmaba así eran Ambulatorio (procedimientos del mismo día con derecho de sala). Lo decide una persona.
        var hd = Nuevo(MotorTipoReembolso.HospitalDia);
        if (mismoDia) hd.Encontrado.Add(new($"Ingreso y alta el mismo día ({D(l.Ingreso!.Value)})", fechasDoc));
        foreach (var d in conQuirofano) hd.Encontrado.Add(Cobra(d, d.CobraQuirofano, "quirófano"));
        if (!mismoDia) hd.NoEncontrado.Add("Ingreso y alta el mismo día");
        if (conQuirofano.Count == 0) hd.NoEncontrado.Add("Una factura que cobre quirófano, anestesia, sedación o recuperación");
        if (nocheDelEvento) hd.EnContra.Add(new("Pasó al menos una noche: " + Lista(noches.Select(n => n.Que.ToLowerInvariant())), noches[0].Documento));
        var hdCompleto = hd.EnContra.Count == 0 && mismoDia && conQuirofano.Count > 0;
        if (hdCompleto) hd.NoEncontrado.Add("Que lo confirme una persona: un procedimiento del mismo día con quirófano también puede ser ambulatorio");
        hd.Resultado = hd.EnContra.Count > 0 ? ResultadoAnalisis.Descartado
                     : mismoDia || conQuirofano.Count > 0 ? ResultadoAnalisis.Probable
                     : ResultadoAnalisis.Descartado;

        // ---- HH: hospital del día y un diagnóstico o procedimiento de la lista HH escrito en los documentos.
        var hh = Nuevo(MotorTipoReembolso.HH);
        var dxHH = docs.SelectMany(d => d.Diagnosticos.Where(c.DxHH.Contains).Select(x => new Hallazgo($"Diagnóstico {x} de la lista HH", d.Nombre))).ToList();
        var procHH = hh.Frases.Select(p => new Hallazgo(PrefijoProcedimientoHH + p.Que, p.Documento)).ToList();
        hh.Frases = new();
        var hayHH = dxHH.Count > 0 || procHH.Count > 0;
        if (hd.Resultado != ResultadoAnalisis.Descartado)
            hh.Encontrado.Add(new(hdCompleto ? "Ingreso y alta el mismo día y una factura que cobra quirófano" : "Hospital del día probable", null));
        hh.Encontrado.AddRange(dxHH); hh.Encontrado.AddRange(procHH);
        if (!hdCompleto) hh.NoEncontrado.Add("Ingreso y alta el mismo día y una factura que cobre quirófano");
        if (!hayHH) hh.NoEncontrado.Add("Diagnóstico o procedimiento de la lista HH escrito en los documentos");
        if (hd.Resultado == ResultadoAnalisis.Descartado) hh.EnContra.Add(new("No es hospital del día", null));
        var appHH = s.Diagnosticos.Where(c.DxHH.Contains).OrderBy(z => z, StringComparer.Ordinal).ToList();
        if (!hayHH && appHH.Count > 0)
            hh.EnContra.Add(new($"El diagnóstico HH ({Lista(appHH)}) lo puso el cliente en el App; no está en los documentos", null, DelApp: true));
        hh.Resultado = hh.EnContra.Count > 0 || !hayHH ? ResultadoAnalisis.Descartado
                     : hdCompleto ? ResultadoAnalisis.Confirmado
                     : ResultadoAnalisis.Probable;

        // ---- Ambulatorio: todas las facturas son ambulatorias. Una epicrisis vieja adjunta no lo descarta.
        var am = Nuevo(MotorTipoReembolso.Ambulatorio);
        foreach (var d in facturas.Where(d => d.EsAmbulatoria))
            am.Encontrado.Add(new($"Factura{(d.FechaFactura is DateTime ff ? " del " + D(ff) : "")} sin internación ni quirófano", d.Nombre));
        if (facturas.Count == 0) am.NoEncontrado.Add("Una factura en los documentos");
        foreach (var d in conInternacion) am.EnContra.Add(Cobra(d, d.CobraInternacion, "internación"));
        foreach (var d in conQuirofano) am.EnContra.Add(Cobra(d, d.CobraQuirofano, "quirófano"));
        if (parto.Count > 0 && deHospital.Count > 0) am.EnContra.Add(new("Parto o cesárea con factura de hospital o clínica", parto[0].Nombre));
        // El total de las facturas leído en los documentos (cada factura una vez), no el que declaró el cliente. Más del
        // máximo de Ambulatorio no es Ambulatorio (Néstor, 8-dic-2026: medido en producción, los que pasaban de US$ 3.000
        // y tenían tipo en Zendesk eran Onco, HH u Hospitalario).
        var totalFacturas = FacturasUnaVez(facturas).Where(x => x.Total != null).Sum(x => x.Total!.Value);
        if (c.MontoZona > 0 && totalFacturas > c.MontoZona)
            am.EnContra.Add(new($"Las facturas suman US$ {totalFacturas.ToString("N2", Es)}: más que el máximo de Ambulatorio (US$ {c.MontoZona.ToString("N0", Es)})", null));
        var descartaAm = am.EnContra.Count > 0;
        var enLasFechas = nocheDelEvento && facturas.Any(DelEvento);
        if (!descartaAm && enLasFechas)
            am.EnContra.Add(new($"Hay una internación en las mismas fechas de la factura ({Lista(noches.Select(n => n.Que.ToLowerInvariant()))})", fechasDoc));
        // Facturas sin internación ni quirófano no bastan: si los documentos traen algo de otro tipo (un diagnóstico de
        // las listas de HH, Hospitalario o cáncer, o un procedimiento HH) o el producto es oncológico, Ambulatorio no se
        // confirma y lo ve una persona. No se descarta: esos diagnósticos también salen en consultas de control
        // (Néstor, 8-dic-2026: medido en producción, de los Ambulatorio confirmados con tipo del agente, 17 de 62 eran
        // Onco, HH u Hospitalario).
        var deOtroTipo = new List<Hallazgo>();
        foreach (var doc in docs)
        {
            foreach (var dx in doc.Diagnosticos.Where(c.DxHH.Contains).Distinct())
                deOtroTipo.Add(new($"Diagnóstico {dx} de la lista de HH", doc.Nombre));
            foreach (var dx in doc.Diagnosticos.Where(c.DxParto.Contains).Distinct())
                deOtroTipo.Add(new($"Diagnóstico {dx} de la lista de Hospitalario", doc.Nombre));
            foreach (var dx in doc.Diagnosticos.Where(z => c.DxCancerPrefijos.Any(p => z.StartsWith(p, StringComparison.Ordinal))).Distinct())
                deOtroTipo.Add(new($"Diagnóstico {dx} de la lista de cáncer", doc.Nombre));
        }
        deOtroTipo.AddRange(procHH);
        if (!string.IsNullOrEmpty(s.Producto) && c.ProductosOnco.Contains(s.Producto))
            deOtroTipo.Add(new($"El producto del contrato ({s.Producto}) es oncológico", null));
        var otroTipo = !descartaAm && deOtroTipo.Count > 0;
        if (otroTipo) am.EnContra.AddRange(deOtroTipo.DistinctBy(z => z.Que));
        am.Resultado = descartaAm ? ResultadoAnalisis.Descartado
                     : facturas.Count == 0 || enLasFechas || otroTipo ? ResultadoAnalisis.Probable
                     : ResultadoAnalisis.Confirmado;

        // ---- Mixto: un evento hospitalario o de hospital del día y facturas ambulatorias fuera de sus fechas.
        // Nunca lo confirman las reglas: va a la IA o a una persona.
        var mx = Nuevo(MotorTipoReembolso.Mixto);
        var evento = new[] { h, hd, hh }.Where(a => a.Resultado != ResultadoAnalisis.Descartado).ToList();
        var fuera = facturas.Where(d => d.EsAmbulatoria && FueraDelEvento(d)).ToList();
        foreach (var a in evento)
            mx.Encontrado.Add(new($"{c.NombreCategoria.GetValueOrDefault(a.Tipo, a.Tipo)} {ResultadoAnalisis.Nombre(a.Resultado).ToLowerInvariant()}", null));
        foreach (var d in fuera)
            mx.Encontrado.Add(new($"Factura ambulatoria del {D(d.FechaFactura!.Value)}, fuera de las fechas del evento ({D(desde!.Value)} a {D(hasta!.Value)}, ±{x} días)", d.Nombre));
        if (evento.Count == 0) mx.NoEncontrado.Add("Una atención hospitalaria o de hospital del día");
        if (fuera.Count == 0) mx.NoEncontrado.Add("Facturas ambulatorias fuera de las fechas del evento");
        mx.Resultado = evento.Count > 0 && fuera.Count > 0 ? ResultadoAnalisis.Probable : ResultadoAnalisis.Descartado;

        // ---- Onco. Tres caminos (Néstor, 3-dic-2026: «Onco = producto oncológico + diagnóstico oncológico»):
        //   1. producto oncológico, cáncer escrito en los documentos y tratamiento oncológico;
        //   2. producto oncológico y un diagnóstico de cáncer puesto por el cliente;
        //   3. un diagnóstico de cáncer puesto por el cliente y la casilla «Gasto oncológico» marcada.
        // Medido el 8-dic-2026 en 13.769 sobres de mayo a septiembre con el tipo del agente (reglas buscadas en mayo-agosto,
        // comprobadas en septiembre): el 2 acertó 100 % y 88 %, el 3, 98 % y 99 %. Solo el 1 acertaba 5 % de los Onco.
        var on = Nuevo(MotorTipoReembolso.Onco);
        var dxCli = DxCancerCliente(s, c);
        var gastoOnco = s.Marcas.Contains("onco");
        var productoOnco = !string.IsNullOrEmpty(s.Producto) && c.ProductosOnco.Contains(s.Producto);
        var cancer = docs.Where(d => d.Cancer.Count > 0).ToList();
        var trat = docs.Where(d => d.TratamientoOnco.Count > 0).ToList();
        if (productoOnco) on.Encontrado.Add(new($"Producto del contrato: {s.Producto}", null));
        if (dxCli.Count > 0) on.Encontrado.Add(new($"Diagnóstico de cáncer que puso el cliente: {Lista(dxCli.Select(DxConNombre))}", null, DelApp: true));
        if (gastoOnco) on.Encontrado.Add(new("El cliente marcó «Gasto oncológico»", null, DelApp: true));
        foreach (var d in cancer) on.Encontrado.Add(new("Cáncer escrito: " + Lista(d.Cancer), d.Nombre));
        foreach (var d in trat) on.Encontrado.Add(new("Tratamiento: " + Lista(d.TratamientoOnco), d.Nombre));
        if (cancer.Count == 0) on.NoEncontrado.Add("Diagnóstico de cáncer escrito en los documentos");
        if (trat.Count == 0) on.NoEncontrado.Add("Tratamiento oncológico (quimioterapia, radioterapia, inmunoterapia)");
        var porDocumentos = productoOnco && cancer.Count > 0 && trat.Count > 0;
        var porCliente = dxCli.Count > 0 && (productoOnco || gastoOnco);
        if (!productoOnco && !porCliente)
            on.EnContra.Add(new($"El producto del contrato{(string.IsNullOrEmpty(s.Producto) ? "" : $" ({s.Producto})")} no es oncológico", null));
        on.Resultado = porDocumentos || porCliente ? ResultadoAnalisis.Confirmado : ResultadoAnalisis.Descartado;

        return res;
    }

    /// <summary>
    /// Cada factura una vez. La misma llega varias veces: la factura del SRI y su desglose, el PDF y la foto, o en dos
    /// comentarios del ticket. Se juntan las que tienen el mismo número (si las dos traen RUC, también el mismo RUC); la que
    /// no trae número legible, si su total es el de una ya contada, es su copia o su desglose. Del grupo, el total mayor.
    /// </summary>
    public static List<(string? Ruc, string? Numero, decimal? Total)> FacturasUnaVez(IEnumerable<LecturaDocumento> docs)
    {
        var grupos = new List<(string? Ruc, string? Numero, decimal? Total)>();
        foreach (var d in docs.Where(d => d.EsFactura).OrderBy(d => d.NumeroFactura == null))
        {
            var i = d.NumeroFactura == null ? -1
                  : grupos.FindIndex(g => g.Numero == d.NumeroFactura && (g.Ruc == null || d.Ruc == null || g.Ruc == d.Ruc));
            if (i < 0 && d.NumeroFactura == null && d.TotalFactura != null) i = grupos.FindIndex(g => g.Total == d.TotalFactura);
            if (i < 0 && d.NumeroFactura == null && d.TotalFactura == null) continue;   // sin número ni total: nada que sumar
            if (i < 0) { grupos.Add((d.Ruc, d.NumeroFactura, d.TotalFactura)); continue; }
            var g0 = grupos[i];
            grupos[i] = (g0.Ruc ?? d.Ruc, g0.Numero ?? d.NumeroFactura,
                         g0.Total is decimal a && d.TotalFactura is decimal b ? Math.Max(a, b) : g0.Total ?? d.TotalFactura);
        }
        return grupos;
    }

    public const string PrefijoProcedimientoHH = "Procedimiento de la lista HH: ";

    /// <summary>
    /// El análisis del cliente. El diagnóstico «fuerte» sale de las reglas aprendidas de un solo diagnóstico, prendidas, de
    /// un tipo que no es Ambulatorio, con precisión de al menos <c>CLIENTE_PRECISION</c> (90 %) y precisión mínima de al
    /// menos <c>PRECISION_MINIMA</c> (80 %), que exige una muestra suficiente. Medido el 8-dic-2026 en 474 sobres con el
    /// tipo del agente: acertó 8 de 8; y si el cliente no puso nada de otro tipo, el sobre fue Ambulatorio 329 de 340 veces.
    /// </summary>
    public static AnalisisCliente AnalizarCliente(DatosSobreTipo s, ConfiguracionTipoReembolso c)
    {
        var dxs = s.Diagnosticos.Select(d => d.Trim().ToUpperInvariant()).Where(d => d.Length > 0).Distinct().ToList();
        var k = new AnalisisCliente
        {
            AtencionHospitalaria = s.Categorias.Contains("ATE_HOS"), Valor = s.Valor,
            DxCancer = DxCancerCliente(s, c),
            ProductoOnco = !string.IsNullOrEmpty(s.Producto) && c.ProductosOnco.Contains(s.Producto),
            GastoOncologico = s.Marcas.Contains("onco"),
            OncoAntes = s.OncoAntes,
        };
        static string DxDe(ConfiguracionTipoReembolso.ReglaSenal r) => r.Partes[0][3..].Trim().ToUpperInvariant();
        var fuertes = c.Reglas.Where(r => r.Partes.Length == 1 && r.Partes[0].StartsWith("dx ", StringComparison.Ordinal)
                                          && !r.Partes[0].StartsWith("dx grupo", StringComparison.Ordinal)
                                          && r.Categoria != MotorTipoReembolso.Ambulatorio && c.Activo(r.Categoria)
                                          && (r.Precision ?? 0m) >= c.PrecisionCliente && (r.PrecisionMinima ?? 0m) >= c.PrecisionMinima
                                          && dxs.Contains(DxDe(r)))
                              .OrderByDescending(r => r.Precision).ToList();
        if (fuertes.Count > 0 && fuertes.Select(r => r.Categoria).Distinct().Count() == 1)
        {
            var r = fuertes[0];
            k.Tipo = r.Categoria; k.Diagnostico = DxDe(r); k.Regla = r.Id; k.Precision = r.Precision;
        }
        foreach (var d in dxs)
        {
            if (c.DxHH.Contains(d)) k.DeOtroTipo.Add($"Diagnóstico {DxConNombre(d)} de la lista de HH");
            else if (c.DxParto.Contains(d)) k.DeOtroTipo.Add($"Diagnóstico {DxConNombre(d)} de la lista de Hospitalario");
            else if (c.DxCancerPrefijos.Any(p => d.StartsWith(p, StringComparison.Ordinal))) k.DeOtroTipo.Add($"Diagnóstico {DxConNombre(d)} de la lista de cáncer");
            else if (fuertes.FirstOrDefault(r => DxDe(r) == d) is { } f)
                k.DeOtroTipo.Add($"Diagnóstico {DxConNombre(d)}, que fue {c.NombreCategoria.GetValueOrDefault(f.Categoria, f.Categoria)} en lo aprendido");
        }
        if (s.Categorias.Contains("ATE_HOS")) k.DeOtroTipo.Add("Marcó «Atención hospitalaria»");
        if (s.Valor > c.MontoZona)
            k.DeOtroTipo.Add($"Declaró US$ {s.Valor.ToString("N2", System.Globalization.CultureInfo.GetCultureInfo("es-EC"))}, más que el máximo de Ambulatorio");
        if (!string.IsNullOrEmpty(s.Producto) && c.ProductosOnco.Contains(s.Producto)) k.DeOtroTipo.Add($"El producto del contrato ({s.Producto}) es oncológico");
        return k;
    }

    /// <summary>Los diagnósticos que puso el cliente que son de la lista de cáncer (por el inicio del código).</summary>
    public static List<string> DxCancerCliente(DatosSobreTipo s, ConfiguracionTipoReembolso c) =>
        s.Diagnosticos.Select(d => d.Trim().ToUpperInvariant())
                      .Where(d => d.Length > 0 && c.DxCancerPrefijos.Any(p => d.StartsWith(p, StringComparison.Ordinal)))
                      .Distinct().OrderBy(d => d, StringComparer.Ordinal).ToList();

    /// <summary>«O82 (parto único por cesárea)», o solo el código si no está en el catálogo.</summary>
    public static string DxConNombre(string d) => CatalogoCie10.Nombre(d) is { } n ? $"{d} ({Minuscula(n)})" : d;

    /// <summary>Hay un diagnóstico o un procedimiento de la lista HH escrito en los documentos (lo que pide HH).</summary>
    public static bool HHEscrito(EvidenciaTipo ev, ConfiguracionTipoReembolso c) =>
        ev.Documentos.Any(d => d.Diagnosticos.Any(c.DxHH.Contains))
        || ev.Analisis.Any(a => a.Tipo == MotorTipoReembolso.HH && a.Encontrado.Any(h => h.Que.StartsWith(PrefijoProcedimientoHH, StringComparison.Ordinal)));

    /// <summary>
    /// El tipo que deciden los dos análisis (documentos y cliente), o null y por qué no. <c>Regla</c> dice qué decidió:
    /// los documentos (DOC_tipo), el diagnóstico del cliente (REGLA_id) o los dos juntos para Ambulatorio (AMB_CLIENTE).
    /// <list type="bullet">
    /// <item>Los documentos confirman un tipo y el cliente no dice otro con seguridad: ese tipo.</item>
    /// <item>Los documentos confirman un tipo y el diagnóstico del cliente dice otro: revisión, con los dos a la vista.</item>
    /// <item>Los documentos no confirman ninguno y el diagnóstico del cliente dice uno: el del cliente.</item>
    /// <item>Los documentos solo dejan Ambulatorio, sin nada en contra (lo que falta es la factura), y el cliente no puso
    /// nada de otro tipo: Ambulatorio.</item>
    /// <item>Los documentos solo dejan Ambulatorio, aunque algo lo deje en probable, y el cliente no marcó atención
    /// hospitalaria, no puso diagnóstico de cáncer, su producto no es oncológico y declaró hasta el máximo de Ambulatorio:
    /// Ambulatorio (AMB_SOLO_POSIBLE).</item>
    /// <item>Y al final: si sale Ambulatorio pero el cliente marcó atención hospitalaria y declaró desde
    /// <c>MONTO_REVISAR_ATE_HOS</c>, revisión.</item>
    /// </list>
    /// </summary>
    public static (string? Tipo, string Motivo, string? Regla) Elegir(IReadOnlyList<AnalisisTipo> analisis, ConfiguracionTipoReembolso c,
                                                                     AnalisisCliente? cliente = null, ResumenFacturas? facturas = null)
    {
        var r = ElegirSinRevisarMonto(analisis, c, cliente, facturas);
        // Un Hospitalario con pocos documentos se escapa como Ambulatorio. Medido el 8-dic-2026 en mayo-septiembre: de los
        // Ambulatorio decididos con «Atención hospitalaria» marcada y US$ 1.500 o más declarados, 6 de cada 10 eran
        // Hospitalario, HH, Hospital del día u Onco para el agente.
        if (r.Tipo == MotorTipoReembolso.Ambulatorio && cliente is { AtencionHospitalaria: true } k
            && c.MontoRevisarAteHos > 0 && k.Valor >= c.MontoRevisarAteHos)
            return (null, r.Motivo + $" Pero el cliente marcó «Atención hospitalaria» y declaró US$ {k.Valor.ToString("N2", Es)}:"
                          + $" desde US$ {c.MontoRevisarAteHos.ToString("N0", Es)} lo ve una persona, porque puede ser una atención hospitalaria con documentos incompletos.", null);
        // Un tipo que el motor todavía no decide bien va a revisión, con ese tipo como sugerencia (Reglas › el tipo ›
        // «Lo revisa siempre una persona»). Hoy Hospitalario y HH: ver ArmarConfiguracion.
        if (r.Tipo != null && c.RevisarSiempre.Contains(r.Tipo))
            return (null, r.Motivo + $" Pero «{c.NombreCategoria.GetValueOrDefault(r.Tipo, r.Tipo)}» lo revisa siempre una persona.", null);
        return r;
    }

    private static (string? Tipo, string Motivo, string? Regla) ElegirSinRevisarMonto(IReadOnlyList<AnalisisTipo> analisis,
                                                                                     ConfiguracionTipoReembolso c, AnalisisCliente? cliente,
                                                                                     ResumenFacturas? facturas)
    {
        string N(string t) => c.NombreCategoria.GetValueOrDefault(t, t);
        var activos = analisis.Where(a => c.Activo(a.Tipo)).ToList();
        var conf = activos.Where(a => a.Resultado == ResultadoAnalisis.Confirmado).Select(a => a.Tipo).ToList();
        var nota = "";
        if (conf.Contains(MotorTipoReembolso.HH)) conf.Remove(MotorTipoReembolso.HospitalDia);
        if (conf.Contains(MotorTipoReembolso.Onco) && conf.Count > 1)
        {
            // Onco con internación: hoy gana Onco (pendiente de decisión de Néstor).
            nota = $" Los documentos también confirman {Lista(conf.Where(t => t != MotorTipoReembolso.Onco).Select(N))}; gana Onco.";
            conf = new() { MotorTipoReembolso.Onco };
        }
        if (activos.FirstOrDefault(a => a.Tipo == MotorTipoReembolso.Mixto && a.Resultado == ResultadoAnalisis.Probable) is { } mx)
            return (null, "Puede ser Mixto: " + Resumen(mx.Encontrado) + ". Eso no lo decide el motor.", null);
        var delCliente = cliente?.Tipo is { } tc && c.Activo(tc) ? tc : null;
        var dicho = delCliente == null ? ""
                  : $"el diagnóstico que puso el cliente, {DxConNombre(cliente!.Diagnostico!)}, fue {N(delCliente)} en el {cliente.Precision:P0} de lo aprendido";
        if (conf.Count == 1)
        {
            var a = activos.First(z => z.Tipo == conf[0]);
            if (delCliente != null && delCliente != conf[0])
                return (null, $"Los documentos dicen {N(conf[0])} ({Resumen(a.Encontrado)}), pero {dicho}. No coinciden.", null);
            return (conf[0], $"{N(conf[0])}: " + Resumen(a.Encontrado) + "." + nota
                             + (delCliente != null ? $" Coincide con el cliente: {dicho}." : ""), ReglaFija.Documentos(conf[0]));
        }
        if (conf.Count > 1) return (null, $"Los documentos confirman más de un tipo ({string.Join(" y ", conf.Select(N))}).", null);
        var prob = activos.Where(a => a.Resultado == ResultadoAnalisis.Probable).Select(a => N(a.Tipo)).ToList();
        if (delCliente != null)
            return (delCliente, $"{N(delCliente)}: los documentos no confirman ningún tipo"
                                + (prob.Count > 0 ? $" (pueden ser: {Lista(prob)})" : "") + $", y {dicho}.",
                    ReglaFija.Aprendida(cliente!.Regla!.Value));
        // Solo Ambulatorio es posible, no tiene nada en contra (lo que falta es la factura) y el cliente no puso nada de otro tipo.
        var ambP = activos.FirstOrDefault(a => a.Tipo == MotorTipoReembolso.Ambulatorio && a.Resultado == ResultadoAnalisis.Probable);
        if (cliente != null && ambP != null && ambP.EnContra.Count == 0 && cliente.DeOtroTipo.Count == 0
            && activos.All(a => a.Tipo == MotorTipoReembolso.Ambulatorio || a.Resultado == ResultadoAnalisis.Descartado))
            return (MotorTipoReembolso.Ambulatorio,
                    $"{N(MotorTipoReembolso.Ambulatorio)}: los documentos no traen nada de otro tipo"
                    + (ambP.NoEncontrado.Count > 0 ? $" (falta: {Lista(ambP.NoEncontrado.Select(Minuscula))})" : "")
                    + " y el cliente tampoco puso nada de otro tipo.", ReglaFija.AmbCliente);
        // Solo Ambulatorio es posible aunque algo lo deje en probable, y el cliente no puso nada que apunte a una atención
        // hospitalaria ni a Onco. Medido el 8-dic-2026 en mayo-septiembre (pesando los ambulatorios por su volumen real):
        // 99 % en mayo-agosto y en septiembre; saca de revisión unos 20 sobres al día.
        if (cliente != null && ambP != null && !cliente.AtencionHospitalaria && cliente.DxCancer.Count == 0 && !cliente.ProductoOnco
            && (c.MontoZona <= 0 || cliente.Valor <= c.MontoZona)
            && activos.All(a => a.Tipo == MotorTipoReembolso.Ambulatorio || a.Resultado == ResultadoAnalisis.Descartado))
            return (MotorTipoReembolso.Ambulatorio,
                    $"{N(MotorTipoReembolso.Ambulatorio)}: es el único tipo posible en los documentos"
                    + (ambP.EnContra.Count > 0 ? $" (no lo confirman del todo: {Resumen(ambP.EnContra)})"
                       : ambP.NoEncontrado.Count > 0 ? $" (falta: {Lista(ambP.NoEncontrado.Select(Minuscula))})" : "")
                    + ", y el cliente no marcó atención hospitalaria, no puso diagnóstico de cáncer y declaró hasta el máximo de Ambulatorio.",
                    ReglaFija.AmbSoloPosible);
        // Las facturas electrónicas solo cobran cosas de Ambulatorio (medicinas, laboratorio, imagen, consulta…), todas las
        // facturas del sobre son electrónicas, los documentos no confirman otro tipo y el cliente no marcó atención
        // hospitalaria ni puso nada oncológico. Medido el 8-dic-2026 en mayo-septiembre: 99 % Ambulatorio.
        if (cliente != null && facturas is { SoloAmbulatorio: true } && conf.Count == 0 && !cliente.AtencionHospitalaria
            && cliente.DxCancer.Count == 0 && !cliente.ProductoOnco && !cliente.GastoOncologico)
            return (MotorTipoReembolso.Ambulatorio,
                    $"{N(MotorTipoReembolso.Ambulatorio)}: las facturas electrónicas solo cobran {facturas.Cobros()}"
                    + $" (facturan: {facturas.Emisores()}), y el cliente no marcó atención hospitalaria ni puso nada oncológico.",
                    ReglaFija.AmbFacturas);
        // Lo único en contra de Ambulatorio son palabras de hospital que el OCR leyó en las facturas (hospitalización,
        // quirófano, parto, una internación en esas fechas), pero las facturas electrónicas del sobre no cobran nada de
        // hospital, y el cliente no puso nada de otro tipo. El OCR lee el encabezado del laboratorio, la endoscopia en
        // consultorio o la epicrisis de otra atención; el XML dice lo que se cobró. Medido el 8-dic-2026 en mayo-septiembre
        // (simulación sobre el banco): 98 % Ambulatorio; los que no, cobraban solo honorarios de una internación.
        var amX = activos.FirstOrDefault(a => a.Tipo == MotorTipoReembolso.Ambulatorio);
        if (cliente != null && facturas is { SinCobroDeHospital: true } && conf.Count == 0 && amX is { EnContra.Count: > 0 }
            && amX.EnContra.All(PalabraDeHospitalEnFactura) && cliente.DeOtroTipo.Count == 0 && !cliente.GastoOncologico)
            return (MotorTipoReembolso.Ambulatorio,
                    $"{N(MotorTipoReembolso.Ambulatorio)}: los documentos hablan de hospital ({Resumen(amX.EnContra)}), pero las facturas"
                    + $" electrónicas solo cobran {facturas.Cobros()} (facturan: {facturas.Emisores()}), y el cliente no puso nada de otro tipo.",
                    ReglaFija.AmbXml);
        // Lo único en contra de Ambulatorio es cáncer (un diagnóstico de la lista o el producto oncológico del contrato), pero
        // todas las facturas del sobre son electrónicas y ninguna cobra tratamiento oncológico ni hospital, el cliente no marcó
        // gasto oncológico ni puso nada más de otro tipo, y el paciente no tuvo antes un sobre cerrado como Oncológico. Es el
        // control del paciente que ya terminó su tratamiento, o el cáncer de piel que se trata en consultorio. Medido el
        // 8-dic-2026 en mayo-septiembre (simulación sobre el banco): 97 % Ambulatorio; sin el historial del paciente, 95 %,
        // porque deja pasar como Ambulatorio la consulta de quien está en tratamiento. Por eso sin historial no decide.
        if (cliente is { OncoAntes: false, GastoOncologico: false } && facturas is { SinElectronica.Count: 0, SinCobroDeHospital: true }
            && !facturas.Electronicas.Any(f => f.Emisor != null && RxEmisorOncologico.IsMatch(f.Emisor))
            && conf.Count == 0 && amX is { EnContra.Count: > 0 } && amX.EnContra.All(h => DeCancer(h.Que))
            && cliente.DeOtroTipo.All(DeCancer))
            return (MotorTipoReembolso.Ambulatorio,
                    $"{N(MotorTipoReembolso.Ambulatorio)}: hay cáncer ({Resumen(amX.EnContra)}), pero las facturas electrónicas solo cobran"
                    + $" {facturas.Cobros()} (facturan: {facturas.Emisores()}), y el paciente no tuvo antes un reembolso oncológico.",
                    ReglaFija.AmbCancerXml);
        // Ambulatorio probable con algo en contra: se dice qué, para que la persona sepa qué mirar.
        var amb = activos.FirstOrDefault(a => a.Tipo == MotorTipoReembolso.Ambulatorio && a.Resultado == ResultadoAnalisis.Probable && a.EnContra.Count > 0);
        var delApp = amb == null && ambP != null && cliente is { DeOtroTipo.Count: > 0 }
                   ? $" El cliente puso algo de otro tipo: {Lista(cliente.DeOtroTipo.Select(Minuscula))}." : "";
        return (null, "Los documentos no confirman ningún tipo" + (prob.Count > 0 ? $"; pueden ser: {Lista(prob)}." : ".")
                      + (amb != null ? $" {N(amb.Tipo)} no se confirma: {Resumen(amb.EnContra)}." : "") + delApp, null);
    }

    /// <summary>Lo que el OCR leyó en una factura y deja a Ambulatorio en contra: que cobra internación o quirófano, un
    /// parto con factura de hospital o una internación en las fechas de la factura.</summary>
    private static bool PalabraDeHospitalEnFactura(Hallazgo h) =>
        (h.Que.StartsWith("La factura", StringComparison.Ordinal)
         && (h.Que.Contains(" cobra internación", StringComparison.Ordinal) || h.Que.Contains(" cobra quirófano", StringComparison.Ordinal)))
        || h.Que.StartsWith("Parto o cesárea con factura", StringComparison.Ordinal)
        || h.Que.StartsWith("Hay una internación en las mismas fechas", StringComparison.Ordinal);

    /// <summary>Hospitales oncológicos: lo que facturan es tratamiento de cáncer aunque el renglón diga «servicios».</summary>
    private static readonly System.Text.RegularExpressions.Regex RxEmisorOncologico = new(@"lucha contra el c.ncer|\bsolca\b|oncol",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>Lo que solo dice cáncer: un diagnóstico de la lista de cáncer o el producto oncológico del contrato.</summary>
    private static bool DeCancer(string que) =>
        (que.StartsWith("Diagnóstico ", StringComparison.Ordinal) && que.Contains(" de la lista de cáncer", StringComparison.Ordinal))
        || (que.StartsWith("El producto del contrato", StringComparison.Ordinal) && que.EndsWith("es oncológico", StringComparison.Ordinal));

    /// <summary>El mejor candidato si nadie decide: el confirmado (cuando hay más de uno, el primero) o el probable.</summary>
    public static string? Candidato(IReadOnlyList<AnalisisTipo> analisis, ConfiguracionTipoReembolso c)
    {
        var posibles = analisis.Where(a => c.Activo(a.Tipo) && a.Resultado != ResultadoAnalisis.Descartado)
                               .OrderBy(a => a.Resultado == ResultadoAnalisis.Confirmado ? 0 : 1).ToList();
        // Si puede ser Mixto, el sobre va a revisión por eso: la sugerencia es Mixto, como dice el motivo.
        if (posibles.Any(a => a.Tipo == MotorTipoReembolso.Mixto)) return MotorTipoReembolso.Mixto;
        // HH es un hospital del día con diagnóstico o procedimiento de su lista: si los dos son posibles, se sugiere HH
        // (como al decidir, HH quita a Hospital del día), salvo que Hospital del día esté confirmado y HH no.
        var hd = posibles.FirstOrDefault(a => a.Tipo == MotorTipoReembolso.HospitalDia);
        var hh = posibles.FirstOrDefault(a => a.Tipo == MotorTipoReembolso.HH);
        if (hd != null && hh != null && !(hd.Resultado == ResultadoAnalisis.Confirmado && hh.Resultado != ResultadoAnalisis.Confirmado))
            posibles.Remove(hd);
        return posibles.Select(a => a.Tipo).FirstOrDefault();
    }

    public static ComparacionApp Comparar(DatosSobreTipo s, Lectura l, IReadOnlyList<AnalisisTipo> analisis)
    {
        bool Conf(string t) => analisis.Any(a => a.Tipo == t && a.Resultado == ResultadoAnalisis.Confirmado);
        var k = new ComparacionApp
        {
            AtencionApp = s.Categorias.Contains("ATE_HOS"), ValorApp = s.Valor,
            DxApp = s.Diagnosticos.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            DxDocumentos = l.Documentos.SelectMany(d => d.Diagnosticos).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList(),
        };
        k.AtencionDocumentos = Conf(MotorTipoReembolso.Hospitalario) || Conf(MotorTipoReembolso.HospitalDia) || Conf(MotorTipoReembolso.HH) ? true
                             : Conf(MotorTipoReembolso.Ambulatorio) ? false : null;
        k.AtencionCoincide = k.AtencionDocumentos is bool ad ? ad == k.AtencionApp : null;
        var totales = FacturasUnaVez(l.Documentos).Select(f => f.Total).OfType<decimal>().ToList();
        k.ValorDocumentos = totales.Count > 0 ? totales.Sum() : null;
        k.ValorCoincide = k.ValorDocumentos is decimal vd ? Math.Abs(vd - k.ValorApp) <= 1m : null;
        k.DxCoincide = k.DxApp.Count == 0 || k.DxDocumentos.Count == 0 ? null : k.DxApp.Intersect(k.DxDocumentos).Any();
        return k;
    }

    /// <summary>Lo encontrado, para la explicación: cada cosa una vez y, si son muchas, las tres primeras y cuántas más.
    /// El detalle completo, con el documento de cada una, está en el análisis del tipo.</summary>
    private static string Resumen(IEnumerable<Hallazgo> hs)
    {
        var x = hs.Select(h => Minuscula(h.Que)).Distinct().ToList();
        return x.Count <= 3 ? Lista(x) : Lista(x.Take(3)) + $" y {x.Count - 3} más";
    }

    private static string Minuscula(string s) => s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s[1..];
}
