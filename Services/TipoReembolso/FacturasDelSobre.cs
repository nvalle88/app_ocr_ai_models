using System.Globalization;
using System.Text.RegularExpressions;

namespace app_ocr_ai_models.Services.TipoReembolso;

// =============================================================================
// Las facturas electrónicas del sobre: QUIÉN factura y QUÉ cobra cada renglón (motor 2026.12.12).
//
// El texto OCR de una factura dice mal lo que cobra: los renglones salen partidos, sin valor o mezclados con la cabecera.
// El XML que la factura electrónica deja en el repositorio de comprobantes trae cada renglón con su descripción, su
// cantidad y su valor. Aquí cada renglón se clasifica por diccionario (sin IA) en un tipo de cobro, y el emisor se busca en
// el catálogo de convenios (Co03Convenio.TipoPrestador).
//
// Medido el 8-dic-2026 en mayo-septiembre (93 % de las facturas del banco tenían XML; ambulatorios pesados por su volumen):
//   · Sobres cuyas facturas cobran solo medicina, laboratorio, imagen o consulta: 99 % Ambulatorio en los dos tramos.
//   · Sobres que cobran habitación: 62-76 % Ambulatorio para el agente. El renglón no basta para decir Hospitalario.
// Por eso hoy la factura solo DECIDE Ambulatorio (AMB_FACTURAS); lo demás se muestra para que la persona lo vea.
// =============================================================================

/// <summary>Un renglón de la factura electrónica, con su tipo de cobro (<see cref="CobroRenglon"/>).</summary>
public sealed record RenglonFactura(string Descripcion, decimal? Cantidad, decimal Valor, string Cobro);

/// <summary>Una factura electrónica del sobre, leída del repositorio de comprobantes.</summary>
/// <param name="TipoPrestador">El del catálogo de convenios (Farmacia, Clínica/Hospital, Médico…); null si el RUC no tiene convenio.</param>
public sealed record FacturaElectronica(string Clave, string? Ruc, string? Emisor, string? TipoPrestador, IReadOnlyList<RenglonFactura> Renglones)
{
    public decimal Total => Renglones.Sum(r => r.Valor);
}

/// <summary>Los tipos de cobro de un renglón y el diccionario que los reconoce.</summary>
public static class CobroRenglon
{
    public const string Onco = "ONCO", Habitacion = "HABITACION", Quirofano = "QUIROFANO", HonorarioCirugia = "HONORARIO_Q",
                        Parto = "PARTO", Procedimiento = "PROCED", ServicioHospital = "SERV_HOSP", Emergencia = "EMERGENCIA",
                        Imagen = "IMAGEN", Laboratorio = "LABORATORIO", Consulta = "CONSULTA", Terapia = "TERAPIA",
                        Honorario = "HONORARIO", Odontologia = "ODONTO", Insumo = "INSUMO", Medicamento = "MEDICAMENTO",
                        Otros = "IVA_OTROS", SinClasificar = "OTRO";

    /// <summary>Lo que se cobra en una atención ambulatoria. Un sobre cuyas facturas cobran solo esto es Ambulatorio.
    /// Honorarios y «sin clasificar» NO están: un honorario solo puede ser de una cirugía.</summary>
    public static readonly IReadOnlySet<string> Ambulatorios = new HashSet<string>(StringComparer.Ordinal)
        { Medicamento, Laboratorio, Imagen, Consulta, Otros, Terapia, Insumo, Odontologia, Emergencia };

    /// <summary>Lo que solo cobra un hospital, una clínica o un quirófano: si la factura electrónica no trae nada de esto,
    /// las palabras de hospital que lee el OCR (hospitalización, quirófano, parto) no salen de lo que se cobró.</summary>
    public static readonly IReadOnlySet<string> DeHospital = new HashSet<string>(StringComparer.Ordinal)
        { Habitacion, Quirofano, HonorarioCirugia, Parto, ServicioHospital, Onco };

    public static string Nombre(string cobro) => cobro switch
    {
        Onco => "tratamiento oncológico", Habitacion => "habitación", Quirofano => "quirófano", HonorarioCirugia => "honorarios de cirugía",
        Parto => "parto o cesárea", Procedimiento => "procedimiento o cirugía", ServicioHospital => "servicios hospitalarios",
        Emergencia => "emergencia", Imagen => "imagen", Laboratorio => "laboratorio", Consulta => "consulta", Terapia => "terapia",
        Honorario => "honorarios", Odontologia => "odontología", Insumo => "insumos", Medicamento => "medicinas",
        Otros => "impuestos y otros", _ => "sin clasificar",
    };

