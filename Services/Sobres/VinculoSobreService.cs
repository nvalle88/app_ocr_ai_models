using System.Text.Json;
using System.Text.RegularExpressions;
using app_tramites.Services.Zendesk;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.Sobres;

// ============================================================
// REQ-046n — ¿Este sobre COMPLETA a uno anterior? + su atención en Zendesk.
//
// Cuando al afiliado le devuelven un reembolso y lo completa desde la App, sale
// un sobre NUEVO que apunta al anterior. El vínculo NO está en bdd_Salud_Consultas:
// está en bdd_MessageBroker.dbo.Sobre, con la marca CompletaReembolsoAnterior y el
// número del anterior en la nota interna, con formato fijo:
//   "Reembolso completando el sobre- [#NA-2959930], número de ticket- [#9608094]."
// Medido (29-sep-2026, 60 días): 5,1 % de los sobres completan otro; el número se lee
// en el 100 %; y el 20,4 % trae el prefijo "Documentos no recuperados-" = llegó SIN
// los documentos del anterior (api-liquidaciones no los encontró en M-Files).
//
// Zendesk va POR SERVICIO: API de la instancia de reembolso con las credenciales de
// Saludsa.Administracion.ParametroServicioWeb (ParametrosZendesk), lo mismo que la tool
// del chat. A diferencia del chat del afiliado, aquí SÍ van las notas internas: el
// motivo de una devolución suele estar ahí y esto lo lee el auditor, no el afiliado.
// ============================================================

