using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using app_ocr_ai_models.Data;
using app_tramites.Services.Zendesk;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.TipoReembolso;

// =============================================================================
// Escritura del tipo en Zendesk: trazada, con reintentos y configurable.
//
//   · Nada se escribe en el momento. Al revisar un sobre (o cuando Nexus decide solo, si se prende) se anota un ENVÍO
//     (TipoReembolsoEnvio). Un solo envío abierto por sobre: si el tipo cambia antes de enviarse, se actualiza ese.
//   · Un proceso en segundo plano (EnvioZendeskTipoWorker) los manda. Por cada uno: lee el ticket (GET), y si está
//     cerrado, si ya tiene ese valor o si una persona cambió el tipo a mano en Zendesk, no escribe y deja el motivo.
//     Si no, cambia SOLO el campo «Tipo de Reembolso» (PUT con safe_update: no pisa un cambio hecho al mismo tiempo).
//     No agrega comentarios ni cambia estado, grupo ni agente.
//   · Cada intento queda en TipoReembolsoEnvioIntento. Si Zendesk no responde, pide esperar o hubo un cambio al mismo
//     tiempo, se reintenta cada vez más espaciado (1 min, 5 min, 30 min, 2 h, 12 h) hasta ZD_MAX_INTENTOS; después,
//     Fallido. Credenciales, permisos o un valor que no existe no se reintentan solos: repetir no lo arregla.
//   · Desde «Envíos a Zendesk» se reintenta (uno o todos los fallidos) o se cancela.
//   · A MANO (Origen Manual): una persona manda uno, los marcados o todos los de un filtro, en una TANDA. Antes de
//     confirmar ve qué pasa con cada uno (PlanEnvioZendesk) y marca uno por uno los que sobrescriben un tipo que el
//     ticket ya tenía. Se guarda lo que vio (ValorVisto): si al escribir el ticket tiene otra cosa, no se escribe.
//     VOLVER ATRÁS (Origen Deshacer) vuelve a poner lo que tenía el ticket antes de que Nexus lo cambiara (ValorAntes).
//     De cada intento queda lo que contestó Zendesk (RespuestaZendesk), sin datos personales.
//   · Configurable: ZD_ESCRIBIR (apagado por defecto), ZD_ESCRIBIR_REVISADOS, ZD_ESCRIBIR_NEXUS, ZD_MAX_INTENTOS,
//     ZD_POR_MINUTO, ZD_RESPETAR_PERSONAS. Con ZD_ESCRIBIR = 0 no se anotan envíos nuevos ni se manda nada; lo que ya
//     estaba pendiente espera a que se prenda.
// =============================================================================

public sealed class TipoReembolsoEnvio
{
    public long Id { get; set; }
    public string NumeroSobre { get; set; } = null!;
    public long? Ticket { get; set; }
    /// <summary>El tipo que se pone (código). Null al volver atrás a un valor que no es un tipo de Nexus o a «sin tipo».</summary>
    public string? Categoria { get; set; }
    /// <summary>El valor que se escribe en el campo. Null = dejarlo vacío (volver atrás a «sin tipo»).</summary>
    public string? ValorZendesk { get; set; }
    /// <summary>Revision | Nexus | Manual | Deshacer.</summary>
    public string Origen { get; set; } = null!;
    public long? EvaluacionId { get; set; }
    public long? RevisionId { get; set; }
    public string Estado { get; set; } = null!;
    public int Intentos { get; set; }
    public DateTime? ProximoIntento { get; set; }
    public string? Motivo { get; set; }
    public string? ValorAntes { get; set; }
    public string Usuario { get; set; } = null!;
    public DateTime Creado { get; set; }
    public DateTime Actualizado { get; set; }
    public DateTime? Escrito { get; set; }
    /// <summary>La tanda en la que lo pidió una persona (null: los automáticos).</summary>
    public int? Tanda { get; set; }
    /// <summary>Producto del contrato, para buscar los envíos por producto.</summary>
    public string? Producto { get; set; }
    /// <summary>Lo que tenía el campo en Zendesk cuando la persona confirmó (null = sin tipo).</summary>
    public string? ValorVisto { get; set; }
    /// <summary>La persona confirmó cambiar el tipo que ya tenía el ticket (el de <see cref="ValorVisto"/>).</summary>
    public bool Sobrescribir { get; set; }
    /// <summary>El envío que este deshace.</summary>
    public long? Deshace { get; set; }
}

/// <summary>Un envío hecho de una vez por una persona: enviar, volver a enviar o volver atrás.</summary>
public sealed class TipoReembolsoTanda
{
    public int Id { get; set; }
    /// <summary>Ver <see cref="AccionTanda"/>.</summary>
    public string Accion { get; set; } = null!;
    /// <summary>De dónde salió: «Corrida 1 · Hospitalario», «Sobre NA-…», «Envíos a Zendesk · Fallidos».</summary>
    public string? Origen { get; set; }
    public int? LoteId { get; set; }
    public int Total { get; set; }
    public int Sobrescriben { get; set; }
    /// <summary>Lo que quedó fuera y por qué.</summary>
    public string? Resumen { get; set; }
    public string Usuario { get; set; } = null!;
    public DateTime Creado { get; set; }
}

public static class AccionTanda
{
    public const string Enviar = "ENVIAR", Reenviar = "REENVIAR", Deshacer = "DESHACER";
    public static string Nombre(string? a) => a switch { Reenviar => "Volver a enviar", Deshacer => "Volver atrás", _ => "Enviar" };
}

public sealed class TipoReembolsoEnvioIntento
{
    public long Id { get; set; }
    public long EnvioId { get; set; }
    public DateTime FechaHora { get; set; }
    public string Resultado { get; set; } = null!;
    public int? Http { get; set; }
    public string? Mensaje { get; set; }
    public string? ValorAntes { get; set; }
    public string? ValorDespues { get; set; }
    public string? Usuario { get; set; }
    /// <summary>Lo que contestó Zendesk, sin datos personales: el cambio que registró (antes y después), lo leído del
    /// ticket si no se escribió, o el error tal cual.</summary>
    public string? RespuestaZendesk { get; set; }
}

public static class EstadoEnvio
{
    public const string Pendiente = "Pendiente", Escrito = "Escrito", Omitido = "Omitido", Fallido = "Fallido", Cancelado = "Cancelado";
    public static readonly string[] Todos = { Pendiente, Escrito, Omitido, Fallido, Cancelado };
}

/// <summary>Lo que pasó en un intento.</summary>
public sealed record ResultadoEnvio(string Resultado, int? Http, string Mensaje, string? Antes = null, string? Despues = null, TimeSpan? Espera = null,
                                    string? Respuesta = null)
{
    public const string Escrito = "Escrito", Omitido = "Omitido", Reintentar = "Reintentar", Fallido = "Fallido";
}

/// <summary>
/// Las llamadas a Zendesk de un envío. Sin base de datos: así se prueba con un Zendesk simulado.
/// </summary>
public static class EscrituraZendeskTipo
{
    /// <summary>Canales de Zendesk que son una persona trabajando el ticket (no una integración ni un disparador).</summary>
    private static readonly HashSet<string> CanalesDePersona = new(StringComparer.OrdinalIgnoreCase) { "web", "mobile", "mobile_sdk" };

