using System.Globalization;
using System.Text.Json;
using app_tramites.Services.Zendesk;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.Afiliado;

// ============================================================================================================================
// Las quejas del cliente en Zendesk, para el chip «Quejas» de la ficha del caso. Solo lee.
//
// · De dónde: Zendesk y no la tabla de quejas de la base (Saludsa.Quejas.Queja). La tabla solo recibe lo que entra por el App y
//   el Portal, y su estado se queda en «Recibido» para siempre; en Zendesk está todo: medido el 30-oct-2026 en 3.901 tickets del
//   formulario «Queja», el 23 % lo creó un agente (607) o llegó por correo (275).
// · Cómo: el formulario «Queja» trae el número de contrato, la identificación del cliente (titular) y la del beneficiario en más
//   del 98 % de los tickets. Se busca por la cédula del paciente, por la del titular y por el número de contrato; el contrato se
//   confirma con su producto y su región (98 % de los tickets los trae), porque el número solo no es único.
// · Credencial: la de reembolsos que ya usa Nexus (ParametroServicioWeb); ve el formulario de quejas (1.324 desde el 1-oct).
// ============================================================================================================================

/// <summary>A quién se buscan quejas: el paciente, su titular y el contrato del caso (número + producto + región).
/// <paramref name="CedulasContrato"/>: las de las personas del contrato (titular y beneficiarios), para aceptar un ticket del
/// contrato que no trae producto o región solo si es de una de ellas.</summary>
public sealed record IdentidadQuejas(string CedulaPaciente, string? CedulaTitular, int? Contrato, string? Producto, string? Region,
                                     string? NumeroSobre, long? TicketSobre, IReadOnlyCollection<string>? CedulasContrato = null)
{
    public string Clave => $"{Cedula(CedulaPaciente)}|{Cedula(CedulaTitular)}|{Contrato}|{Producto}|{Region}";
    /// <summary>La cédula sin espacios ni ceros adelante: Armonix guarda algunas con 9 dígitos.</summary>
    public static string Cedula(string? c) => new string((c ?? "").Where(char.IsLetterOrDigit).ToArray()).TrimStart('0');
}

/// <summary>Las quejas del cliente de los últimos <see cref="QuejasClienteService.Meses"/> meses, la más nueva primero.</summary>
public sealed class QuejasCliente
{
    public List<QuejaCliente> Quejas { get; set; } = new();
    public int Meses { get; set; } = QuejasClienteService.Meses;
    /// <summary>Se buscó de verdad (el paciente tiene cédula): sin quejas, el chip dice «No se detectaron quejas».</summary>
    public bool Buscada { get; set; }
    public int Abiertas => Quejas.Count(q => q.Abierta);
    public bool AlgunaDeEsteReembolso => Quejas.Any(q => q.DeEsteReembolso);
}

public sealed class QuejaCliente
{
    public long Ticket { get; set; }
    public string Url { get; set; } = "";
    public DateTime Creada { get; set; }
    /// <summary>Como lo ve el cliente en el App: Recibida, En proceso o Gestionada.</summary>
    public string Estado { get; set; } = "";
    public bool Abierta { get; set; }
    public string? Asunto { get; set; }
    public string? Tipo { get; set; }
    public string? Motivo { get; set; }
    /// <summary>Por dónde entró: App, Portal, la creó un agente, correo… (el «Canal de ingreso» del ticket si lo dice).</summary>
    public string? Canal { get; set; }
    /// <summary>De quién es la queja frente al caso: el paciente, el titular u otra persona del contrato.</summary>
    public string DeQuien { get; set; } = "";
    public string? NombreBeneficiario { get; set; }
    /// <summary>Lo que escribió el cliente (la descripción del requerimiento).</summary>
    public string? Texto { get; set; }
    /// <summary>Nombra el sobre de este caso o su ticket.</summary>
    public bool DeEsteReembolso { get; set; }
}

public sealed class QuejasClienteService
{
    public const long FormularioQueja = 8131101818125;
    public const long FormularioComercial = 37436803896205;
    public const long CampoContrato = 360039631111;
    public const long CampoIdCliente = 360032254511;
    public const long CampoIdBeneficiario = 360039692572;
    public const long CampoNombreBeneficiario = 360021773692;
    public const long CampoProductos = 360039637031;
    public const long CampoRegion = 360021559251;
    public const long CampoTipo = 8132224258445;
    public const long CampoMotivo = 32860214809229;
    public const long CampoDescripcion = 8168531923085;
    public const long CampoCanal = 360039612191;
    /// <summary>Hasta cuándo se buscan: 12 meses, como los sobres anteriores y las liquidaciones.</summary>
    public const int Meses = 12;

