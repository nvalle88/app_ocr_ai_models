using System.Text.Json;
using System.Text.RegularExpressions;
using app_ocr_ai_models.Services.Sobres;
using app_tramites.Services.Zendesk;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.Afiliado;

// =============================================================================
// El ticket de visación del contrato en Zendesk, leído para mostrarlo EN Nexus (no para mandar al auditor a Zendesk): la
// declaración firmada en PDF (leída con LectorDeclaracionPdf), los demás documentos y lo que escribió quien visó. Medido el
// 23-oct-2026 en 300 tickets: los de 2024–2026 traen 1 o 2 PDF y casi solo plantillas; los de 2022–2023 eran hilos de correo
// con cédulas, certificados y escaneados (hasta 13 adjuntos). Un ticket ya cerrado no cambia: se guarda 12 horas.
// =============================================================================

public sealed class DocumentoVisacion
{
    public long Id { get; set; }
    public string Nombre { get; set; } = "";
    /// <summary>«Declaración de preexistencias», «Información médica de importancia»… o vacío si no es del formulario.</summary>
    public string Titulo { get; set; } = "";
    public string? Tipo { get; set; }
    public long Tamano { get; set; }
    public int Hojas { get; set; }
    /// <summary>preexistencias | informacion | nuevo | escaneado | otro | imagen | no_leido.</summary>
    public string Forma { get; set; } = "no_leido";
    public bool EsDelFormulario => Forma is "preexistencias" or "informacion" or "nuevo";
}

public sealed class NotaVisacion
{
    public DateTime Cuando { get; set; }
    public string? Autor { get; set; }
    public string Texto { get; set; } = "";
}

public sealed class TicketVisacionLeido
{
    public long Ticket { get; set; }
    public string Asunto { get; set; } = "";
    public DateTime Creado { get; set; }
    /// <summary>Visación | Inclusión de beneficiario | No se envió a visar.</summary>
    public string Tipo { get; set; } = "Visación";
    /// <summary>El contrato que dice el ticket (vacío si no lo dice): puede ser otro contrato del paciente.</summary>
    public string? ContratoDelTicket { get; set; }
    public List<DocumentoVisacion> Documentos { get; set; } = new();
    /// <summary>Lo que escribió alguien (no las plantillas del proceso), del más viejo al más nuevo.</summary>
    public List<NotaVisacion> Notas { get; set; } = new();
    /// <summary>Quien visó cerró el proceso («hemos concluido…», «hemos ingresado las enfermedades…»).</summary>
    public bool Concluida { get; set; }
    public DateTime? ConcluidaEl { get; set; }
    /// <summary>La declaración del formulario viejo, leída del PDF. Null si el ticket no lo trae (o es el nuevo, que está en las tablas).</summary>
    public DeclaracionPdf? Declaracion { get; set; }
}

public sealed class VisacionZendeskService
{
    private readonly VinculoSobreService _vinculo;
    private readonly ParametrosZendesk _zendesk;
    private readonly IHttpClientFactory _http;
    private readonly IMemoryCache _cache;
    private readonly ILogger<VisacionZendeskService> _log;
    private static readonly TimeSpan Vida = TimeSpan.FromHours(12);
    private const int MaxPdfLeidos = 6;
    private const long MaxBytesPdf = 8 * 1024 * 1024;

    public VisacionZendeskService(VinculoSobreService vinculo, ParametrosZendesk zendesk, IHttpClientFactory http, IMemoryCache cache, ILogger<VisacionZendeskService> log)
    {
        _vinculo = vinculo; _zendesk = zendesk; _http = http; _cache = cache; _log = log;
    }

    /// <summary>
    /// Los tickets de visación del contrato, leídos (hasta 3, del más nuevo). Los de otros contratos del paciente van aparte
    /// (<see cref="DeOtrosContratosAsync"/>). <paramref name="nombresDelContrato"/>: los beneficiarios en Armonix, por si el PDF
    /// no trae la cabecera. Null si Zendesk no respondió; vacío si no hay ticket.
    /// </summary>
    public async Task<List<TicketVisacionLeido>?> DelContratoAsync(string producto, int contrato, IReadOnlyList<string>? nombresDelContrato,
                                                                 CancellationToken ct, bool forzar = false)
    {
        var tickets = await _vinculo.TicketsDeVisacionAsync(producto, contrato, ct, forzar);
        if (tickets == null) return null;
        var leidos = await Task.WhenAll(tickets.Take(3).Select(t => LeerAsync(t, nombresDelContrato, ct, forzar)));
        if (leidos.Any(l => l == null)) return null;
        return leidos.Select(l => l!).OrderByDescending(l => l.Creado).ToList();
    }

    /// <summary>Cuántas declaraciones de otros contratos se leen (las más nuevas); las demás se cuentan.</summary>
    public const int MaxOtrosContratos = 4;