    public static string N(string? s) =>
        new string((s ?? "").Normalize(NormalizationForm.FormD).Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c)
            != System.Globalization.UnicodeCategory.NonSpacingMark).ToArray()).Trim().ToLowerInvariant().Replace(' ', '_');

    /// <summary>El valor (etiqueta) de la opción del campo que corresponde al tipo: por su valor o por su nombre.</summary>
    public static string? Opcion(IReadOnlyList<(string Nombre, string Valor)> opciones, params string?[] candidatos)
    {
        foreach (var c in candidatos.Where(x => !string.IsNullOrWhiteSpace(x)))
        {
            var o = opciones.FirstOrDefault(x => N(x.Valor) == N(c)).Valor ?? opciones.FirstOrDefault(x => N(x.Nombre) == N(c)).Valor;
            if (o != null) return o;
        }
        return null;
    }

    /// <summary>Opciones del campo desplegable (nombre que se ve y etiqueta que se guarda). Solo lectura.</summary>
    public static async Task<List<(string Nombre, string Valor)>> OpcionesAsync(HttpClient cli, string raiz, long campo, CancellationToken ct)
    {
        using var r = await cli.GetAsync($"{raiz}/api/v2/ticket_fields/{campo}.json", ct);
        r.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
        var l = new List<(string, string)>();
        if (doc.RootElement.GetProperty("ticket_field").TryGetProperty("custom_field_options", out var ops) && ops.ValueKind == JsonValueKind.Array)
            foreach (var o in ops.EnumerateArray())
                l.Add((o.GetProperty("name").GetString() ?? "", o.GetProperty("value").GetString() ?? ""));
        return l;
    }

    /// <summary>Lo que interesa de un ticket: estado, sello de la última modificación y el valor del campo del tipo.</summary>
    public static (string? Estado, string? Valor, string? Sello) Leido(JsonElement t, long campo)
    {
        string? estado = t.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        string? sello = t.TryGetProperty("updated_at", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        string? valor = null;
        if (t.TryGetProperty("custom_fields", out var cf) && cf.ValueKind == JsonValueKind.Array)
            foreach (var f in cf.EnumerateArray())
                if (f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.GetInt64() == campo
                    && f.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String)
                    valor = v.GetString();
        return (estado, string.IsNullOrWhiteSpace(valor) ? null : valor, sello);
    }

    public sealed record TicketLeido(long Id, string? Estado, string? Valor, string? Sello);

    /// <summary>Lee varios tickets de una vez (de a 100 por pedido). Los que no vienen no están en Zendesk. Solo lectura.</summary>
    public static async Task<Dictionary<long, TicketLeido>> LeerAsync(HttpClient cli, string raiz, IEnumerable<long> tickets, long campo, CancellationToken ct)
    {
        var r = new Dictionary<long, TicketLeido>();
        foreach (var lote in tickets.Distinct().Chunk(100))
        {
            using var g = await cli.GetAsync($"{raiz}/api/v2/tickets/show_many.json?ids={string.Join(',', lote)}", ct);
            g.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await g.Content.ReadAsStringAsync(ct));
            foreach (var t in doc.RootElement.GetProperty("tickets").EnumerateArray())
            {
                if (!t.TryGetProperty("id", out var idt) || idt.ValueKind != JsonValueKind.Number) continue;
                var (estado, valor, sello) = Leido(t, campo);
                r[idt.GetInt64()] = new(idt.GetInt64(), estado, valor, sello);
            }
        }
        return r;
    }

    /// <summary>
    /// Un intento: lee el ticket, decide si corresponde y cambia solo el campo del tipo. <paramref name="valor"/> null deja
    /// el campo vacío (volver atrás a «sin tipo»). <paramref name="antesDeEscribir"/>, para lo que pidió una persona: mira
    /// lo que tiene ahora el ticket y devuelve el motivo para no escribir, o null.
    /// </summary>
    public static async Task<ResultadoEnvio> IntentarAsync(HttpClient cli, string raiz, long ticket, long campo, string? valor,
                                                           bool respetarPersonas, CancellationToken ct, Func<string?, string?>? antesDeEscribir = null)
    {
        try
        {
            // 1. El ticket como está ahora.
            using var g = await cli.GetAsync($"{raiz}/api/v2/tickets/{ticket}.json", ct);
            var tg = await Texto(g, ct);
            if (!g.IsSuccessStatusCode) return PorRespuesta(g, tg, "leer el ticket") with { Respuesta = RespuestaError(g, tg) };
            string? estado, actual, sello;
            using (var doc = JsonDocument.Parse(tg))
                (estado, actual, sello) = Leido(doc.RootElement.GetProperty("ticket"), campo);
            var leido = JsonSerializer.Serialize(new { leido = new { id = ticket, status = estado, updated_at = sello, valor_del_campo = actual } });
            var http = (int)g.StatusCode;
            if (string.Equals(estado, "closed", StringComparison.OrdinalIgnoreCase))
                return new(ResultadoEnvio.Omitido, http, "El ticket está cerrado: Zendesk no deja cambiarlo.", actual, Respuesta: leido);
            if (actual is null ? valor is null : string.Equals(actual, valor, StringComparison.OrdinalIgnoreCase))
                return new(ResultadoEnvio.Omitido, http, valor is null ? "El ticket ya estaba sin tipo." : "Zendesk ya tenía ese tipo.", actual, actual, Respuesta: leido);
            if (antesDeEscribir?.Invoke(actual) is string no)
                return new(ResultadoEnvio.Omitido, http, no, actual, Respuesta: leido);

            // 2. ¿Una persona puso el tipo a mano en Zendesk? Eso no se pisa (en lo automático).
            if (respetarPersonas && actual != null)
            {
                var quien = await PersonaQueLoCambioAsync(cli, raiz, ticket, campo, ct);
                if (quien != null)
                    return new(ResultadoEnvio.Omitido, 200, $"Lo puso {quien} en Zendesk: no se cambia lo que eligió una persona.", actual, Respuesta: leido);
            }

            // 3. Solo el campo del tipo; safe_update: si alguien guardó el ticket entre la lectura y ahora, Zendesk responde 409.
            var cuerpo = JsonSerializer.Serialize(new
            {
                ticket = new { custom_fields = new[] { new { id = campo, value = valor } }, safe_update = sello != null, updated_stamp = sello },
            });
            using var p = await cli.PutAsync($"{raiz}/api/v2/tickets/{ticket}.json", new StringContent(cuerpo, Encoding.UTF8, "application/json"), ct);
            var texto = await Texto(p, ct);
            if (!p.IsSuccessStatusCode)
                return PorRespuesta(p, texto, "escribir el tipo") with { Antes = actual, Respuesta = RespuestaError(p, texto) };
            string? despues = null, respuesta;
            using (var doc = JsonDocument.Parse(texto))
            {
                if (doc.RootElement.TryGetProperty("ticket", out var t)) despues = Leido(t, campo).Valor;
                respuesta = RespuestaCambio(doc.RootElement, campo, p);
            }
            if (!(despues is null ? valor is null : string.Equals(despues, valor, StringComparison.OrdinalIgnoreCase)))
                return new(ResultadoEnvio.Fallido, (int)p.StatusCode, $"Zendesk respondió bien pero el campo quedó en «{despues ?? "vacío"}».", actual, despues, Respuesta: respuesta);
            return new(ResultadoEnvio.Escrito, (int)p.StatusCode, valor is null ? "Tipo borrado en Zendesk: el ticket queda sin tipo." : "Tipo escrito en Zendesk.",
                       actual, despues, Respuesta: respuesta);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new(ResultadoEnvio.Reintentar, null, "Zendesk no respondió: " + Cortar(ex.Message, 300));
        }
    }

    /// <summary>
    /// De la respuesta al cambio, lo que sirve para seguirlo y deshacerlo, sin datos personales: el registro del cambio en
    /// Zendesk (id, fecha, autor y canal), el cambio del campo del tipo (antes y después) y el estado del ticket.
    /// </summary>
    public static string RespuestaCambio(JsonElement r, long campo, HttpResponseMessage? http = null)
    {
        object? audit = null, ticket = null;
        if (r.TryGetProperty("audit", out var a) && a.ValueKind == JsonValueKind.Object)
        {
            object? cambio = null;
            if (a.TryGetProperty("events", out var evs) && evs.ValueKind == JsonValueKind.Array)
                foreach (var e in evs.EnumerateArray())
                    if (e.TryGetProperty("type", out var ty) && ty.GetString() == "Change" && e.TryGetProperty("field_name", out var fn)
                        && fn.ToString() == campo.ToString(System.Globalization.CultureInfo.InvariantCulture))
                        cambio = new { id = Num(e, "id"), previous_value = Txt(e, "previous_value"), value = Txt(e, "value") };
            audit = new
            {
                id = Num(a, "id"), created_at = Txt(a, "created_at"), author_id = Num(a, "author_id"),
                via = a.TryGetProperty("via", out var via) && via.TryGetProperty("channel", out var ch) ? ch.ToString() : null,
                cambio,
            };
        }
        if (r.TryGetProperty("ticket", out var t) && t.ValueKind == JsonValueKind.Object)
            ticket = new { id = Num(t, "id"), status = Txt(t, "status"), updated_at = Txt(t, "updated_at") };
        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["audit"] = audit, ["ticket"] = ticket, ["x-request-id"] = Pedido(http) });

        static long? Num(JsonElement x, string k) => x.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
        static string? Txt(JsonElement x, string k) => x.TryGetProperty(k, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? v.ToString() : null;
    }

    /// <summary>Un error de Zendesk tal cual vino (el cuerpo y el código), con el id del pedido para preguntarle a Zendesk.</summary>
    public static string RespuestaError(HttpResponseMessage r, string texto)
    {
        var o = new Dictionary<string, object?> { ["http"] = (int)r.StatusCode, ["x-request-id"] = Pedido(r) };
        try { using var d = JsonDocument.Parse(texto); o["cuerpo"] = d.RootElement.Clone(); }
        catch (JsonException) { o["cuerpo"] = Cortar(texto, 2000); }
        return Cortar(JsonSerializer.Serialize(o), 4000);
    }

    private static string? Pedido(HttpResponseMessage? r) =>
        r == null ? null
        : r.Headers.TryGetValues("X-Request-Id", out var v) ? v.FirstOrDefault()
        : r.Headers.TryGetValues("X-Zendesk-Request-Id", out var z) ? z.FirstOrDefault() : null;

    /// <summary>Nombre de quien cambió el campo por última vez, si fue una persona desde Zendesk; null si no.</summary>
    private static async Task<string?> PersonaQueLoCambioAsync(HttpClient cli, string raiz, long ticket, long campo, CancellationToken ct)
    {
        string? url = $"{raiz}/api/v2/tickets/{ticket}/audits.json";
        (long Autor, bool Persona)? ultimo = null;
        for (var pag = 0; url != null && pag < 5; pag++)
        {
            using var r = await cli.GetAsync(url, ct);
            if (!r.IsSuccessStatusCode) return null;   // sin historial no se puede saber: se escribe
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
            foreach (var a in doc.RootElement.GetProperty("audits").EnumerateArray())
            {
                var canal = a.TryGetProperty("via", out var via) && via.TryGetProperty("channel", out var ch) ? ch.GetString() : null;
                foreach (var e in a.GetProperty("events").EnumerateArray())
                    if (e.TryGetProperty("type", out var ty) && ty.GetString() == "Change"
                        && e.TryGetProperty("field_name", out var fn) && fn.ToString() == campo.ToString(System.Globalization.CultureInfo.InvariantCulture))
                        ultimo = (a.TryGetProperty("author_id", out var au) && au.ValueKind == JsonValueKind.Number ? au.GetInt64() : 0,
                                  canal != null && CanalesDePersona.Contains(canal));
            }
            url = doc.RootElement.TryGetProperty("next_page", out var np) && np.ValueKind == JsonValueKind.String ? np.GetString() : null;
        }
        if (ultimo is not { Persona: true } u) return null;
        try
        {
            using var r = await cli.GetAsync($"{raiz}/api/v2/users/{u.Autor}.json", ct);
            if (r.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
                if (doc.RootElement.GetProperty("user").TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } nom) return nom;
            }
        }
        catch (HttpRequestException) { /* basta con saber que fue una persona */ }
        return "una persona";
    }

    /// <summary>Qué hacer según la respuesta de Zendesk.</summary>
    public static ResultadoEnvio PorRespuesta(HttpResponseMessage r, string texto, string que)
    {
        var c = (int)r.StatusCode;
        var detalle = Cortar(texto, 400);
        return c switch
        {
            401 => new(ResultadoEnvio.Fallido, c, "Zendesk rechazó las credenciales (401). Revisar el token; no se reintenta solo."),
            403 => new(ResultadoEnvio.Fallido, c, "El usuario de Zendesk no tiene permiso para " + que + " (403). No se reintenta solo."),
            404 => new(ResultadoEnvio.Fallido, c, "El ticket no existe en la instancia de reembolsos de Zendesk (404)."),
            409 => new(ResultadoEnvio.Reintentar, c, "Alguien guardó el ticket al mismo tiempo (409): se vuelve a intentar.", Espera: TimeSpan.FromMinutes(1)),
            422 when detalle.Contains("closed", StringComparison.OrdinalIgnoreCase) =>
                new(ResultadoEnvio.Omitido, c, "El ticket está cerrado: Zendesk no deja cambiarlo."),
            422 => new(ResultadoEnvio.Fallido, c, "Zendesk no aceptó el cambio (422): " + detalle),
            429 => new(ResultadoEnvio.Reintentar, c, "Zendesk pidió esperar (429).", Espera: r.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(1)),
            >= 500 => new(ResultadoEnvio.Reintentar, c, $"Zendesk falló ({c}) al {que}."),
            _ => new(ResultadoEnvio.Fallido, c, $"Respuesta inesperada de Zendesk ({c}) al {que}: {detalle}"),
        };
    }

    private static async Task<string> Texto(HttpResponseMessage r, CancellationToken ct)
    {
        try { return await r.Content.ReadAsStringAsync(ct); } catch { return ""; }
    }

    internal static string Cortar(string? s, int n) => s is null ? "" : s.Length <= n ? s : s[..n];
}

