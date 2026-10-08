using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using app_ocr_ai_models.Data;
using app_tramites.Models.ModelAi;
using Azure;
using Azure.AI.DocumentIntelligence;
using Azure.Storage.Blobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.Documents;

// ============================================================
// REQ-046o — El dictamen CITA documentos del sobre ("Factura 013-006-000024988:
// 'ATENCION MEDICA HOSPITALARIA SIN IVA' USD 1.113,98", "epicrisis", "solicitud de
// cobertura (fecha síntomas '01/2026')"): aquí se resuelve a QUÉ documento y a QUÉ hoja
// se refiere, para que el auditor llegue con un clic al trozo resaltado.
//
// Sin tocar el prompt: la cita se busca en el texto OCR de cada hoja (DataFilePage), así
// sirve también para los dictámenes ya generados. Lo que manda, de más a menos
// específico: la cita literal entre comillas, el número de comprobante SRI, el monto, la
// fecha, los códigos CIE-10/CPT y el tipo de documento que nombra ("epicrisis", "factura").
//
// Resaltar: el visor usa la capa de texto del PDF; los escaneos no la tienen (NA-2980907:
// 8 de 15, entre ellos la factura, la epicrisis y la solicitud). Para esos, UbicarAsync
// pide al OCR (el mismo modelo de la ingesta) SOLO esa hoja y devuelve el recuadro de las
// palabras en coordenadas relativas. Una vez por hoja: queda en caché.
// ============================================================

/// <summary>Documento del sobre al que se refiere una cita del dictamen.</summary>
public sealed class CitaDocumento
{
    public int DataFileId { get; set; }
    /// <summary>Nombre del archivo: el visor decide PDF o imagen por la extensión.</summary>
    public string Nombre { get; set; } = "";
    /// <summary>Qué es, leído de su contenido: "Factura 013-006-000024988", "Epicrisis"…</summary>
    public string Etiqueta { get; set; } = "";
    public int Pagina { get; set; }
    /// <summary>La frase a resaltar, tal como la leyó el OCR (normalizada).</summary>
    public string Evidencia { get; set; } = "";
    public int Puntaje { get; set; }
}

/// <summary>Ticket de Zendesk (de la atención del sobre) que respalda una cita del dictamen.</summary>
public sealed class CitaZendesk
{
    public long Ticket { get; set; }
    /// <summary>Qué es: "Ticket del sobre", "Autorización hospitalaria", "Reembolso anterior NA-x"…</summary>
    public string Etiqueta { get; set; } = "";
    /// <summary>El número o código de la alerta que se encontró en sus comentarios (si fue por eso).</summary>
    public string? Dato { get; set; }
}

/// <summary>Una hoja del sobre con su texto OCR normalizado.</summary>
public sealed class PaginaDoc
{
    public int DataFileId { get; init; }
    public string Nombre { get; init; } = "";
    public int Pagina { get; init; }
    /// <summary>Texto normalizado con un espacio en cada borde (búsqueda por palabra entera).</summary>
    public string Norm { get; init; } = " ";
}

/// <summary>Recuadro en coordenadas RELATIVAS a la hoja (0..1, origen arriba a la izquierda).</summary>
public sealed class CajaRelativa
{
    public double X { get; set; }
    public double Y { get; set; }
    public double W { get; set; }
    public double H { get; set; }
}

public sealed class CitasDocumentoService
{
    private readonly OCRDbContext _db;
    private readonly IMemoryCache _cache;
    private readonly ILogger<CitasDocumentoService> _logger;

    public CitasDocumentoService(OCRDbContext db, IMemoryCache cache, ILogger<CitasDocumentoService> logger)
    {
        _db = db; _cache = cache; _logger = logger;
    }

    private const int MaxDocumentosPorCita = 3;
    private const int PuntajeMinimo = 4;

