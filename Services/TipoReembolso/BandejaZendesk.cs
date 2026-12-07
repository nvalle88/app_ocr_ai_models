using System.Globalization;
using System.Text;
using System.Text.Json;
using app_ocr_ai_models.Data;
using app_tramites.Services.Zendesk;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.TipoReembolso;

// =============================================================================
// La bandeja de Zendesk que se clasifica: por defecto la vista «RON -Total de Reembolsos por Gestionar»
// (parámetro VISTA_BANDEJA). Dos formas de traerla, las dos SOLO LECTURA:
//   · la vista directo por la API (GET /api/v2/views/{id}/tickets, de 100 en 100), y los nombres de los agentes con
//     /api/v2/users/show_many;
//   · el CSV que se exporta de esa vista (columnas «ID», «Número de Sobre», «Tipo de Reembolso»…).
// Y los documentos de cada sobre: TODOS los adjuntos de su ticket, de todos los comentarios (también los que suben los
// agentes; Néstor, 6-dic-2026), que se bajan para leerlos con OCR. Todo esto es solo lectura: aquí no se escribe en Zendesk.
// La cuenta de Zendesk es una sola y la comparten las integraciones de producción (700 pedidos por minuto para todos):
// además de esperar cuando Zendesk lo pide (429), se baja el ritmo si al cupo le queda menos del 40 %.
// =============================================================================

public sealed class TicketBandeja
{
    public long Ticket { get; set; }
    public string? NumeroSobre { get; set; }
    public string? Estado { get; set; }
    public string? Agente { get; set; }
    public string? Beneficiario { get; set; }
    public decimal? Valor { get; set; }
    public string? CategoriaZendesk { get; set; }
}

public sealed class BandejaZendesk
{
    private readonly ApplicationDbContext _db;
    private readonly ParametrosZendesk _zendesk;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<BandejaZendesk> _log;

    // Campos del formulario de reembolso (360000730692).
    public const long CampoBeneficiario = 360021773692, CampoValor = 360029155291;
    private const long CampoSobrePorDefecto = 360029154411, CampoTipoPorDefecto = 360029618432;
    public const string VistaPorDefecto = "360157274612";

    internal static readonly Dictionary<string, string> EstadoEs = new()
    {
        ["new"] = "Nuevo", ["open"] = "Abierto", ["pending"] = "Pendiente", ["hold"] = "En espera", ["solved"] = "Resuelto", ["closed"] = "Cerrado",
    };

    public BandejaZendesk(ApplicationDbContext db, ParametrosZendesk zendesk, IHttpClientFactory http, ILogger<BandejaZendesk> log)
    {
        _db = db; _zendesk = zendesk; _http = http; _log = log;
    }

    public async Task<string> VistaAsync(CancellationToken ct = default) =>
        await Parametro("VISTA_BANDEJA", ct) ?? VistaPorDefecto;

    private Task<string?> Parametro(string clave, CancellationToken ct) =>
        _db.Set<TipoReembolsoParametro>().AsNoTracking().Where(p => p.Clave == clave).Select(p => p.Valor).FirstOrDefaultAsync(ct);

    /// <summary>
    /// Los tickets de la vista (todos, o los primeros <paramref name="maximo"/>: deja de pedir páginas al juntarlos),
    /// con su sobre y el tipo que tienen hoy en Zendesk.
    /// </summary>
    public async Task<List<TicketBandeja>> LeerVistaAsync(string vista, CancellationToken ct = default, int? maximo = null)
    {
        if (!long.TryParse(vista, out _)) throw new ArgumentException("El id de la vista no es un número.", nameof(vista));
        var campoSobre = long.TryParse(await Parametro("CAMPO_ZENDESK_SOBRE", ct), out var cs) ? cs : CampoSobrePorDefecto;
        var campoTipo = long.TryParse(await Parametro("CODIGO_ZENDESK_TIPO", ct), out var cti) ? cti : CampoTipoPorDefecto;
        var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().ToListAsync(ct);
        var (token, raiz) = await _zendesk.ObtenerAsync(ParametrosZendesk.Reembolso, ct);
        using var cli = _http.CreateClient();
        cli.Timeout = TimeSpan.FromSeconds(60);
        cli.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + token);
        cli.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");