public sealed class VinculoSobreService
{
    private static readonly Regex RxCompleta =
        new(@"completando el sobre-\s*\[#(?<sobre>NA-\d+)\](?:.*?ticket-\s*\[#(?<ticket>\d+)\])?",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly Regex RxCoordinacion =
        new(@"coordinacion creado desde\s+(?<sobre>NA-\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    // Otro ticket o sobre NOMBRADO en la atención ("los documentos reposan en el Ticket #9608249",
    // "revisar el NA-2953239"). Número de ticket: 7-8 dígitos tras "ticket" o "#"; así no se
    // confunde con la carta de autorización ("N° 6923575") ni con un teléfono.
    private static readonly Regex RxTicketMencionado =
        new(@"(?:\bticket\b[^\d\n]{0,12}|#\s?)(?<t>\d{7,8})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly Regex RxSobreMencionado =
        new(@"\bNA-\d{6,8}\b", RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    // Devolución por documentos DENTRO del mismo ticket (sin sobre nuevo): el texto estándar del
    // ejecutivo. Sobre el texto normalizado (sin tildes, mayúsculas).
    private static readonly Regex RxPideDocumentos =
        new(@"REQUIERE\s+(?:LOS|LAS)\s+SIGUIENTES|SE\s+ENCUENTRA[N]?\s+INCOMPLET|(?:DOCUMENTOS|DOCUMENTACION)\s+(?:FALTANTE|INCOMPLETA)|NECESITAMOS\s+(?:EL|LA|LOS|LAS)\s+SIGUIENTE|PARA\s+CONTINUAR\s+CON\s+EL\s+ANALISIS",
            RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    // ...y la respuesta anotada por el ejecutivo ("Cliente me adjunta lo solicitado").
    private static readonly Regex RxRespondeDocumentos =
        new(@"\b(?:ADJUNTA|ENVIA|ENVIO|REMITE|ENTREGA|REMITIO|ENVIADO)\w*\b[\s\S]{0,40}?\b(?:SOLICITADO|FALTANTE|DOCUMENT|REQUERID)",
            RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private const int MaxTicketsMencionados = 3;

    private readonly IConfiguration _config;
    private readonly ParametrosZendesk _zendesk;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<VinculoSobreService> _log;

    private readonly Microsoft.Extensions.Caching.Memory.IMemoryCache _cache;
    private static readonly TimeSpan VidaCache = TimeSpan.FromMinutes(30);
    private static string ClavePermitidos(string numeroSobre) => "zd-permitidos:" + numeroSobre.Trim().ToUpperInvariant();
    private static string ClaveAdjunto(long ticket, long adjunto) => $"zd-adj:{ticket}:{adjunto}";

    public VinculoSobreService(IConfiguration config, ParametrosZendesk zendesk, IHttpClientFactory http,
                               Microsoft.Extensions.Caching.Memory.IMemoryCache cache, ILogger<VinculoSobreService> log)
    {
        _config = config; _zendesk = zendesk; _http = http; _cache = cache; _log = log;
    }

    /// <summary>
    /// Solo el broker (rápido, sin Zendesk): ¿completa a otro?, cuál, su ticket y si
    /// llegaron sus documentos. Es lo que se muestra en el resultado de la búsqueda.
    /// </summary>
    public async Task<VinculoSobre?> LeerVinculoAsync(string? numeroSobre, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(numeroSobre)) return null;
        var fila = await LeerBrokerAsync(numeroSobre.Trim(), ct);
        if (fila == null) return null;

        var v = new VinculoSobre
        {
            NumeroSobre  = fila.NumeroSobre,
            Ticket       = fila.Ticket,
            EstadoBroker = fila.Estado,
            Recibido     = fila.FechaCreacion
        };
        var nota = fila.NotaInterna ?? "";
        if (fila.CompletaAnterior)
        {
            var m = RxCompleta.Match(nota);
            v.CompletaAnterior = true;
            v.SobreAnterior    = m.Success ? m.Groups["sobre"].Value.ToUpperInvariant() : null;
            v.TicketAnterior   = m.Success && long.TryParse(m.Groups["ticket"].Value, out var t) ? t : null;
            v.DocumentosAnteriorRecuperados = !nota.TrimStart().StartsWith("Documentos no recuperados", StringComparison.OrdinalIgnoreCase);
        }
        var mc = RxCoordinacion.Match(nota);
        if (mc.Success) v.CoordinacionDesde = mc.Groups["sobre"].Value.ToUpperInvariant();

        // El anterior puede, a su vez, completar a otro (4 % de los vínculos, hasta 3 saltos).
        if (v.SobreAnterior != null)
        {
            var ant = await LeerBrokerAsync(v.SobreAnterior, ct);
            if (ant != null)
            {
                v.TicketAnterior ??= ant.Ticket;
                v.AnteriorRecibido = ant.FechaCreacion;
                if (ant.CompletaAnterior)
                {
                    var m2 = RxCompleta.Match(ant.NotaInterna ?? "");
                    if (m2.Success) v.AnteriorCompletaA = m2.Groups["sobre"].Value.ToUpperInvariant();
                }
            }
        }
        return v;
    }

    /// <summary>
    /// Vínculo + atención en Zendesk de los dos tickets (el del sobre y el del anterior),
    /// CON notas internas. Las dos lecturas de Zendesk van en paralelo.
    /// </summary>
    public async Task<VinculoSobre?> ResolverAsync(string? numeroSobre, CancellationToken ct = default)
    {
        var v = await LeerVinculoAsync(numeroSobre, ct);
        if (v == null) return null;

        var tActual   = v.Ticket is long ta ? LeerTicketAsync(ta, ct) : Task.FromResult<TicketZendesk?>(null);
        var tAnterior = v.TicketAnterior is long tb ? LeerTicketAsync(tb, ct) : Task.FromResult<TicketZendesk?>(null);
        await Task.WhenAll(tActual, tAnterior);
        v.ZendeskActual   = tActual.Result;
        v.ZendeskAnterior = tAnterior.Result;

        // Lo que la atención de ESTE sobre nombra: otros tickets (p. ej. la autorización
        // hospitalaria donde "reposan los documentos") y otros sobres. Se traen a la vez.
        if (v.ZendeskActual != null)
        {
            v.Mencionados = v.ZendeskActual.Menciones
                .Where(m => (m.Ticket == null || (m.Ticket != v.Ticket && m.Ticket != v.TicketAnterior))
                         && (m.Sobre == null || (!m.Sobre.Equals(v.NumeroSobre, StringComparison.OrdinalIgnoreCase)
                                                 && !m.Sobre.Equals(v.SobreAnterior, StringComparison.OrdinalIgnoreCase))))
                .ToList();
            v.PidioDocumentos = v.ZendeskActual.PidioDocumentos;
            var tickets = v.Mencionados.Where(m => m.Ticket != null).Select(m => m.Ticket!.Value).Distinct().Take(MaxTicketsMencionados).ToList();
            // cada ticket mencionado se lee de Zendesk y, a la vez, se busca si es el de otro SOBRE (broker)
            var lecturas = tickets.Select(async t =>
            {
                var leido = await LeerTicketAsync(t, ct);
                if (leido != null) leido.SobreDelTicket = await LeerSobrePorTicketAsync(t, ct);
                return leido;
            }).ToList();
            await Task.WhenAll(lecturas);
            v.ZendeskMencionados = lecturas.Select(l => l.Result).Where(t => t != null).Select(t => t!).ToList();
        }
        // Qué tickets puede abrir este sobre (sus adjuntos): el propio, el anterior y los mencionados.
        var permitidos = new HashSet<long>(v.ZendeskMencionados.Select(t => t.Id));
        if (v.Ticket is long p1) permitidos.Add(p1);
        if (v.TicketAnterior is long p2) permitidos.Add(p2);
        _cache.Set(ClavePermitidos(v.NumeroSobre), permitidos, VidaCache);
        v.ConsultadoEn    = DateTime.UtcNow;
        return v;
    }

    /// <summary>
    /// Abre un adjunto de Zendesk A PEDIDO del auditor, pasando por el servidor (el token
    /// nunca sale al navegador). Solo sirve adjuntos del ticket del sobre o del de su
    /// anterior: con un número de ticket cualquiera no se puede leer otro expediente.
    /// Devuelve null si el ticket/adjunto no corresponde al sobre.
    /// </summary>
    public async Task<(HttpResponseMessage Respuesta, string Tipo, string Nombre)?> AbrirAdjuntoAsync(
        string numeroSobre, long ticket, long adjunto, CancellationToken ct = default)
    {
        // Qué tickets puede abrir este sobre: lo dejó en caché la última lectura de su atención
        // (el propio, el anterior y los mencionados). Si no está, se resuelve de nuevo aquí:
        // nunca vale lo que diga el navegador.
        if (!_cache.TryGetValue(ClavePermitidos(numeroSobre), out HashSet<long>? permitidos) || permitidos == null || !permitidos.Contains(ticket))
        {
            var v = await LeerVinculoAsync(numeroSobre, ct);
            if (v == null) return null;
            if (v.Ticket != ticket && v.TicketAnterior != ticket)
            {
                // Un ticket MENCIONADO en la atención del sobre también vale (ahí suelen estar los
                // documentos); se comprueba releyendo el ticket del sobre.
                var propio = v.Ticket is long tp ? await LeerTicketAsync(tp, ct) : null;
                if (propio == null || !propio.Menciones.Any(m => m.Ticket == ticket)) return null;
            }
        }

        return await AbrirAdjuntoDelTicketAsync(ticket, adjunto, ct);
    }

    /// <summary>Guarda la dirección de un adjunto ya leído: abrirlo después no vuelve a consultar el ticket.</summary>
    public void RecordarAdjunto(long ticket, long adjunto, string url, string? tipo, string? nombre) =>
        _cache.Set(ClaveAdjunto(ticket, adjunto), (url, tipo, nombre), VidaCache);

    /// <summary>
    /// Abre un adjunto que esté EN ese ticket, pasando por el servidor (el token no sale al navegador). Quien lo llama ya
    /// comprobó que el ticket le corresponde (el del sobre, o el de visación del contrato del caso). Null si no está.
    /// </summary>
    public async Task<(HttpResponseMessage Respuesta, string Tipo, string Nombre)?> AbrirAdjuntoDelTicketAsync(
        long ticket, long adjunto, CancellationToken ct = default)
    {
        var (token, raiz) = await _zendesk.ObtenerAsync(ParametrosZendesk.Reembolso, ct);
        var cli = _http.CreateClient();
        cli.Timeout = TimeSpan.FromSeconds(60);
        cli.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + token);

        // El adjunto tiene que estar EN ese ticket. Al leer el ticket ya se guardó su dirección
        // (así abrir un documento no repite la consulta a Zendesk: 78 KB tardaban 1,4 s); si no
        // está en caché, se busca en sus comentarios.
        string? url = null, tipo = null, nombre = null;
        if (_cache.TryGetValue(ClaveAdjunto(ticket, adjunto), out (string Url, string? Tipo, string? Nombre) guardado))
            (url, tipo, nombre) = guardado;
        else
        {
            var rc = await cli.GetAsync($"{raiz}/api/v2/tickets/{ticket}/comments.json", ct);
            if (!rc.IsSuccessStatusCode) return null;
            using var dc = JsonDocument.Parse(await rc.Content.ReadAsStringAsync(ct));
            if (dc.RootElement.TryGetProperty("comments", out var cs) && cs.ValueKind == JsonValueKind.Array)
                foreach (var com in cs.EnumerateArray())
                    if (com.TryGetProperty("attachments", out var ads) && ads.ValueKind == JsonValueKind.Array)
                        foreach (var ad in ads.EnumerateArray())
                            if (ad.TryGetProperty("id", out var id) && id.GetInt64() == adjunto)
                            {
                                url    = ad.TryGetProperty("content_url", out var u) ? u.GetString() : null;
                                tipo   = ad.TryGetProperty("content_type", out var t) ? t.GetString() : null;
                                nombre = ad.TryGetProperty("file_name", out var n) ? n.GetString() : null;
                            }
        }
        if (string.IsNullOrWhiteSpace(url)) return null;

        // Zendesk redirige a una URL firmada; el Authorization no viaja en la redirección.
        var r = await cli.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!r.IsSuccessStatusCode) { r.Dispose(); return null; }
        return (r, tipo ?? r.Content.Headers.ContentType?.MediaType ?? "application/octet-stream", nombre ?? $"adjunto-{adjunto}");
    }

    /// <summary>El plain_body de Zendesk trae entidades HTML ("&amp;nbsp;") y saltos de sobra:
    /// se dejan como texto legible (en pantalla salían tal cual, "Oña:&amp;nbsp;").</summary>
    private static string? Limpiar(string? txt)
    {
        if (string.IsNullOrWhiteSpace(txt)) return txt;
        var t = System.Net.WebUtility.HtmlDecode(txt).Replace('\u00A0', ' ');
        t = Regex.Replace(t, @"[ \t]+", " ", RegexOptions.None, TimeSpan.FromSeconds(1));
        t = Regex.Replace(t, @" ?\n ?", "\n", RegexOptions.None, TimeSpan.FromSeconds(1));
        t = Regex.Replace(t, @"\n{3,}", "\n\n", RegexOptions.None, TimeSpan.FromSeconds(1));
        return t.Trim();
    }

    /// <summary>Sin tildes y en mayúsculas, para reconocer el texto estándar del ejecutivo.
    /// Conserva la longitud (texto NFC): el índice de un hallazgo vale en el texto original.</summary>
    private static string Plano(string? t)
    {
        if (string.IsNullOrEmpty(t)) return "";
        var d = t.Normalize(System.Text.NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder(d.Length);
        foreach (var ch in d)
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.NonSpacingMark)
                sb.Append(char.ToUpperInvariant(ch));
        return sb.ToString();
    }

    /// <summary>La oración donde aparece la mención (hasta ~200 caracteres), para mostrar el porqué.</summary>
    private static string Frase(string texto, int pos, int largo)
    {
        int ini = pos, fin = pos + largo;
        while (ini > 0 && pos - ini < 90 && texto[ini - 1] != '\n' && !(texto[ini - 1] == '.' && ini >= 2 && char.IsWhiteSpace(texto[ini]))) ini--;
        while (fin < texto.Length && fin - pos < 110 && texto[fin] != '\n' && texto[fin] != '.') fin++;
        var f = texto[ini..fin].Trim();
        return (ini > 0 ? "…" : "") + f + (fin < texto.Length && texto[fin] != '.' && texto[fin] != '\n' ? "…" : "");
    }

    /// <summary>
    /// Otros tickets y sobres NOMBRADOS en la atención (públicos o notas internas), una vez
    /// cada uno, con quién lo escribió, cuándo y la frase. El propio ticket no cuenta.
    /// </summary>
    private static List<MencionTicket> DetectarMenciones(List<ComentarioZendesk> comentarios, long propio)
    {
        var lista = new List<MencionTicket>();
        foreach (var c in comentarios)
        {
            var t = c.Texto ?? "";
            if (t.Length == 0) continue;
            // "Este ticket ahora incluye contenido fusionado de #…" lo escribe Zendesk al fusionar: es el mismo expediente.
            foreach (Match m in RxTicketMencionado.Matches(t))
            {
                if (!long.TryParse(m.Groups["t"].Value, out var n) || n == propio || lista.Any(x => x.Ticket == n)) continue;
                lista.Add(new MencionTicket { Ticket = n, Autor = c.Autor, Cuando = c.Cuando, Publico = c.Publico, Frase = Frase(t, m.Index, m.Length) });
            }
            foreach (Match m in RxSobreMencionado.Matches(t))
            {
                var sobre = m.Value.ToUpperInvariant();
                if (lista.Any(x => x.Sobre == sobre)) continue;
                lista.Add(new MencionTicket { Sobre = sobre, Autor = c.Autor, Cuando = c.Cuando, Publico = c.Publico, Frase = Frase(t, m.Index, m.Length) });
            }
        }
        return lista;
    }

    /// <summary>
    /// ¿Se devolvió por documentos DENTRO de este ticket? El último pedido del ejecutivo (texto
    /// estándar, público) y lo primero que llega después: un comentario del afiliado con
    /// adjuntos, o la nota del ejecutivo ("Cliente me adjunta lo solicitado").
    /// </summary>
    private static PedidoDocumentos? DetectarPedidoDocumentos(List<ComentarioZendesk> comentarios)
    {
        var idx = comentarios.FindLastIndex(c => c.Publico && !c.DelAfiliado && RxPideDocumentos.IsMatch(Plano(c.Texto)));
        if (idx < 0) return null;
        var pedido = comentarios[idx];
        var texto = pedido.Texto ?? "";
        var m = RxPideDocumentos.Match(Plano(texto));
        var ini = Math.Min(m.Index, Math.Max(0, texto.Length - 1));
        var ped = new PedidoDocumentos
        {
            Cuando = pedido.Cuando, Autor = pedido.Autor,
            // Plano() conserva la longitud: el hallazgo se ubica en el texto limpio, con sus tildes
            Frase = Frase(texto, ini, Math.Min(m.Length, texto.Length - ini))
        };
        // Lo que se pidió: las viñetas que siguen al pedido ("• Desglose completo de la factura…").
        foreach (var linea in texto[ini..].Split('\n').Skip(1))
        {
            var l = linea.Trim();
            if (l.Length == 0) continue;
            if (!(l.StartsWith('•') || l.StartsWith('-') || l.StartsWith('*') || Regex.IsMatch(l, @"^\d{1,2}[.)]\s", RegexOptions.None, TimeSpan.FromSeconds(1))))
            { if (ped.Items.Count > 0) break; else continue; }
            l = l.TrimStart('•', '-', '*', ' ');
            ped.Items.Add(l.Length > 180 ? l[..180] + "…" : l);
            if (ped.Items.Count == 6) break;
        }
        var resp = comentarios.Skip(idx + 1).FirstOrDefault(c =>
            (c.DelAfiliado && (c.Adjuntos > 0 || !string.IsNullOrWhiteSpace(c.Texto)))
            || (!c.Publico && RxRespondeDocumentos.IsMatch(Plano(c.Texto))));
        if (resp != null)
        {
            ped.RespuestaCuando = resp.Cuando;
            ped.RespuestaAutor  = resp.Autor;
            ped.RespuestaDelAfiliado = resp.DelAfiliado;
            var rt = resp.Texto ?? "";
            ped.RespuestaFrase = rt.Length > 220 ? rt[..220] + "…" : rt;
        }
        return ped;
    }

    /// <summary>¿El ticket es el de otro sobre de reembolso? (broker, por NumeroTicketZendesk).</summary>
    private async Task<string?> LeerSobrePorTicketAsync(long ticket, CancellationToken ct)
    {
        var cs = _config.GetConnectionString("SaludMessageBroker");
        if (string.IsNullOrWhiteSpace(cs)) return null;
        try
        {
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);
            await using var cmd = new SqlCommand(
                "SELECT TOP 1 NumeroSobre FROM dbo.Sobre WITH (NOLOCK) WHERE NumeroTicketZendesk = @t ORDER BY FechaCreacion DESC", cn) { CommandTimeout = 20 };
            cmd.Parameters.AddWithValue("@t", ticket);
            return (await cmd.ExecuteScalarAsync(ct)) as string;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[REQ-046o] No se pudo buscar en el broker el sobre del ticket {Ticket}.", ticket);
            return null;
        }
    }

    /// <summary>Un ticket de visación en Zendesk. <paramref name="Contrato"/>: el número que dice su campo de contrato (vacío si no lo dice).</summary>
    public sealed record TicketVisacion(long Ticket, string Asunto, DateTime Creado, string Url, string? Contrato = null);

    // Los ids del formulario «Visaciones 2.0» y de sus campos. Valen los de la tabla de parámetros de Zendesk (de ahí toma
    // api-contrato el formulario al crear el ticket); estos, medidos en Zendesk el 23-oct-2026, solo si falta la fila.
    public const long FormularioVisaciones = 1900000228947;
    public const long CampoContrato = 360021839771;
    public const long CampoProducto = 360021839331;

    /// <summary>
    /// Los tickets de visación de un contrato en Zendesk, del más nuevo al más viejo: los del formulario «Visaciones 2.0» con ese
    /// número en su campo de contrato. El número del ticket no queda en ninguna tabla, y los tickets son anteriores a las tablas
    /// del formulario (que empiezan en jul-2025): los hay desde 2022, con la declaración en PDF.
    /// <para>Por el campo y no por el asunto ni por la cédula (medido el 23-oct-2026 con 60 casos de Nexus): el asunto colaba
    /// solicitudes de inclusión de otros formularios y, en un contrato con muchos tickets, dejaba la visación fuera de la primera
    /// página; la cédula del titular traía también las visaciones de sus otros contratos (23 de 62 tickets).</para>
    /// Null si Zendesk no respondió; vacío si no hay. Se guarda 30 min.
    /// </summary>
    public async Task<List<TicketVisacion>?> TicketsDeVisacionAsync(string producto, int contrato, CancellationToken ct = default, bool forzar = false)
    {
        if (contrato <= 0) return new();
        var clave = $"zd-visa:v2:{producto.Trim().ToUpperInvariant()}|{contrato}";
        if (!forzar && _cache.TryGetValue(clave, out List<TicketVisacion>? guardado) && guardado != null) return guardado;
        try
        {
            var (token, raiz) = await _zendesk.ObtenerAsync(ParametrosZendesk.Reembolso, ct);
            var formulario = await _zendesk.IdAsync("FormularioIdFormularioVisacionZenDesk", FormularioVisaciones, ct);
            var campoContrato = await _zendesk.IdAsync("NumeroContratoIdGenericoZenDesk", CampoContrato, ct);
            var campoProducto = await _zendesk.IdAsync("ProductoIdGenericoZenDesk", CampoProducto, ct);
            using var cli = _http.CreateClient();
            cli.Timeout = TimeSpan.FromSeconds(20);
            cli.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + token);
            cli.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            var q = Uri.EscapeDataString($"type:ticket ticket_form_id:{formulario} custom_field_{campoContrato}:{contrato}");
            var r = await cli.GetAsync($"{raiz}/api/v2/search.json?query={q}&sort_by=created_at&sort_order=desc&per_page=100", ct);
            if (!r.IsSuccessStatusCode)
            {
                _log.LogWarning("Zendesk respondió {Estado} al buscar la visación del contrato {Contrato}.", (int)r.StatusCode, contrato);
                return null;
            }
            using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
            var res = TicketsDeVisacion(d.RootElement, raiz, producto, contrato, formulario, campoContrato, campoProducto);
            _cache.Set(clave, res, TimeSpan.FromMinutes(30));
            return res;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "No se pudo buscar en Zendesk la visación del contrato {Contrato}.", contrato);
            return null;
        }
    }