    private const RegexOptions Op = RegexOptions.CultureInvariant | RegexOptions.Compiled;
    private static readonly TimeSpan Tope = TimeSpan.FromMilliseconds(200);

    // Orden = prioridad: el primero que calza gana. Sobre el texto normalizado (minúsculas, sin tildes). Es el diccionario
    // con el que se midió (renglones.py del análisis del 8-dic-2026): si se cambia aquí, se vuelve a medir.
    private static readonly (string Cobro, Regex Rx)[] Diccionario =
    {
        (Onco, R(@"quimioterap|radioterap|inmunoterap|oncolog|braquiterap|acelerador lineal|trastuzumab|pembrolizumab|rituximab|bevacizumab|carboplatino|cisplatino|paclitaxel|docetaxel|oxaliplatino|nivolumab|vidaza|azacitidina|venetoclax|yodo radiactivo|oncotype|mammaprint|guardant|cancerdetect|tempus|tamoxif|taxus|letrozol|anastrozol|exemestan|fulvestrant|leuprol|lupron|goserelin|zoladex|octreot|sandostatin|denosumab|xgeva|enzalutamid|xalut|xtandi|abirater|zytiga|bicalutamid|temozolom|temodal|capecitabin|xeloda|imatinib|palbociclib|ribociclib|abemaciclib|mitomicin|instilaci.n vesical|pet[ -]?ct|pet[ -]?scan|emisi.n de positrones")),
        (Habitacion, R(@"habitacion|dia cama|dias cama|estancia|hospitalizacion|\bpension\b|cuidados intensivos|\buci\b|\buti\b|\bucin\b|terapia intensiva|neonatologia|cuidados intermedios|alojamiento conjunto|suite|cama hospital|gastos hospitalarios")),
        (Quirofano, R(@"quirofano|sala de operaciones|derechos? de sala|uso de sala|sala quirurgica|centro quirurgico|recuperacion|sala de parto|sala de procedimientos|tiempo quirurgico|sala de hemodinamia|paquetes? quirurgic|derecho uso equipos")),
        (HonorarioCirugia, R(@"cirujano|ayudant|anestesi|instrumentista|honorarios? (medicos? )?(por )?(cirugia|quirurg|intervencion|procedimiento)")),
        (Parto, R(@"cesarea|parto|alumbramiento|legrado")),
        (Procedimiento, R(@"cirugia|ectomia|plastia|scopia|otomia|ostomia|biopsia|endoscop|colonoscop|artroscop|laparoscop|facoemulsif|catarata|faco\b|cateterismo|angioplast|reduccion|osteosintesis|procedimientos? quirurgic|intervencion quirurgica|bypass|manga gastrica|colelap|reconstruccion|intravitre|lente intraocular|implante|sutura de herida|curacion")),
        (ServicioHospital, R(@"servicios? hospitalari|cuidados? de enfermeria|enfermeria|oxigeno|monitoreo|monitorizacion|nebulizacion|bomba de infusion|ventilacion mecanica|ventilador")),
        (Emergencia, R(@"emergencia|urgencia|observacion|atencion inmediata|triage|shock room")),
        (Imagen, R(@"electrocardiogra|\becg\b|\bekg\b|holter|electroencefalogra|espirometr|audiometr|\brx\b|radiograf|ecograf|\beco\b|ecocardio|ultrason|tomograf|\btac\b|tatsc|resonancia|\brm\b|mamograf|densitometr|doppler|angiotac|fluoroscop|gammagraf|pet ?(scan|ct)|fdg|imagen")),
        (Laboratorio, R(@"hemograma|biometria|glucosa|creatinina|\burea\b|colesterol|triglicer|perfil|cultivo|antibiograma|examen|laboratorio|\btsh\b|\bt4\b|\bft4\b|\bt3\b|orina|heces|coprop|\bpcr\b|hemoglobina|electrolit|sodio|potasio|hepatic|lipidic|trombina|tromboplastina|\btp\b|\btpt\b|serolog|anticuerpo|antigeno|patolog|citolog|papanicola|histopatolog|inmunohistoquim|\bvih\b|\bhiv\b|ferritina|vitamina|insulina|hba1c|glicosilada|\bpsa\b|marcador|acido urico|\balt\b|\bast\b|\btgp\b|\btgo\b|sgpt|sgot|g ?p ?t|g ?o ?t|fosfatasa|gamma|proteina|calcio|cloro|albumina|amilasa|lipasa|bilirrubin|magnesio|fosforo|lactato|deshidrogenasa|\bldh\b|\bemo\b|uroanalisis|prolactina|b ?12|testosterona|\bbun\b|hierro|transferrina|\bf ?s ?h\b|\bl ?h\b|progesterona|estradiol|tiroglobulina|frotis|c ?\.? ?a ?\.? ?-? ?(15|125|19)|flebotom|toma de muestra|\bhcg\b|beta|troponina|dimero|procalcitonina|gasometria|reticulocit|plaqueta|leucocit|sedimentacion|\bvsg\b|grupo sanguineo|\brh\b|\bigg\b|\bigm\b|\bige\b|hepatitis|dengue|covid|influenza|helicobacter|parasit|estudio genetico|genomic|chequeo")),
        (Consulta, R(@"consulta|valoracion|visita medica|control medico|atencion medica|teleconsulta|cita medica|interconsulta")),
        (Terapia, R(@"terapia|fisioterap|rehabilita|kinesio|psicolog|psicoterap|fonoaudiol|lenguaje|ocupacional|magnetoterap|electroterap")),
        (Honorario, R(@"honorario|servicios? (profesional|medico)|atencion profesional|visita|evolucion|\bhm dr")),
        (Odontologia, R(@"odontolog|dental|endodoncia|profilaxis|resina|extraccion|ortodoncia|corona")),
        (Insumo, R(@"jeringa|guante|gasa|cateter|catlon|sonda|equipo de (venoclisis|microgoteo|macrogoteo)|venoclisis|aposito|esparadrapo|algodon|mascarilla|electrodo|bajalengua|torunda|llave de 3|llave de tres|canula|tubo endotraq|bolsa colectora|insumo|material|dispositivo|vendaje|venda|ferula|yeso|malla|tornillo|placa|protesis|stent|grapa|clip|sutura|hilo|campo quirurgico|bata|gorro|panal|lente\b|inventario")),
        (Medicamento, R(@"\d+ ?(mg|mcg|g|ml|ui|%)\b|\d+ ?mg|tableta|tab\b|comp\b|comprimido|capsula|cap\b|ampolla|amp\b|vial|jarabe|suspension|solucion|crema|unguento|gel\b|gotas|inyectable|inhalador|spray|frasco|parche|ovulo|supositorio|polvo|emulsion|locion|colirio|\bx ?\d+\b|medicamento|medicina|farmac")),
        (Otros, R(@"\biva\b|descuento|redondeo|propina|copago|deducible|abono|anticipo|gasto administrativo|alimentacion|dieta|comida|desayuno|almuerzo|merienda|parqueadero|telefono|lavanderia|recargo|domicilio")),
    };