        var lista = new List<TicketBandeja>();
        // Zendesk pagina la vista por posición: si un ticket cambia de lugar mientras se lee, llega en dos páginas.
        var vistos = new HashSet<long>();
        var agentes = new Dictionary<long, List<TicketBandeja>>();
        string? url = $"{raiz}/api/v2/views/{vista}/tickets.json?per_page=100";
        var paginas = 0;
        while (url != null && paginas++ < 200 && (maximo is null || lista.Count < maximo))
        {
            using var doc = JsonDocument.Parse(await GetAsync(cli, url, ct));
            foreach (var t in doc.RootElement.GetProperty("tickets").EnumerateArray())
            {
                if (!vistos.Add(t.GetProperty("id").GetInt64())) continue;
                var it = new TicketBandeja
                {
                    Ticket = t.GetProperty("id").GetInt64(),
                    Estado = t.TryGetProperty("status", out var st) && st.GetString() is { } e ? EstadoEs.GetValueOrDefault(e, e) : null,
                };
                if (t.TryGetProperty("custom_fields", out var cf) && cf.ValueKind == JsonValueKind.Array)
                    foreach (var f in cf.EnumerateArray())
                    {
                        if (!f.TryGetProperty("id", out var id) || !f.TryGetProperty("value", out var v) || v.ValueKind == JsonValueKind.Null) continue;
                        var idc = id.GetInt64();
                        var txt = v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString();
                        if (idc == campoSobre) it.NumeroSobre = Sobre(txt);
                        else if (idc == campoTipo) it.CategoriaZendesk = CodigoDeTexto(txt, cats);
                        else if (idc == CampoBeneficiario) it.Beneficiario = Cortar(txt, 200);
                        else if (idc == CampoValor) it.Valor = Numero(txt);
                    }
                if (t.TryGetProperty("assignee_id", out var a) && a.ValueKind == JsonValueKind.Number)
                {
                    if (!agentes.TryGetValue(a.GetInt64(), out var l)) agentes[a.GetInt64()] = l = new();
                    l.Add(it);
                }
                lista.Add(it);
                if (maximo is int m && lista.Count >= m) break;
            }
            url = doc.RootElement.TryGetProperty("next_page", out var np) && np.ValueKind == JsonValueKind.String ? np.GetString() : null;
        }