    /// <summary>
    /// Las declaraciones del paciente en OTROS contratos: los tickets de visación con su cédula que no son del contrato del caso
    /// (incluidos los que no dicen su contrato), leídos hasta <see cref="MaxOtrosContratos"/>, de la más nueva. Total: cuántos
    /// hay. Vacío si no tiene cédula o no hay; null si Zendesk no respondió.
    /// </summary>
    public async Task<(List<TicketVisacionLeido> Leidos, int Total)?> DeOtrosContratosAsync(string? cedulaPaciente, int contratoCaso,
                                                                                           CancellationToken ct, bool forzar = false)
    {
        if (string.IsNullOrWhiteSpace(cedulaPaciente)) return (new(), 0);
        var tickets = await _vinculo.TicketsDeVisacionPorCedulaAsync(cedulaPaciente, ct, forzar);
        if (tickets == null) return null;
        var caso = contratoCaso.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var otros = tickets.Where(t => t.Contrato != caso).OrderByDescending(t => t.Creado).ToList();
        var leidos = await Task.WhenAll(otros.Take(MaxOtrosContratos).Select(t => LeerAsync(t, null, ct, forzar)));
        return (leidos.Where(l => l != null).Select(l => l!).ToList(), otros.Count);
    }

    private static readonly Regex Plantilla = new(
        @"hemos concluido con el proceso|hemos ingresado las enfermedades|Ticket actualizado con datos|Creado con datos de|Resumen de Declaraci|"
        + @"Listado de [Bb]eneficiarios|^Visaci[oó]nes? 2\.0$|adjunto (los )?doc|Se adjunta(n)? (los )?documentos|Email was read|"
        + @"^(Proceso de visaci[oó]n concluido|Visaci[oó]n concluida|Se concluye (el )?proceso de visaci[oó]n)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex Cierre = new(
        @"hemos concluido con el proceso|hemos ingresado las enfermedades|proceso de visaci[oó]n concluido|visaci[oó]n concluida|se concluye (el )?proceso de visaci[oó]n",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    private async Task<TicketVisacionLeido?> LeerAsync(VinculoSobreService.TicketVisacion t, IReadOnlyList<string>? nombres, CancellationToken ct, bool forzar)
    {
        var clave = $"zd-visa-leido:v1:{t.Ticket}";
        if (!forzar && _cache.TryGetValue(clave, out TicketVisacionLeido? guardado) && guardado != null) return guardado;
        try
        {
            var (token, raiz) = await _zendesk.ObtenerAsync(ParametrosZendesk.Reembolso, ct);
            using var cli = _http.CreateClient();
            cli.Timeout = TimeSpan.FromSeconds(25);
            cli.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + token);
            var r = await cli.GetAsync($"{raiz}/api/v2/tickets/{t.Ticket}/comments.json?include=users", ct);
            if (!r.IsSuccessStatusCode)
            {
                _log.LogWarning("Zendesk respondió {Estado} al leer el ticket de visación {Ticket}.", (int)r.StatusCode, t.Ticket);
                return null;
            }
            var leido = new TicketVisacionLeido { Ticket = t.Ticket, Asunto = t.Asunto, Creado = t.Creado, Tipo = TipoDe(t.Asunto), ContratoDelTicket = t.Contrato };
            var pdfs = new List<(DocumentoVisacion Doc, string Url)>();
            using (var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct)))
            {
                var autores = new Dictionary<long, string>();
                if (d.RootElement.TryGetProperty("users", out var us) && us.ValueKind == JsonValueKind.Array)
                    foreach (var u in us.EnumerateArray())
                        if (u.TryGetProperty("id", out var id) && u.TryGetProperty("name", out var nm)) autores[id.GetInt64()] = nm.GetString() ?? "";
                if (d.RootElement.TryGetProperty("comments", out var cs) && cs.ValueKind == JsonValueKind.Array)
                    foreach (var c in cs.EnumerateArray())
                    {
                        var cuando = c.TryGetProperty("created_at", out var f) && f.TryGetDateTime(out var dt) ? dt : t.Creado;
                        var texto = Limpiar(c.TryGetProperty("plain_body", out var pb) ? pb.GetString() : null);
                        if (Cierre.IsMatch(texto)) { leido.Concluida = true; leido.ConcluidaEl = cuando; }
                        texto = SinFirma(texto);
                        if (texto.Length >= 25 && !Plantilla.IsMatch(texto))
                            leido.Notas.Add(new NotaVisacion
                            {
                                Cuando = cuando, Texto = texto.Length > 1200 ? texto[..1200] + "…" : texto,
                                Autor = c.TryGetProperty("author_id", out var a) && a.ValueKind == JsonValueKind.Number && autores.TryGetValue(a.GetInt64(), out var n) ? n : null,
                            });
                        if (!c.TryGetProperty("attachments", out var ads) || ads.ValueKind != JsonValueKind.Array) continue;
                        foreach (var ad in ads.EnumerateArray())
                        {
                            var doc = new DocumentoVisacion
                            {
                                Id = ad.TryGetProperty("id", out var aid) ? aid.GetInt64() : 0,
                                Nombre = ad.TryGetProperty("file_name", out var fn) ? fn.GetString() ?? "" : "",
                                Tipo = ad.TryGetProperty("content_type", out var ctp) ? ctp.GetString() : null,
                                Tamano = ad.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : 0,
                            };
                            var url = ad.TryGetProperty("content_url", out var cu) ? cu.GetString() : null;
                            if (doc.Id == 0 || string.IsNullOrWhiteSpace(url)) continue;
                            _vinculo.RecordarAdjunto(t.Ticket, doc.Id, url!, doc.Tipo, doc.Nombre);   // abrirlo no vuelve a leer el ticket
                            leido.Documentos.Add(doc);
                            var esPdf = (doc.Tipo ?? "").StartsWith("application/pdf", StringComparison.OrdinalIgnoreCase) || doc.Nombre.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);
                            if (!esPdf) doc.Forma = (doc.Tipo ?? "").StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? "imagen" : "otro";
                            else if (doc.Tamano <= MaxBytesPdf && pdfs.Count < MaxPdfLeidos) pdfs.Add((doc, url!));
                        }
                    }
            }

            // Los PDF a la vez (son 1 o 2 casi siempre): su texto dice qué son y, si es el formulario viejo, qué se declaró.
            var lecturas = await Task.WhenAll(pdfs.Select(async p =>
            {
                try
                {
                    var bytes = await cli.GetByteArrayAsync(p.Url, ct);   // Zendesk redirige a una URL firmada; el token no viaja en ella
                    var lineas = LectorDeclaracionPdf.Lineas(bytes);
                    p.Doc.Forma = LectorDeclaracionPdf.Forma(lineas);
                    p.Doc.Hojas = lineas.Count > 0 ? lineas.Max(l => l.Hoja) : 0;
                    p.Doc.Titulo = LectorDeclaracionPdf.TituloDe(p.Doc.Forma);
                    return (p.Doc.Forma, (IReadOnlyList<LineaPdf>)lineas);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _log.LogWarning(ex, "No se pudo leer el PDF {Adjunto} del ticket de visación {Ticket}.", p.Doc.Id, t.Ticket);
                    p.Doc.Forma = "no_leido";
                    return ("no_leido", (IReadOnlyList<LineaPdf>)Array.Empty<LineaPdf>());
                }
            }));
            leido.Declaracion = LectorDeclaracionPdf.Leer(lecturas.ToList(), nombres);
            _cache.Set(clave, leido, Vida);
            return leido;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "No se pudo leer el ticket de visación {Ticket}.", t.Ticket);
            return null;
        }
    }

    public static string TipoDe(string asunto) =>
        Regex.IsMatch(asunto, @"NO SE ENV", RegexOptions.IgnoreCase) ? "No se envió a visar"
        : Regex.IsMatch(asunto, @"INCLUSI[OÓ]N", RegexOptions.IgnoreCase) ? "Inclusión de beneficiario"
        : "Visación";

    /// <summary>El plain_body de Zendesk con sus entidades («&amp;nbsp;») y espacios de sobra, como texto de una línea por párrafo.</summary>
    public static string Limpiar(string? txt)
    {
        if (string.IsNullOrWhiteSpace(txt)) return "";
        var t = System.Net.WebUtility.HtmlDecode(txt).Replace(' ', ' ');
        t = Regex.Replace(t, @"[ \t]+", " ", RegexOptions.None, TimeSpan.FromSeconds(1));
        t = Regex.Replace(t, @"\s*\n\s*", "\n", RegexOptions.None, TimeSpan.FromSeconds(1));
        return t.Trim();
    }

    // El pie de un correo: el aviso de confidencialidad, «Antes de imprimir…», los teléfonos de las oficinas.
    private static readonly Regex PieDeCorreo = new(
        @"(?i)(COMUNICACI[ÓO]N CONFIDENCIAL|CONFIDENTIAL AND PRIVILEGED|AVISO DE CONFIDENCIALIDAD|Antes de imprimir|Este (correo|mensaje) (electr[óo]nico )?y sus anexos|Servicio al Cliente:\s*\(?\d|Oficinas Administrativas)",
        RegexOptions.None, TimeSpan.FromSeconds(1));
    // La despedida que abre la firma.
    private static readonly Regex Despedida = new(@"(?i)\b(saludos( cordiales)?|atentamente|cordialmente|un saludo)\s*[,.]?", RegexOptions.None, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Un mensaje del ticket sin la firma de quien lo mandó: se corta en la despedida («Saludos,») si después viene el pie del
    /// correo (el aviso de confidencialidad, los teléfonos de las oficinas) a menos de 400 letras; si no, en el pie. Sin pie, igual.
    /// </summary>
    public static string SinFirma(string texto)
    {
        if (string.IsNullOrEmpty(texto)) return texto;
        var pie = PieDeCorreo.Match(texto);
        if (!pie.Success) return texto;
        var corte = pie.Index;
        var desp = Despedida.Matches(texto[..pie.Index]).LastOrDefault();
        if (desp != null && desp.Index > 0 && pie.Index - desp.Index <= 400) corte = desp.Index;   // una firma no es más larga
        return texto[..corte].TrimEnd(' ', '\n', ',', '-', '—');
    }
}
