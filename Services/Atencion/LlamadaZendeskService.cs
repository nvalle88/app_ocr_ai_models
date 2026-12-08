using System.Globalization;
using System.Text.Json;
using app_ocr_ai_models.Services.Afiliado;
using app_tramites.Services.Zendesk;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.Atencion;

// =============================================================================
// ATENCIÓN AL CLIENTE — el ticket de Zendesk de la llamada. Solo lee.
//
// La central crea el ticket por API y ya trae al cliente (medido ago–sep 2026 en servicioexperience):
//   · «Transferencia/ Spam Contac Center» (6328191434509): 100 % con contrato, cédulas, celular, grabación y línea marcada.
//   · «Gestión de Servicio al Cliente» (39869193669773): 97 % con lo mismo.
// Una llamada suele dejar dos tickets (la transferencia de Samy/IVR y la gestión del asesor) y el 37 % vuelve a llamar en
// dos días: por eso, además del ticket, se traen los de la misma persona de los últimos días.
// =============================================================================

public sealed class TicketLlamada
{
    public long Id { get; init; }
    public string Url { get; init; } = "";
    public string? Asunto { get; init; }
    /// <summary>new | open | pending | hold | solved | closed.</summary>
    public string Estado { get; init; } = "";
    public DateTime Creado { get; init; }
    public DateTime? Actualizado { get; init; }
    public long Formulario { get; init; }
    public string FormularioNombre { get; init; } = "";
    public string? Asignado { get; init; }
    public long? AsignadoId { get; init; }
    /// <summary>El correo del asesor asignado en Zendesk (para saber si es el usuario de Nexus que mira).</summary>
    public string? AsignadoCorreo { get; init; }
    /// <summary>¿Está asignado en Zendesk al usuario de Nexus que mira? (su correo empieza con su usuario de red).</summary>
    public bool EsDe(string? usuarioNexus)
    {
        var u = app_ocr_ai_models.Services.Seguridad.AccesoCasos.UsuarioDe(usuarioNexus);
        return !string.IsNullOrWhiteSpace(u) && AsignadoCorreo is string c
               && c.StartsWith(u + "@", StringComparison.OrdinalIgnoreCase);
    }
    public string? CedulaBeneficiario { get; init; }
    public string? CedulaCliente { get; init; }
    public int? Contrato { get; init; }
    public string? NombreBeneficiario { get; init; }
    public string? Celular { get; init; }
    public string? Grabacion { get; init; }
    public string? LineaMarcada { get; init; }
    /// <summary>El identificador de la conversación con Samy (el asistente de la central) y la opción que marcó en el IVR.</summary>
    public string? InteraccionSamy { get; init; }
    public string? OpcionIvr { get; init; }
    public string? TipoSolicitud { get; init; }
    public string? Canal { get; init; }
    public bool Abierto => Estado is "new" or "open" or "pending" or "hold";
    public string EstadoTexto => Estado switch
    {
        "new" => "Nuevo", "open" => "Abierto", "pending" => "Pendiente del cliente", "hold" => "En espera",
        "solved" => "Resuelto", "closed" => "Cerrado", _ => Estado,
    };
    /// <summary>La cédula con la que se busca a la persona: la del beneficiario (quien se atiende) y, si no, la del cliente.</summary>
    public string? Cedula => CedulaBeneficiario ?? CedulaCliente;
}

/// <summary>Un comentario del ticket: lo que escribió quién, si lo vio el cliente (público) o quedó adentro (interno), y sus documentos.</summary>
public sealed record ComentarioTicket(DateTime Fecha, string Autor, bool EsAgente, bool Publico, string Texto, string? Via, List<AdjuntoTicket> Adjuntos);
public sealed record AdjuntoTicket(long Id, string Nombre, string? Tipo, long Tamano);
/// <summary>Un campo del ticket con su nombre en Zendesk y su valor legible (las etiquetas, con su nombre).</summary>
public sealed record CampoTicket(long Id, string Titulo, string Valor, bool Principal);

