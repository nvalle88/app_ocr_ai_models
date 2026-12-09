using System.Globalization;
using Microsoft.Extensions.Caching.Memory;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using app_tramites.Services.Ai.Tools;

namespace app_ocr_ai_models.Services.Auditoria;

// =============================================================================
// ¿EXISTE la factura? (12-nov-2026). «Validar facturas» y el dictamen ya decían si una factura del sobre se PAGÓ en otro
// reclamo de Armonix; esto dice si EXISTE, preguntando a DOS fuentes por separado, porque dicen cosas distintas:
//
//   · El SRI (servicio web oficial de autorización, público): ¿la factura está AUTORIZADA? Es lo que dice si existe de verdad.
//   · El repositorio de comprobantes de Saludsa: ¿la tenemos cargada? Si está, trae emisor, fecha, total y comprador.
//
//   SRI autorizada + repositorio sí  → existe.
//   SRI autorizada + repositorio no  → existe; solo falta cargarla en el repositorio.
//   SRI no existe  + repositorio no  → NO EXISTE: alerta seria.
//
// SOLO LEE. Al repositorio: GET /api/Documento/ObtenerFactura, nunca el POST /api/Sri, que pide la factura al SRI y la GUARDA
// (VerificadorSri lo hace; aquí no). Al SRI: la consulta de autorización por clave, que no escribe nada.
//
// Medido el 12-nov-2026: 12 de 12 claves de sobres recientes estaban en el repositorio (0,75 s cada una). La factura de
// NA-3006431 (clave bien formada, dígito verificador correcto) no estaba en el repositorio y el SRI devolvió 0 comprobantes:
// no existe. Una consulta al SRI se quedó colgada (el SRI redirige a veces a un servidor que no contesta): eso es «el SRI no
// respondió», NUNCA «no existe».
// =============================================================================

/// <summary>Lo que dicen el SRI y el repositorio de una clave. null = no se pudo preguntar.</summary>
public sealed record FacturaEnRepositorio(string Clave, bool? Existe, string? Ruc = null, string? Emisor = null, string? Numero = null,
                                          DateTime? Fecha = null, decimal? Total = null, string? Comprador = null, string? CompradorNombre = null)
{
    /// <summary>A nombre de quién está, frente al caso: «titular», «paciente», «otra persona» o null si no se sabe.</summary>
    public string? ANombreDe { get; init; }
    /// <summary>¿Autorizada en el SRI? null = el SRI no respondió.</summary>
    public bool? EnSri { get; init; }
    /// <summary>El estado que devolvió el SRI («AUTORIZADO», «NO AUTORIZADO»…) y cuándo se autorizó.</summary>
    public string? EstadoSri { get; init; }
    public DateTime? FechaAutorizacion { get; init; }
    /// <summary>Las líneas de la factura (descripción, cantidad y valor sin impuestos), del XML del SRI que guarda el repositorio.</summary>
    public IReadOnlyList<(string Descripcion, decimal? Cantidad, decimal? Valor)> Lineas { get; init; } = Array.Empty<(string, decimal?, decimal?)>();

    /// <summary>
    /// ¿Existe? Sí, si está en el repositorio (solo guarda facturas autorizadas por el SRI) o si el SRI la devolvió AUTORIZADA.
    /// Que el servicio del SRI no la devuelva NO prueba que no exista: medido el 13-nov-2026 (NA-2896224), 8 facturas cargadas en
    /// el repositorio salieron «0 comprobantes» o «RECHAZADA» en ese servicio, que a veces responde vacío.
    /// </summary>
    public bool Confirmada => Existe == true || EnSri == true;
    /// <summary>No está en el repositorio y el SRI no la devolvió: hay que verificarla (no se afirma que no exista).</summary>
    public bool SinConfirmar => Existe == false && EnSri == false;

    /// <summary>En una frase, lo que dicen las dos fuentes juntas.</summary>
    public string Veredicto => Existe == true ? "existe"
        : EnSri == true ? "existe en el SRI; falta cargarla en el repositorio"
        : SinConfirmar ? "no se pudo confirmar: no está en el repositorio y el SRI no la devolvió"
        : Existe == false ? "no está en el repositorio (el SRI no respondió)"
        : "no se pudo consultar";
}

public sealed class RepositorioComprobantes
{
    public const string UrlSri = "https://cel.sri.gob.ec/comprobantes-electronicos-ws/AutorizacionComprobantesOffline";