    /// <summary>
    /// De la respuesta de la búsqueda, los tickets que de verdad son la visación de ESE contrato: del formulario, con el número
    /// exacto en el campo de contrato y, si el ticket dice el producto, del mismo producto (los más viejos no lo traen).
    /// </summary>
    public static List<TicketVisacion> TicketsDeVisacion(JsonElement respuesta, string raiz, string producto, int contrato,
        long formulario = FormularioVisaciones, long campoContrato = CampoContrato, long campoProducto = CampoProducto)
    {
        var res = new List<TicketVisacion>();
        if (!respuesta.TryGetProperty("results", out var rs) || rs.ValueKind != JsonValueKind.Array) return res;
        var numero = contrato.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var t in rs.EnumerateArray())
        {
            if (!t.TryGetProperty("id", out var i) || !i.TryGetInt64(out var id) || res.Any(x => x.Ticket == id)) continue;
            var form = t.TryGetProperty("ticket_form_id", out var f) && f.ValueKind == JsonValueKind.Number ? f.GetInt64() : 0;
            if (form != formulario || CampoDelTicket(t, campoContrato) != numero) continue;
            var prod = CampoDelTicket(t, campoProducto);
            if (prod.Length > 0 && !prod.Equals(producto.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            var asunto = t.TryGetProperty("subject", out var s) ? (s.GetString() ?? "").Trim() : "";
            var creado = t.TryGetProperty("created_at", out var c) && c.TryGetDateTime(out var dt) ? dt : DateTime.MinValue;
            res.Add(new TicketVisacion(id, asunto, creado, app_ocr_ai_models.Services.EnlacesSistemas.ZendeskTicket(raiz, id), numero));
        }
        return res.OrderByDescending(x => x.Creado).ToList();
    }

    /// <summary>
    /// Los tickets de visación donde aparece la cédula del paciente, cuando su contrato no tiene ninguno. Medido el 28-oct-2026 en
    /// 250 casos: 26 tenían la visación del paciente en OTRO contrato suyo (el anterior, casi siempre) y 2 en tickets viejos sin el
    /// campo de contrato; con la cédula del paciente salen 8 de 9 (la del titular trae contratos donde el paciente no está, por
    /// eso no se usa). Null si Zendesk no respondió; vacío si no hay. Se guarda 30 min.
    /// </summary>
    public async Task<List<TicketVisacion>?> TicketsDeVisacionPorCedulaAsync(string? cedula, CancellationToken ct = default, bool forzar = false)
    {
        var ced = new string((cedula ?? "").Where(char.IsLetterOrDigit).ToArray());
        if (ced.Length < 6) return new();
        var clave = $"zd-visa-ced:v1:{ced}";
        if (!forzar && _cache.TryGetValue(clave, out List<TicketVisacion>? guardado) && guardado != null) return guardado;
        try
        {
            var (token, raiz) = await _zendesk.ObtenerAsync(ParametrosZendesk.Reembolso, ct);
            var formulario = await _zendesk.IdAsync("FormularioIdFormularioVisacionZenDesk", FormularioVisaciones, ct);
            var campoContrato = await _zendesk.IdAsync("NumeroContratoIdGenericoZenDesk", CampoContrato, ct);
            using var cli = _http.CreateClient();
            cli.Timeout = TimeSpan.FromSeconds(20);
            cli.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + token);
            var q = Uri.EscapeDataString($"type:ticket ticket_form_id:{formulario} {ced}");
            var r = await cli.GetAsync($"{raiz}/api/v2/search.json?query={q}&sort_by=created_at&sort_order=desc&per_page=50", ct);
            if (!r.IsSuccessStatusCode)
            {
                _log.LogWarning("Zendesk respondió {Estado} al buscar la visación por cédula.", (int)r.StatusCode);
                return null;
            }
            using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
            var res = new List<TicketVisacion>();
            if (d.RootElement.TryGetProperty("results", out var rs) && rs.ValueKind == JsonValueKind.Array)
                foreach (var t in rs.EnumerateArray())
                {
                    if (!t.TryGetProperty("id", out var i) || !i.TryGetInt64(out var id) || res.Any(x => x.Ticket == id)) continue;
                    var form = t.TryGetProperty("ticket_form_id", out var f) && f.ValueKind == JsonValueKind.Number ? f.GetInt64() : 0;
                    if (form != formulario) continue;
                    var asunto = t.TryGetProperty("subject", out var s) ? (s.GetString() ?? "").Trim() : "";
                    var creado = t.TryGetProperty("created_at", out var c) && c.TryGetDateTime(out var dt) ? dt : DateTime.MinValue;
                    res.Add(new TicketVisacion(id, asunto, creado, app_ocr_ai_models.Services.EnlacesSistemas.ZendeskTicket(raiz, id), CampoDelTicket(t, campoContrato)));
                }
            res = res.OrderByDescending(x => x.Creado).ToList();
            _cache.Set(clave, res, TimeSpan.FromMinutes(30));
            return res;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "No se pudo buscar en Zendesk la visación por cédula.");
            return null;
        }
    }

    /// <summary>El valor de un campo propio del ticket, como texto ("" si no lo tiene).</summary>
    private static string CampoDelTicket(JsonElement ticket, long campo)
    {
        if (!ticket.TryGetProperty("custom_fields", out var cf) || cf.ValueKind != JsonValueKind.Array) return "";
        foreach (var c in cf.EnumerateArray())
            if (c.TryGetProperty("id", out var i) && i.TryGetInt64(out var n) && n == campo && c.TryGetProperty("value", out var v))
                return v.ValueKind switch { JsonValueKind.String => (v.GetString() ?? "").Trim(), JsonValueKind.Number => v.GetRawText(), _ => "" };
        return "";
    }

    /// <summary>
    /// El ticket de Zendesk de varios sobres (broker), con su enlace: para el historial del paciente, donde cada sobre
    /// anterior lleva su ticket. Una sola consulta. Vacío si el broker no responde.
    /// </summary>
    public async Task<Dictionary<string, (long Ticket, string Url)>> TicketsDeSobresAsync(IReadOnlyCollection<string> sobres, CancellationToken ct = default)
    {
        var res = new Dictionary<string, (long, string)>(StringComparer.OrdinalIgnoreCase);
        var lista = sobres.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToList();
        var cs = _config.GetConnectionString("SaludMessageBroker");
        if (lista.Count == 0 || string.IsNullOrWhiteSpace(cs)) return res;
        try
        {
            var (_, raiz) = await _zendesk.ObtenerAsync(ParametrosZendesk.Reembolso, ct);
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);
            await using var cmd = cn.CreateCommand();
            cmd.CommandTimeout = 20;
            var nombres = lista.Select((_, i) => "@s" + i).ToList();
            cmd.CommandText = $@"SELECT NumeroSobre, NULLIF(NumeroTicketZendesk, 0) FROM dbo.Sobre WITH (NOLOCK)
                                 WHERE NumeroSobre IN ({string.Join(",", nombres)}) ORDER BY FechaCreacion DESC";
            for (var i = 0; i < lista.Count; i++) cmd.Parameters.Add(new SqlParameter(nombres[i], System.Data.SqlDbType.VarChar, 30) { Value = lista[i] });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                if (!r.IsDBNull(1) && r.GetValue(0)?.ToString()?.Trim() is { Length: > 0 } sobre && !res.ContainsKey(sobre))
                {
                    var t = Convert.ToInt64(r.GetValue(1));
                    res[sobre] = (t, app_ocr_ai_models.Services.EnlacesSistemas.ZendeskTicket(raiz, t));
                }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        { _log.LogWarning(ex, "No se pudieron leer los tickets de {N} sobres en el broker.", lista.Count); }
        return res;
    }

    /// <summary>
    /// Los CIE-10 que declaró el afiliado al enviar el sobre: van en el primer comentario del ticket («E784 - OTRA
    /// HIPERLIPIDEMIA, M891 - …»). El sobre no los guarda en ninguna tabla. Sirven para buscar el mismo diagnóstico en el
    /// historial cuando los documentos no traen el código (21 de 64 sobres reales, 13-oct-2026) o el caso aún no existe.
    /// Vacío si no hay ticket o Zendesk no responde. Se guarda 30 min.
    /// </summary>
    public async Task<List<string>> DiagnosticosDeclaradosAsync(string? numeroSobre, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(numeroSobre)) return new();
        var clave = "zd-dx:" + numeroSobre.Trim();
        if (_cache.TryGetValue(clave, out List<string>? guardado) && guardado != null) return guardado;
        var res = new List<string>();
        try
        {
            var b = await LeerBrokerAsync(numeroSobre.Trim(), ct);
            if (b?.Ticket is not long ticket) return res;
            var (token, raiz) = await _zendesk.ObtenerAsync(ParametrosZendesk.Reembolso, ct);
            using var cli = _http.CreateClient();
            cli.Timeout = TimeSpan.FromSeconds(20);
            cli.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + token);
            // Los primeros comentarios (Zendesk los da del más viejo al más nuevo): ahí está lo que envió el afiliado.
            var r = await cli.GetAsync($"{raiz}/api/v2/tickets/{ticket}/comments.json?per_page=3", ct);
            if (!r.IsSuccessStatusCode) return res;
            using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
            if (d.RootElement.TryGetProperty("comments", out var cs) && cs.ValueKind == JsonValueKind.Array)
                foreach (var c in cs.EnumerateArray())
                    if (c.TryGetProperty("plain_body", out var pb) && pb.GetString() is { } cuerpo)
                        res.AddRange(app_ocr_ai_models.Services.Sobres.HistorialPacienteService.Cie10Declarados(cuerpo));
            res = res.Distinct().ToList();
            _cache.Set(clave, res, TimeSpan.FromMinutes(30));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        { _log.LogWarning(ex, "No se pudieron leer los diagnósticos declarados del sobre {Sobre}.", numeroSobre); }
        return res;
    }

    private sealed record FilaBroker(string NumeroSobre, long? Ticket, string? Estado, DateTime? FechaCreacion,
                                     bool CompletaAnterior, string? NotaInterna);

    private async Task<FilaBroker?> LeerBrokerAsync(string numeroSobre, CancellationToken ct)
    {
        var cs = _config.GetConnectionString("SaludMessageBroker");
        if (string.IsNullOrWhiteSpace(cs))
        {
            _log.LogWarning("[REQ-046n] ConnectionStrings:SaludMessageBroker no configurada; sin vínculo de sobre.");
            return null;
        }
        try
        {
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);
            await using var cmd = new SqlCommand(
                @"SELECT TOP 1 NumeroSobre, NULLIF(NumeroTicketZendesk, 0) Ticket, Estado, FechaCreacion,
                         ISNULL(CompletaReembolsoAnterior, 0) Completa,
                         CONVERT(nvarchar(600), NotaInternaZendesk) Nota
                  FROM dbo.Sobre WITH (NOLOCK)
                  WHERE NumeroSobre = @s
                  ORDER BY FechaCreacion DESC", cn) { CommandTimeout = 20 };
            cmd.Parameters.AddWithValue("@s", numeroSobre);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) return null;
            return new FilaBroker(
                r["NumeroSobre"]?.ToString() ?? numeroSobre,
                r["Ticket"] == DBNull.Value ? null : Convert.ToInt64(r["Ticket"]),
                r["Estado"]?.ToString(),
                r["FechaCreacion"] == DBNull.Value ? null : Convert.ToDateTime(r["FechaCreacion"]),
                Convert.ToBoolean(r["Completa"]),
                r["Nota"] == DBNull.Value ? null : r["Nota"]?.ToString());
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[REQ-046n] No se pudo leer el sobre {Sobre} en el broker.", numeroSobre);
            return null;
        }
    }

    // Las notas internas que escribe un proceso y no una persona. Medido el 30-oct-2026 en 40 tickets de reembolso: 89 de las
    // 109 notas internas eran de estas plantillas (el resumen de Shift, la auditoría basada en riesgo, la sincronización con
    // Armonix, los reintentos de Shift); se suman las del broker (sobre que completa a otro, documentos no recuperados).
    private static readonly Regex RxNotaAutomatica = new(
        @"^\s*(?:📋|resumen\s*✅|auditor[ií]a\s+basada\s+en\s+riesgo|sincronizaci[oó]n\s+exitosa|se\s+ha\s+completado\s+\d+\s+intento|reembolso\s+completando\s+el\s+sobre|documentos\s+no\s+recuperados|nuevo\s+sobre\s+para\s+coordinaci[oó]n)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Lo que pasó con el reembolso de un sobre anterior, leído de su ticket: UNA consulta a Zendesk, guardada 30 min. Se pide al
    /// abrir el cajón de documentos anteriores, sobre por sobre. Null si Zendesk no respondió (el cajón ofrece «Reintentar»).
    /// </summary>
    public async Task<GestionTicket?> GestionDelTicketAsync(long ticket, CancellationToken ct = default, bool forzar = false)
    {
        var clave = $"zd-gestion:v1:{ticket}";
        if (!forzar && _cache.TryGetValue(clave, out GestionTicket? guardada) && guardada != null) return guardada;
        try
        {
            var (token, raiz) = await _zendesk.ObtenerAsync(ParametrosZendesk.Reembolso, ct);
            using var cli = _http.CreateClient();
            cli.Timeout = TimeSpan.FromSeconds(20);
            cli.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + token);
            cli.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            var r = await cli.GetAsync($"{raiz}/api/v2/tickets/{ticket}/comments.json?include=users&per_page=100", ct);
            if (!r.IsSuccessStatusCode)
            {
                _log.LogWarning("Zendesk respondió {Estado} al leer el ticket {Ticket} de un sobre anterior.", (int)r.StatusCode, ticket);
                return null;
            }
            using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
            var (g, direcciones) = Gestion(d.RootElement, ticket);
            // La dirección de cada documento queda a mano: abrirlo no vuelve a leer el ticket.
            foreach (var x in direcciones) RecordarAdjunto(ticket, x.Id, x.Url, x.Tipo, x.Nombre);
            _cache.Set(clave, g, VidaCache);
            return g;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "No se pudo leer en Zendesk el ticket {Ticket} de un sobre anterior.", ticket);
            return null;
        }
    }

    /// <summary>
    /// De los comentarios del ticket (con sus usuarios), lo que le sirve al auditor: las notas que escribieron personas (sin las
    /// automáticas), si se le pidieron documentos al cliente, la última respuesta que recibió (con sus documentos) y los documentos
    /// que llegaron después del envío. El primer comentario es el envío del sobre: sus documentos son los de M-Files.
    /// </summary>
    public static (GestionTicket Gestion, List<(long Id, string Url, string? Tipo, string? Nombre)> Direcciones) Gestion(JsonElement raiz, long ticket)
    {
        var g = new GestionTicket { Ticket = ticket };
        var direcciones = new List<(long, string, string?, string?)>();
        var usuarios = new Dictionary<long, (string Nombre, string Rol)>();
        if (raiz.TryGetProperty("users", out var us) && us.ValueKind == JsonValueKind.Array)
            foreach (var u in us.EnumerateArray())
                if (u.TryGetProperty("id", out var uid) && uid.ValueKind == JsonValueKind.Number)
                    usuarios[uid.GetInt64()] = (u.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                                                u.TryGetProperty("role", out var rl) ? rl.GetString() ?? "" : "");
        if (!raiz.TryGetProperty("comments", out var cs) || cs.ValueKind != JsonValueKind.Array) return (g, direcciones);
        var todos = new List<ComentarioZendesk>();
        var primero = true;
        foreach (var com in cs.EnumerateArray())
        {
            long autorId = com.TryGetProperty("author_id", out var aid) && aid.ValueKind == JsonValueKind.Number ? aid.GetInt64() : 0;
            var (autor, rol) = usuarios.GetValueOrDefault(autorId, ("", ""));
            var publico = com.TryGetProperty("public", out var p) && p.ValueKind == JsonValueKind.True;
            var cuando = com.TryGetProperty("created_at", out var f) ? f.GetString() : null;
            var texto = Limpiar(com.TryGetProperty("plain_body", out var pb) ? pb.GetString() : null) ?? "";
            var delAfiliado = rol == "end-user";
            var adjuntos = new List<AdjuntoZendesk>();
            if (com.TryGetProperty("attachments", out var ads) && ads.ValueKind == JsonValueKind.Array)
                foreach (var ad in ads.EnumerateArray())
                {
                    var adj = new AdjuntoZendesk
                    {
                        Id = ad.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number ? i.GetInt64() : 0,
                        Nombre = ad.TryGetProperty("file_name", out var an) ? an.GetString() : null,
                        Tipo = ad.TryGetProperty("content_type", out var at) ? at.GetString() : null,
                        Tamano = ad.TryGetProperty("size", out var az) && az.ValueKind == JsonValueKind.Number ? az.GetInt64() : 0,
                        Cuando = cuando, Publico = publico,
                    };
                    if (adj.Id == 0) continue;
                    adjuntos.Add(adj);
                    if (ad.TryGetProperty("content_url", out var cu) && cu.GetString() is { Length: > 0 } url) direcciones.Add((adj.Id, url, adj.Tipo, adj.Nombre));
                }
            todos.Add(new ComentarioZendesk { Cuando = cuando, Publico = publico, Autor = autor, Texto = texto, DelAfiliado = delAfiliado, Adjuntos = adjuntos.Count });
            if (primero)
            {
                // En un sobre sus documentos son los de M-Files; en una queja son lo que el cliente mandó al quejarse (Inicio).
                primero = false;
                if (adjuntos.Count > 0) g.Inicio = new NotaGestion { Cuando = cuando, Autor = autor, DelAfiliado = delAfiliado, Adjuntos = adjuntos };
                continue;
            }
            if (!publico && RxNotaAutomatica.IsMatch(texto)) continue;
            // La conversación del cliente con Samy (el asistente virtual) llega como nota de «Notificaciones Zendesk».
            if (texto.StartsWith("SAMY:", StringComparison.OrdinalIgnoreCase)) autor = "Samy";
            var nota = new NotaGestion { Cuando = cuando, Autor = autor, DelAfiliado = delAfiliado, Adjuntos = adjuntos };
            if (publico && !delAfiliado)
            {
                // Lo que se le dijo al cliente: vale la ÚLTIMA respuesta; los documentos de una anterior pasan a «llegaron después».
                if (g.Respuesta is { Adjuntos.Count: > 0 } antes) g.Llegaron.Add(new NotaGestion { Cuando = antes.Cuando, Autor = antes.Autor, Adjuntos = antes.Adjuntos });
                nota.Texto = texto;
                g.Respuesta = nota;
            }
            else if (!publico && !delAfiliado && texto.Length > 0)
            {
                nota.Texto = texto;
                g.Notas.Add(nota);
            }
            else if (adjuntos.Count > 0) g.Llegaron.Add(nota);
        }
        g.PidioDocumentos = DetectarPedidoDocumentos(todos);
        // Si la última respuesta ES el pedido de documentos, se dice una vez.
        if (g.Respuesta != null && g.PidioDocumentos != null && g.Respuesta.Cuando == g.PidioDocumentos.Cuando && g.Respuesta.Adjuntos.Count == 0) g.Respuesta = null;
        return (g, direcciones);
    }


    /// <summary>Ticket + sus últimos comentarios (públicos E internos) con el nombre de quien escribió.</summary>
    private async Task<TicketZendesk?> LeerTicketAsync(long ticket, CancellationToken ct)
    {
        var tz = new TicketZendesk { Id = ticket };
        try
        {
            var (token, raiz) = await _zendesk.ObtenerAsync(ParametrosZendesk.Reembolso, ct);
            tz.Url = app_ocr_ai_models.Services.EnlacesSistemas.ZendeskTicket(raiz, ticket);
            using var cli = _http.CreateClient();
            cli.Timeout = TimeSpan.FromSeconds(30);
            cli.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + token);
            cli.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");

            var rt = await cli.GetAsync($"{raiz}/api/v2/tickets/{ticket}.json", ct);
            if (!rt.IsSuccessStatusCode)
            {
                tz.Error = rt.StatusCode == System.Net.HttpStatusCode.NotFound
                    ? "Zendesk respondió 404 (el ticket puede estar en la otra instancia)."
                    : $"Zendesk respondió {(int)rt.StatusCode}.";
                return tz;
            }
            using (var doc = JsonDocument.Parse(await rt.Content.ReadAsStringAsync(ct)))
            {
                var t = doc.RootElement.GetProperty("ticket");
                string? S(string n) => t.TryGetProperty(n, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString() : null;
                tz.Asunto = S("subject"); tz.Estado = S("status"); tz.Creado = S("created_at"); tz.Actualizado = S("updated_at");
                if (t.TryGetProperty("tags", out var tg) && tg.ValueKind == JsonValueKind.Array)
                    tz.Tags = tg.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToList();
                tz.EstadoSignifica = tz.Estado switch
                {
                    "new" => "Recibido, sin asignar", "open" => "Abierto: en atención",
                    "pending" => "Pendiente: se espera algo del afiliado", "hold" => "En espera de un tercero",
                    "solved" => "Resuelto", "closed" => "Cerrado", _ => null
                };
            }

            var rc = await cli.GetAsync($"{raiz}/api/v2/tickets/{ticket}/comments.json?include=users&sort_order=desc", ct);
            if (rc.IsSuccessStatusCode)
            {
                using var dc = JsonDocument.Parse(await rc.Content.ReadAsStringAsync(ct));
                var autores = new Dictionary<long, string>();
                var afiliados = new HashSet<long>();   // rol end-user: el afiliado, no un ejecutivo
                if (dc.RootElement.TryGetProperty("users", out var us) && us.ValueKind == JsonValueKind.Array)
                    foreach (var u in us.EnumerateArray())
                        if (u.TryGetProperty("id", out var id) && u.TryGetProperty("name", out var nm))
                        {
                            autores[id.GetInt64()] = nm.GetString() ?? "";
                            if (u.TryGetProperty("role", out var rol) && rol.GetString() == "end-user") afiliados.Add(id.GetInt64());
                        }
                if (dc.RootElement.TryGetProperty("comments", out var cs) && cs.ValueKind == JsonValueKind.Array)
                {
                    var i = 0;
                    var todos = new List<ComentarioZendesk>();   // TODOS, para buscar menciones y devoluciones
                    foreach (var com in cs.EnumerateArray())   // más recientes primero (sort desc)
                    {
                        var cuando  = com.TryGetProperty("created_at", out var f) ? f.GetString() : null;
                        var publico = com.TryGetProperty("public", out var p) && p.ValueKind == JsonValueKind.True;
                        long autorId = com.TryGetProperty("author_id", out var aid0) && aid0.ValueKind == JsonValueKind.Number ? aid0.GetInt64() : 0;
                        var cuerpo = Limpiar(com.TryGetProperty("plain_body", out var pb) ? pb.GetString() : null);
                        var nAdj = com.TryGetProperty("attachments", out var ads0) && ads0.ValueKind == JsonValueKind.Array ? ads0.GetArrayLength() : 0;
                        todos.Add(new ComentarioZendesk
                        {
                            Cuando = cuando, Publico = publico, Texto = cuerpo, Adjuntos = nAdj,
                            Autor = autores.TryGetValue(autorId, out var an0) ? an0 : null,
                            DelAfiliado = afiliados.Contains(autorId)
                        });
                        // Adjuntos de TODO el ticket (los documentos que mandó el afiliado o el ejecutivo).
                        if (com.TryGetProperty("attachments", out var ads) && ads.ValueKind == JsonValueKind.Array)
                            foreach (var ad in ads.EnumerateArray())
                            {
                                var adj = new AdjuntoZendesk
                                {
                                    Id      = ad.TryGetProperty("id", out var aid) ? aid.GetInt64() : 0,
                                    Nombre  = ad.TryGetProperty("file_name", out var an) ? an.GetString() : null,
                                    Tipo    = ad.TryGetProperty("content_type", out var at) ? at.GetString() : null,
                                    Tamano  = ad.TryGetProperty("size", out var az) && az.ValueKind == JsonValueKind.Number ? az.GetInt64() : 0,
                                    Cuando  = cuando,
                                    Publico = publico
                                };
                                tz.Adjuntos.Add(adj);
                                // la dirección queda a mano: abrir el documento no vuelve a consultar el ticket
                                var curl = ad.TryGetProperty("content_url", out var cu) ? cu.GetString() : null;
                                if (!string.IsNullOrWhiteSpace(curl))
                                    _cache.Set(ClaveAdjunto(ticket, adj.Id), (curl!, adj.Tipo, adj.Nombre), VidaCache);
                            }
                        if (i++ >= 8) continue;   // texto: solo los 8 comentarios más recientes
                        var ultimo = todos[^1];
                        tz.Comentarios.Add(new ComentarioZendesk
                        {
                            Cuando = ultimo.Cuando, Publico = ultimo.Publico, Autor = ultimo.Autor,
                            DelAfiliado = ultimo.DelAfiliado, Adjuntos = ultimo.Adjuntos,
                            Texto = ultimo.Texto is { Length: > 900 } ? ultimo.Texto[..900] + "…" : ultimo.Texto
                        });
                    }
                    tz.Comentarios.Reverse();   // cronológico para leerlo
                    tz.Adjuntos.Reverse();
                    todos.Reverse();
                    tz.Menciones       = DetectarMenciones(todos, ticket);
                    tz.PidioDocumentos = DetectarPedidoDocumentos(todos);
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[REQ-046n] No se pudo leer el ticket {Ticket} en Zendesk.", ticket);
            tz.Error = "No se pudo consultar Zendesk en este momento.";
        }
        return tz;
    }
}

/// <summary>El sobre en el broker, su vínculo con el anterior y la atención en Zendesk de ambos.</summary>
public sealed class VinculoSobre
{
    public string NumeroSobre { get; set; } = string.Empty;
    public long? Ticket { get; set; }
    public string? EstadoBroker { get; set; }
    public DateTime? Recibido { get; set; }

    /// <summary>true = este sobre COMPLETA a uno anterior (bdd_MessageBroker.CompletaReembolsoAnterior).</summary>
    public bool CompletaAnterior { get; set; }
    public string? SobreAnterior { get; set; }
    public long? TicketAnterior { get; set; }
    public DateTime? AnteriorRecibido { get; set; }
    /// <summary>false = llegó SIN los documentos del anterior ("Documentos no recuperados-").</summary>
    public bool DocumentosAnteriorRecuperados { get; set; } = true;
    /// <summary>Si el anterior a su vez completaba a otro.</summary>
    public string? AnteriorCompletaA { get; set; }
    /// <summary>Sobre de coordinación de beneficios creado desde otro ("…creado desde NA-x").</summary>
    public string? CoordinacionDesde { get; set; }

    public TicketZendesk? ZendeskActual { get; set; }
    public TicketZendesk? ZendeskAnterior { get; set; }
    public DateTime? ConsultadoEn { get; set; }

    /// <summary>Otros tickets y sobres NOMBRADOS en la atención de este sobre (sin el propio ni el
    /// anterior): "los documentos reposan en el Ticket #9608249". Sale de Zendesk, no del broker.</summary>
    public List<MencionTicket> Mencionados { get; set; } = new();
    /// <summary>Los tickets mencionados, leídos (máx. 3), con sus comentarios y documentos.</summary>
    public List<TicketZendesk> ZendeskMencionados { get; set; } = new();
    /// <summary>Devolución por documentos DENTRO del mismo ticket (sin sobre nuevo) y su respuesta.</summary>
    public PedidoDocumentos? PidioDocumentos { get; set; }

    /// <summary>¿Hay algo que el auditor deba saber antes de auditar? (completa a otro, lo
    /// relacionan con otro ticket o se le pidieron documentos).</summary>
    public bool TieneAviso => CompletaAnterior || Mencionados.Any(m => m.Ticket != null || m.Sobre != null) || PidioDocumentos != null;

    /// <summary>Caso de Nexus del sobre anterior, si ya existe (lo pone el controlador).</summary>
    public Guid? CasoAnterior { get; set; }
}

public sealed class TicketZendesk
{
    public long Id { get; set; }
    public string? Asunto { get; set; }
    public string? Estado { get; set; }
    public string? EstadoSignifica { get; set; }
    public string? Creado { get; set; }
    public string? Actualizado { get; set; }
    public List<ComentarioZendesk> Comentarios { get; set; } = new();
    /// <summary>Documentos adjuntos en el ticket (se abren a pedido, vía Nexus).</summary>
    public List<AdjuntoZendesk> Adjuntos { get; set; } = new();
    public string? Error { get; set; }
    /// <summary>Enlace al ticket en la instancia de reembolso (para abrirlo en Zendesk).</summary>
    public string? Url { get; set; }
    /// <summary>Otros tickets/sobres nombrados en TODOS sus comentarios.</summary>
    public List<MencionTicket> Menciones { get; set; } = new();
    public List<string> Tags { get; set; } = new();
    /// <summary>Si el ticket es el de otro sobre de reembolso (broker), su número.</summary>
    public string? SobreDelTicket { get; set; }

    /// <summary>Qué ES el ticket, en palabras del auditor (para los tickets relacionados).</summary>
    public string Tipo
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(SobreDelTicket)) return "Reembolso " + SobreDelTicket;
            var asunto = (Asunto ?? "").ToLowerInvariant();
            if (Tags.Any(t => t.Contains("autorizacion") || t.Contains("alta_hospitalaria")) || asunto.Contains("alta médica") || asunto.Contains("autorizaci"))
                return "Autorización hospitalaria";
            if (Tags.Contains("factura") || asunto.StartsWith("factura"))
                return "Factura del prestador" + (Tags.Contains("liquidado") ? " (liquidada)" : "");
            return "Ticket de atención";
        }
    }
    /// <summary>Último pedido de documentos del ejecutivo en este ticket y lo que llegó después.</summary>
    public PedidoDocumentos? PidioDocumentos { get; set; }
}