/// <summary>
/// Lo que Zendesk anota en el PERFIL del cliente (el usuario de Zendesk, no un ticket), por su cédula (campo «Numero Documento»):
/// «Cliente VIP?» (85 personas el 4-dic-2026; pone la etiqueta «vip»), «Cliente con capacidades especiales» y «Cliente presentó queja
/// en Redes Sociales?» (262). Una persona puede tener más de un usuario: basta con que uno lo diga.
/// </summary>
/// <summary>Lo que dice el perfil del cliente en Zendesk; Nota es el campo «Notas» del perfil (lo escriben los agentes).</summary>
public sealed record PerfilZendesk(bool Vip, bool CapacidadesEspeciales, bool QuejaEnRedes, string? Url, string? Nota = null);

/// <summary>El ticket completo: sus campos (primero los que explican la llamada) y toda la conversación, interna y pública.</summary>
public sealed class ConversacionTicket
{
    public TicketLlamada Ticket { get; init; } = new();
    public List<CampoTicket> Campos { get; init; } = new();
    public List<ComentarioTicket> Comentarios { get; init; } = new();
}

public sealed class LlamadaZendeskService
{
    public const long FormTransferencia = 6328191434509;
    public const long FormSac = 39869193669773;
    private const long CampoGrabacion = 6563941272845, CampoLinea = 25383476535053, CampoCelular = 360039636731, CampoTipoSac = 360039662092;
    /// <summary>Los formularios más usados en voz, con el nombre que entiende el asesor (los demás se leen de Zendesk una vez).</summary>
    private static readonly Dictionary<long, string> Formularios = new()
    {
        [FormTransferencia] = "Transferencia (Samy / IVR)", [FormSac] = "Gestión de Servicio al Cliente",
        [360000507751] = "Información Dr Salud", [360000507731] = "Asesoría y atención médica (triaje)",
        [360001273832] = "Condiciones del contrato individual", [11791727158797] = "Gestión retención",
        [360000589351] = "Autorizaciones ambulatorias", [360000817731] = "Gestión SAC Experience", [360000424312] = "Citas médicas",
        [360000501452] = "Transferencia a otra área o prestador", [360001285891] = "Liquidaciones",
    };

    private readonly ParametrosZendesk _zendesk;
    private readonly IHttpClientFactory _http;
    private readonly IMemoryCache _cache;
    private readonly ILogger<LlamadaZendeskService> _log;

    public LlamadaZendeskService(ParametrosZendesk zendesk, IHttpClientFactory http, IMemoryCache cache, ILogger<LlamadaZendeskService> log)
    {
        _zendesk = zendesk; _http = http; _cache = cache; _log = log;
    }