    private static Regex R(string p) => new(p, Op, Tope);
    private static readonly Regex Espacios = new(@"\s+", Op, Tope);

    /// <summary>El tipo de cobro de un renglón por su descripción.</summary>
    public static string Clase(string? descripcion)
    {
        var d = Espacios.Replace(MotorTipoReembolso.Normalizar(descripcion), " ").Trim();
        if (d.Length == 0) return SinClasificar;
        foreach (var (cobro, rx) in Diccionario)
        {
            try { if (rx.IsMatch(d)) return cobro; }
            catch (RegexMatchTimeoutException) { }
        }
        return SinClasificar;
    }
}

/// <summary>Lo que cobran las facturas del sobre, junto.</summary>
public sealed class ResumenFacturas
{
    public List<FacturaElectronica> Electronicas { get; set; } = new();
    /// <summary>Facturas del sobre (leídas del OCR) que no tienen factura electrónica: de ellas no se conocen los renglones.</summary>
    public List<string> SinElectronica { get; set; } = new();
    /// <summary>US$ por tipo de cobro, sumando las facturas electrónicas.</summary>
    public Dictionary<string, decimal> ValorPorCobro { get; set; } = new(StringComparer.Ordinal);
    /// <summary>Noches de habitación: la suma de la cantidad de los renglones de habitación.</summary>
    public decimal Noches { get; set; }

    /// <summary>Los tipos de cobro con valor que no son de Ambulatorio.</summary>
    public List<string> DeOtroTipo => ValorPorCobro.Where(x => x.Value > 0 && !CobroRenglon.Ambulatorios.Contains(x.Key))
                                                   .Select(x => x.Key).OrderBy(x => x, StringComparer.Ordinal).ToList();
    /// <summary>Hay facturas electrónicas con renglones, todas las facturas del sobre lo son y solo cobran cosas de Ambulatorio.</summary>
    public bool SoloAmbulatorio => Electronicas.Any(f => f.Renglones.Count > 0) && SinElectronica.Count == 0
                                   && ValorPorCobro.Any(x => x.Value > 0) && DeOtroTipo.Count == 0;
    /// <summary>Hay facturas electrónicas con renglones y ninguna cobra habitación, quirófano, honorarios de cirugía,
    /// parto, servicios hospitalarios ni tratamiento oncológico. Puede haber facturas sin electrónica.</summary>
    public bool SinCobroDeHospital => Electronicas.Any(f => f.Renglones.Count > 0)
                                      && !ValorPorCobro.Keys.Any(CobroRenglon.DeHospital.Contains);

