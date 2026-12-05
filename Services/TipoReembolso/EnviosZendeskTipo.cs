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
//   · Configurable: ZD_ESCRIBIR (apagado por defecto), ZD_ESCRIBIR_REVISADOS, ZD_ESCRIBIR_NEXUS, ZD_MAX_INTENTOS,
//     ZD_POR_MINUTO, ZD_RESPETAR_PERSONAS. Con ZD_ESCRIBIR = 0 no se anotan envíos nuevos ni se manda nada; lo que ya
//     estaba pendiente espera a que se prenda.
// =============================================================================

public sealed class TipoReembolsoEnvio
{
    public long Id { get; set; }
    public string NumeroSobre { get; set; } = null!;
    public long? Ticket { get; set; }
    public string Categoria { get; set; } = null!;
    public string ValorZendesk { get; set; } = null!;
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
}

public static class EstadoEnvio
{
    public const string Pendiente = "Pendiente", Escrito = "Escrito", Omitido = "Omitido", Fallido = "Fallido", Cancelado = "Cancelado";
    public static readonly string[] Todos = { Pendiente, Escrito, Omitido, Fallido, Cancelado };
}

/// <summary>Lo que pasó en un intento.</summary>
public sealed record ResultadoEnvio(string Resultado, int? Http, string Mensaje, string? Antes = null, string? Despues = null, TimeSpan? Espera = null)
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

    /// <summary>Un intento: lee el ticket, decide si corresponde y cambia solo el campo del tipo.</summary>
    public static async Task<ResultadoEnvio> IntentarAsync(HttpClient cli, string raiz, long ticket, long campo, string valor,
                                                           bool respetarPersonas, CancellationToken ct)
    {
        try
        {
            // 1. El ticket como está ahora.
            using var g = await cli.GetAsync($"{raiz}/api/v2/tickets/{ticket}.json", ct);
            if (!g.IsSuccessStatusCode) return PorRespuesta(g, await Texto(g, ct), "leer el ticket");
            string? estado, actual = null, sello;
            using (var doc = JsonDocument.Parse(await g.Content.ReadAsStringAsync(ct)))
            {
                var t = doc.RootElement.GetProperty("ticket");
                estado = t.TryGetProperty("status", out var s) ? s.GetString() : null;
                sello = t.TryGetProperty("updated_at", out var u) ? u.GetString() : null;
                if (t.TryGetProperty("custom_fields", out var cf) && cf.ValueKind == JsonValueKind.Array)
                    foreach (var f in cf.EnumerateArray())
                        if (f.TryGetProperty("id", out var id) && id.GetInt64() == campo && f.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String)
                            actual = v.GetString();
            }
            if (string.Equals(estado, "closed", StringComparison.OrdinalIgnoreCase))
                return new(ResultadoEnvio.Omitido, (int)g.StatusCode, "El ticket está cerrado: Zendesk no deja cambiarlo.", actual);
            if (string.Equals(actual, valor, StringComparison.OrdinalIgnoreCase))
                return new(ResultadoEnvio.Omitido, (int)g.StatusCode, "Zendesk ya tenía ese tipo.", actual, actual);

            // 2. ¿Una persona puso el tipo a mano en Zendesk? Eso no se pisa.
            if (respetarPersonas && actual != null)
            {
                var quien = await PersonaQueLoCambioAsync(cli, raiz, ticket, campo, ct);
                if (quien != null)
                    return new(ResultadoEnvio.Omitido, 200, $"Lo puso {quien} en Zendesk: no se cambia lo que eligió una persona.", actual);
            }

            // 3. Solo el campo del tipo; safe_update: si alguien guardó el ticket entre la lectura y ahora, Zendesk responde 409.
            var cuerpo = JsonSerializer.Serialize(new
            {
                ticket = new { custom_fields = new[] { new { id = campo, value = valor } }, safe_update = sello != null, updated_stamp = sello },
            });
            using var p = await cli.PutAsync($"{raiz}/api/v2/tickets/{ticket}.json", new StringContent(cuerpo, Encoding.UTF8, "application/json"), ct);
            var texto = await Texto(p, ct);
            if (!p.IsSuccessStatusCode)
            {
                var r = PorRespuesta(p, texto, "escribir el tipo");
                return r with { Antes = actual };
            }
            string? despues = null;
            using (var doc = JsonDocument.Parse(texto))
                if (doc.RootElement.TryGetProperty("ticket", out var t) && t.TryGetProperty("custom_fields", out var cf))
                    foreach (var f in cf.EnumerateArray())
                        if (f.GetProperty("id").GetInt64() == campo && f.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String)
                            despues = v.GetString();
            if (!string.Equals(despues, valor, StringComparison.OrdinalIgnoreCase))
                return new(ResultadoEnvio.Fallido, (int)p.StatusCode, $"Zendesk respondió bien pero el campo quedó en «{despues ?? "vacío"}».", actual, despues);
            return new(ResultadoEnvio.Escrito, (int)p.StatusCode, "Tipo escrito en Zendesk.", actual, despues);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new(ResultadoEnvio.Reintentar, null, "Zendesk no respondió: " + Cortar(ex.Message, 300));
        }
    }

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
    public const string OrigenRevision = "Revision", OrigenNexus = "Nexus";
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

        var (token, raiz) = await _zendesk.ObtenerAsync(ParametrosZendesk.Reembolso, ct);
        using var cli = _http.CreateClient();
        cli.Timeout = TimeSpan.FromSeconds(30);
        cli.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        cli.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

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
            var cat = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().FirstOrDefaultAsync(c => c.Codigo == e.Categoria, ct);
            var valor = EscrituraZendeskTipo.Opcion(opciones, e.ValorZendesk, cat?.Nombre, e.Categoria);
            var r = valor is null
                ? new ResultadoEnvio(ResultadoEnvio.Fallido, null, $"«{e.ValorZendesk}» no es una opción del campo «Tipo de Reembolso» en Zendesk. Revisar el valor en Tipos de reembolso.")
                : await EscrituraZendeskTipo.IntentarAsync(cli, raiz, e.Ticket!.Value, cfg.Campo, valor, cfg.RespetarPersonas, ct);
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