/// <summary>Anota, manda, reintenta y cancela los envíos del tipo a Zendesk.</summary>
public sealed class EnviosZendeskTipo
{
    public static readonly TimeSpan[] Esperas =
        { TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30), TimeSpan.FromHours(2), TimeSpan.FromHours(12) };
    public const string OrigenRevision = "Revision", OrigenNexus = "Nexus", OrigenManual = "Manual", OrigenDeshacer = "Deshacer";
    /// <summary>Lo pidió una persona (enviar, volver a enviar o volver atrás), no la revisión ni Nexus solo.</summary>
    public static bool EsAMano(string? origen) => origen is OrigenManual or OrigenDeshacer;
    private const long CampoTipoPorDefecto = 360029618432;

    private readonly ApplicationDbContext _db;
    private readonly ParametrosZendesk _zendesk;
    private readonly IHttpClientFactory _http;
    private readonly IMemoryCache _cache;
    private readonly ILogger<EnviosZendeskTipo> _log;

    public EnviosZendeskTipo(ApplicationDbContext db, ParametrosZendesk zendesk, IHttpClientFactory http, IMemoryCache cache, ILogger<EnviosZendeskTipo> log)
    {
        _db = db; _zendesk = zendesk; _http = http; _cache = cache; _log = log;
    }

    public sealed record Config(bool Escribir, bool Revisados, bool Nexus, int MaxIntentos, int PorMinuto, bool RespetarPersonas, long Campo);

    /// <summary>Se lee de la tabla en cada uso (no de la caché): apagar la escritura surte efecto en la siguiente vuelta.</summary>
    public async Task<Config> ConfigAsync(CancellationToken ct = default)
    {
        var p = await _db.Set<TipoReembolsoParametro>().AsNoTracking()
                         .Where(x => x.Clave.StartsWith("ZD_") || x.Clave == "CODIGO_ZENDESK_TIPO").ToDictionaryAsync(x => x.Clave, x => x.Valor, ct);
        bool B(string k, bool d) => p.TryGetValue(k, out var v) ? v.Trim() == "1" : d;
        int I(string k, int d, int min, int max) => p.TryGetValue(k, out var v) && int.TryParse(v, out var n) ? Math.Clamp(n, min, max) : d;
        return new Config(B("ZD_ESCRIBIR", false), B("ZD_ESCRIBIR_REVISADOS", true), B("ZD_ESCRIBIR_NEXUS", false),
                          I("ZD_MAX_INTENTOS", 5, 1, 20), I("ZD_POR_MINUTO", 30, 1, 300), B("ZD_RESPETAR_PERSONAS", true),
                          p.TryGetValue("CODIGO_ZENDESK_TIPO", out var c) && long.TryParse(c, out var cl) ? cl : CampoTipoPorDefecto);
    }

    /// <summary>
    /// Anota que hay que poner <paramref name="categoria"/> en el ticket del sobre. No hace nada si la escritura está apagada
    /// o no está prendida para ese origen. Nunca lanza: un fallo aquí no puede tumbar la revisión.
    /// </summary>
    public async Task<TipoReembolsoEnvio?> EncolarAsync(string numeroSobre, long? ticket, string categoria, string origen, long? evaluacionId,
                                                        long? revisionId, string usuario, CancellationToken ct = default)
    {
        try
        {
            var cfg = await ConfigAsync(ct);
            if (!cfg.Escribir || (origen == OrigenRevision ? !cfg.Revisados : !cfg.Nexus)) return null;
            var cat = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().FirstOrDefaultAsync(c => c.Codigo == categoria, ct);
            if (cat is null || string.IsNullOrWhiteSpace(cat.ValorZendesk)) return null;
            var ahora = DateTime.UtcNow;

            var abierto = await _db.Set<TipoReembolsoEnvio>()
                .FirstOrDefaultAsync(e => e.NumeroSobre == numeroSobre && (e.Estado == EstadoEnvio.Pendiente || e.Estado == EstadoEnvio.Fallido), ct);
            if (abierto is null)
            {
                var ultimo = await _db.Set<TipoReembolsoEnvio>().AsNoTracking().Where(e => e.NumeroSobre == numeroSobre)
                                      .OrderByDescending(e => e.Id).FirstOrDefaultAsync(ct);
                // Lo último que se escribió ya es esto: nada que hacer.
                if (ultimo is { Estado: EstadoEnvio.Escrito } && ultimo.Categoria == categoria) return null;
            }
            var e = abierto ?? new TipoReembolsoEnvio { NumeroSobre = numeroSobre, Creado = ahora };
            var cambio = abierto != null && abierto.Categoria != categoria;
            e.Ticket = ticket ?? e.Ticket; e.Categoria = categoria; e.ValorZendesk = cat.ValorZendesk; e.Origen = origen;
            e.EvaluacionId = evaluacionId; e.RevisionId = revisionId; e.Usuario = usuario; e.Actualizado = ahora; e.Motivo = null;
            if (e.Ticket is null)
            {
                e.Estado = EstadoEnvio.Omitido; e.Motivo = "El sobre no tiene ticket de Zendesk."; e.ProximoIntento = null;
            }
            else
            {
                e.Estado = EstadoEnvio.Pendiente; e.ProximoIntento = ahora;
                if (abierto is null || cambio || abierto.Estado == EstadoEnvio.Fallido) e.Intentos = 0;
            }
            if (abierto is null) _db.Add(e);
            await _db.SaveChangesAsync(ct);
            _db.Add(new TipoReembolsoEnvioIntento
            {
                EnvioId = e.Id, FechaHora = ahora, Resultado = "Pedido", Usuario = usuario,
                Mensaje = (abierto is null ? "Anotado" : cambio ? "Cambió el tipo" : "Vuelto a pedir") + $": {cat.Nombre} ({(origen == OrigenRevision ? "revisión" : "decisión de Nexus")})."
                          + (e.Estado == EstadoEnvio.Omitido ? " " + e.Motivo : ""),
                ValorDespues = cat.ValorZendesk,
            });
            await _db.SaveChangesAsync(ct);
            return e;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _db.ChangeTracker.Clear();
            _log.LogError(ex, "No se pudo anotar el envío a Zendesk del sobre {Sobre}.", numeroSobre);
            return null;
        }
    }

    /// <summary>Una vuelta del proceso: manda hasta ZD_POR_MINUTO envíos vencidos. Devuelve cuántos intentó.</summary>
    public async Task<int> ProcesarAsync(CancellationToken ct = default)
    {
        var cfg = await ConfigAsync(ct);
        if (!cfg.Escribir) return 0;
        var ahora = DateTime.UtcNow;
        var ids = await _db.Set<TipoReembolsoEnvio>().AsNoTracking()
            .Where(e => e.Estado == EstadoEnvio.Pendiente && e.ProximoIntento != null && e.ProximoIntento <= ahora)
            .OrderBy(e => e.ProximoIntento).ThenBy(e => e.Id).Select(e => e.Id).Take(cfg.PorMinuto).ToListAsync(ct);
        if (ids.Count == 0) return 0;

        var (cli, raiz) = await ClienteAsync(ct);
        using var liberar = cli;
        var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().ToListAsync(ct);
        string? Codigo(string? v) => BandejaZendesk.CodigoDeTexto(v, cats);
        string Nombre(string? c) => cats.FirstOrDefault(x => x.Codigo == c)?.Nombre ?? c ?? "";

        List<(string Nombre, string Valor)> opciones;
        try
        {
            opciones = await _cache.GetOrCreateAsync($"zd-opciones-{cfg.Campo}", async c =>
            {
                c.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15);
                return await EscrituraZendeskTipo.OpcionesAsync(cli, raiz, cfg.Campo, ct);
            }) ?? new();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "No se pudieron leer las opciones del campo Tipo de Reembolso en Zendesk; se intenta en la siguiente vuelta.");
            return 0;
        }

        var hechos = 0;
        foreach (var id in ids)
        {
            // Se toma el envío: si otra instancia de Nexus ya lo tomó, no se repite.
            var tomado = await _db.Set<TipoReembolsoEnvio>()
                .Where(e => e.Id == id && e.Estado == EstadoEnvio.Pendiente && e.ProximoIntento <= ahora)
                .ExecuteUpdateAsync(u => u.SetProperty(e => e.ProximoIntento, DateTime.UtcNow.AddMinutes(10)), ct);
            if (tomado == 0) continue;
            var e = await _db.Set<TipoReembolsoEnvio>().FirstAsync(x => x.Id == id, ct);
            var cat = cats.FirstOrDefault(c => c.Codigo == e.Categoria);
            // Volver atrás a «sin tipo» deja el campo vacío; lo demás tiene que ser una opción del campo.
            var valor = e.ValorZendesk is null ? null : EscrituraZendeskTipo.Opcion(opciones, e.ValorZendesk, cat?.Nombre, e.Categoria);
            // Lo pedido por una persona se escribe solo si el ticket tiene lo que ella vio al confirmar; no se mira quién lo
            // puso: ella ya decidió sobrescribirlo.
            var aMano = EsAMano(e.Origen);
            var r = e.ValorZendesk != null && valor is null
                ? new ResultadoEnvio(ResultadoEnvio.Fallido, null, $"«{e.ValorZendesk}» no es una opción del campo «Tipo de Reembolso» en Zendesk. Revisar el valor en Tipos de reembolso.")
                : await EscrituraZendeskTipo.IntentarAsync(cli, raiz, e.Ticket!.Value, cfg.Campo, valor, !aMano && cfg.RespetarPersonas, ct,
                      aMano ? actual => PlanEnvioZendesk.PuedeEscribir(actual, e.ValorVisto, e.Sobrescribir, e.Origen == OrigenDeshacer, Codigo, Nombre) : null);
            Registrar(e, r, cfg.MaxIntentos, ColaTipoReembolso.UsuarioAutomatico);
            await _db.SaveChangesAsync(ct);
            hechos++;
        }
        return hechos;
    }

    /// <summary>Aplica el resultado de un intento al envío y lo deja en la traza.</summary>
    public void Registrar(TipoReembolsoEnvio e, ResultadoEnvio r, int maxIntentos, string usuario) =>
        _db.Add(Aplicar(e, r, maxIntentos, usuario, DateTime.UtcNow));

    /// <summary>Estado, próximo intento y motivo según el resultado; devuelve la fila de la traza. Sin base de datos.</summary>
    public static TipoReembolsoEnvioIntento Aplicar(TipoReembolsoEnvio e, ResultadoEnvio r, int maxIntentos, string usuario, DateTime ahora)
    {
        e.Intentos++; e.Actualizado = ahora; e.Motivo = EscrituraZendeskTipo.Cortar(r.Mensaje, 600);
        if (r.Antes != null) e.ValorAntes = EscrituraZendeskTipo.Cortar(r.Antes, 120);
        switch (r.Resultado)
        {
            case ResultadoEnvio.Escrito: e.Estado = EstadoEnvio.Escrito; e.Escrito = ahora; e.ProximoIntento = null; break;
            case ResultadoEnvio.Omitido: e.Estado = EstadoEnvio.Omitido; e.ProximoIntento = null; break;
            case ResultadoEnvio.Reintentar when e.Intentos < maxIntentos:
                e.Estado = EstadoEnvio.Pendiente;
                var espera = Esperas[Math.Min(e.Intentos - 1, Esperas.Length - 1)];
                if (r.Espera is TimeSpan pedida && pedida > espera) espera = pedida;
                e.ProximoIntento = ahora + espera;
                e.Motivo = EscrituraZendeskTipo.Cortar($"{r.Mensaje} Próximo intento a las {HoraEcuador.DeUtc(e.ProximoIntento.Value):HH:mm}.", 600);
                break;
            case ResultadoEnvio.Reintentar:
                e.Estado = EstadoEnvio.Fallido; e.ProximoIntento = null;
                e.Motivo = EscrituraZendeskTipo.Cortar($"{r.Mensaje} Se agotaron los {maxIntentos} intentos.", 600);
                break;
            default: e.Estado = EstadoEnvio.Fallido; e.ProximoIntento = null; break;
        }
        return new TipoReembolsoEnvioIntento
        {
            EnvioId = e.Id, FechaHora = ahora, Resultado = r.Resultado, Http = r.Http, Mensaje = EscrituraZendeskTipo.Cortar(e.Motivo, 1000),
            ValorAntes = r.Antes == null ? null : EscrituraZendeskTipo.Cortar(r.Antes, 120),
            ValorDespues = r.Despues == null ? null : EscrituraZendeskTipo.Cortar(r.Despues, 120), Usuario = usuario,
            RespuestaZendesk = r.Respuesta,
        };
    }

    /// <summary>Vuelve a poner en cola un envío fallido u omitido (o uno pendiente, para ya).</summary>
    public async Task<bool> ReintentarAsync(long id, string usuario, CancellationToken ct = default)
    {
        var e = await _db.Set<TipoReembolsoEnvio>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (e is null || e.Ticket is null || e.Estado is EstadoEnvio.Escrito or EstadoEnvio.Cancelado) return false;
        if (e.Estado != EstadoEnvio.Pendiente && e.Estado != EstadoEnvio.Fallido
            && await _db.Set<TipoReembolsoEnvio>().AnyAsync(x => x.NumeroSobre == e.NumeroSobre && x.Id != e.Id
                                                            && (x.Estado == EstadoEnvio.Pendiente || x.Estado == EstadoEnvio.Fallido), ct))
            return false;   // ya hay otro abierto para ese sobre
        var antes = e.Estado;
        e.Estado = EstadoEnvio.Pendiente; e.Intentos = 0; e.ProximoIntento = DateTime.UtcNow; e.Actualizado = DateTime.UtcNow;
        e.Motivo = "Reintento pedido.";
        _db.Add(new TipoReembolsoEnvioIntento { EnvioId = e.Id, FechaHora = DateTime.UtcNow, Resultado = "Pedido", Usuario = usuario, Mensaje = $"Reintento pedido (estaba {antes})." });
        await _db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<int> ReintentarFallidosAsync(string usuario, CancellationToken ct = default)
    {
        var ids = await _db.Set<TipoReembolsoEnvio>().AsNoTracking().Where(e => e.Estado == EstadoEnvio.Fallido && e.Ticket != null)
                           .Select(e => e.Id).Take(5000).ToListAsync(ct);
        var n = 0;
        foreach (var id in ids) if (await ReintentarAsync(id, usuario, ct)) n++;
        return n;
    }

    public async Task<bool> CancelarAsync(long id, string usuario, CancellationToken ct = default)
    {
        var e = await _db.Set<TipoReembolsoEnvio>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (e is null || e.Estado is not (EstadoEnvio.Pendiente or EstadoEnvio.Fallido)) return false;
        e.Estado = EstadoEnvio.Cancelado; e.ProximoIntento = null; e.Actualizado = DateTime.UtcNow; e.Motivo = "Cancelado: no se escribe en Zendesk.";
        _db.Add(new TipoReembolsoEnvioIntento { EnvioId = e.Id, FechaHora = DateTime.UtcNow, Resultado = "Cancelado", Usuario = usuario, Mensaje = e.Motivo });
        await _db.SaveChangesAsync(ct);
        return true;
    }

    // ------------------------------------------------------------------ a mano: vista previa, tandas y volver atrás

    /// <summary>El cliente de la API de Zendesk de reembolsos.</summary>
    private async Task<(HttpClient Cli, string Raiz)> ClienteAsync(CancellationToken ct)
    {
        var (token, raiz) = await _zendesk.ObtenerAsync(ParametrosZendesk.Reembolso, ct);
        var cli = _http.CreateClient();
        cli.Timeout = TimeSpan.FromSeconds(30);
        cli.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        cli.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return (cli, raiz);
    }

    /// <summary>Lo que leyó una corrida de un ticket, y cuándo.</summary>
    public sealed record LeidoCorrida(long Ticket, string? EstadoTicket, string? CategoriaZendesk, DateTime Cuando);

    public static bool EsCerrado(string? estado) => estado is not null && (estado.Equals("closed", StringComparison.OrdinalIgnoreCase) || estado == "Cerrado");

    /// <summary>Lo último que se mandó a Zendesk de cada sobre (para el sello de la bandeja y de la corrida).</summary>
    public async Task<Dictionary<string, TipoReembolsoEnvio>> UltimosAsync(IReadOnlyCollection<string> sobres, CancellationToken ct) =>
        sobres.Count == 0 ? new()
        : (await _db.Set<TipoReembolsoEnvio>().AsNoTracking().Where(e => sobres.Contains(e.NumeroSobre)).ToListAsync(ct))
          .GroupBy(e => e.NumeroSobre).ToDictionary(g => g.Key, g => g.OrderByDescending(e => e.Id).First());

    /// <summary>
    /// El sello del último envío de un sobre, en pocas palabras: texto, clase (ok, curso, mal, pend) y el detalle para el
    /// título. <paramref name="tipoActual"/> es el tipo que tiene hoy el sobre: si se envió otro, lo dice.
    /// </summary>
    public static (string Texto, string Cls, string Titulo) Sello(TipoReembolsoEnvio e, string? tipoActual, Func<string?, string> nombre)
    {
        var tipo = e.Origen == OrigenDeshacer ? "lo de antes" : "«" + nombre(e.Categoria) + "»";
        var otro = e.Origen != OrigenDeshacer && e.Categoria != tipoActual;
        var cuando = HoraEcuador.DeUtc(e.Escrito ?? e.Actualizado).ToString("dd/MM/yyyy HH:mm");
        return e.Estado switch
        {
            EstadoEnvio.Escrito => (otro ? $"Se envió {tipo}" : "Enviado a Zendesk", "ok", $"Se escribió {tipo} en Zendesk el {cuando}."),
            EstadoEnvio.Pendiente => ("En la cola de envío", "curso", $"Se va a escribir {tipo} en Zendesk."),
            EstadoEnvio.Fallido => ("Falló el envío", "mal", e.Motivo ?? "Zendesk no aceptó el cambio."),
            EstadoEnvio.Omitido => ("No se envió", "pend", e.Motivo ?? "No se escribió en Zendesk."),
            _ => ("Envío cancelado", "", $"Se canceló el envío de {tipo} el {cuando}."),
        };
    }

    /// <summary>El estado del ticket para la pantalla: «Cerrado», «Abierto»… (la corrida ya lo guarda así; la lectura en vivo no).</summary>
    public static string? EstadoTexto(string? estado) => estado is null ? null : BandejaZendesk.EstadoEs.GetValueOrDefault(estado, estado);

    /// <summary>Los envíos anteriores de cada sobre.</summary>
    private async Task<Dictionary<string, List<EnvioPrevio>>> PreviosAsync(IReadOnlyCollection<string> sobres, CancellationToken ct) =>
        (await _db.Set<TipoReembolsoEnvio>().AsNoTracking().Where(e => sobres.Contains(e.NumeroSobre))
                  .Select(e => new { e.NumeroSobre, P = new EnvioPrevio(e.Id, e.Estado, e.Categoria, e.ValorZendesk, e.ValorAntes, e.Origen, e.Actualizado, e.Escrito) })
                  .ToListAsync(ct))
        .GroupBy(x => x.NumeroSobre).ToDictionary(g => g.Key, g => g.Select(x => x.P).OrderBy(p => p.Id).ToList());

    /// <summary>Lo que dicen del ticket los envíos anteriores: lo que se escribió, o lo que se leyó al intentarlo.</summary>
    private static void SaberDeEnvios(CandidatoEnvio c, IEnumerable<EnvioPrevio> ps, Func<string?, string?> codigo)
    {
        foreach (var p in ps)
        {
            if (p.Estado == EstadoEnvio.Escrito && p.Escrito is DateTime w) PlanEnvioZendesk.Saber(c, p.ValorZendesk, p.Categoria ?? codigo(p.ValorZendesk), w, "envio");
            else if (p.ValorAntes != null) PlanEnvioZendesk.Saber(c, p.ValorAntes, codigo(p.ValorAntes), p.Actualizado, "envio");
        }
        var lista = ps.ToList();
        c.Abierto = lista.LastOrDefault(p => p.Estado is EstadoEnvio.Pendiente or EstadoEnvio.Fallido);
        c.Ultimo = lista.LastOrDefault();
    }

    /// <summary>
    /// Enviar o volver a enviar: por cada sobre, el tipo que hay que poner (lo de la persona que lo revisó o, si nadie, lo
    /// de Nexus) y lo último que se sabe de su ticket (la evaluación, la corrida o los envíos anteriores, lo más nuevo).
    /// </summary>
    public async Task<List<CandidatoEnvio>> CandidatosAsync(IReadOnlyCollection<string> sobres, IReadOnlyDictionary<string, LeidoCorrida>? corrida,
                                                            CancellationToken ct)
    {
        var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().ToListAsync(ct);
        string? Codigo(string? v) => BandejaZendesk.CodigoDeTexto(v, cats);
        string? ValorDe(string? cod) => cod == null ? null : cats.FirstOrDefault(c => c.Codigo == cod)?.ValorZendesk;
        var evs = (await _db.Set<TipoReembolsoEvaluacion>().AsNoTracking().Where(e => e.Vigente && sobres.Contains(e.NumeroSobre))
                            .Select(e => new { e.Id, e.NumeroSobre, e.Categoria, e.TicketZendesk, e.CategoriaZendesk, e.FechaHora,
                                               Producto = SqlJson.Valor(e.EvidenciaJson, "$.producto") })
                            .ToListAsync(ct))
                  .GroupBy(e => e.NumeroSobre).ToDictionary(g => g.Key, g => g.OrderByDescending(e => e.Id).First());
        var revs = (await _db.Set<TipoReembolsoRevision>().AsNoTracking().Where(r => sobres.Contains(r.NumeroSobre))
                             .Select(r => new { r.Id, r.NumeroSobre, r.Categoria, r.Usuario, r.Nombre }).ToListAsync(ct))
                   .GroupBy(r => r.NumeroSobre).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.Id).First());
        var previos = await PreviosAsync(sobres, ct);

        var lista = new List<CandidatoEnvio>(sobres.Count);
        foreach (var s in sobres)
        {
            evs.TryGetValue(s, out var ev); revs.TryGetValue(s, out var rev);
            LeidoCorrida? lc = null; corrida?.TryGetValue(s, out lc);
            var c = new CandidatoEnvio
            {
                NumeroSobre = s, Ticket = lc?.Ticket ?? ev?.TicketZendesk, EvaluacionId = ev?.Id, Producto = Cortar(ev?.Producto, 20),
                // La revisión de una persona manda sobre lo que dijo Nexus (como en el sobre).
                Categoria = ev == null ? null : rev?.Categoria ?? ev.Categoria, RevisionId = ev == null ? null : rev?.Id,
                RevisadoPor = ev == null || rev == null ? null : rev.Nombre ?? rev.Usuario,
            };
            c.Valor = ValorDe(c.Categoria);
            if (ev != null) PlanEnvioZendesk.Saber(c, ValorDe(ev.CategoriaZendesk), ev.CategoriaZendesk, ev.FechaHora, "evaluacion");
            if (lc != null) { PlanEnvioZendesk.Saber(c, ValorDe(lc.CategoriaZendesk), lc.CategoriaZendesk, lc.Cuando, "corrida"); PlanEnvioZendesk.SaberEstado(c, lc.EstadoTicket, lc.Cuando, "corrida"); }
            if (previos.TryGetValue(s, out var ps)) SaberDeEnvios(c, ps, Codigo);
            lista.Add(c);
        }
        await SaberDeCorridasAsync(lista, ct);
        return lista;
    }

    /// <summary>
    /// De la última corrida que trajo cada ticket: a nombre de quién está, qué agente lo tiene y en qué estado estaba. Así
    /// la vista previa muestra el ticket aunque se pida desde un sobre suelto.
    /// </summary>
    private async Task SaberDeCorridasAsync(IReadOnlyCollection<CandidatoEnvio> cs, CancellationToken ct)
    {
        var sobres = cs.Select(c => c.NumeroSobre).Distinct().ToList();
        if (sobres.Count == 0) return;
        var ult = (await (from i in _db.Set<TipoReembolsoLoteItem>().AsNoTracking()
                          join l in _db.Set<TipoReembolsoLote>().AsNoTracking() on i.LoteId equals l.Id
                          where i.NumeroSobre != null && sobres.Contains(i.NumeroSobre)
                          select new { i.Id, i.NumeroSobre, i.EstadoTicket, i.Agente, i.Beneficiario, l.Creado }).ToListAsync(ct))
                  .GroupBy(x => x.NumeroSobre!).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.Id).First());
        foreach (var c in cs)
        {
            if (!ult.TryGetValue(c.NumeroSobre, out var u)) continue;
            c.Beneficiario ??= u.Beneficiario; c.Agente ??= u.Agente;
            PlanEnvioZendesk.SaberEstado(c, u.EstadoTicket, u.Creado, "corrida");
        }
    }

    /// <summary>
    /// Volver atrás: por cada envío escrito, lo que tenía el ticket antes de que Nexus lo cambiara. Si se marcaron varios
    /// del mismo sobre, cuenta el más nuevo.
    /// </summary>
    public async Task<List<CandidatoEnvio>> CandidatosDeshacerAsync(IReadOnlyCollection<long> envios, CancellationToken ct)
    {
        var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().ToListAsync(ct);
        string? Codigo(string? v) => BandejaZendesk.CodigoDeTexto(v, cats);
        var sel = await _db.Set<TipoReembolsoEnvio>().AsNoTracking().Where(e => envios.Contains(e.Id)).ToListAsync(ct);
        var sobres = sel.Select(e => e.NumeroSobre).Distinct().ToList();
        var previos = await PreviosAsync(sobres, ct);
        var lista = new List<CandidatoEnvio>();
        foreach (var e in sel.GroupBy(x => x.NumeroSobre).Select(g => g.OrderByDescending(x => x.Id).First()).OrderBy(x => x.Id))
        {
            var ps = previos.GetValueOrDefault(e.NumeroSobre) ?? new();
            var c = new CandidatoEnvio
            {
                NumeroSobre = e.NumeroSobre, Ticket = e.Ticket, Producto = e.Producto, EvaluacionId = e.EvaluacionId, RevisionId = e.RevisionId,
                Valor = PlanEnvioZendesk.Vacio(e.ValorAntes) ? null : e.ValorAntes, Categoria = Codigo(e.ValorAntes),
                Deshace = ps.FirstOrDefault(p => p.Id == e.Id), HayOtroDespues = ps.Any(p => p.Id > e.Id && p.Estado == EstadoEnvio.Escrito),
            };
            SaberDeEnvios(c, ps, Codigo);
            lista.Add(c);
        }
        await SaberDeCorridasAsync(lista, ct);
        return lista;
    }

    /// <summary>
    /// Un ticket leído ahora, para el sobre: en qué estado está de verdad (una corrida vieja puede decir «Abierto» de un
    /// ticket que ya se cerró). Null si Zendesk no contesta en 4 segundos o el ticket no está: queda lo de la corrida.
    /// </summary>
    public async Task<EscrituraZendeskTipo.TicketLeido?> LeerTicketAsync(long ticket, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var cfg = await ConfigAsync(cts.Token);
            var (cli, raiz) = await ClienteAsync(cts.Token);
            using var liberar = cli;
            return (await EscrituraZendeskTipo.LeerAsync(cli, raiz, new[] { ticket }, cfg.Campo, cts.Token)).GetValueOrDefault(ticket);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "No se pudo leer el ticket {Ticket} de Zendesk para el sobre; queda lo de la corrida.", ticket);
            return null;
        }
    }

    /// <summary>
    /// Para la vista previa (y al confirmar): si son pocos, lee de Zendesk ahora lo que tiene cada ticket, de a 100 por
    /// pedido. Devuelve null si se leyó; si no, por qué (muchos, ninguno con ticket o Zendesk no respondió): queda lo
    /// último que se sabía.
    /// </summary>
    public async Task<string?> LeerAhoraAsync(IReadOnlyList<CandidatoEnvio> cs, CancellationToken ct)
    {
        const string queda = "lo que tiene cada ticket es lo último que se sabe.";
        var tickets = cs.Where(c => c.Ticket != null).Select(c => c.Ticket!.Value).Distinct().ToList();
        if (tickets.Count == 0) return "Ninguno tiene ticket de Zendesk.";
        if (tickets.Count > PlanEnvioZendesk.LeerAhoraHasta) return $"Son más de {PlanEnvioZendesk.LeerAhoraHasta:N0}: {queda}";
        try
        {
            var cfg = await ConfigAsync(ct);
            var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().ToListAsync(ct);
            var (cli, raiz) = await ClienteAsync(ct);
            using var liberar = cli;
            var leidos = await EscrituraZendeskTipo.LeerAsync(cli, raiz, tickets, cfg.Campo, ct);
            var ahora = DateTime.UtcNow;
            foreach (var c in cs.Where(c => c.Ticket != null))
            {
                if (!leidos.TryGetValue(c.Ticket!.Value, out var t)) { c.NoEstaEnZendesk = true; continue; }
                PlanEnvioZendesk.Saber(c, t.Valor, BandejaZendesk.CodigoDeTexto(t.Valor, cats), ahora, "ahora");
                PlanEnvioZendesk.SaberEstado(c, t.Estado, ahora, "ahora");
                if (DateTime.TryParse(t.Sello, System.Globalization.CultureInfo.InvariantCulture,
                                      System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var mod))
                    c.TicketModificado = mod;
            }
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "No se pudieron leer {N} tickets de Zendesk para la vista previa; queda lo último que se sabía.", tickets.Count);
            return $"No se pudo leer Zendesk en este momento: {queda} Vuelve a abrir la lista para intentarlo de nuevo.";
        }
    }

    /// <summary>
    /// Anota de una vez lo que se manda: los que van y los que sobrescriben y la persona dejó marcados, con lo que vio en
    /// cada uno (<paramref name="confirmados"/>: ticket → valor que tenía; "" = sin tipo). Si el ticket ya no tiene lo que
    /// vio, no se anota. Todo o nada: si falla, no queda ninguno. Devuelve la tanda (null si no se anotó nada) y lo que
    /// quedó fuera, con su motivo.
    /// </summary>
    public async Task<(TipoReembolsoTanda? Tanda, List<LineaPlan> Fuera)> AnotarAsync(string accion, string? origen, int? loteId,
        IReadOnlyList<LineaPlan> plan, IReadOnlyDictionary<long, string> confirmados, string usuario, CancellationToken ct)
    {
        var cfg = await ConfigAsync(ct);
        if (!cfg.Escribir) throw new InvalidOperationException("La escritura en Zendesk está apagada: no se anotó nada.");
        var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().ToListAsync(ct);
        string? Codigo(string? v) => BandejaZendesk.CodigoDeTexto(v, cats);
        string Como(string? v) => PlanEnvioZendesk.Vacio(v) ? "sin tipo" : "«" + (Codigo(v) is string c ? cats.First(x => x.Codigo == c).Nombre : v) + "»";
        var deshacer = accion == AccionTanda.Deshacer;

        var van = new List<(LineaPlan L, bool Sob, string? Visto)>();
        var fuera = new List<LineaPlan>();
        foreach (var l in plan)
        {
            if (l.Caso == CasoEnvio.Va)
                van.Add((l, deshacer, deshacer ? l.C.Deshace!.ValorZendesk : null));
            else if (l.Caso == CasoEnvio.Sobrescribe && l.C.Ticket is long tk)
            {
                if (!confirmados.TryGetValue(tk, out var visto)) fuera.Add(l with { Caso = CasoEnvio.NoSePuede, Que = "No se marcó para sobrescribir: " + l.Que });
                else if (!PlanEnvioZendesk.Igual(visto, l.C.ZendeskValor, Codigo))
                    fuera.Add(l with { Caso = CasoEnvio.NoSePuede, Que = $"Cambió desde que lo viste: tenía {Como(visto)} y ahora tiene {Como(l.C.ZendeskValor)}. No se sobrescribe sin volver a confirmarlo." });
                else van.Add((l, true, l.C.ZendeskValor));
            }
            else fuera.Add(l);
        }
        if (van.Count == 0) return (null, fuera);

        var ahora = DateTime.UtcNow;
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        try
        {
            var tanda = new TipoReembolsoTanda
            {
                Accion = accion, Origen = Cortar(origen, 400), LoteId = loteId, Total = van.Count, Sobrescriben = deshacer ? 0 : van.Count(v => v.Sob),
                Resumen = Cortar(ResumenFuera(fuera), 600), Usuario = usuario, Creado = ahora,
            };
            _db.Add(tanda);
            await _db.SaveChangesAsync(ct);

            // Uno por uno se reemplaza lo que estaba en la cola de ese sobre (en lote, esos ya quedaron fuera).
            var idsAbiertos = van.Where(v => v.L.C.Abierto != null).Select(v => v.L.C.Abierto!.Id).ToList();
            var abiertos = await _db.Set<TipoReembolsoEnvio>().Where(e => idsAbiertos.Contains(e.Id)
                                       && (e.Estado == EstadoEnvio.Pendiente || e.Estado == EstadoEnvio.Fallido)).ToDictionaryAsync(e => e.Id, ct);
            var anotados = new List<(TipoReembolsoEnvio E, string Que, bool Reemplaza, string? Visto)>();
            foreach (var (l, sob, visto) in van)
            {
                var c = l.C;
                var reemplaza = c.Abierto != null && abiertos.ContainsKey(c.Abierto.Id);
                var e = reemplaza ? abiertos[c.Abierto!.Id] : new TipoReembolsoEnvio { NumeroSobre = c.NumeroSobre, Creado = ahora };
                e.Ticket = c.Ticket; e.Categoria = c.Categoria; e.ValorZendesk = c.Valor;
                e.Origen = deshacer ? OrigenDeshacer : OrigenManual; e.EvaluacionId = c.EvaluacionId; e.RevisionId = c.RevisionId;
                e.Usuario = usuario; e.Estado = EstadoEnvio.Pendiente; e.Intentos = 0; e.ProximoIntento = ahora; e.Actualizado = ahora;
                e.Motivo = null; e.ValorAntes = null; e.Escrito = null;
                e.Tanda = tanda.Id; e.Producto = c.Producto; e.ValorVisto = Cortar(visto, 120); e.Sobrescribir = sob; e.Deshace = c.Deshace?.Id;
                if (!reemplaza) _db.Add(e);
                anotados.Add((e, l.Que, reemplaza, visto));
            }
            await _db.SaveChangesAsync(ct);
            foreach (var (e, que, reemplaza, visto) in anotados)
                _db.Add(new TipoReembolsoEnvioIntento
                {
                    EnvioId = e.Id, FechaHora = ahora, Resultado = "Pedido", Usuario = usuario, ValorAntes = Cortar(visto, 120), ValorDespues = e.ValorZendesk,
                    Mensaje = Cortar($"{AccionTanda.Nombre(accion)}, tanda {tanda.Id}{(reemplaza ? " (reemplaza el que estaba en la cola)" : "")}: {que}", 1000),
                });
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return (tanda, fuera);
        }
        catch (DbUpdateException ex)
        {
            await tx.RollbackAsync(ct);
            _db.ChangeTracker.Clear();
            _log.LogWarning(ex, "No se pudo anotar la tanda de envíos a Zendesk.");
            throw new InvalidOperationException("Otro proceso anotó envíos de estos sobres al mismo tiempo: no se anotó nada. Vuelve a intentarlo.", ex);
        }
    }

    /// <summary>«Ya tienen ese tipo: 500 · Para revisión: 442…», para la tanda.</summary>
    public static string ResumenFuera(IEnumerable<LineaPlan> fuera) =>
        string.Join(" · ", fuera.GroupBy(l => l.Caso).OrderBy(g => g.Key)
                         .Select(g => $"{NombreCaso(g.Key)}: {g.Count().ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("es-EC"))}"));

    public static string NombreCaso(CasoEnvio c) => c switch
    {
        CasoEnvio.Va => "Se ponen",
        CasoEnvio.Sobrescribe => "Sobrescriben",
        CasoEnvio.YaTiene => "Ya tienen ese tipo",
        CasoEnvio.EnCola => "Ya en la cola",
        CasoEnvio.Cancelado => "Cancelados antes",
        CasoEnvio.ParaRevision => "Para revisión",
        _ => "No se pueden",
    };

    /// <summary>Cancela lo que de la tanda aún no se mandó (pendiente o fallido). Lo escrito queda.</summary>
    public async Task<int> CancelarTandaAsync(int tanda, string usuario, CancellationToken ct = default)
    {
        var abiertos = await _db.Set<TipoReembolsoEnvio>().Where(e => e.Tanda == tanda && (e.Estado == EstadoEnvio.Pendiente || e.Estado == EstadoEnvio.Fallido))
                                .ToListAsync(ct);
        var ahora = DateTime.UtcNow;
        foreach (var e in abiertos)
        {
            e.Estado = EstadoEnvio.Cancelado; e.ProximoIntento = null; e.Actualizado = ahora; e.Motivo = $"Cancelado con el resto de la tanda {tanda}: no se escribe en Zendesk.";
            _db.Add(new TipoReembolsoEnvioIntento { EnvioId = e.Id, FechaHora = ahora, Resultado = "Cancelado", Usuario = usuario, Mensaje = e.Motivo });
        }
        await _db.SaveChangesAsync(ct);
        return abiertos.Count;
    }

    private static string? Cortar(string? s, int n) => s is null ? null : EscrituraZendeskTipo.Cortar(s, n);
}

