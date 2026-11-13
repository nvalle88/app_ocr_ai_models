using System.Globalization;
using System.Text;
using System.Text.Json;
using app_tramites.Services.Ai.Tools;

namespace app_ocr_ai_models.Services.Auditoria;

// =============================================================================
// ¿EXISTE la factura? (12-nov-2026). «Validar facturas» y el dictamen ya decían si una factura del sobre se PAGÓ en otro
// reclamo de Armonix; esto dice si EXISTE: si está en el repositorio de comprobantes electrónicos de Saludsa (las facturas
// autorizadas por el SRI) y qué dice ahí — emisor, fecha, total y a nombre de quién —, para compararlo con el documento.
//
// SOLO LEE: GET /api/Documento/ObtenerFactura. Nunca el POST /api/Sri, que pide la factura al SRI y la GUARDA en el
// repositorio (VerificadorSri lo hace; aquí no).
//
// Medido el 12-nov-2026 con 12 claves de sobres recientes contra el repositorio de producción: 12 de 12 estaban, 0,75 s cada
// una. La que no existe contesta 200 con Estado «Error» y «No existen datos de: documento electrónico»: eso es «no está», no
// una falla. Solo se pueden consultar las facturas con clave de acceso (las que solo traen número y RUC, no).
// =============================================================================

/// <summary>Lo que dice el repositorio de una clave. Existe null = no se pudo preguntar.</summary>
public sealed record FacturaEnRepositorio(string Clave, bool? Existe, string? Ruc = null, string? Emisor = null, string? Numero = null,
                                          DateTime? Fecha = null, decimal? Total = null, string? Comprador = null, string? CompradorNombre = null)
{
    /// <summary>A nombre de quién está, frente al caso: «titular», «paciente», «otra persona» o null si no se sabe.</summary>
    public string? ANombreDe { get; init; }
}

public sealed class RepositorioComprobantes
{
    private readonly IHttpClientFactory _http;
    private readonly ISaludsaTokenProvider _token;
    private readonly IConfiguration _config;
    private readonly ILogger<RepositorioComprobantes> _log;

    public RepositorioComprobantes(IHttpClientFactory http, ISaludsaTokenProvider token, IConfiguration config, ILogger<RepositorioComprobantes> log)
    { _http = http; _token = token; _config = config; _log = log; }

    /// <summary>Cada clave en el repositorio (de a 4). Null si no hay dirección del repositorio o no se pudo obtener el token.</summary>
    public async Task<List<FacturaEnRepositorio>?> ConsultarAsync(IEnumerable<string> claves, CancellationToken ct)
    {
        var lista = claves.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct().Take(20).ToList();
        if (lista.Count == 0) return new();
        var baseUrl = (_config["Saludsa:BaseUrls:ApiRepositorio"] ?? "").TrimEnd('/');
        if (baseUrl.Length == 0) return null;
        IReadOnlyDictionary<string, string> cab;
        try { cab = await _token.GetAuthHeadersAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "[Repositorio] Sin token."); return null; }
        using var sem = new SemaphoreSlim(4);
        var tareas = lista.Select(async c =>
        {
            await sem.WaitAsync(ct);
            try { return await UnaAsync(baseUrl, cab, c, ct); }
            finally { sem.Release(); }
        });
        return (await Task.WhenAll(tareas)).ToList();
    }

    private async Task<FacturaEnRepositorio> UnaAsync(string baseUrl, IReadOnlyDictionary<string, string> cab, string clave, CancellationToken ct)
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

    /// <summary>La respuesta del repositorio: «OK» con Datos = existe; «Error» con «No existen datos» = no existe; otra cosa = no se sabe.</summary>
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
                return new(clave, true, S(it, "Ruc"), S(it, "RazonSocial"), S(it, "NumeroDocumento"), fecha, N(f, "ImporteTotal"),
                           S(f, "IdentificacionComprador"), S(f, "RazonSocialComprador"));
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

    public sealed record Resumen(int Consultadas, int Existen, int NoExisten, int SinComprobar, int AOtraPersona)
    {
        public string Nota => Consultadas == 0 ? "ninguna factura con clave de acceso"
            : NoExisten > 0 ? $"{NoExisten} no existe{(NoExisten == 1 ? "" : "n")} en el repositorio"
            : SinComprobar == Consultadas ? "no se pudo consultar"
            : $"{Existen} de {Consultadas} existe{(Existen == 1 ? "" : "n")}" + (AOtraPersona > 0 ? $" · {AOtraPersona} a nombre de otra persona" : "");
        public bool Alerta => NoExisten > 0 || AOtraPersona > 0;
    }

    public static Resumen Resumir(IReadOnlyCollection<FacturaEnRepositorio> r) =>
        new(r.Count, r.Count(x => x.Existe == true), r.Count(x => x.Existe == false), r.Count(x => x.Existe == null), r.Count(x => x.ANombreDe == "otra persona"));

    /// <summary>El bloque del dictamen. Null si no hay nada que decir.</summary>
    public static string? TextoParaModelo(IReadOnlyList<FacturaEnRepositorio> facturas, int sinClave)
    {
        if (facturas.Count == 0 && sinClave == 0) return null;
        var sb = new StringBuilder("## ¿Existe la factura? Repositorio de comprobantes electrónicos (facturas autorizadas por el SRI)\n");
        string F(DateTime d) => d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        foreach (var f in facturas)
        {
            var num = f.Numero ?? FacturasEnOtrosReclamos.NumeroDeLaClave(f.Clave);
            if (f.Existe == true)
                sb.Append($"- Factura {num}: EXISTE en el repositorio. Emisor {f.Emisor} (RUC {f.Ruc})")
                  .Append(f.Fecha is DateTime d ? $", emitida el {F(d)}" : "")
                  .Append(f.Total is decimal t ? $", total USD {t.ToString("0.00", CultureInfo.InvariantCulture)}" : "")
                  .Append(f.ANombreDe switch { "paciente" => ", a nombre del paciente", "titular" => ", a nombre del titular", "otra persona" => ", a nombre de OTRA PERSONA (ni el titular ni el paciente)", _ => "" })
                  .AppendLine(".");
            else if (f.Existe == false)
                sb.AppendLine($"- Factura {num}: NO EXISTE en el repositorio de comprobantes (clave {f.Clave}).");
            else
                sb.AppendLine($"- Factura {num}: no se pudo consultar el repositorio.");
        }
        if (sinClave > 0)
            sb.AppendLine($"- {sinClave} factura{(sinClave == 1 ? "" : "s")} sin clave de acceso legible: no se pudo{(sinClave == 1 ? "" : "ieron")} consultar en el repositorio.");
        sb.AppendLine("REGLA: compara la fecha, el total y el emisor del repositorio con lo que dice el documento del sobre: si no coinciden, el documento "
                    + "pudo ser alterado y se reporta como alerta. Una factura que NO EXISTE en el repositorio no es por eso falsa (puede no haberse "
                    + "cargado todavía): se reporta como alerta y se pide verificarla, sin negarla solo por eso. Una factura a nombre de otra persona "
                    + "se menciona como hallazgo.");
        return sb.ToString().TrimEnd();
    }
}