    private static readonly Regex RxCorrida = new(@"\d[\d \t\r\n]*\d",RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>Las claves de acceso de factura (tipo 01) escritas en un texto. El OCR parte la clave en varias líneas y la
    /// pega a la fecha o a la cédula que le sigue: se juntan los dígitos y se prueba cada ventana de 49 con su fecha, su
    /// RUC (termina en 001), su ambiente y su dígito verificador (módulo 11). Medido el 8-dic-2026: buscar solo 49 dígitos
    /// sueltos perdía 812 de 2.506 facturas del banco.</summary>
    public static List<string> Claves(string? texto)
    {
        var o = new List<string>();
        if (string.IsNullOrEmpty(texto)) return o;
        MatchCollection corridas;
        try { corridas = RxCorrida.Matches(texto); } catch (RegexMatchTimeoutException) { return o; }
        foreach (Match m in corridas)
        {
            var d = string.Concat(m.Value.Where(char.IsAsciiDigit));
            for (var i = 0; i + 49 <= d.Length; i++)
            {
                var k = d.Substring(i, 49);
                if (ClaveValida(k) && !o.Contains(k)) o.Add(k);
            }
        }
        return o;
    }

    /// <summary>Fecha ddMMaaaa razonable, tipo 01 (factura), RUC que termina en 001, ambiente 1 o 2 y dígito verificador.</summary>
    public static bool ClaveValida(string k)
    {
        if (k.Length != 49 || !k.All(char.IsAsciiDigit)) return false;
        int dd = int.Parse(k[..2]), mm = int.Parse(k[2..4]), aa = int.Parse(k[4..8]);
        if (dd is < 1 or > 31 || mm is < 1 or > 12 || aa is < 2015 or > 2035 || k[8..10] != "01" || k[20..23] != "001" || k[23] is not ('1' or '2'))
            return false;
        int suma = 0, f = 2;
        for (var i = 47; i >= 0; i--) { suma += (k[i] - '0') * f; f = f == 7 ? 2 : f + 1; }
        var r = 11 - suma % 11;
        return (r == 11 ? 0 : r == 10 ? 1 : r) == k[48] - '0';
    }

    /// <summary>Junta las facturas electrónicas y marca las facturas del OCR que no tienen la suya.</summary>
    public static ResumenFacturas Armar(IReadOnlyList<FacturaElectronica> electronicas, IReadOnlyList<(string Nombre, string Texto)> documentos,
                                        IReadOnlyList<LecturaDocumento> lecturas)
    {
        var r = new ResumenFacturas { Electronicas = electronicas.ToList() };
        var conXml = new HashSet<string>(electronicas.Where(f => f.Renglones.Count > 0).Select(f => f.Clave), StringComparer.Ordinal);
        foreach (var l in lecturas.Where(l => l.EsFactura))
        {
            var texto = documentos.FirstOrDefault(d => d.Nombre == l.Nombre).Texto;
            if (!Claves(texto).Any(conXml.Contains)) r.SinElectronica.Add(l.Nombre);
        }
        foreach (var f in electronicas)
            foreach (var x in f.Renglones)
            {
                r.ValorPorCobro[x.Cobro] = r.ValorPorCobro.GetValueOrDefault(x.Cobro) + x.Valor;
                if (x.Cobro == CobroRenglon.Habitacion) r.Noches += x.Cantidad ?? 0;
            }
        return r;
    }

    private static readonly CultureInfo Es = CultureInfo.GetCultureInfo("es-EC");

    /// <summary>«medicinas US$ 45,20, laboratorio US$ 30,00», de mayor a menor.</summary>
    public string Cobros() => string.Join(", ", ValorPorCobro.Where(x => x.Value > 0).OrderByDescending(x => x.Value)
                                                              .Select(x => $"{CobroRenglon.Nombre(x.Key)} US$ {x.Value.ToString("N2", Es)}"));

    /// <summary>«Farmacia Cruz Azul (farmacia), Laboratorio X (laboratorio clínico)».</summary>
    public string Emisores() => string.Join(", ", Electronicas.Select(f => (f.Emisor ?? f.Ruc ?? "emisor sin nombre")
                                     + (f.TipoPrestador is { Length: > 0 } t ? $" ({t.ToLowerInvariant()})" : " (sin convenio)")).Distinct());
}