/// <summary>Un ticket o sobre nombrado en un comentario: quién, cuándo y en qué frase.</summary>
public sealed class MencionTicket
{
    public long? Ticket { get; set; }
    public string? Sobre { get; set; }
    public string? Autor { get; set; }
    public string? Cuando { get; set; }
    public bool Publico { get; set; }
    public string Frase { get; set; } = "";
}

/// <summary>El ejecutivo pidió documentos en el ticket (texto estándar) y qué pasó después.</summary>
public sealed class PedidoDocumentos
{
    public string? Cuando { get; set; }
    public string? Autor { get; set; }
    public string Frase { get; set; } = "";
    /// <summary>Lo pedido, según las viñetas del mensaje.</summary>
    public List<string> Items { get; set; } = new();
    public string? RespuestaCuando { get; set; }
    public string? RespuestaAutor { get; set; }
    public bool RespuestaDelAfiliado { get; set; }
    public string? RespuestaFrase { get; set; }
}

public sealed class AdjuntoZendesk
{
    public long Id { get; set; }
    public string? Nombre { get; set; }
    public string? Tipo { get; set; }
    public long Tamano { get; set; }
    public string? Cuando { get; set; }
    public bool Publico { get; set; }
}

public sealed class ComentarioZendesk
{
    public string? Cuando { get; set; }
    public bool Publico { get; set; }
    public string? Autor { get; set; }
    public string? Texto { get; set; }
    /// <summary>Lo escribió el afiliado (rol end-user), no un ejecutivo ni un proceso automático.</summary>
    public bool DelAfiliado { get; set; }
    /// <summary>Cuántos documentos trae el comentario.</summary>
    public int Adjuntos { get; set; }
}