    private static readonly TimeSpan RxTiempo = TimeSpan.FromSeconds(1);
    private static readonly Regex RxCita   = new(@"[""'“”‘’«»]([^""'“”‘’«»]{3,})[""'“”‘’«»]", RegexOptions.Compiled, RxTiempo);
    private static readonly Regex RxPuntos = new(@"\.{2,}|…", RegexOptions.Compiled, RxTiempo);
    private static readonly Regex RxNumSri = new(@"\b\d{3}-\d{3}-\d{6,9}\b", RegexOptions.Compiled, RxTiempo);
    private static readonly Regex RxMonto  = new(@"\b\d{1,3}(?:[.,]\d{3})*[.,]\d{2}\b", RegexOptions.Compiled, RxTiempo);
    private static readonly Regex RxFecha  = new(@"\b(\d{1,2})[/-](\d{1,2})[/-](\d{4})\b", RegexOptions.Compiled, RxTiempo);
    private static readonly Regex RxCie    = new(@"\b[A-TV-Z]\d{2}(?:\.\d{1,2}|\d{1,2})?\b", RegexOptions.Compiled, RxTiempo);
    private static readonly Regex RxCpt    = new(@"\b\d{5}\b", RegexOptions.Compiled, RxTiempo);
    // Códigos con letras y guiones ("COB-2026-09-46514") y números largos ("6923575", una carta).
    private static readonly Regex RxCodigo = new(@"\b[A-Z]{2,6}-\d{2,}(?:-\d+)+\b", RegexOptions.Compiled, RxTiempo);
    private static readonly Regex RxNumLargo = new(@"(?<![\d.,-])\d{6,}(?![\d.,-])", RegexOptions.Compiled, RxTiempo);
    private static readonly Regex RxTicketCitado = new(@"(?:\bticket\b[^\d\n]{0,12}|#\s?)(?<t>\d{7,8})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled, RxTiempo);
    private static readonly Regex RxSriNorm = new(@"\b\d{3} \d{3} \d{6,9}\b", RegexOptions.Compiled, RxTiempo);
    private static readonly Regex RxSufijo = new(@"-(\d+)\.\w+$", RegexOptions.Compiled, RxTiempo);

    // Tipo de documento que NOMBRA la cita → cómo se reconoce en la hoja, y cuánto suma.
    private static readonly (string[] EnCita, string[] EnHoja, int Peso)[] Tipos =
    {
        (new[] { "EPICRISIS" },                                     new[] { "EPICRISIS" }, 4),
        (new[] { "SOLICITUD DE COBERTURA", "FORMULARIO DE SOLICITUD" }, new[] { "SOLICITUD DE COBERTURA" }, 4),
        (new[] { "ECOGRAF", "IMAGENOLOG", "ULTRASONIDO", "RADIOGRAF", "TOMOGRAF", "RESONANCIA" },
                                                                    new[] { "IMAGENOLOGIA", "ECOGRAFIA", "RADIOGRAFIA", "TOMOGRAFIA" }, 4),
        (new[] { "EVOLUCION" },                                     new[] { "EVOLUCION" }, 3),
        (new[] { "ANESTESIA" },                                     new[] { "REGISTRO DE ANESTESIA" }, 3),
        (new[] { "PROTOCOLO" },                                     new[] { "PROTOCOLO" }, 3),
        (new[] { "LABORATORIO", "ESPERMATOGRAMA", "CULTIVO", "HEMOGRAMA", "EXAMENES" }, new[] { "LABORATORIO" }, 2),
        (new[] { "RECETA", "PRESCRIPCION" },                        new[] { "RECETA", "PRESCRIPCION" }, 2),
        (new[] { "FACTURA" },                                       new[] { "FACTURA" }, 2),
        (new[] { "HISTORIA CLINICA", "ANAMNESIS" },                 new[] { "ANAMNESIS" }, 1),
    };

    /// <summary>Una marca que se busca en las hojas: sus variantes de escritura y su peso.</summary>
    private sealed record Ancla(string[] Agujas, int Peso, bool EsCita);

    // ─────────────────────────────────────────────────────────────────
    // Normalización: IDÉNTICA a la del visor (st-pdf-viewer.js · normalizar): sin tildes,
    // mayúsculas, todo lo que no es letra o dígito pasa a un solo espacio.
    // ─────────────────────────────────────────────────────────────────
    public static string Norm(string? texto)
    {
        if (string.IsNullOrEmpty(texto)) return "";
        var d = texto.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        var espacio = false;
        foreach (var ch in d)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            var c = char.ToUpperInvariant(ch);
            if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')) { sb.Append(c); espacio = false; }
            else if (!espacio && sb.Length > 0) { sb.Append(' '); espacio = true; }
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Las hojas del sobre con su texto OCR (una consulta por caso).</summary>
    public async Task<List<PaginaDoc>> PaginasDelCasoAsync(ProcessCase caso, CancellationToken ct = default)
    {
        // Los XML (factura electrónica parseada) no se pueden mostrar en el visor: no se citan.
        var docs = caso.DataFile
            .Where(f => !f.OriginalName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(f => f.Id, f => f.OriginalName);
        if (docs.Count == 0) return new();
        var ids = docs.Keys.ToList();
        var filas = await _db.DataFilePage.AsNoTracking()
            .Where(p => ids.Contains(p.DataFileId))
            .Select(p => new { p.DataFileId, p.PageNumber, p.Text })
            .ToListAsync(ct);
        var paginas = filas
            .Select(p => new PaginaDoc { DataFileId = p.DataFileId, Nombre = docs[p.DataFileId], Pagina = p.PageNumber, Norm = " " + Norm(p.Text) + " " })
            .ToList();
        // Documento sin desglose por hoja (ingesta vieja): su texto completo cuenta como hoja 1.
        foreach (var f in caso.DataFile.Where(f => docs.ContainsKey(f.Id) && !paginas.Any(p => p.DataFileId == f.Id)))
            paginas.Add(new PaginaDoc { DataFileId = f.Id, Nombre = f.OriginalName, Pagina = 1, Norm = " " + Norm(f.Text) + " " });
        return paginas.OrderBy(p => p.DataFileId).ThenBy(p => p.Pagina).ToList();
    }

    /// <summary>Lo mismo, por el código del caso y sin traer el texto entero de cada documento (el detalle de prestadores).</summary>
    public async Task<List<PaginaDoc>> PaginasDelCasoAsync(Guid caseCode, CancellationToken ct = default)
    {
        var docs = (await _db.DataFile.AsNoTracking().Where(f => f.CaseCode == caseCode)
                .Select(f => new { f.Id, f.OriginalName }).ToListAsync(ct))
            .Where(f => !f.OriginalName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(f => f.Id, f => f.OriginalName);
        if (docs.Count == 0) return new();
        var ids = docs.Keys.ToList();
        var paginas = (await _db.DataFilePage.AsNoTracking()
                .Where(p => ids.Contains(p.DataFileId))
                .Select(p => new { p.DataFileId, p.PageNumber, p.Text })
                .ToListAsync(ct))
            .Select(p => new PaginaDoc { DataFileId = p.DataFileId, Nombre = docs[p.DataFileId], Pagina = p.PageNumber, Norm = " " + Norm(p.Text) + " " })
            .ToList();
        var sinHojas = ids.Where(id => !paginas.Any(p => p.DataFileId == id)).ToList();
        if (sinHojas.Count > 0)
            foreach (var f in await _db.DataFile.AsNoTracking().Where(f => sinHojas.Contains(f.Id)).Select(f => new { f.Id, f.Text }).ToListAsync(ct))
                paginas.Add(new PaginaDoc { DataFileId = f.Id, Nombre = docs[f.Id], Pagina = 1, Norm = " " + Norm(f.Text) + " " });
        return paginas.OrderBy(p => p.DataFileId).ThenBy(p => p.Pagina).ToList();
    }

    /// <summary>
    /// A qué documentos (máx. 3) y hojas se refiere el texto de una cita del dictamen.
    /// Vacío si nada supera el umbral: mejor sin enlace que con uno equivocado.
    /// </summary>
    public static List<CitaDocumento> Resolver(IReadOnlyList<PaginaDoc> paginas, string? referencia)
    {
        if (paginas.Count == 0 || string.IsNullOrWhiteSpace(referencia)) return new();
        var anclas = Anclas(referencia);
        var refNorm = " " + Norm(referencia) + " ";
        var tipos = Tipos.Where(t => t.EnCita.Any(k => refNorm.Contains(k, StringComparison.Ordinal))).ToList();
        if (anclas.Count == 0 && tipos.Count == 0) return new();

        var etiquetas = paginas.GroupBy(p => p.DataFileId)
            .ToDictionary(g => g.Key, g => Etiqueta(g.OrderBy(p => p.Pagina).Select(p => p.Norm).ToList(), g.First().Nombre));
        // Dos documentos con la misma etiqueta ("Notas de evolución"): se distinguen por su número de archivo.
        foreach (var rep in etiquetas.GroupBy(e => e.Value).Where(g => g.Count() > 1).ToList())
            foreach (var e in rep)
            {
                var suf = RxSufijo.Match(paginas.First(p => p.DataFileId == e.Key).Nombre);
                etiquetas[e.Key] = e.Value + " · doc. " + (suf.Success ? suf.Groups[1].Value : e.Key.ToString());
            }

        var numerosSri = RxNumSri.Matches(referencia).Select(m => Norm(m.Value)).ToHashSet(StringComparer.Ordinal);
        var porHoja = new List<CitaDocumento>();
        foreach (var p in paginas)
        {
            int puntaje = 0, mejor = 0; string? evid = null;
            foreach (var a in anclas)
            {
                var (s, e) = Puntuar(p.Norm, a);
                if (s <= 0) continue;
                puntaje += s;
                // Lo que se resalta: la cita literal completa manda (es lo que el modelo quiso
                // mostrar); si no hay, la marca que más pesa.
                var prioridad = a.EsCita && s == a.Peso ? s + 100 : s;
                if (prioridad > mejor) { mejor = prioridad; evid = e; }
            }
            foreach (var t in tipos)
            {
                var hallado = t.EnHoja.FirstOrDefault(k => p.Norm.Contains(k, StringComparison.Ordinal));
                if (hallado == null) continue;
                puntaje += t.Peso;
                evid ??= hallado;   // solo el tipo: se resalta el título del documento
            }
            // De una factura se señala su clave de acceso, no el número: el número se repite entre
            // emisores; la clave (= número de autorización) es la que identifica la factura.
            if (evid != null && numerosSri.Contains(evid))
                evid = ClaveDeAccesoEnHoja(p.Norm, evid) ?? evid;
            if (puntaje > 0 && evid != null)
                porHoja.Add(new CitaDocumento { DataFileId = p.DataFileId, Nombre = p.Nombre, Pagina = p.Pagina, Evidencia = evid, Puntaje = puntaje, Etiqueta = etiquetas[p.DataFileId] });
        }

        return porHoja
            .GroupBy(c => c.DataFileId)
            .Select(g => g.OrderByDescending(c => c.Puntaje).ThenBy(c => c.Pagina).First())
            .Where(c => c.Puntaje >= PuntajeMinimo)
            .OrderByDescending(c => c.Puntaje).ThenBy(c => c.DataFileId)
            .Take(MaxDocumentosPorCita)
            .ToList();
    }

    // Clave de acceso del SRI: 49 dígitos, en el texto de la hoja seguidos o en grupos.
    private static readonly Regex RxClaveSeguida   = new(@"(?<!\d)\d{49}(?!\d)", RegexOptions.Compiled, RxTiempo);
    private static readonly Regex RxClaveEnGrupos  = new(@"(?<!\d)(?:\d+ ){1,12}\d+(?!\d)", RegexOptions.Compiled, RxTiempo);

    /// <summary>
    /// La clave de acceso de ESA factura en la hoja (tal como aparece en el texto normalizado),
    /// o null. Se comprueba que sea de esa factura: la clave lleva dentro establecimiento,
    /// punto de emisión y secuencial (posiciones 25-39), además de la fecha, el tipo de
    /// comprobante y el ambiente. Así no se toma por clave una fila de números pegados.
    /// </summary>
    public static string? ClaveDeAccesoEnHoja(string hojaNorm, string numeroSriNorm)
    {
        var partes = numeroSriNorm.Split(' ');
        if (partes.Length != 3) return null;
        var serie = partes[0].PadLeft(3, '0') + partes[1].PadLeft(3, '0') + partes[2].PadLeft(9, '0');
        bool EsDeEstaFactura(string c) =>
            c.Length == 49 && c.Substring(24, 15) == serie
            && int.TryParse(c[..2], out var dd) && dd is >= 1 and <= 31
            && int.TryParse(c.Substring(2, 2), out var mm) && mm is >= 1 and <= 12
            && c.Substring(4, 2) == "20"
            && c.Substring(8, 2) is "01" or "03" or "04" or "05" or "06" or "07"
            && c[23] is '1' or '2';
        try
        {
            foreach (Match m in RxClaveSeguida.Matches(hojaNorm))
                if (EsDeEstaFactura(m.Value)) return m.Value;
            foreach (Match m in RxClaveEnGrupos.Matches(hojaNorm))
            {
                // una ventana de grupos seguidos que sume justo 49 dígitos
                var grupos = m.Value.Split(' ');
                for (int i = 0; i < grupos.Length; i++)
                {
                    var largo = 0;
                    for (int j = i; j < grupos.Length && largo < 49; j++)
                    {
                        largo += grupos[j].Length;
                        if (largo != 49) continue;
                        var tramo = string.Join(' ', grupos, i, j - i + 1);
                        if (EsDeEstaFactura(tramo.Replace(" ", ""))) return tramo;
                    }
                }
            }
        }
        catch (RegexMatchTimeoutException) { }
        return null;
    }

    private static List<Ancla> Anclas(string referencia)
    {
        var lista = new List<Ancla>();
        // 1) Cita literal entre comillas: el modelo corta con "..." lo que omite.
        foreach (Match m in RxCita.Matches(referencia))
            foreach (var trozo in RxPuntos.Split(m.Groups[1].Value))
            {
                var n = Norm(trozo);
                if (n.Length < 3) continue;
                var palabras = n.Split(' ').Length;
                lista.Add(new Ancla(new[] { n }, palabras >= 4 ? 12 : palabras >= 2 ? 6 : 3, true));
            }
        // 2) Número de comprobante SRI (establecimiento-punto-secuencial).
        foreach (Match m in RxNumSri.Matches(referencia))
            lista.Add(new Ancla(new[] { Norm(m.Value) }, 14, false));
        // 3) Monto: "1.113,98" se lee "1 113 98" (y "1113 98" si el OCR no puso el separador de miles).
        foreach (Match m in RxMonto.Matches(referencia))
        {
            var n = Norm(m.Value);
            var partes = n.Split(' ');
            var sinMiles = string.Concat(partes.Take(partes.Length - 1)) + " " + partes[^1];
            lista.Add(new Ancla(new[] { n, sinMiles }.Distinct().ToArray(), 8, false));
        }
        // 4) Fechas: dd/mm/aaaa y su forma corta dd/mm/aa.
        foreach (Match m in RxFecha.Matches(referencia))
        {
            var dd = m.Groups[1].Value.PadLeft(2, '0'); var mm = m.Groups[2].Value.PadLeft(2, '0'); var aa = m.Groups[3].Value;
            lista.Add(new Ancla(new[] { $"{dd} {mm} {aa}", $"{dd} {mm} {aa[2..]}" }, 4, false));
        }
        // 5) Códigos: CIE-10 (N511) y CPT (54640), débiles por sí solos.
        foreach (Match m in RxCie.Matches(referencia)) lista.Add(new Ancla(new[] { Norm(m.Value) }, 3, false));
        foreach (Match m in RxCpt.Matches(referencia))  lista.Add(new Ancla(new[] { m.Value }, 3, false));
        // 6) Códigos de comprobante con guiones y números largos (carta de autorización, orden).
        foreach (Match m in RxCodigo.Matches(referencia)) lista.Add(new Ancla(new[] { Norm(m.Value) }, 10, false));
        foreach (Match m in RxNumLargo.Matches(referencia)) lista.Add(new Ancla(new[] { m.Value }, 6, false));

        // una misma marca repetida en el texto cuenta una vez, con su mayor peso
        return lista.GroupBy(a => a.Agujas[0]).Select(g => g.OrderByDescending(a => a.Peso).First()).ToList();
    }

    /// <summary>Cuánto suma la marca en la hoja y qué trozo resaltar. Las citas largas valen
    /// en proporción a lo que el OCR reproduce (el modelo resume y el OCR se equivoca).</summary>
    private static (int Puntaje, string? Evidencia) Puntuar(string hoja, Ancla a)
    {
        foreach (var ag in a.Agujas)
            if (hoja.Contains(" " + ag + " ", StringComparison.Ordinal)) return (a.Peso, ag);
        if (!a.EsCita) return (0, null);

        var pal = a.Agujas[0].Split(' ');
        if (pal.Length < 5) return (0, null);
        const int V = 4;                              // ventanas de 4 palabras
        var total = pal.Length - V + 1;
        var esta = new bool[total];
        for (int i = 0; i < total; i++)
            esta[i] = hoja.Contains(" " + string.Join(' ', pal, i, V) + " ", StringComparison.Ordinal);
        var halladas = esta.Count(x => x);
        if (halladas == 0) return (0, null);
        // el tramo más largo de ventanas seguidas es lo que se resalta
        int mejorIni = 0, mejorLen = 0;
        for (int i = 0; i < total; )
        {
            if (!esta[i]) { i++; continue; }
            var j = i; while (j < total && esta[j]) j++;
            if (j - i > mejorLen) { mejorIni = i; mejorLen = j - i; }
            i = j;
        }
        var evid = string.Join(' ', pal, mejorIni, mejorLen + V - 1);
        return (Math.Max(PuntajeMinimo, a.Peso * halladas / total), evid);
    }

    /// <summary>Qué es el documento, leído de su texto (orden: lo más distintivo primero).</summary>
    public static string Etiqueta(IReadOnlyList<string> hojasNorm, string nombreArchivo)
    {
        var t = hojasNorm.Count > 0 ? hojasNorm[0] : "";
        var todo = string.Concat(hojasNorm);
        var sri = RxSriNorm.Match(t);
        var propio = TipoPropioDe(t);
        if (propio == LiquidacionSalud) return propio.Nombre;
        if (propio == NotaCredito) return sri.Success ? "Nota de crédito " + sri.Value.Replace(' ', '-') : propio.Nombre;
        if (t.Contains("FACTURA") && sri.Success) return "Factura " + sri.Value.Replace(' ', '-');
        if (todo.Contains("EPICRISIS")) return "Epicrisis";
        var tipo = TipoDeHoja(t);
        if (tipo != null && tipo.Clave is not ("sin-texto" or "sin-identificar")) return tipo.Nombre;
        var suf = RxSufijo.Match(nombreArchivo ?? "");
        return suf.Success ? "Documento " + suf.Groups[1].Value : "Documento";
    }

    // ─────────────────────────────────────────────────────────────────
    // Qué hay en cada HOJA de un soporte. Un PDF escaneado trae a menudo la factura, la receta y
    // el laboratorio juntos (medido el 1-oct-2026: 30 de 68 soportes de varias hojas traen 2 o
    // más tipos). Se lee del texto OCR que el caso ya tiene; reglas en orden: lo más distintivo
    // primero, y FACTURA al final porque aparece en casi todo ("factura No." en una orden).
    // ─────────────────────────────────────────────────────────────────

    /// <summary>Un tipo de documento: clave estable, nombre, familia (color) e icono (Font Awesome 4).</summary>
    public sealed record TipoSoporte(string Clave, string Nombre, string Familia, string Icono);

    public static readonly TipoSoporte SinTexto       = new("sin-texto", "Sin texto (imagen sin OCR)", "otro", "fa-eye-slash");
    public static readonly TipoSoporte SinIdentificar = new("sin-identificar", "Sin identificar", "otro", "fa-question-circle-o");
    public static readonly TipoSoporte FacturaSri     = new("factura", "Factura", "factura", "fa-usd");
    public static readonly TipoSoporte NotaCredito    = new("nota-credito", "Nota de crédito", "factura", "fa-undo");
    public static readonly TipoSoporte LiquidacionSalud = new("liquidacion", "Liquidación de Salud S.A.", "otro", "fa-calculator");

    /// <summary>
    /// Lo que NO es una factura aunque lo parezca: las dos citan un número de factura del SRI
    /// («Comprobante que se modifica: FACTURA 001-…», «Observaciones por factura: FACT 001-…»)
    /// y por eso caían en la regla de factura. Van antes que ella.
    /// </summary>
    private static TipoSoporte? TipoPropioDe(string t)
    {
        if (t.Contains("LIQUIDACION DE RECLAMOS", StringComparison.Ordinal)
            || t.Contains("DETALLES LIQUIDACION DEL RECLAMO", StringComparison.Ordinal))
            return LiquidacionSalud;
        // El XML de una nota trae su etiqueta (<notaCredito>, <codDocModificado>); el PDF (RIDE), su título.
        if (t.Contains(" NOTACREDITO ", StringComparison.Ordinal) || t.Contains(" CODDOCMODIFICADO ", StringComparison.Ordinal)
            || t.Contains("NOTA DE CREDITO ELECTRONICA", StringComparison.Ordinal)
            || (t.Contains("NOTA DE CREDITO", StringComparison.Ordinal)
                && (t.Contains("SE MODIFICA", StringComparison.Ordinal) || t.Contains("MODIFICACION", StringComparison.Ordinal)
                    || t.Contains("NOTA DE CREDITO NO", StringComparison.Ordinal))))
            return NotaCredito;
        return null;
    }

    /// <summary>Qué comprobante es un XML del SRI (por su texto normalizado): factura o nota de crédito.</summary>
    public static TipoSoporte TipoDeXml(string? textoNorm) =>
        TipoPropioDe(" " + (textoNorm ?? string.Empty) + " ") == NotaCredito ? NotaCredito : FacturaSri;

    private static readonly (string Texto, TipoSoporte Tipo)[] ReglasDeHoja = BuildReglas();

    private static (string, TipoSoporte)[] BuildReglas()
    {
        var anest = new TipoSoporte("anestesia", "Registro de anestesia", "clinico", "fa-heartbeat");
        var proto = new TipoSoporte("protocolo", "Protocolo operatorio", "clinico", "fa-scissors");
        var orden = new TipoSoporte("orden", "Orden médica", "examen", "fa-clipboard");
        var infMed = new TipoSoporte("informe", "Informe médico", "clinico", "fa-user-md");
        var cert = new TipoSoporte("certificado", "Certificado médico", "otro", "fa-certificate");
        var cita = new TipoSoporte("cita", "Cita médica", "otro", "fa-calendar");
        var imagen = new TipoSoporte("imagen", "Informe de imagen", "examen", "fa-picture-o");
        var receta = new TipoSoporte("receta", "Receta", "receta", "fa-medkit");
        var hc = new TipoSoporte("historia", "Historia clínica", "clinico", "fa-stethoscope");
        var venta = new TipoSoporte("comprobante", "Comprobante de venta", "factura", "fa-usd");
        return new (string, TipoSoporte)[]
        {
            ("SOLICITUD DE COBERTURA", new("solicitud", "Solicitud de cobertura", "otro", "fa-shield")),
            ("REGISTRO DE ANESTESIA", anest), ("DROGAS ADMINISTRADAS", anest),
            ("PROTOCOLO OPERATORIO", proto), ("PROTOCOLO QUIRURGICO", proto), ("PROCEDIMIENTO QUIRURGICO", proto), ("CIRUGIA SEGURA", proto),
            ("CONSENTIMIENTO INFORMADO", new("consentimiento", "Consentimiento informado", "otro", "fa-pencil-square-o")),
            ("INDICACIONES DE ALTA", new("alta", "Indicaciones de alta", "clinico", "fa-sign-out")),
            ("EPICRISIS", new("epicrisis", "Epicrisis", "clinico", "fa-hospital-o")),
            ("INTERCONSULTA", new("interconsulta", "Interconsulta", "clinico", "fa-exchange")),
            ("ORDEN DE SERVICIO", orden), ("ORDEN DE EXAMEN", orden), ("ORDEN MEDICA", orden), ("ORDEN PARA ESTUDIOS", orden),
            ("PEDIDO DE EXAMEN", orden), ("SOLICITUD DE EXAMEN", orden), ("SOLICITUD DE PROCEDIMIENTO", orden),
            ("INFORME DE PROCEDIMIENTO", infMed), ("INFORME MEDICO", infMed),
            ("CERTIFICADO", cert), ("SALUD EN EL TRABAJO", cert),
            ("SOLICITUD DE CITA", cita), ("LISTA DE CITAS", cita),
            ("IMAGENOLOGIA", imagen), ("ECOGRAFIA", imagen), ("RADIOGRAFIA", imagen), ("TOMOGRAFIA", imagen),
            ("RESONANCIA", imagen), ("MAMOGRAFIA", imagen), ("DENSITOMETRIA", imagen), ("ULTRASONIDO", imagen),
            ("LABORATORIO", new("laboratorio", "Laboratorio", "examen", "fa-flask")),
            ("EVOLUCION", new("evolucion", "Notas de evolución", "clinico", "fa-list-alt")),
            ("RECETA", receta), ("PRESCRIPCION", receta),
            ("ANAMNESIS", hc), ("HISTORIA CLINICA", hc), ("EXPEDIENTE", hc), ("PERCENTILES", hc),
            ("INSUMOS", new("insumos", "Insumos y materiales", "factura", "fa-cubes")),
            ("NOTA DE VENTA", venta), ("COMPROBANTE DE VENTA", venta), ("RECIBO", venta),
            ("CONTRATO DE PRESTACION", new("contrato", "Contrato", "otro", "fa-file-text-o")),
            ("FACTURA", FacturaSri),
        };
    }

    private static readonly Regex RxMembreteMedico = new(@"^ ?(DR|DRA|DOCTOR|DOCTORA) [A-Z]+ [A-Z]+", RegexOptions.Compiled, RxTiempo);

    /// <summary>Qué es UNA hoja, por su texto normalizado (<see cref="Norm"/>).</summary>
    public static TipoSoporte TipoDeHoja(string? hojaNorm)
    {
        var t = hojaNorm ?? string.Empty;
        if (t.Trim().Length < 20) return SinTexto;
        if (TipoPropioDe(t) is { } propio) return propio;
        if (t.Contains("FACTURA", StringComparison.Ordinal) && RxSriNorm.IsMatch(t)) return FacturaSri;
        foreach (var (texto, tipo) in ReglasDeHoja)
            if (t.Contains(texto, StringComparison.Ordinal)) return tipo;
        try { if (RxMembreteMedico.IsMatch(t)) return ReglasDeHoja.First(r => r.Tipo.Clave == "informe").Tipo; }
        catch (RegexMatchTimeoutException) { }
        return SinIdentificar;
    }

    /// <summary>El número de factura (001-034-000002412) que trae la hoja, o null.</summary>
    public static string? NumeroFacturaDe(string? hojaNorm)
    {
        if (string.IsNullOrEmpty(hojaNorm)) return null;
        try { var m = RxSriNorm.Match(hojaNorm); return m.Success ? m.Value.Replace(' ', '-') : null; }
        catch (RegexMatchTimeoutException) { return null; }
    }

    // ─────────────────────────────────────────────────────────────────
    // Citas a ZENDESK: la alerta dice "Ticket #9608249" o "autorización 6923575" y eso vive en la
    // atención del sobre (su ticket, el del anterior o los relacionados), no en un documento.
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Qué tickets de la atención del sobre respaldan el texto de una alerta: los que nombra
    /// ("Ticket #9608249") y aquellos cuyos comentarios contienen un número o código de la alerta
    /// (la carta 6923575, el comprobante COB-2026-09-46514). Máx. 3.
    /// </summary>
    public static List<CitaZendesk> ResolverZendesk(app_ocr_ai_models.Services.Sobres.VinculoSobre? v, string? texto)
    {
        var res = new List<CitaZendesk>();
        if (v == null || string.IsNullOrWhiteSpace(texto)) return res;
        var tickets = new List<(app_ocr_ai_models.Services.Sobres.TicketZendesk T, string Etiqueta)>();
        if (v.ZendeskActual != null) tickets.Add((v.ZendeskActual, "Ticket del sobre"));
        if (v.ZendeskAnterior != null) tickets.Add((v.ZendeskAnterior, "Reembolso anterior" + (v.SobreAnterior != null ? " " + v.SobreAnterior : "")));
        foreach (var t in v.ZendeskMencionados) tickets.Add((t, t.Tipo));
        if (tickets.Count == 0) return res;

        // 1) la alerta NOMBRA el ticket
        foreach (Match m in RxTicketCitado.Matches(texto))
        {
            if (!long.TryParse(m.Groups["t"].Value, out var n) || res.Any(r => r.Ticket == n)) continue;
            var x = tickets.FirstOrDefault(t => t.T.Id == n);
            if (x.T != null) res.Add(new CitaZendesk { Ticket = n, Etiqueta = x.Etiqueta });
        }
        // 2) un número o código de la alerta aparece en los comentarios de un ticket
        var agujas = RxCodigo.Matches(texto).Select(m => Norm(m.Value))
            .Concat(RxNumSri.Matches(texto).Select(m => Norm(m.Value)))
            .Concat(RxNumLargo.Matches(texto).Select(m => m.Value))
            .Where(a => a.Length >= 6).Distinct().ToList();
        if (agujas.Count > 0)
            foreach (var (t, etiqueta) in tickets)
            {
                if (res.Any(r => r.Ticket == t.Id)) continue;
                var cuerpo = " " + Norm((t.Asunto ?? "") + " " + string.Join(" ", t.Comentarios.Select(c => c.Texto))) + " ";
                var hallada = agujas.FirstOrDefault(a => cuerpo.Contains(" " + a + " ", StringComparison.Ordinal));
                if (hallada != null) res.Add(new CitaZendesk { Ticket = t.Id, Etiqueta = etiqueta, Dato = hallada });
            }
        return res.Take(3).ToList();
    }

    // ─────────────────────────────────────────────────────────────────
    // Ubicar la frase en una hoja ESCANEADA (sin capa de texto): recuadro por OCR.
    // ─────────────────────────────────────────────────────────────────

    private sealed class PalabraOcr
    {
        public string Norm = "";
        public double X0, Y0, X1, Y1;   // relativas a la hoja
    }

    /// <summary>
    /// Recuadros (relativos a la hoja) de la frase en esa hoja del documento. Null si el
    /// OCR no responde o la frase no aparece. Consecutivas en la misma línea = un recuadro.
    /// </summary>
    public async Task<List<CajaRelativa>?> UbicarAsync(DataFile file, int pagina, string evidencia, CancellationToken ct = default)
    {
        var palabras = await PalabrasAsync(file, pagina, ct);
        if (palabras == null || palabras.Count == 0) return null;

        var aguja = Norm(evidencia);
        if (aguja.Length < 2) return null;

        // Pajar: las palabras normalizadas en orden de lectura, con el rango de cada una.
        var sb = new StringBuilder();
        var mapa = new List<(int Ini, int Fin, int Idx)>();
        for (int i = 0; i < palabras.Count; i++)
        {
            var w = palabras[i].Norm;
            if (w.Length == 0) continue;
            if (sb.Length > 0) sb.Append(' ');
            mapa.Add((sb.Length, sb.Length + w.Length, i));
            sb.Append(w);
        }
        var pajar = " " + sb + " ";

        var candidatos = new List<string> { aguja };
        var pal = aguja.Split(' ');
        if (pal.Length > 4)
        {
            candidatos.Add(string.Join(' ', pal.Take(4)));
            candidatos.Add(string.Join(' ', pal.Skip(pal.Length - 4)));
        }
        foreach (var c in candidatos)
        {
            var pos = pajar.IndexOf(" " + c + " ", StringComparison.Ordinal);   // en 'pajar' con borde = índice en sb
            if (pos < 0) continue;
            var fin = pos + c.Length;
            var tocadas = mapa.Where(m => m.Fin > pos && m.Ini < fin).Select(m => palabras[m.Idx]).ToList();
            return Unir(tocadas);
        }
        // Un número largo (la clave de acceso): el OCR lo parte en grupos distintos según la hoja,
        // así que se busca por sus dígitos y se marcan las palabras que lo forman.
        var compacta = aguja.Replace(" ", "");
        if (compacta.Length >= 13 && compacta.All(char.IsDigit))
        {
            var digitos = new StringBuilder(); var idx = new List<int>();
            for (int i = 0; i < sb.Length; i++) if (sb[i] != ' ') { digitos.Append(sb[i]); idx.Add(i); }
            var pd = digitos.ToString().IndexOf(compacta, StringComparison.Ordinal);
            if (pd >= 0)
            {
                int ini = idx[pd], fin = idx[pd + compacta.Length - 1] + 1;
                var tocadas = mapa.Where(m => m.Fin > ini && m.Ini < fin).Select(m => palabras[m.Idx]).ToList();
                return Unir(tocadas);
            }
        }
        return null;
    }

    /// <summary>Junta en un recuadro las palabras seguidas de una misma línea.</summary>
    private static List<CajaRelativa> Unir(List<PalabraOcr> palabras)
    {
        var cajas = new List<CajaRelativa>();
        PalabraOcr? act = null;
        foreach (var w in palabras)
        {
            if (act != null)
            {
                var alto = Math.Max(act.Y1 - act.Y0, w.Y1 - w.Y0);
                var mismaLinea = Math.Abs((act.Y0 + act.Y1) / 2 - (w.Y0 + w.Y1) / 2) < alto * 0.6 && w.X0 >= act.X0 - alto;
                if (mismaLinea)
                {
                    act.X0 = Math.Min(act.X0, w.X0); act.Y0 = Math.Min(act.Y0, w.Y0);
                    act.X1 = Math.Max(act.X1, w.X1); act.Y1 = Math.Max(act.Y1, w.Y1);
                    continue;
                }
                cajas.Add(Caja(act));
            }
            act = new PalabraOcr { X0 = w.X0, Y0 = w.Y0, X1 = w.X1, Y1 = w.Y1 };
        }
        if (act != null) cajas.Add(Caja(act));
        return cajas;

        static CajaRelativa Caja(PalabraOcr p)
        {
            const double m = 0.004;   // un poco de aire alrededor
            return new CajaRelativa
            {
                X = Math.Max(0, p.X0 - m), Y = Math.Max(0, p.Y0 - m),
                W = Math.Min(1, p.X1 + m) - Math.Max(0, p.X0 - m),
                H = Math.Min(1, p.Y1 + m) - Math.Max(0, p.Y0 - m)
            };
        }
    }

    /// <summary>Palabras de UNA hoja con su posición. Se pide al OCR solo esa hoja y se guarda
    /// en memoria: el segundo clic sobre la misma hoja no vuelve a llamar al servicio.</summary>
    private async Task<List<PalabraOcr>?> PalabrasAsync(DataFile file, int pagina, CancellationToken ct)
    {
        var clave = $"ocr-palabras:{file.Id}:{pagina}";
        if (_cache.TryGetValue(clave, out List<PalabraOcr>? enCache)) return enCache;

        try
        {
            var bytes = await DescargarAsync(file, ct);
            if (bytes == null) return null;

            var ocr = await _db.OCRSetting.AsNoTracking()
                .FirstOrDefaultAsync(x => x.SettingCode == "DEFAULT" && x.PlatformCode == "AZURE", ct);
            if (ocr == null || string.IsNullOrWhiteSpace(ocr.ApiKey)) return null;

            var cliente = new DocumentIntelligenceClient(new Uri(ocr.Endpoint), new AzureKeyCredential(ocr.ApiKey));
            var esPdf = file.OriginalName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
            var opciones = new AnalyzeDocumentOptions(ocr.ModelId ?? "prebuilt-read", BinaryData.FromBytes(bytes));
            if (esPdf) opciones.Pages = pagina.ToString(CultureInfo.InvariantCulture);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(60));
            var op = await cliente.AnalyzeDocumentAsync(WaitUntil.Completed, opciones, cts.Token);
            var hoja = op.Value.Pages?.FirstOrDefault(p => p.PageNumber == pagina) ?? op.Value.Pages?.FirstOrDefault();
            if (hoja == null || hoja.Width is not float ancho || hoja.Height is not float alto || ancho <= 0 || alto <= 0) return null;

            var lista = new List<PalabraOcr>();
            foreach (var w in hoja.Words ?? (IReadOnlyList<DocumentWord>)Array.Empty<DocumentWord>())
            {
                var poly = w.Polygon;
                if (poly == null || poly.Count < 8) continue;
                double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
                for (int i = 0; i + 1 < poly.Count; i += 2)
                {
                    x0 = Math.Min(x0, poly[i]); x1 = Math.Max(x1, poly[i]);
                    y0 = Math.Min(y0, poly[i + 1]); y1 = Math.Max(y1, poly[i + 1]);
                }
                lista.Add(new PalabraOcr { Norm = Norm(w.Content), X0 = x0 / ancho, Y0 = y0 / alto, X1 = x1 / ancho, Y1 = y1 / alto });
            }
            _cache.Set(clave, lista, new MemoryCacheEntryOptions { SlidingExpiration = TimeSpan.FromHours(12), Size = 1 });
            return lista;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "[REQ-046o] No se pudo ubicar por OCR la hoja {Pagina} del documento {FileId}.", pagina, file.Id);
            return null;
        }
    }

    /// <summary>Los bytes del documento desde el blob privado (misma regla que DownloadCaseDocument).</summary>
    private async Task<byte[]?> DescargarAsync(DataFile file, CancellationToken ct)
    {
        var cfg = await _db.AzureBlobConf.AsNoTracking().FirstOrDefaultAsync(ct);
        if (cfg == null || string.IsNullOrWhiteSpace(cfg.ConnectionString)
            || !Uri.TryCreate(file.FileUri, UriKind.Absolute, out var uri)) return null;
        var ruta = uri.AbsolutePath.Trim('/');
        var corte = ruta.IndexOf('/');
        if (corte <= 0 || corte >= ruta.Length - 1) return null;
        var contenedor = ruta[..corte];
        if (!string.IsNullOrWhiteSpace(cfg.ContainerName) && !contenedor.Equals(cfg.ContainerName, StringComparison.OrdinalIgnoreCase)) return null;
        var blob = new BlobServiceClient(cfg.ConnectionString)
            .GetBlobContainerClient(contenedor)
            .GetBlobClient(Uri.UnescapeDataString(ruta[(corte + 1)..]));
        var r = await blob.DownloadContentAsync(ct);
        return r.Value.Content.ToArray();
    }
}