/// <summary>Lo que contestó Zendesk en un intento, en una frase para la pantalla.</summary>
public static class RespuestaZendesk
{
    /// <param name="como">Un valor del campo como se muestra: «Hospitalario» o «sin tipo».</param>
    public static string? Legible(string? json, Func<string?, string> como)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var d = JsonDocument.Parse(json);
            var r = d.RootElement;
            static string? T(JsonElement x, string k) => x.TryGetProperty(k, out var v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined) ? v.ToString() : null;
            if (r.TryGetProperty("audit", out var a) && a.ValueKind == JsonValueKind.Object)
            {
                var cuando = T(a, "created_at") is string iso ? " el " + HoraEcuador.Texto(iso, "dd/MM/yyyy HH:mm:ss") : "";
                return a.TryGetProperty("cambio", out var c) && c.ValueKind == JsonValueKind.Object
                    ? $"Zendesk registró el cambio{cuando}: de {como(T(c, "previous_value"))} a {como(T(c, "value"))}."
                    : $"Zendesk registró el cambio{cuando}.";
            }
            if (r.TryGetProperty("leido", out var l) && l.ValueKind == JsonValueKind.Object)
            {
                var est = T(l, "status") is string s ? BandejaZendesk.EstadoEs.GetValueOrDefault(s, s).ToLowerInvariant() : "sin estado";
                var mod = T(l, "updated_at") is string u ? ", modificado el " + HoraEcuador.Texto(u, "dd/MM/yyyy HH:mm:ss") : "";
                return $"Zendesk dijo: ticket {est}{mod}, el campo tenía {como(T(l, "valor_del_campo"))}.";
            }
            if (r.TryGetProperty("http", out var h))
            {
                var cuerpo = r.TryGetProperty("cuerpo", out var b) ? b.ValueKind == JsonValueKind.String ? b.GetString() : b.GetRawText() : null;
                return $"Zendesk respondió {h}" + (string.IsNullOrWhiteSpace(cuerpo) ? "." : ": " + EscrituraZendeskTipo.Cortar(cuerpo, 400));
            }
            return null;
        }
        catch (JsonException) { return EscrituraZendeskTipo.Cortar(json, 400); }
    }
}

/// <summary>Cada 30 segundos manda lo que esté vencido (si la escritura está prendida).</summary>
public sealed class EnvioZendeskTipoWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<EnvioZendeskTipoWorker> _log;

    public EnvioZendeskTipoWorker(IServiceScopeFactory scopes, ILogger<EnvioZendeskTipoWorker> log) { _scopes = scopes; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(20), stop); } catch (OperationCanceledException) { return; }
        while (!stop.IsCancellationRequested)
        {
            var hechos = 0;
            try
            {
                using var scope = _scopes.CreateScope();
                hechos = await scope.ServiceProvider.GetRequiredService<EnviosZendeskTipo>().ProcesarAsync(stop);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogError(ex, "Falló una vuelta de los envíos del tipo a Zendesk; se sigue en la siguiente.");
            }
            // Con trabajo pendiente se respeta el tope por minuto; sin trabajo, se mira cada 30 s.
            try { await Task.Delay(hechos > 0 ? TimeSpan.FromSeconds(60) : TimeSpan.FromSeconds(30), stop); }
            catch (OperationCanceledException) { return; }
        }
    }
}