/// <summary>Lo que pasó con el reembolso de un sobre anterior, según su ticket de Zendesk.</summary>
public sealed class GestionTicket
{
    public long Ticket { get; set; }
    /// <summary>Las notas internas que escribieron personas (auditor, ejecutivo), en orden.</summary>
    public List<NotaGestion> Notas { get; set; } = new();
    /// <summary>La última respuesta que recibió el cliente, con sus documentos (la carta).</summary>
    public NotaGestion? Respuesta { get; set; }
    /// <summary>Los documentos que llegaron después del envío: del cliente o del ejecutivo.</summary>
    public List<NotaGestion> Llegaron { get; set; } = new();
    /// <summary>Si se le pidieron documentos al cliente, qué y qué pasó después.</summary>
    public PedidoDocumentos? PidioDocumentos { get; set; }
    /// <summary>Los documentos del primer comentario (con los que se abrió el ticket). No cuenta para <see cref="Vacia"/>:
    /// en un sobre son los de M-Files y no se muestran; solo las quejas de Atención al cliente los piden.</summary>
    public NotaGestion? Inicio { get; set; }
    public bool Vacia => Notas.Count == 0 && Respuesta == null && Llegaron.Count == 0 && PidioDocumentos == null;
}

public sealed class NotaGestion
{
    public string? Cuando { get; set; }
    public string? Autor { get; set; }
    public string? Texto { get; set; }
    public bool DelAfiliado { get; set; }
    public List<AdjuntoZendesk> Adjuntos { get; set; } = new();
}