    private readonly IHttpClientFactory _http;
    private readonly ISaludsaTokenProvider _token;
    private readonly IConfiguration _config;
    private readonly ILogger<RepositorioComprobantes> _log;

    private readonly Microsoft.Extensions.Caching.Memory.IMemoryCache _cache;
    /// <summary>Lo que respondió cada fuente se guarda 30 min por clave: «Validar facturas», el dictamen y el cajón «Farmacia» del
    /// mismo caso no vuelven a preguntar. Lo que no respondió no se guarda.</summary>
    private static readonly TimeSpan Vigencia = TimeSpan.FromMinutes(30);

    public RepositorioComprobantes(IHttpClientFactory http, ISaludsaTokenProvider token, IConfiguration config, ILogger<RepositorioComprobantes> log,
                                   Microsoft.Extensions.Caching.Memory.IMemoryCache cache)
    { _http = http; _token = token; _config = config; _log = log; _cache = cache; }

    /// <summary>Cada clave en el SRI y en el repositorio (de a 4). Nunca null: lo que no se pudo preguntar queda en null. Sin
    /// <paramref name="conSri"/>, solo el repositorio (las líneas de la factura para el cruce de medicinas).</summary>
    public async Task<List<FacturaEnRepositorio>> ConsultarAsync(IEnumerable<string> claves, CancellationToken ct, bool conSri = true)
    {
        var lista = claves.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct().Take(20).ToList();
        if (lista.Count == 0) return new();
        var baseUrl = (_config["Saludsa:BaseUrls:ApiRepositorio"] ?? "").TrimEnd('/');
        IReadOnlyDictionary<string, string>? cab = null;
        if (baseUrl.Length > 0 && lista.Any(c => !_cache.TryGetValue("repo:" + c, out _)))
            try { cab = await _token.GetAuthHeadersAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "[Repositorio] Sin token."); }
        using var sem = new SemaphoreSlim(4);
        var tareas = lista.Select(async c =>
        {
            await sem.WaitAsync(ct);
            try
            {
                if (!_cache.TryGetValue("repo:" + c, out FacturaEnRepositorio? repo) || repo == null)
                {
                    repo = cab == null ? new FacturaEnRepositorio(c, null) : await RepositorioAsync(baseUrl, cab, c, ct);
                    if (repo.Existe != null) _cache.Set("repo:" + c, repo, Vigencia);
                }
                if (!conSri) return repo;
                if (!_cache.TryGetValue("sri:" + c, out (bool? EnSri, string? Estado, DateTime? Fecha) sri))
                {
                    sri = await SriAsync(c, ct);
                    if (sri.EnSri != null) _cache.Set("sri:" + c, sri, Vigencia);
                }
                return repo with { EnSri = sri.EnSri, EstadoSri = sri.Estado, FechaAutorizacion = sri.Fecha };
            }
            finally { sem.Release(); }
        });
        return (await Task.WhenAll(tareas)).ToList();
    }

    private async Task<FacturaEnRepositorio> RepositorioAsync(string baseUrl, IReadOnlyDictionary<string, string> cab, string clave, CancellationToken ct)
    {
        try
        {
            var cli = _http.CreateClient();
            cli.Timeout = TimeSpan.FromSeconds(15);
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/Documento/ObtenerFactura?claveAcceso={Uri.EscapeDataString(clave)}");
            foreach (var (k, v) in cab) req.Headers.TryAddWithoutValidation(k, v);
            using var resp = await cli.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return new(clave, null);
            return Leer(clave, await resp.Content.ReadAsStringAsync(ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "[Repositorio] No se pudo consultar una clave.");
            return new(clave, null);
        }
    }

    /// <summary>La consulta de autorización del SRI, con un reintento (a veces no contesta). (null, …) si no respondió.</summary>
    private async Task<(bool? EnSri, string? Estado, DateTime? Fecha)> SriAsync(string clave, CancellationToken ct)
    {
        var sobre = "<soapenv:Envelope xmlns:soapenv=\"http://schemas.xmlsoap.org/soap/envelope/\" xmlns:ec=\"http://ec.gob.sri.ws.autorizacion\">"
                  + $"<soapenv:Header/><soapenv:Body><ec:autorizacionComprobante><claveAccesoComprobante>{clave}</claveAccesoComprobante>"
                  + "</ec:autorizacionComprobante></soapenv:Body></soapenv:Envelope>";
        for (var intento = 0; intento < 2; intento++)
        {
            try
            {
                var cli = _http.CreateClient();
                cli.Timeout = TimeSpan.FromSeconds(12);
                using var cont = new StringContent(sobre, Encoding.UTF8, "text/xml");
                using var resp = await cli.PostAsync(_config["Saludsa:Sri:UrlAutorizacion"] is { Length: > 0 } u ? u : UrlSri, cont, ct);
                if (resp.IsSuccessStatusCode) return LeerSri(await resp.Content.ReadAsStringAsync(ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            { _log.LogInformation("[SRI] Sin respuesta ({Intento}): {Tipo}", intento + 1, ex.GetType().Name); }
        }
        return (null, null, null);
    }

    /// <summary>La respuesta del SRI: «numeroComprobantes» 0 = no existe; si hay, su «estado» (AUTORIZADO = existe) y la fecha.</summary>
    public static (bool? EnSri, string? Estado, DateTime? Fecha) LeerSri(string xml)
    {
        string? Tag(string n) { var m = Regex.Match(xml, $"<{n}>(.*?)</{n}>", RegexOptions.Singleline); return m.Success ? m.Groups[1].Value.Trim() : null; }
        var n = Tag("numeroComprobantes");
        if (n == null) return (null, null, null);
        if (n == "0") return (false, null, null);
        var estado = Tag("estado");
        DateTime? fecha = DateTimeOffset.TryParse(Tag("fechaAutorizacion"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var f) ? f.Date : null;
        return (string.Equals(estado, "AUTORIZADO", StringComparison.OrdinalIgnoreCase), estado, fecha);
    }

    /// <summary>La respuesta del repositorio: «OK» con Datos = está; «Error» con «No existen datos» = no está; otra cosa = no se sabe.</summary>
    public static FacturaEnRepositorio Leer(string clave, string json)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            var r = d.RootElement;
            var estado = r.TryGetProperty("Estado", out var e) ? e.GetString() : null;
            if (r.TryGetProperty("Datos", out var datos) && datos.ValueKind == JsonValueKind.Object && string.Equals(estado, "OK", StringComparison.OrdinalIgnoreCase))
            {
                datos.TryGetProperty("InfoTributaria", out var it);
                datos.TryGetProperty("InfoFactura", out var f);
                string? S(JsonElement o, string p) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                decimal? N(JsonElement o, string p) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;
                DateTime? fecha = DateTime.TryParse(S(f, "FechaEmision"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var x) ? x.Date : null;
                var lineas = new List<(string, decimal?, decimal?)>();
                if (datos.TryGetProperty("InfoDetalle", out var det) && det.ValueKind == JsonValueKind.Object
                    && det.TryGetProperty("Detalles", out var ds) && ds.ValueKind == JsonValueKind.Array)
                    // Topes: el XML es de un tercero (una factura de farmacia trae decenas de líneas, no miles).
                    foreach (var l in ds.EnumerateArray().Take(200))
                        if (S(l, "Descripcion") is { Length: > 0 } desc) lineas.Add((desc.Length > 200 ? desc[..200] : desc, N(l, "Cantidad"), N(l, "PrecioTotalSinImpuesto")));
                return new(clave, true, S(it, "Ruc"), S(it, "RazonSocial"), S(it, "NumeroDocumento"), fecha, N(f, "ImporteTotal"),
                           S(f, "IdentificacionComprador"), S(f, "RazonSocialComprador")) { Lineas = lineas };
            }
            var mensajes = r.TryGetProperty("Mensajes", out var m) ? m.ToString() : "";
            if (mensajes.Contains("No existen datos", StringComparison.OrdinalIgnoreCase)) return new(clave, false);
            return new(clave, null);
        }
        catch (JsonException) { return new(clave, null); }
    }

    /// <summary>A nombre de quién está la factura: compara la identificación del comprador (cédula o RUC) con el titular y el paciente.</summary>
    public static string? QuienCompra(string? comprador, string? cedulaTitular, string? cedulaPaciente)
    {
        static string? Ced(string? s)
        {
            var d = new string((s ?? "").Where(char.IsDigit).ToArray());
            if (d.Length == 13) d = d[..10];               // RUC de persona natural = cédula + 001
            if (d.Length == 9) d = "0" + d;                // cédulas guardadas sin el cero inicial
            return d.Length == 10 ? d : null;
        }
        var c = Ced(comprador);
        if (c == null) return null;
        if (c == Ced(cedulaPaciente)) return "paciente";
        if (c == Ced(cedulaTitular)) return "titular";
        return Ced(cedulaPaciente) == null && Ced(cedulaTitular) == null ? null : "otra persona";
    }

    public sealed record Resumen(int Consultadas, int Confirmadas, int SinConfirmar, int SinRespuesta, int AOtraPersona)
    {
        public string Nota => Consultadas == 0 ? "ninguna factura con clave de acceso"
            : SinConfirmar > 0 ? $"{SinConfirmar} sin confirmar: verificar en el SRI"
            : Confirmadas == 0 && SinRespuesta == Consultadas ? "el SRI y el repositorio no respondieron"
            : $"{Confirmadas} de {Consultadas} existe{(Confirmadas == 1 ? "" : "n")}"
              + (SinRespuesta > 0 ? $" ({SinRespuesta} sin respuesta)" : "")
              + (AOtraPersona > 0 ? $" · {AOtraPersona} a nombre de otra persona" : "");
        public bool Alerta => SinConfirmar > 0 || AOtraPersona > 0;
    }

    public static Resumen Resumir(IReadOnlyCollection<FacturaEnRepositorio> r) =>
        new(r.Count, r.Count(x => x.Confirmada), r.Count(x => x.SinConfirmar), r.Count(x => !x.Confirmada && !x.SinConfirmar),
            r.Count(x => x.ANombreDe == "otra persona"));

    /// <summary>El bloque del dictamen. Null si no hay nada que decir.</summary>
    public static string? TextoParaModelo(IReadOnlyList<FacturaEnRepositorio> facturas, int sinClave)
    {
        if (facturas.Count == 0 && sinClave == 0) return null;
        var sb = new StringBuilder("## ¿Existe la factura? En el SRI (autorización oficial) y en el repositorio de comprobantes de Saludsa\n");
        string F(DateTime d) => d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        foreach (var f in facturas)
        {
            var num = f.Numero ?? FacturasEnOtrosReclamos.NumeroDeLaClave(f.Clave);
            sb.Append($"- Factura {num}: ");
            if (f.Existe == true)
                sb.Append($"EXISTE: está en el repositorio de comprobantes de Saludsa (que solo guarda facturas autorizadas por el SRI). Emisor {f.Emisor} (RUC {f.Ruc})")
                  .Append(f.Fecha is DateTime d ? $", emitida el {F(d)}" : "")
                  .Append(f.Total is decimal t ? $", total USD {t.ToString("0.00", CultureInfo.InvariantCulture)}" : "")
                  .Append(f.ANombreDe switch { "paciente" => ", a nombre del paciente", "titular" => ", a nombre del titular", "otra persona" => ", a nombre de OTRA PERSONA (ni el titular ni el paciente)", _ => "" });
            else if (f.EnSri == true)
                sb.Append($"EXISTE: AUTORIZADA en el SRI{(f.FechaAutorizacion is DateTime fa ? $" el {F(fa)}" : "")} (no está cargada en el repositorio de Saludsa)");
            else if (f.SinConfirmar)
                sb.Append("NO SE PUDO CONFIRMAR: no está en el repositorio de Saludsa y el servicio del SRI no la devolvió (ese servicio a veces responde vacío)");
            else
                sb.Append("no se pudo consultar (el repositorio o el SRI no respondieron)");
            sb.AppendLine(".");
        }
        if (sinClave > 0)
            sb.AppendLine($"- {sinClave} factura{(sinClave == 1 ? "" : "s")} sin clave de acceso legible: no se pudo{(sinClave == 1 ? "" : "ieron")} consultar.");
        sb.AppendLine("REGLA: EXISTE = la factura existe y está autorizada: no es alerta. NO SE PUDO CONFIRMAR = pide verificarla en el "
                    + "portal del SRI; NO afirmes que no existe ni que es falsa, y no la niegues solo por esto (el servicio del SRI a veces no "
                    + "devuelve facturas que sí están autorizadas). Si el repositorio trae emisor, fecha y total, compáralos con el documento "
                    + "del sobre: si no coinciden, el documento pudo ser alterado. Una factura a nombre de otra persona se menciona como hallazgo.");
        return sb.ToString().TrimEnd();
    }
}