    private readonly ParametrosZendesk _zendesk;
    private readonly IHttpClientFactory _http;
    private readonly IMemoryCache _cache;
    private readonly ILogger<QuejasClienteService> _log;

    public QuejasClienteService(ParametrosZendesk zendesk, IHttpClientFactory http, IMemoryCache cache, ILogger<QuejasClienteService> log)
    {
        _zendesk = zendesk; _http = http; _cache = cache; _log = log;
    }

    /// <summary>Encendido con «Quejas:Habilitado» (App Setting Quejas__Habilitado): apagado, no se registra ni se muestra.</summary>
    public static bool Habilitado(IConfiguration config) => config.GetValue<bool>("Quejas:Habilitado");

    /// <summary>
    /// Las quejas del cliente: 3 o 4 búsquedas en Zendesk (cédula del paciente, cédula del titular, número de contrato y el
    /// formulario comercial por la cédula), guardadas 30 min. Null si Zendesk no respondió (el chip ofrece «Reintentar»).
    /// </summary>
    public async Task<QuejasCliente?> BuscarAsync(IdentidadQuejas id, CancellationToken ct, bool forzar = false)
    {
        if (IdentidadQuejas.Cedula(id.CedulaPaciente).Length < 6) return new QuejasCliente();
        var clave = "quejas:v2:" + id.Clave;
        if (!forzar && _cache.TryGetValue(clave, out QuejasCliente? guardadas) && guardadas != null) return guardadas;
        try
        {
            var (token, raiz) = await _zendesk.ObtenerAsync(ParametrosZendesk.Reembolso, ct);
            using var cli = _http.CreateClient();
            cli.Timeout = TimeSpan.FromSeconds(20);
            cli.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + token);
            cli.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            var desde = DateTime.UtcNow.AddMonths(-Meses).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var consultas = Consultas(id, desde);
            var respuestas = new List<JsonDocument>();
            try
            {
                foreach (var q in consultas)
                {
                    var r = await cli.GetAsync($"{raiz}/api/v2/search.json?query={Uri.EscapeDataString(q)}&sort_by=created_at&sort_order=desc&per_page=100", ct);
                    if (!r.IsSuccessStatusCode)
                    {
                        _log.LogWarning("Zendesk respondió {Estado} al buscar quejas.", (int)r.StatusCode);
                        return null;
                    }
                    respuestas.Add(JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct)));
                }
                var etiquetas = await EtiquetasAsync(cli, raiz, ct);
                var res = Quejas(respuestas.Select(d => d.RootElement), id, raiz, etiquetas);
                _cache.Set(clave, res, TimeSpan.FromMinutes(30));
                return res;
            }
            finally { foreach (var d in respuestas) d.Dispose(); }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "No se pudieron buscar las quejas del cliente en Zendesk.");
            return null;
        }
    }

    /// <summary>
    /// Las búsquedas: por cédula como texto libre (el ticket la tiene en «Identificación del cliente» o «del beneficiario»; después
    /// se comprueba el campo) y por el campo de número de contrato. Cada una, solo en el formulario de quejas y en el periodo.
    /// </summary>
    public static List<string> Consultas(IdentidadQuejas id, string desde)
    {
        var res = new List<string>();
        var paciente = IdentidadQuejas.Cedula(id.CedulaPaciente);
        var titular = IdentidadQuejas.Cedula(id.CedulaTitular);
        res.Add($"type:ticket ticket_form_id:{FormularioQueja} created>{desde} {paciente}");
        if (titular.Length >= 6 && titular != paciente) res.Add($"type:ticket ticket_form_id:{FormularioQueja} created>{desde} {titular}");
        if (id.Contrato is > 0) res.Add($"type:ticket ticket_form_id:{FormularioQueja} created>{desde} custom_field_{CampoContrato}:{id.Contrato}");
        // «Quejas/Peticiones Comercial» no trae producto ni región: ahí solo por la cédula del paciente.
        res.Add($"type:ticket ticket_form_id:{FormularioComercial} created>{desde} {paciente}");
        return res;
    }

    /// <summary>
    /// De las respuestas de la búsqueda, las quejas de verdad de este cliente, sin repetir: la cédula tiene que estar en su campo
    /// (la búsqueda por texto trae también un teléfono o una factura que la contenga), y el contrato tiene que coincidir en número,
    /// producto y región (el número solo se repite entre contratos). Si al ticket le falta el producto o la región, entra solo si
    /// su cédula es de una persona del contrato; si no, no se puede saber de qué contrato es y no se muestra.
    /// </summary>
    public static QuejasCliente Quejas(IEnumerable<JsonElement> respuestas, IdentidadQuejas id, string raiz,
                                       IReadOnlyDictionary<long, Dictionary<string, string>>? etiquetas = null)
    {
        var paciente = IdentidadQuejas.Cedula(id.CedulaPaciente);
        var titular = IdentidadQuejas.Cedula(id.CedulaTitular);
        var producto = string.IsNullOrWhiteSpace(id.Producto) ? null : "producto_" + id.Producto.Trim().ToLowerInvariant();
        var region = RegionZendesk(id.Region);
        var delContrato = (id.CedulasContrato ?? Array.Empty<string>()).Select(IdentidadQuejas.Cedula).Where(c => c.Length >= 6).ToHashSet();
        var vistas = new Dictionary<long, QuejaCliente>();
        foreach (var resp in respuestas)
        {
            if (!resp.TryGetProperty("results", out var rs) || rs.ValueKind != JsonValueKind.Array) continue;
            foreach (var t in rs.EnumerateArray())
            {
                if (!t.TryGetProperty("id", out var i) || !i.TryGetInt64(out var ticket) || vistas.ContainsKey(ticket)) continue;
                var form = t.TryGetProperty("ticket_form_id", out var f) && f.ValueKind == JsonValueKind.Number ? f.GetInt64() : 0;
                if (form != FormularioQueja && form != FormularioComercial) continue;
                var campos = Campos(t);
                string C(long campo) => campos.GetValueOrDefault(campo) ?? "";
                var benef = IdentidadQuejas.Cedula(C(CampoIdBeneficiario));
                var cliente = IdentidadQuejas.Cedula(C(CampoIdCliente));
                var porCedula = benef == paciente || cliente == paciente || (titular.Length >= 6 && (cliente == titular || benef == titular));
                var mismoNumero = id.Contrato is > 0 && C(CampoContrato) == id.Contrato.Value.ToString(CultureInfo.InvariantCulture) && form == FormularioQueja;
                var prodTicket = C(CampoProductos).ToLowerInvariant();
                var regTicket = C(CampoRegion).ToLowerInvariant();
                var confirmado = producto != null && region != null && prodTicket == producto && regTicket == region;
                var deAlguienDelContrato = delContrato.Contains(benef) || delContrato.Contains(cliente);
                var porContrato = mismoNumero && (confirmado || ((prodTicket.Length == 0 || regTicket.Length == 0) && deAlguienDelContrato));
                if (!porCedula && !porContrato) continue;
                var estado = t.TryGetProperty("status", out var st) ? st.GetString() ?? "" : "";
                var creada = t.TryGetProperty("created_at", out var cr) && cr.TryGetDateTime(out var dt) ? dt : DateTime.MinValue;
                var asunto = t.TryGetProperty("subject", out var su) ? su.GetString() : null;
                var texto = C(CampoDescripcion);
                if (texto.Length == 0 && t.TryGetProperty("description", out var de)) texto = de.GetString() ?? "";
                texto = System.Net.WebUtility.HtmlDecode(texto).Replace(' ', ' ').Trim();
                vistas[ticket] = new QuejaCliente
                {
                    Ticket = ticket, Url = EnlacesSistemas.ZendeskTicket(raiz, ticket), Creada = creada,
                    Estado = estado switch { "new" or "open" => "Recibida", "pending" or "hold" => "En proceso", "solved" or "closed" => "Gestionada", _ => "Sin estado" },
                    Abierta = estado is not ("solved" or "closed"),
                    Asunto = asunto,
                    Tipo = Etiqueta(etiquetas, CampoTipo, C(CampoTipo)),
                    Motivo = Etiqueta(etiquetas, CampoMotivo, C(CampoMotivo)),
                    Canal = Canal(t, Etiqueta(etiquetas, CampoCanal, C(CampoCanal))),
                    DeQuien = benef == paciente ? "Del paciente"
                            : cliente == paciente ? "Del paciente, como titular"
                            : titular.Length >= 6 && (benef == titular || cliente == titular) ? "Del titular"
                            : "De otra persona del contrato",
                    NombreBeneficiario = C(CampoNombreBeneficiario) is { Length: > 0 } nb ? nb : null,
                    Texto = texto,
                    DeEsteReembolso = Menciona(id, asunto, texto),
                };
            }
        }
        return new QuejasCliente { Quejas = vistas.Values.OrderByDescending(q => q.Creada).ToList(), Buscada = true };
    }

    /// <summary>La región del contrato como la etiqueta Zendesk: «S»/«Sierra» → sierra, «C» → costa, «A» → austro.</summary>
    public static string? RegionZendesk(string? region)
    {
        var r = (region ?? "").Trim().ToLowerInvariant();
        return r.Length == 0 ? null : r[0] switch { 's' => "sierra", 'c' => "costa", 'a' => "austro", _ => r };
    }

    private static Dictionary<long, string> Campos(JsonElement t)
    {
        var res = new Dictionary<long, string>();
        if (t.TryGetProperty("custom_fields", out var cs) && cs.ValueKind == JsonValueKind.Array)
            foreach (var c in cs.EnumerateArray())
                if (c.TryGetProperty("id", out var i) && i.TryGetInt64(out var id) && c.TryGetProperty("value", out var v))
                    res[id] = v.ValueKind switch
                    {
                        JsonValueKind.String => v.GetString() ?? "",
                        JsonValueKind.Number => v.GetRawText(),
                        _ => "",
                    };
        return res;
    }

    /// <summary>El nombre legible de una etiqueta de Zendesk («app_tipo_problema» → «App/Web»); sin catálogo, la etiqueta en palabras.</summary>
    private static string? Etiqueta(IReadOnlyDictionary<long, Dictionary<string, string>>? etiquetas, long campo, string valor)
    {
        if (valor.Length == 0) return null;
        if (etiquetas != null && etiquetas.TryGetValue(campo, out var ops) && ops.TryGetValue(valor, out var nombre)) return nombre;
        var t = valor.Replace("_", " ").Replace("clone1", "").Trim();
        return t.Length == 0 ? null : char.ToUpper(t[0], CultureInfo.InvariantCulture) + t[1..];
    }

    private static string? Canal(JsonElement t, string? canalDelCampo)
    {
        if (!string.IsNullOrWhiteSpace(canalDelCampo)) return canalDelCampo;
        var tags = t.TryGetProperty("tags", out var tg) && tg.ValueKind == JsonValueKind.Array
            ? tg.EnumerateArray().Select(x => x.GetString() ?? "").ToHashSet() : new HashSet<string>();
        if (tags.Contains("app_canal_de_ingreso")) return "App";
        if (tags.Contains("portal_clientes_canal_de_ingreso")) return "Portal";
        var via = t.TryGetProperty("via", out var v) && v.ValueKind == JsonValueKind.Object && v.TryGetProperty("channel", out var ch) ? ch.GetString() : null;
        return via switch { "email" => "Correo", "web" => "La ingresó un agente", "api" => "App o Portal", _ => null };
    }

    /// <summary>¿La queja habla de este reembolso? Nombra su sobre (NA-…) o su ticket.</summary>
    private static bool Menciona(IdentidadQuejas id, string? asunto, string texto)
    {
        var todo = (asunto ?? "") + " " + texto;
        if (!string.IsNullOrWhiteSpace(id.NumeroSobre) && todo.Contains(id.NumeroSobre.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        var soloNumero = (id.NumeroSobre ?? "").Trim().ToUpperInvariant().Replace("NA-", "");
        if (soloNumero.Length >= 6 && System.Text.RegularExpressions.Regex.IsMatch(todo, $@"\b{soloNumero}\b", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1))) return true;
        return id.TicketSobre is > 0 && System.Text.RegularExpressions.Regex.IsMatch(todo, $@"\b{id.TicketSobre}\b", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1));
    }

    /// <summary>Los nombres legibles del tipo, el motivo y el canal (el catálogo de Zendesk), guardados 12 h. Vacío si no responde.</summary>
    private async Task<Dictionary<long, Dictionary<string, string>>> EtiquetasAsync(HttpClient cli, string raiz, CancellationToken ct)
    {
        const string clave = "quejas:etiquetas:v1";
        if (_cache.TryGetValue(clave, out Dictionary<long, Dictionary<string, string>>? guardadas) && guardadas != null) return guardadas;
        var res = new Dictionary<long, Dictionary<string, string>>();
        foreach (var campo in new[] { CampoTipo, CampoMotivo, CampoCanal })
        {
            try
            {
                var r = await cli.GetAsync($"{raiz}/api/v2/ticket_fields/{campo}.json", ct);
                if (!r.IsSuccessStatusCode) continue;
                using var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
                var ops = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (d.RootElement.TryGetProperty("ticket_field", out var tf) && tf.TryGetProperty("custom_field_options", out var os) && os.ValueKind == JsonValueKind.Array)
                    foreach (var o in os.EnumerateArray())
                        if (o.TryGetProperty("value", out var v) && o.TryGetProperty("name", out var n) && v.GetString() is { Length: > 0 } val)
                            ops[val] = (n.GetString() ?? val).Trim();
                res[campo] = ops;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogWarning(ex, "No se pudo leer el catálogo del campo {Campo} de Zendesk.", campo);
            }
        }
        if (res.Count == 3) _cache.Set(clave, res, TimeSpan.FromHours(12));
        return res;
    }
}