        foreach (var lote in agentes.Keys.Chunk(100))
        {
            using var doc = JsonDocument.Parse(await GetAsync(cli, $"{raiz}/api/v2/users/show_many.json?ids={string.Join(",", lote)}", ct));
            foreach (var u in doc.RootElement.GetProperty("users").EnumerateArray())
                if (agentes.TryGetValue(u.GetProperty("id").GetInt64(), out var l))
                    foreach (var it in l) it.Agente = Cortar(u.TryGetProperty("name", out var n) ? n.GetString() : null, 200);
        }
        return lista;
    }

    private async Task<string> GetAsync(HttpClient cli, string url, CancellationToken ct, string que = "la bandeja")
    {
        using var resp = await PedirAsync(cli, url, que, ct);
        return await resp.Content.ReadAsStringAsync(ct);
    }

    // ------------------------------------------------------------------ el ticket del sobre

    private async Task<(long Sobre, long Tipo)> CamposSobreAsync(CancellationToken ct) =>
        (long.TryParse(await Parametro("CAMPO_ZENDESK_SOBRE", ct), out var cs) ? cs : CampoSobrePorDefecto,
         long.TryParse(await Parametro("CODIGO_ZENDESK_TIPO", ct), out var cti) ? cti : CampoTipoPorDefecto);

    private async Task<(HttpClient Cli, string Raiz)> ClienteAsync(int segundos, CancellationToken ct)
    {
        var (token, raiz) = await _zendesk.ObtenerAsync(ParametrosZendesk.Reembolso, ct);
        var cli = _http.CreateClient();
        cli.Timeout = TimeSpan.FromSeconds(segundos);
        cli.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + token);
        cli.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
        return (cli, raiz);
    }

    /// <summary>Un ticket con los campos del sobre (solo lectura). Null si el ticket no existe; lanza si Zendesk no responde.</summary>
    public async Task<TicketSobre?> TicketSobreAsync(long ticket, CancellationToken ct = default)
    {
        var (campoSobre, campoTipo) = await CamposSobreAsync(ct);
        var (cli, raiz) = await ClienteAsync(30, ct);
        using (cli)
        {
            using var resp = await PedirAsync(cli, $"{raiz}/api/v2/tickets/{ticket}.json", $"el ticket {ticket}", ct, aceptarNoExiste: true);
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return SobreZendesk.Leer(doc.RootElement.GetProperty("ticket"), campoSobre, campoTipo, EstadoEs);
        }
    }

    /// <summary>
    /// Los tickets cuyo campo «Número de Sobre» es este, del más nuevo al más viejo (búsqueda de Zendesk, solo lectura). Se
    /// queda solo con los que de verdad tienen ese sobre en el campo.
    /// </summary>
    public async Task<List<TicketSobre>> BuscarTicketsDelSobreAsync(string numeroSobre, CancellationToken ct = default)
    {
        var sobre = Sobre(numeroSobre);
        if (sobre is null || !sobre.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-')) return new();
        var (campoSobre, campoTipo) = await CamposSobreAsync(ct);
        var (cli, raiz) = await ClienteAsync(30, ct);
        using (cli)
        {
            var q = Uri.EscapeDataString($"type:ticket custom_field_{campoSobre}:\"{sobre}\"");
            using var doc = JsonDocument.Parse(await GetAsync(cli, $"{raiz}/api/v2/search.json?query={q}", ct, $"la búsqueda del sobre {sobre}"));
            if (!doc.RootElement.TryGetProperty("results", out var rs) || rs.ValueKind != JsonValueKind.Array) return new();
            return rs.EnumerateArray().Select(r => SobreZendesk.Leer(r, campoSobre, campoTipo, EstadoEs))
                     .Where(t => t.Ticket != 0 && t.NumeroSobre == sobre)
                     .OrderByDescending(t => t.CreadoUtc ?? DateTime.MinValue).ToList();
        }
    }

    // Hasta cuándo esperar antes del siguiente pedido, común a todas las corridas y pantallas de esta instancia.
    private static readonly object _cupoLock = new();
    private static DateTime _pausaHasta = DateTime.MinValue;

    /// <summary>
    /// Cuánto esperar antes del siguiente pedido según el cupo que informa Zendesk en cada respuesta: nada si queda el 40 %
    /// o más; si queda menos, hasta que el cupo se renueve (como mucho un minuto). Sin datos del cupo, nada.
    /// </summary>
    public static TimeSpan EsperaPorCupo(int? limite, int? quedan, int? reinicioSegundos)
    {
        if (limite is not int l || quedan is not int q || l <= 0 || q >= l * 0.4) return TimeSpan.Zero;
        return TimeSpan.FromSeconds(Math.Clamp(reinicioSegundos ?? 60, 1, 60));
    }

    private static int? Entero(HttpResponseMessage r, string nombre) =>
        r.Headers.TryGetValues(nombre, out var v) && int.TryParse(v.FirstOrDefault(), out var n) ? n : null;

    /// <summary>
    /// GET con hasta 3 esperas si Zendesk pide bajar el ritmo (429), y bajando el ritmo si al cupo le queda poco. Falla con
    /// un mensaje que dice qué se leía.
    /// </summary>
    private async Task<HttpResponseMessage> PedirAsync(HttpClient cli, string url, string que, CancellationToken ct, bool aceptarNoExiste = false)
    {
        for (var intento = 1; ; intento++)
        {
            TimeSpan antes;
            lock (_cupoLock) antes = _pausaHasta - DateTime.UtcNow;
            if (antes > TimeSpan.Zero) await Task.Delay(antes, ct);
            var resp = await cli.GetAsync(url, ct);
            var porCupo = EsperaPorCupo(Entero(resp, "ratelimit-limit") ?? Entero(resp, "X-Rate-Limit"),
                                        Entero(resp, "ratelimit-remaining") ?? Entero(resp, "X-Rate-Limit-Remaining"),
                                        Entero(resp, "ratelimit-reset"));
            if (porCupo > TimeSpan.Zero)
            {
                lock (_cupoLock) if (DateTime.UtcNow + porCupo > _pausaHasta) _pausaHasta = DateTime.UtcNow + porCupo;
                _log.LogInformation("Al cupo de Zendesk le queda poco: los próximos pedidos esperan {Segundos} s.", porCupo.TotalSeconds);
            }
            if ((int)resp.StatusCode == 429 && intento <= 3)
            {
                var espera = resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(30);
                resp.Dispose();
                _log.LogInformation("Zendesk pidió esperar {Segundos} s al leer {Que}.", espera.TotalSeconds, que);
                await Task.Delay(espera, ct);
                continue;
            }
            if (aceptarNoExiste && resp.StatusCode == System.Net.HttpStatusCode.NotFound) return resp;
            if (!resp.IsSuccessStatusCode)
            {
                var codigo = (int)resp.StatusCode;
                resp.Dispose();
                throw new InvalidOperationException($"Zendesk respondió {codigo} al leer {que}.");
            }
            return resp;
        }
    }

    // ------------------------------------------------------------------ documentos del sobre

    /// <summary>Un documento del sobre: un adjunto de su ticket (de cualquier comentario).</summary>
    public sealed record AdjuntoTicket(long Id, string Nombre, string Url, string Extension, long Tamano);

    /// <summary>Todos los adjuntos del ticket, de todos los comentarios (solo lectura; de 100 en 100 comentarios).</summary>
    public async Task<List<AdjuntoTicket>> AdjuntosDelTicketAsync(long ticket, CancellationToken ct = default)
    {
        var (token, raiz) = await _zendesk.ObtenerAsync(ParametrosZendesk.Reembolso, ct);
        using var cli = _http.CreateClient();
        cli.Timeout = TimeSpan.FromSeconds(60);
        cli.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + token);
        cli.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
        var res = new List<AdjuntoTicket>();
        string? url = $"{raiz}/api/v2/tickets/{ticket}/comments.json?per_page=100";
        for (var paginas = 0; url != null && paginas < 20; paginas++)
        {
            using var doc = JsonDocument.Parse(await GetAsync(cli, url, ct, $"los adjuntos del ticket {ticket}"));
            foreach (var a in Adjuntos(doc.RootElement))
                if (!res.Any(x => x.Id == a.Id)) res.Add(a);
            url = doc.RootElement.TryGetProperty("next_page", out var np) && np.ValueKind == JsonValueKind.String ? np.GetString() : null;
        }
        return res;
    }

    /// <summary>Baja un adjunto. Zendesk lo redirige a su almacenamiento con una dirección firmada.</summary>
    public async Task<byte[]> DescargarAdjuntoAsync(AdjuntoTicket adjunto, CancellationToken ct = default)
    {
        var (token, _) = await _zendesk.ObtenerAsync(ParametrosZendesk.Reembolso, ct);
        using var cli = _http.CreateClient();
        cli.Timeout = TimeSpan.FromSeconds(120);
        cli.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + token);
        using var resp = await PedirAsync(cli, adjunto.Url, $"el adjunto «{adjunto.Nombre}»", ct);
        return await resp.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>
    /// Los adjuntos de todos los comentarios de una página de comentarios: del cliente y de los agentes. Se saltan los
    /// vacíos, los que no traen dirección y los repetidos (el mismo adjunto citado en otro comentario).
    /// </summary>
    public static List<AdjuntoTicket> Adjuntos(JsonElement raiz)
    {
        var res = new List<AdjuntoTicket>();
        if (!raiz.TryGetProperty("comments", out var cs) || cs.ValueKind != JsonValueKind.Array) return res;
        foreach (var c in cs.EnumerateArray())
        {
            if (!c.TryGetProperty("attachments", out var ads) || ads.ValueKind != JsonValueKind.Array) continue;
            foreach (var ad in ads.EnumerateArray())
            {
                var url = ad.TryGetProperty("content_url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                var tamano = ad.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0;
                if (string.IsNullOrWhiteSpace(url) || tamano <= 0) continue;
                var nombre = (ad.TryGetProperty("file_name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null) ?? "documento";
                var tipo = ad.TryGetProperty("content_type", out var ty) && ty.ValueKind == JsonValueKind.String ? ty.GetString() : null;
                var id = ad.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number ? i.GetInt64() : 0;
                if (id != 0 && res.Any(x => x.Id == id)) continue;
                res.Add(new AdjuntoTicket(id, nombre, url, Extension(nombre, tipo), tamano));
            }
        }
        return res;
    }

    /// <summary>La extensión del nombre; si no trae, la del tipo de archivo. Sin ninguna, PDF (como los sobres en M-Files).</summary>
    public static string Extension(string nombre, string? tipo)
    {
        var ext = Path.GetExtension(nombre);
        if (!string.IsNullOrEmpty(ext) && ext.Length <= 6) return ext.ToLowerInvariant();
        return (tipo ?? "").ToLowerInvariant() switch
        {
            "image/jpeg" or "image/jpg" => ".jpg",
            "image/png" => ".png",
            "image/tiff" => ".tif",
            "image/heic" or "image/heif" => ".heic",
            "text/xml" or "application/xml" => ".xml",
            _ => ".pdf",
        };
    }

    /// <summary>
    /// El CSV exportado de la vista. Busca las columnas por su nombre (sin importar tildes ni mayúsculas): ID, Número de
    /// Sobre, Estado del ticket, Agente asignado, Nombre y Apellido del Beneficiario, Valor Presentado…, Tipo de Reembolso.
    /// </summary>
    public async Task<List<TicketBandeja>> LeerCsvAsync(Stream csv, CancellationToken ct = default)
    {
        var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().ToListAsync(ct);
        using var sr = new StreamReader(csv, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return LeerCsv(await sr.ReadToEndAsync(ct), cats);
    }

    public static List<TicketBandeja> LeerCsv(string texto, IReadOnlyCollection<TipoReembolsoCategoria> cats)
    {
        var filas = Csv(texto, texto.Split('\n')[0].Count(c => c == ';') > texto.Split('\n')[0].Count(c => c == ',') ? ';' : ',');
        if (filas.Count == 0) return new();
        var cab = filas[0].Select(h => MotorTipoReembolso.Normalizar(h).Trim()).ToList();
        int Col(Func<string, bool> f) => cab.FindIndex(h => f(h));
        var cId = Col(h => h == "id");
        var cSobre = Col(h => h.Contains("numero de sobre"));
        var cEstado = Col(h => h.StartsWith("estado del ticket"));
        var cAgente = Col(h => h.StartsWith("agente asignado"));
        var cBenef = Col(h => h.Contains("beneficiario"));
        var cValor = Col(h => h.StartsWith("valor presentado"));
        var cTipo = Col(h => h == "tipo de reembolso");
        if (cId < 0) throw new InvalidOperationException("El CSV no tiene la columna «ID». Expórtalo desde la vista de Zendesk.");

        string? Celda(List<string> f, int i) => i >= 0 && i < f.Count && !string.IsNullOrWhiteSpace(f[i]) && f[i].Trim() != "-" ? f[i].Trim() : null;
        var lista = new List<TicketBandeja>();
        foreach (var f in filas.Skip(1))
        {
            if (!long.TryParse(Celda(f, cId)?.TrimStart('#'), out var id)) continue;
            lista.Add(new TicketBandeja
            {
                Ticket = id, NumeroSobre = Sobre(Celda(f, cSobre)), Estado = Cortar(Celda(f, cEstado), 15),
                Agente = Cortar(Celda(f, cAgente), 200), Beneficiario = Cortar(Celda(f, cBenef), 200),
                Valor = Numero(Celda(f, cValor)), CategoriaZendesk = CodigoDeTexto(Celda(f, cTipo), cats),
            });
        }
        return lista.GroupBy(x => x.Ticket).Select(g => g.First()).ToList();
    }

    /// <summary>
    /// Del valor del campo («hospital_del_dia_hh») o de su nombre visible en el CSV («Hospital del día HH») al código.
    /// </summary>
    public static string? CodigoDeTexto(string? texto, IEnumerable<TipoReembolsoCategoria> cats)
    {
        if (string.IsNullOrWhiteSpace(texto)) return null;
        static string N(string x) => string.Join(' ', new string(MotorTipoReembolso.Normalizar(x.Replace('_', ' ')).Where(ch => !char.IsDigit(ch)).ToArray())
                                       .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var t = N(texto);
        foreach (var c in cats)
            if (N(c.ValorZendesk) == t || N(c.Nombre) == t || N(c.Codigo) == t) return c.Codigo;
        return null;
    }

    /// <summary>Una fecha de Zendesk («2026-12-07T15:04:26Z») en UTC; null si no viene o no se entiende.</summary>
    public static DateTime? FechaUtc(JsonElement t, string campo) =>
        t.TryGetProperty(campo, out var v) && v.ValueKind == JsonValueKind.String
        && DateTime.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var f)
            ? DateTime.SpecifyKind(f, DateTimeKind.Utc) : null;

    private static string? Sobre(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim().ToUpperInvariant();
        return s.Length is >= 4 and <= 20 ? s : null;
    }

    /// <summary>«46,54», «46.54», «1.234,50» o «1,234.50».</summary>
    public static decimal? Numero(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim().Replace("$", "").Replace(" ", "");
        var coma = s.LastIndexOf(','); var punto = s.LastIndexOf('.');
        if (coma > punto) s = s.Replace(".", "").Replace(',', '.');
        else s = s.Replace(",", "");
        return decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    /// <summary>CSV con comillas (RFC 4180): campos entre comillas con separadores, saltos de línea y "" dentro.</summary>
    public static List<List<string>> Csv(string texto, char sep = ',')
    {
        var filas = new List<List<string>>(); var fila = new List<string>(); var campo = new StringBuilder(); var comillas = false;
        for (var i = 0; i < texto.Length; i++)
        {
            var c = texto[i];
            if (comillas)
            {
                if (c == '"' && i + 1 < texto.Length && texto[i + 1] == '"') { campo.Append('"'); i++; }
                else if (c == '"') comillas = false;
                else campo.Append(c);
            }
            else if (c == '"') comillas = true;
            else if (c == sep) { fila.Add(campo.ToString()); campo.Clear(); }
            else if (c == '\n') { fila.Add(campo.ToString()); campo.Clear(); filas.Add(fila); fila = new(); }
            else if (c != '\r') campo.Append(c);
        }
        if (campo.Length > 0 || fila.Count > 0) { fila.Add(campo.ToString()); filas.Add(fila); }
        return filas.Where(f => f.Any(x => x.Length > 0)).ToList();
    }

    private static string? Cortar(string? s, int n) => s is null ? null : s.Length <= n ? s : s[..n];
}