    private async Task<(HttpClient Cli, string Raiz)> ClienteAsync(CancellationToken ct)
    {
        var (token, raiz) = await _zendesk.ObtenerAsync(ParametrosZendesk.Reembolso, ct);
        var cli = _http.CreateClient();
        cli.Timeout = TimeSpan.FromSeconds(15);
        cli.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + token);
        cli.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
        return (cli, raiz);
    }

    /// <summary>Un ticket por su número. Null si no existe o Zendesk no respondió (<paramref name="error"/> dice cuál).</summary>
    public async Task<(TicketLlamada? Ticket, string? Error)> TicketAsync(long id, CancellationToken ct, bool forzar = false)
    {
        if (id <= 0) return (null, "Ese no es un número de ticket.");
        var clave = $"atn:zd-ticket:{id}";
        if (!forzar && _cache.TryGetValue(clave, out TicketLlamada? ya) && ya != null) return (ya, null);
        try
        {
            var (cli, raiz) = await ClienteAsync(ct);
            using (cli)
            {
                var r = await cli.GetAsync($"{raiz}/api/v2/tickets/{id}.json?include=users", ct);
                if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return (null, $"No existe el ticket #{id} en Zendesk.");
                if (!r.IsSuccessStatusCode) { _log.LogWarning("Zendesk respondió {Estado} al leer el ticket {Ticket}.", (int)r.StatusCode, id); return (null, "Zendesk no respondió."); }
                using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
                var usuarios = Usuarios(d.RootElement);
                GuardarCorreos(d.RootElement);
                var t = await ArmarAsync(cli, raiz, d.RootElement.GetProperty("ticket"), usuarios, ct);
                _cache.Set(clave, t, TimeSpan.FromMinutes(2));
                return (t, null);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "No se pudo leer el ticket {Ticket} de Zendesk.", id);
            return (null, "Zendesk no respondió.");
        }
    }

    /// <summary>
    /// Los tickets de la persona de los últimos <paramref name="dias"/> días, por su cédula como beneficiario o como cliente
    /// (con y sin el cero inicial), del más nuevo al más viejo. Null si Zendesk no respondió.
    /// </summary>
    public Task<List<TicketLlamada>?> DeLaPersonaAsync(IEnumerable<string> cedulas, int dias, CancellationToken ct, bool forzar = false) =>
        DeLaGenteAsync(cedulas, Array.Empty<int>(), dias, ct, forzar);

    /// <summary>
    /// Los tickets de varias personas y contratos a la vez: los que traen una de esas cédulas como beneficiario o como cliente,
    /// o uno de esos contratos. Para la llamada: la persona, sus beneficiarios y sus contratos. Zendesk junta con O los valores
    /// del mismo campo, así que va una búsqueda por campo y por tanda de hasta 8 valores (todas a la vez). Null si Zendesk no respondió.
    /// </summary>
    public async Task<List<TicketLlamada>?> DeLaGenteAsync(IEnumerable<string> cedulas, IEnumerable<int> contratos, int dias, CancellationToken ct, bool forzar = false)
    {
        var docs = cedulas.Select(IdentidadQuejas.Cedula).Where(c => c.Length >= 6)
            .SelectMany(c => c.Length == 10 && c[0] == '0' ? new[] { c, c[1..] } : c.Length == 9 ? new[] { c, "0" + c } : new[] { c })
            .Distinct().Take(32).ToList();
        var kontratos = contratos.Where(k => k > 0).Distinct().Take(16).Select(k => k.ToString(CultureInfo.InvariantCulture)).ToList();
        if (docs.Count == 0 && kontratos.Count == 0) return new List<TicketLlamada>();
        var clave = $"atn:zd-gente:{string.Join(",", docs)}|{string.Join(",", kontratos)}:{dias}";
        if (!forzar && _cache.TryGetValue(clave, out List<TicketLlamada>? ya) && ya != null) return ya;
        try
        {
            var (cli, raiz) = await ClienteAsync(ct);
            using (cli)
            {
                var desde = DateTime.UtcNow.AddDays(-dias).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var consultas = new List<string>();
                foreach (var tanda in docs.Chunk(8))
                    foreach (var campo in new[] { QuejasClienteService.CampoIdBeneficiario, QuejasClienteService.CampoIdCliente })
                        consultas.Add($"type:ticket created>{desde} " + string.Join(" ", tanda.Select(c => $"custom_field_{campo}:{c}")));
                foreach (var tanda in kontratos.Chunk(8))
                    consultas.Add($"type:ticket created>{desde} " + string.Join(" ", tanda.Select(k => $"custom_field_{QuejasClienteService.CampoContrato}:{k}")));
                var respuestas = await Task.WhenAll(consultas.Select(async q =>
                {
                    var r = await cli.GetAsync($"{raiz}/api/v2/search.json?query={Uri.EscapeDataString(q)}&sort_by=created_at&sort_order=desc&per_page=50", ct);
                    if (!r.IsSuccessStatusCode) { _log.LogWarning("Zendesk respondió {Estado} al buscar los tickets de la persona.", (int)r.StatusCode); return null; }
                    return await r.Content.ReadAsStringAsync(ct);
                }));
                if (respuestas.All(r => r == null)) return null;
                var docsJson = new List<JsonDocument>();
                try
                {
                    var crudos = new Dictionary<long, JsonElement>();
                    foreach (var texto in respuestas.Where(r => r != null))
                    {
                        var d = JsonDocument.Parse(texto!);
                        docsJson.Add(d);
                        foreach (var t in d.RootElement.GetProperty("results").EnumerateArray())
                            if (t.TryGetProperty("id", out var i) && Num(i, out var id)) crudos.TryAdd(id, t);
                    }
                    // Los nombres de los asesores asignados, en una sola consulta.
                    var ids = crudos.Values.Select(t => t.TryGetProperty("assignee_id", out var a) && Num(a, out var x) ? x : 0).Where(x => x > 0).Distinct().ToList();
                    var usuarios = await UsuariosAsync(cli, raiz, ids, ct);
                    var res = new List<TicketLlamada>();
                    foreach (var t in crudos.Values) res.Add(await ArmarAsync(cli, raiz, t, usuarios, ct));
                    foreach (var t in res) _cache.Set($"atn:zd-ticket:{t.Id}", t, TimeSpan.FromMinutes(2));
                    res = res.OrderByDescending(t => t.Creado).ToList();
                    // Si una tanda falló, la lista va incompleta: se guarda poco para que el siguiente intento la complete.
                    _cache.Set(clave, res, TimeSpan.FromMinutes(respuestas.Any(r => r == null) ? 0.25 : 2));
                    return res;
                }
                finally { foreach (var d in docsJson) d.Dispose(); }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "No se pudieron buscar los tickets de la persona en Zendesk.");
            return null;
        }
    }

    private async Task<TicketLlamada> ArmarAsync(HttpClient cli, string raiz, JsonElement t, Dictionary<long, string> usuarios, CancellationToken ct)
    {
        var campos = new Dictionary<long, string>();
        if (t.TryGetProperty("custom_fields", out var cs) && cs.ValueKind == JsonValueKind.Array)
            foreach (var c in cs.EnumerateArray())
                if (c.TryGetProperty("id", out var i) && Num(i, out var cid) && c.TryGetProperty("value", out var v))
                {
                    var s = v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null };
                    if (!string.IsNullOrWhiteSpace(s) && s.Trim() is not ("0" or "-")) campos[cid] = s.Trim();
                }
        string? C(long k) => campos.TryGetValue(k, out var v) ? v : null;
        long L(string p) => t.TryGetProperty(p, out var x) && Num(x, out var n) ? n : 0;
        DateTime? D(string p) => t.TryGetProperty(p, out var x) && x.ValueKind == JsonValueKind.String && DateTime.TryParse(x.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var f) ? f : null;
        // Las listas de Zendesk guardan una etiqueta («app_canal_de_ingreso»): se muestra el nombre de la opción («App Saludsa»).
        var catalogo = await CatalogoCamposAsync(cli, raiz, ct);
        string? Opcion(long campo) => C(campo) is not { } v ? null
            : catalogo.TryGetValue(campo, out var def) && def.Opciones.TryGetValue(v, out var nom) && nom.Length > 0 ? nom : Bonito(v);
        var id = L("id");
        var form = L("ticket_form_id");
        var asignado = L("assignee_id");
        return new TicketLlamada
        {
            Id = id, Url = $"{raiz}/agent/tickets/{id}",
            Asunto = t.TryGetProperty("subject", out var su) ? su.GetString() : null,
            Estado = t.TryGetProperty("status", out var es) ? es.GetString() ?? "" : "",
            Creado = D("created_at") ?? DateTime.UtcNow, Actualizado = D("updated_at"),
            Formulario = form, FormularioNombre = await FormularioAsync(cli, raiz, form, ct),
            AsignadoId = asignado > 0 ? asignado : null, Asignado = asignado > 0 && usuarios.TryGetValue(asignado, out var nom) ? nom : null,
            AsignadoCorreo = asignado > 0 && _cache.TryGetValue($"atn:zd-correo:{asignado}", out string? correo) ? correo : null,
            CedulaBeneficiario = Doc(C(QuejasClienteService.CampoIdBeneficiario)), CedulaCliente = Doc(C(QuejasClienteService.CampoIdCliente)),
            Contrato = int.TryParse(C(QuejasClienteService.CampoContrato), out var k) && k > 0 ? k : null,
            NombreBeneficiario = C(QuejasClienteService.CampoNombreBeneficiario), Celular = C(CampoCelular), Grabacion = C(CampoGrabacion),
            LineaMarcada = C(CampoLinea), InteraccionSamy = C(25383348590093), OpcionIvr = Opcion(6326501575437), TipoSolicitud = Opcion(CampoTipoSac), Canal = Opcion(QuejasClienteService.CampoCanal),
        };
    }

    // Los campos que explican la llamada, en este orden; los demás van en «Todos los campos». Los de identidad (nombres, cédulas,
    // contrato, registrador) no se repiten: ya están en la ficha.
    private static readonly long[] CamposPrincipales =
    {
        360039692592 /* Observaciones */, 25383348590093 /* Interacción Samy */, 6326745915405 /* Razón de la transferencia */,
        6326501575437 /* Opción de IVR */, 360039657091 /* Detalle de Gestión */, 8168531923085 /* Descripción del Requerimiento */,
        27573021651853 /* Historia de usuario */, 360039662092 /* Tipo de Solicitud SAC */, 360039612191 /* Canal de Ingreso */,
        6328741691533 /* Tipo de transferencias / Spam */, 25383476535053 /* Línea marcada */, 6563941272845 /* Grabación */, 360039636731 /* Celular */,
    };
    private static readonly HashSet<long> CamposDeIdentidad = new()
    {
        QuejasClienteService.CampoIdBeneficiario, QuejasClienteService.CampoIdCliente, QuejasClienteService.CampoContrato,
        QuejasClienteService.CampoNombreBeneficiario, 360021839291, 360039692852, 360039638051, 360039638031, 360039693072,
        360049720171, 360022133392,
    };

    /// <summary>El ticket completo, con sus campos y toda su conversación (hasta 300 comentarios). Null si Zendesk no respondió.</summary>
    public async Task<ConversacionTicket?> ConversacionAsync(long id, CancellationToken ct, bool forzar = false)
    {
        var clave = $"atn:zd-conv:{id}";
        if (!forzar && _cache.TryGetValue(clave, out ConversacionTicket? ya) && ya != null) return ya;
        try
        {
            var (cli, raiz) = await ClienteAsync(ct);
            using (cli)
            {
                var r = await cli.GetAsync($"{raiz}/api/v2/tickets/{id}.json?include=users", ct);
                if (!r.IsSuccessStatusCode) { _log.LogWarning("Zendesk respondió {Estado} al leer el ticket {Ticket}.", (int)r.StatusCode, id); return null; }
                using var dt = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
                var tj = dt.RootElement.GetProperty("ticket");
                GuardarCorreos(dt.RootElement);
                var ticket = await ArmarAsync(cli, raiz, tj, Usuarios(dt.RootElement), ct);
                var catalogo = await CatalogoCamposAsync(cli, raiz, ct);

                var campos = new List<CampoTicket>();
                if (tj.TryGetProperty("custom_fields", out var cs) && cs.ValueKind == JsonValueKind.Array)
                    foreach (var c in cs.EnumerateArray())
                    {
                        if (!c.TryGetProperty("id", out var i) || !Num(i, out var cid) || CamposDeIdentidad.Contains(cid)) continue;
                        if (!c.TryGetProperty("value", out var v)) continue;
                        var crudo = v.ValueKind switch
                        {
                            JsonValueKind.String => v.GetString(),
                            JsonValueKind.Number => v.GetRawText(),
                            JsonValueKind.True => "Sí",
                            JsonValueKind.Array => string.Join(", ", v.EnumerateArray().Select(e => e.ToString())),
                            _ => null,
                        };
                        if (string.IsNullOrWhiteSpace(crudo) || crudo.Trim() is "0" or "-" or "false") continue;
                        catalogo.TryGetValue(cid, out var def);
                        var valor = string.Join(", ", crudo.Split(", ").Select(x => def != null && def.Opciones.TryGetValue(x.Trim(), out var n) ? n : x.Trim()));
                        campos.Add(new CampoTicket(cid, def?.Titulo ?? $"Campo {cid}", valor, Array.IndexOf(CamposPrincipales, cid) >= 0));
                    }
                campos = campos.OrderBy(c => c.Principal ? Array.IndexOf(CamposPrincipales, c.Id) : 999).ThenBy(c => c.Titulo).ToList();

                var comentarios = new List<ComentarioTicket>();
                string? url = $"{raiz}/api/v2/tickets/{id}/comments.json?include=users&per_page=100";
                for (var pag = 0; url != null && pag < 3; pag++)
                {
                    var rc = await cli.GetAsync(url, ct);
                    if (!rc.IsSuccessStatusCode) { _log.LogWarning("Zendesk respondió {Estado} al leer los comentarios del ticket {Ticket}.", (int)rc.StatusCode, id); return null; }
                    using var dc = JsonDocument.Parse(await rc.Content.ReadAsStringAsync(ct));
                    var roles = new Dictionary<long, (string Nombre, bool Agente)>();
                    if (dc.RootElement.TryGetProperty("users", out var us) && us.ValueKind == JsonValueKind.Array)
                        foreach (var u in us.EnumerateArray())
                            if (u.TryGetProperty("id", out var ui) && Num(ui, out var uid))
                                roles[uid] = (u.TryGetProperty("name", out var un) ? un.GetString() ?? "" : "",
                                              u.TryGetProperty("role", out var ro) && ro.GetString() is "agent" or "admin");
                    foreach (var k in dc.RootElement.GetProperty("comments").EnumerateArray())
                    {
                        var autor = k.TryGetProperty("author_id", out var ai) && Num(ai, out var aid) && roles.TryGetValue(aid, out var rr) ? rr : ("Sistema", true);
                        var adj = new List<AdjuntoTicket>();
                        if (k.TryGetProperty("attachments", out var aa) && aa.ValueKind == JsonValueKind.Array)
                            foreach (var a in aa.EnumerateArray())
                                if (a.TryGetProperty("id", out var xi) && Num(xi, out var xid))
                                    adj.Add(new AdjuntoTicket(xid,
                                        a.TryGetProperty("file_name", out var fn) ? fn.GetString() ?? $"documento-{xid}" : $"documento-{xid}",
                                        a.TryGetProperty("content_type", out var ctp) ? ctp.GetString() : null,
                                        a.TryGetProperty("size", out var sz) && Num(sz, out var szv) ? szv : 0));
                        var fecha = k.TryGetProperty("created_at", out var fc) && DateTime.TryParse(fc.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var f) ? f : ticket.Creado;
                        var via = k.TryGetProperty("via", out var vv) && vv.TryGetProperty("channel", out var chn) ? chn.GetString() : null;
                        var texto = k.TryGetProperty("plain_body", out var pl) ? pl.GetString() : k.TryGetProperty("body", out var bo) ? bo.GetString() : "";
                        comentarios.Add(new ComentarioTicket(fecha, string.IsNullOrWhiteSpace(autor.Item1) ? "Sistema" : autor.Item1, autor.Item2,
                            k.TryGetProperty("public", out var pb) && pb.ValueKind == JsonValueKind.True, Limpio(texto), via, adj));
                    }
                    url = dc.RootElement.TryGetProperty("next_page", out var np) && np.ValueKind == JsonValueKind.String ? np.GetString() : null;
                }
                var res = new ConversacionTicket { Ticket = ticket, Campos = campos, Comentarios = comentarios.OrderBy(c => c.Fecha).ToList() };
                _cache.Set(clave, res, TimeSpan.FromMinutes(2));
                return res;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "No se pudo leer la conversación del ticket {Ticket} de Zendesk.", id);
            return null;
        }
    }

    /// <summary>El texto del comentario sin entidades HTML («&amp;nbsp;») ni renglones vacíos repetidos.</summary>
    private static string Limpio(string? t)
    {
        var s = System.Net.WebUtility.HtmlDecode(t ?? "").Replace((char)0xA0, (char)32).Replace("\r", "");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"[ \t]+\n", "\n");
        return System.Text.RegularExpressions.Regex.Replace(s, @"\n{3,}", "\n\n").Trim();
    }

    private sealed record DefCampo(string Titulo, Dictionary<string, string> Opciones);

    /// <summary>El catálogo de campos de Zendesk (título y nombres de las opciones), leído una vez cada 12 horas.</summary>
    private async Task<Dictionary<long, DefCampo>> CatalogoCamposAsync(HttpClient cli, string raiz, CancellationToken ct)
    {
        if (_cache.TryGetValue("atn:zd-campos", out Dictionary<long, DefCampo>? ya) && ya != null) return ya;
        var res = new Dictionary<long, DefCampo>();
        try
        {
            string? url = $"{raiz}/api/v2/ticket_fields.json?per_page=100";
            for (var pag = 0; url != null && pag < 20; pag++)
            {
                var r = await cli.GetAsync(url, ct);
                if (!r.IsSuccessStatusCode) break;
                using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
                foreach (var fld in d.RootElement.GetProperty("ticket_fields").EnumerateArray())
                {
                    if (!fld.TryGetProperty("id", out var i) || !Num(i, out var id)) continue;
                    var ops = new Dictionary<string, string>();
                    if (fld.TryGetProperty("custom_field_options", out var os) && os.ValueKind == JsonValueKind.Array)
                        foreach (var o in os.EnumerateArray())
                            if (o.TryGetProperty("value", out var ov) && o.TryGetProperty("name", out var on))
                                ops[ov.GetString() ?? ""] = (on.GetString() ?? "").Replace("::", " · ");
                    var titulo = fld.TryGetProperty("title", out var tt) ? tt.GetString() ?? $"Campo {id}" : $"Campo {id}";
                    res[id] = new DefCampo(titulo.Trim(), ops);
                }
                url = d.RootElement.TryGetProperty("next_page", out var np) && np.ValueKind == JsonValueKind.String ? np.GetString() : null;
            }
            if (res.Count > 0) _cache.Set("atn:zd-campos", res, TimeSpan.FromHours(12));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "No se pudo leer el catálogo de campos de Zendesk."); }
        return res;
    }

    /// <summary>Un número de la respuesta de Zendesk; false si viene null (p. ej. assignee_id de un ticket sin asignar).</summary>
    private static bool Num(JsonElement e, out long n)
    {
        n = 0;
        return e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out n);
    }

    private static string? Doc(string? s) => s is { Length: >= 6 } && s.All(char.IsLetterOrDigit) ? s : null;
    private static string? Bonito(string? etiqueta)
    {
        if (string.IsNullOrWhiteSpace(etiqueta)) return null;
        var t = etiqueta.Replace("_", " ").Trim();
        return char.ToUpper(t[0], CultureInfo.InvariantCulture) + t[1..];
    }

    /// <summary>Los correos de los usuarios de la respuesta, guardados 1 hora (para saber a quién está asignado un ticket).</summary>
    private void GuardarCorreos(JsonElement raiz)
    {
        if (raiz.TryGetProperty("users", out var us) && us.ValueKind == JsonValueKind.Array)
            foreach (var u in us.EnumerateArray())
                if (u.TryGetProperty("id", out var i) && Num(i, out var id) && u.TryGetProperty("email", out var e) && e.ValueKind == JsonValueKind.String)
                    _cache.Set($"atn:zd-correo:{id}", e.GetString(), TimeSpan.FromHours(1));
    }

    private static Dictionary<long, string> Usuarios(JsonElement raiz)
    {
        var res = new Dictionary<long, string>();
        if (raiz.TryGetProperty("users", out var us) && us.ValueKind == JsonValueKind.Array)
            foreach (var u in us.EnumerateArray())
                if (u.TryGetProperty("id", out var i) && Num(i, out var id) && u.TryGetProperty("name", out var n)) res[id] = n.GetString() ?? "";
        return res;
    }

    /// <summary>Los nombres de los usuarios de Zendesk (asesores), guardados 1 hora cada uno.</summary>
    private async Task<Dictionary<long, string>> UsuariosAsync(HttpClient cli, string raiz, List<long> ids, CancellationToken ct)
    {
        var res = new Dictionary<long, string>();
        var faltan = new List<long>();
        foreach (var id in ids)
            if (_cache.TryGetValue($"atn:zd-usuario:{id}", out string? n) && n != null && _cache.TryGetValue($"atn:zd-correo:{id}", out string? _)) res[id] = n; else faltan.Add(id);
        if (faltan.Count == 0) return res;
        try
        {
            var r = await cli.GetAsync($"{raiz}/api/v2/users/show_many.json?ids={string.Join(",", faltan.Take(100))}", ct);
            if (!r.IsSuccessStatusCode) return res;
            using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
            foreach (var (id, nom) in Usuarios(d.RootElement)) { res[id] = nom; _cache.Set($"atn:zd-usuario:{id}", nom, TimeSpan.FromHours(1)); }
            GuardarCorreos(d.RootElement);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "No se pudieron leer los nombres de los asesores en Zendesk."); }
        return res;
    }

    /// <summary>El nombre del formulario: los conocidos, con su nombre para el asesor; los demás se leen una vez de Zendesk.</summary>
    private async Task<string> FormularioAsync(HttpClient cli, string raiz, long form, CancellationToken ct)
    {
        if (form <= 0) return "Sin formulario";
        if (Formularios.TryGetValue(form, out var n)) return n;
        if (_cache.TryGetValue($"atn:zd-form:{form}", out string? ya) && ya != null) return ya;
        try
        {
            var r = await cli.GetAsync($"{raiz}/api/v2/ticket_forms/{form}.json", ct);
            if (r.IsSuccessStatusCode)
            {
                using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
                var nombre = d.RootElement.GetProperty("ticket_form").GetProperty("display_name").GetString() ?? $"Formulario {form}";
                _cache.Set($"atn:zd-form:{form}", nombre, TimeSpan.FromHours(12));
                return nombre;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "No se pudo leer el formulario {Form} de Zendesk.", form); }
        return $"Formulario {form}";
    }

    /// <summary>El perfil del cliente en Zendesk (VIP, capacidades especiales, queja en redes) por su cédula, con y sin el cero
    /// inicial. Null si Zendesk no respondió; un perfil vacío si no tiene usuario en Zendesk.</summary>
    public async Task<PerfilZendesk?> PerfilAsync(IEnumerable<string> cedulas, CancellationToken ct, bool forzar = false)
    {
        var docs = cedulas.Select(IdentidadQuejas.Cedula).Where(c => c.Length >= 6)
            .SelectMany(c => c.Length == 10 && c[0] == '0' ? new[] { c, c[1..] } : c.Length == 9 ? new[] { c, "0" + c } : new[] { c })
            .Distinct().Take(8).ToList();
        if (docs.Count == 0) return new PerfilZendesk(false, false, false, null);
        var clave = "atn:zd-perfil:" + string.Join(",", docs);
        if (!forzar && _cache.TryGetValue(clave, out PerfilZendesk? ya) && ya != null) return ya;
        try
        {
            var (cli, raiz) = await ClienteAsync(ct);
            using (cli)
            {
                // Zendesk junta con O los valores del mismo campo.
                var q = "type:user " + string.Join(" ", docs.Select(d => $"numero_documento:{d}"));
                var r = await cli.GetAsync($"{raiz}/api/v2/search.json?query={Uri.EscapeDataString(q)}&per_page=20", ct);
                if (!r.IsSuccessStatusCode) { _log.LogWarning("Zendesk respondió {Estado} al buscar el perfil del cliente.", (int)r.StatusCode); return null; }
                using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
                bool vip = false, cap = false, redes = false;
                var notas = new List<string>();
                long? vipId = null, primero = null;
                foreach (var u in d.RootElement.GetProperty("results").EnumerateArray())
                {
                    var id = u.TryGetProperty("id", out var i) && Num(i, out var n) ? n : 0;
                    primero ??= id > 0 ? id : null;
                    var etiquetas = u.TryGetProperty("tags", out var tg) && tg.ValueKind == JsonValueKind.Array
                        ? tg.EnumerateArray().Select(x => x.GetString() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase) : new HashSet<string>();
                    var campos = u.TryGetProperty("user_fields", out var uf) && uf.ValueKind == JsonValueKind.Object ? uf : default;
                    bool Si(string k) => campos.ValueKind == JsonValueKind.Object && campos.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.True;
                    string? Txt(string k) => campos.ValueKind == JsonValueKind.Object && campos.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    if (Si("cliente_vip_") || etiquetas.Contains("vip")) { vip = true; vipId ??= id > 0 ? id : null; }
                    if (Si("cliente_con_capacidades_especiales")) cap = true;
                    if (Txt("cliente_con_queja_en_redes_sociales") == "si_queja_redes_sociales") redes = true;
                    foreach (var k in new[] { "notes", "details" })
                        if (u.TryGetProperty(k, out var nt) && nt.ValueKind == JsonValueKind.String && nt.GetString()?.Trim() is { Length: > 0 } tx
                            && !notas.Contains(tx, StringComparer.OrdinalIgnoreCase)) notas.Add(tx);
                }
                var quien = vipId ?? primero;
                var nota = notas.Count == 0 ? null : string.Join("\n", notas);
                if (nota?.Length > 600) nota = nota[..600].TrimEnd() + "…";
                var perfil = new PerfilZendesk(vip, cap, redes, quien is long qi ? $"{raiz}/agent/users/{qi}" : null, nota);
                _cache.Set(clave, perfil, TimeSpan.FromMinutes(10));
                return perfil;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "No se pudo leer el perfil del cliente en Zendesk.");
            return null;
        }
    }
}
