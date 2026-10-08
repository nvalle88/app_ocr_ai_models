using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using app_ocr_ai_models.Data;
using app_tramites.Services.Ai.Tools;
using Azure;
using Azure.AI.DocumentIntelligence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.ContratoArmonix;

/// <summary>
/// «¿Qué dice mi contrato y en qué parte?» para el chat del cliente.
///
/// Las fuentes son SOLO las de Armonix, que son los documentos oficiales del plan:
/// el anexo del plan de su versión (M-Files, vía api-armonix DescargarAnexo, el
/// mismo botón de web-armonix) o, si no está, Salud.dbo.Pr02Planes.AnexoPlan; y el
/// contrato base, Pr02Planes.AnexoContrato. La biblioteca Anexo* de Nexus es de la
/// auditoría y aquí no se usa.
///
/// Ningún sistema de Armonix guarda el texto por página, así que se saca del PDF
/// una vez por documento (Document Intelligence, que lee igual los que traen capa
/// de texto que los escaneados) y se guarda en disco, fuera de la base.
/// </summary>
public interface IContratoArmonixService
{
    /// <summary>Los documentos de Armonix que le corresponden al caso: el anexo de su plan y su contrato.</summary>
    Task<IReadOnlyList<DocumentoArmonix>> DocumentosAsync(Guid caseCode, CancellationToken ct);

    /// <summary>El archivo, para el visor. Null si el caso no tiene ese documento.</summary>
    Task<ArchivoArmonix?> ArchivoAsync(Guid caseCode, string tipo, CancellationToken ct);

    /// <summary>La respuesta de la tool que_dice_mi_contrato: fragmentos con su ubicación y enlace.</summary>
    Task<string> BuscarJsonAsync(Guid caseCode, string? consulta, string? tipo, CancellationToken ct);

    /// <summary>Baja y lee los documentos del caso por adelantado, para que la primera pregunta no espere.</summary>
    Task<int> PrecalentarAsync(Guid caseCode, CancellationToken ct);

    /// <summary>
    /// Los documentos de Armonix de un PLAN, sin caso de por medio: el anexo de esa versión
    /// y el contrato base. Lo usa la importación a la biblioteca de anexos.
    /// </summary>
    Task<IReadOnlyList<DocumentoArmonix>> DocumentosDelPlanAsync(PlanDelCaso plan, CancellationToken ct);

    /// <summary>El archivo de un documento de Armonix. Null si la fuente no lo entrega.</summary>
    Task<ArchivoArmonix?> ArchivoDeAsync(DocumentoArmonix doc, CancellationToken ct);
}

public sealed record DocumentoArmonix(string Tipo, string Nombre, string Fuente, string Clave, string? Url,
                                      PlanDelCaso Plan, int VersionDocumento, bool OtraVersion);

public sealed record PlanDelCaso(string Region, string Producto, string CodigoPlan, int Version, string? NombrePlan);

public sealed record ArchivoArmonix(byte[] Bytes, string ContentType, string Nombre);

public sealed class ContratoArmonixService : IContratoArmonixService
{
    public const string TipoPlan = "plan";
    public const string TipoContrato = "contrato";

    // Los productos con anexo en M-Files (api-armonix, parámetro ProductosCondicionesPlanPersonal).
    private static readonly HashSet<string> ProductosConAnexoMFiles = new(StringComparer.OrdinalIgnoreCase) { "IND", "ONC", "XPR" };

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Candados = new();
    private static readonly TimeSpan VidaEnDisco = TimeSpan.FromDays(7);

    private readonly OCRDbContext _db;
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _http;
    private readonly ISaludsaTokenProvider _token;
    private readonly IMemoryCache _cache;
    private readonly ILogger<ContratoArmonixService> _log;

    public ContratoArmonixService(OCRDbContext db, IConfiguration config, IHttpClientFactory http,
                                  ISaludsaTokenProvider token, IMemoryCache cache, ILogger<ContratoArmonixService> log)
    {
        _db = db; _config = config; _http = http; _token = token; _cache = cache; _log = log;
    }

    // ── Qué documentos son los del caso ───────────────────────────────────

    public async Task<IReadOnlyList<DocumentoArmonix>> DocumentosAsync(Guid caseCode, CancellationToken ct)
    {
        var plan = await PlanDelCasoAsync(caseCode, ct);
        if (plan == null) return Array.Empty<DocumentoArmonix>();
        return await DocumentosDelPlanAsync(plan, ct);
    }

    public async Task<IReadOnlyList<DocumentoArmonix>> DocumentosDelPlanAsync(PlanDelCaso plan, CancellationToken ct)
    {
        var clave = $"armonix-docs:{plan.Region}|{plan.Producto}|{plan.CodigoPlan}|{plan.Version}";
        if (_cache.TryGetValue(clave, out IReadOnlyList<DocumentoArmonix>? enCache) && enCache != null) return enCache;

        var docs = new List<DocumentoArmonix>();
        var urls = await UrlsDePr02Async(plan, ct);

        // 1. El anexo del plan: el de SU versión en M-Files, si su producto lo tiene.
        if (ProductosConAnexoMFiles.Contains(plan.Producto) && await HayAnexoMFilesAsync(plan, ct))
            // La URL de Pr02Planes va de respaldo: si M-Files no contesta, mejor el anexo publicado que ninguno.
            docs.Add(new DocumentoArmonix(TipoPlan, NombreAnexo(plan), "mfiles",
                $"mfiles|{plan.Producto}|{plan.CodigoPlan}|{plan.Version}", urls.AnexoPlan?.Url, plan, plan.Version, false));
        else if (urls.AnexoPlan is { } ap)
            docs.Add(new DocumentoArmonix(TipoPlan, NombreAnexo(plan), "url", "url|" + ap.Url, ap.Url, plan, ap.Version, ap.Version != plan.Version));

        // 2. El contrato base, donde están las cláusulas y las exclusiones.
        if (urls.AnexoContrato is { } ac)
            docs.Add(new DocumentoArmonix(TipoContrato, "Contrato de su plan", "url", "url|" + ac.Url, ac.Url, plan, ac.Version, ac.Version != plan.Version));

        _cache.Set(clave, (IReadOnlyList<DocumentoArmonix>)docs, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6), Size = 1 });
        return docs;
    }

    private static string NombreAnexo(PlanDelCaso p) =>
        string.IsNullOrWhiteSpace(p.NombrePlan) ? "Anexo de su plan" : $"Anexo de su plan {p.NombrePlan}";

    private async Task<PlanDelCaso?> PlanDelCasoAsync(Guid caseCode, CancellationToken ct)
    {
        var sol = await _db.SolicitudCliente.AsNoTracking()
            .Where(s => s.CaseCode == caseCode)
            .OrderByDescending(s => s.Id)
            .Select(s => new { s.CodigoRegion, s.CodigoProducto, s.CodigoPlan, s.NombrePlan, s.ContratoJson })
            .FirstOrDefaultAsync(ct);
        if (sol == null || string.IsNullOrWhiteSpace(sol.CodigoPlan) || string.IsNullOrWhiteSpace(sol.CodigoProducto)) return null;

        // La versión del plan solo viene en el JSON del contrato.
        var version = 0;
        if (!string.IsNullOrWhiteSpace(sol.ContratoJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(sol.ContratoJson);
                if (doc.RootElement.TryGetProperty("Version", out var v) && v.ValueKind == JsonValueKind.Number) version = v.GetInt32();
            }
            catch (JsonException) { }
        }
        return new PlanDelCaso((sol.CodigoRegion ?? "").Trim(), sol.CodigoProducto.Trim(), sol.CodigoPlan.Trim(), version, sol.NombrePlan);
    }

    private sealed record UrlVersion(string Url, int Version);
    private sealed record UrlsPlan(UrlVersion? AnexoPlan, UrlVersion? AnexoContrato);

    /// <summary>
    /// Las URL de Pr02Planes por la llave completa. Si su versión no las trae, la de la
    /// versión más cercana del MISMO plan, marcada como otra versión. Nunca la de otro
    /// plan del mismo producto: puede no ser su contrato.
    /// </summary>
    private async Task<UrlsPlan> UrlsDePr02Async(PlanDelCaso p, CancellationToken ct)
    {
        const string sql = @"SELECT TOP 40 VersionPlan, AnexoPlan, AnexoContrato
FROM Salud.dbo.Pr02Planes WITH (NOLOCK)
WHERE CodigoPlan = @plan AND CodigoProducto = @producto AND UPPER(Region) = UPPER(@region)
  AND (NULLIF(LTRIM(RTRIM(AnexoPlan)), '') IS NOT NULL OR NULLIF(LTRIM(RTRIM(AnexoContrato)), '') IS NOT NULL)
ORDER BY ABS(VersionPlan - @version), VersionPlan DESC";
        var filas = new List<(int Version, string? Plan, string? Contrato)>();
        try
        {
            await using var cn = new SqlConnection(_config.GetConnectionString("SaludReclamos"));
            await cn.OpenAsync(ct);
            await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 30 };
            cmd.Parameters.Add(new SqlParameter("@plan", System.Data.SqlDbType.VarChar, 24) { Value = p.CodigoPlan });
            cmd.Parameters.Add(new SqlParameter("@producto", System.Data.SqlDbType.VarChar, 4) { Value = p.Producto });
            cmd.Parameters.Add(new SqlParameter("@region", System.Data.SqlDbType.VarChar, 16) { Value = p.Region });
            cmd.Parameters.Add(new SqlParameter("@version", System.Data.SqlDbType.Int) { Value = p.Version });
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
                filas.Add((r.GetInt32(0), r.IsDBNull(1) ? null : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)));
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[ContratoArmonix] No se pudo leer Pr02Planes para {Plan} v{Version}.", p.CodigoPlan, p.Version);
        }

        UrlVersion? Primera(Func<(int Version, string? Plan, string? Contrato), string?> campo) =>
            filas.Where(f => UrlPermitida(campo(f))).Select(f => new UrlVersion(campo(f)!.Trim(), f.Version)).FirstOrDefault();

        return new UrlsPlan(Primera(f => f.Plan), Primera(f => f.Contrato));
    }

    /// <summary>Solo https y solo servidores de Saludsa: la URL sale de una tabla, pero el servidor la va a pedir.</summary>
    private static bool UrlPermitida(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps
        && (u.Host.Equals("saludsa.com", StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith(".saludsa.com", StringComparison.OrdinalIgnoreCase)
            || u.Host.EndsWith(".saludsa.com.ec", StringComparison.OrdinalIgnoreCase));

    private async Task<bool> HayAnexoMFilesAsync(PlanDelCaso p, CancellationToken ct)
    {
        const string sql = @"SELECT TOP 1 1 FROM dbo.CondicionesPlanes WITH (NOLOCK)
WHERE CodigoPlan = @plan AND VersionPlan = @version AND Estado = 1";
        try
        {
            await using var cn = new SqlConnection(_config.GetConnectionString("SaludConsultas"));
            await cn.OpenAsync(ct);
            await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 30 };
            cmd.Parameters.Add(new SqlParameter("@plan", System.Data.SqlDbType.VarChar, 50) { Value = p.CodigoPlan });
            cmd.Parameters.Add(new SqlParameter("@version", System.Data.SqlDbType.Int) { Value = p.Version });
            return await cmd.ExecuteScalarAsync(ct) != null;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[ContratoArmonix] No se pudo leer CondicionesPlanes para {Plan} v{Version}.", p.CodigoPlan, p.Version);
            return false;
        }
    }

    // ── El archivo ────────────────────────────────────────────────────────

    public async Task<ArchivoArmonix?> ArchivoAsync(Guid caseCode, string tipo, CancellationToken ct)
    {
        var doc = (await DocumentosAsync(caseCode, ct)).FirstOrDefault(d => d.Tipo == tipo);
        if (doc == null) return null;
        var bytes = await BytesAsync(doc, ct);
        if (bytes == null) return null;
        var esPdf = EsPdf(bytes);
        return new ArchivoArmonix(bytes, esPdf ? "application/pdf" : "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                                  (doc.Tipo == TipoPlan ? "anexo-del-plan" : "contrato") + (esPdf ? ".pdf" : ".docx"));
    }

    public async Task<ArchivoArmonix?> ArchivoDeAsync(DocumentoArmonix doc, CancellationToken ct)
    {
        var bytes = await BytesAsync(doc, ct);
        if (bytes == null) return null;
        var esPdf = EsPdf(bytes);
        return new ArchivoArmonix(bytes, esPdf ? "application/pdf" : "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                                  (doc.Tipo == TipoPlan ? "anexo-del-plan" : "contrato") + (esPdf ? ".pdf" : ".docx"));
    }

    private static bool EsPdf(byte[] b) => b.Length > 4 && b[0] == 0x25 && b[1] == 0x50 && b[2] == 0x44 && b[3] == 0x46;

    private static string DirCache()
    {
        // En App Service, D:\home es persistente y compartido entre instancias.
        var home = Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME") != null
            ? Environment.GetEnvironmentVariable("HOME")
            : null;
        var dir = home != null ? Path.Combine(home, "data", "nexus-contratos-armonix")
                               : Path.Combine(Path.GetTempPath(), "nexus-contratos-armonix");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string Hash(string s) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    private async Task<byte[]?> BytesAsync(DocumentoArmonix doc, CancellationToken ct)
    {
        var ruta = Path.Combine(DirCache(), Hash(doc.Clave) + ".bin");
        var candado = Candados.GetOrAdd(ruta, _ => new SemaphoreSlim(1, 1));
        await candado.WaitAsync(ct);
        try
        {
            var info = new FileInfo(ruta);
            if (info.Exists && info.Length > 0 && DateTime.UtcNow - info.LastWriteTimeUtc < VidaEnDisco)
                return await File.ReadAllBytesAsync(ruta, ct);

            byte[]? nuevos = null;
            if (doc.Fuente == "mfiles")
            {
                try { nuevos = await DescargarAnexoMFilesAsync(doc.Plan, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _log.LogWarning(ex, "[ContratoArmonix] M-Files no entregó {Clave}; se usa el anexo publicado.", doc.Clave);
                }
            }
            if (nuevos is not { Length: > 0 } && doc.Url != null)
            {
                try { nuevos = await DescargarUrlAsync(doc.Url, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _log.LogWarning(ex, "[ContratoArmonix] No se pudo bajar {Url}.", doc.Url);
                }
            }

            if (nuevos is { Length: > 0 })
            {
                await File.WriteAllBytesAsync(ruta, nuevos, ct);
                return nuevos;
            }
            // Si la fuente no contesta, mejor el de hace unos días que nada.
            return info.Exists && info.Length > 0 ? await File.ReadAllBytesAsync(ruta, ct) : null;
        }
        finally { candado.Release(); }
    }

    private async Task<byte[]?> DescargarAnexoMFilesAsync(PlanDelCaso p, CancellationToken ct)
    {
        var baseUrl = (_config["Saludsa:BaseUrls:ApiArmonix"] ?? string.Empty).TrimEnd('/');
        if (baseUrl.Length == 0) return null;
        var headers = await _token.GetAuthHeadersAsync(ct);
        using var http = _http.CreateClient("SaludsaInternalApi");
        using var msg = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/contratos/DescargarAnexo")
        {
            Content = JsonContent.Create(new { codigoPlan = p.CodigoPlan, codigoProducto = p.Producto, versionPlan = p.Version })
        };
        foreach (var (nombre, valor) in headers) msg.Headers.TryAddWithoutValidation(nombre, valor);
        using var resp = await http.SendAsync(msg, ct);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadAsByteArrayAsync(ct);
    }

    private async Task<byte[]?> DescargarUrlAsync(string url, CancellationToken ct)
    {
        if (!UrlPermitida(url)) return null;
        using var http = _http.CreateClient("SaludsaInternalApi");
        using var resp = await http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return null;
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        return EsPdf(bytes) ? bytes : null;   // Marketo devuelve una página HTML cuando el archivo ya no existe
    }

    public async Task<int> PrecalentarAsync(Guid caseCode, CancellationToken ct)
    {
        var listos = 0;
        foreach (var d in await DocumentosAsync(caseCode, ct))
        {
            try { if (await TextoAsync(d, ct) != null) listos++; }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogWarning(ex, "[ContratoArmonix] No se pudo precalentar {Clave}.", d.Clave);
            }
        }
        return listos;
    }

    // ── El texto, por página ──────────────────────────────────────────────

    private sealed class TextoDocumento
    {
        public List<string> Paginas { get; set; } = new();
        public DateTime ExtraidoUtc { get; set; }
    }

    private async Task<TextoDocumento?> TextoAsync(DocumentoArmonix doc, CancellationToken ct)
    {
        var claveMem = "armonix-texto:" + doc.Clave;
        if (_cache.TryGetValue(claveMem, out TextoDocumento? enMem) && enMem != null) return enMem;

        var bytes = await BytesAsync(doc, ct);
        if (bytes == null) return null;

        // El texto va atado al archivo exacto: si el PDF cambia, cambia el hash.
        var ruta = Path.Combine(DirCache(), Hash(doc.Clave) + "-" + Hash(Convert.ToBase64String(SHA1.HashData(bytes))) + ".json");
        TextoDocumento? texto = null;
        if (File.Exists(ruta))
        {
            try { texto = JsonSerializer.Deserialize<TextoDocumento>(await File.ReadAllTextAsync(ruta, ct)); } catch (JsonException) { }
        }
        if (texto == null)
        {
            texto = await ExtraerAsync(bytes, ct);
            if (texto == null) return null;
            await File.WriteAllTextAsync(ruta, JsonSerializer.Serialize(texto), ct);
        }
        _cache.Set(claveMem, texto, new MemoryCacheEntryOptions { SlidingExpiration = TimeSpan.FromHours(12), Size = 1 });
        return texto;
    }

    private async Task<TextoDocumento?> ExtraerAsync(byte[] bytes, CancellationToken ct)
    {
        var ocr = await _db.OCRSetting.AsNoTracking()
            .FirstOrDefaultAsync(x => x.SettingCode == "DEFAULT" && x.PlatformCode == "AZURE", ct);
        if (ocr == null || string.IsNullOrWhiteSpace(ocr.ApiKey)) return null;

        var cliente = new DocumentIntelligenceClient(new Uri(ocr.Endpoint), new AzureKeyCredential(ocr.ApiKey));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(120));
        var op = await cliente.AnalyzeDocumentAsync(WaitUntil.Completed,
            new AnalyzeDocumentOptions("prebuilt-read", BinaryData.FromBytes(bytes)), cts.Token);

        var paginas = new List<string>();
        foreach (var hoja in (op.Value.Pages ?? (IReadOnlyList<DocumentPage>)Array.Empty<DocumentPage>()).OrderBy(h => h.PageNumber))
        {
            while (paginas.Count < hoja.PageNumber - 1) paginas.Add(string.Empty);
            paginas.Add(string.Join("\n", (hoja.Lines ?? (IReadOnlyList<DocumentLine>)Array.Empty<DocumentLine>()).Select(l => l.Content)));
        }
        return new TextoDocumento { Paginas = paginas, ExtraidoUtc = DateTime.UtcNow };
    }

    // ── Partir en pasajes con su ubicación ────────────────────────────────

    private sealed record Pasaje(int Pagina, string? Anexo, string? Clausula, string? Numeral, string Texto);

    private static readonly Regex RxAnexo    = new(@"^\s*(?:ANEXO|Anexo)\s+(?:(?:N[oO°º]\.?\s*)?(\d{1,2})\b.*|(DE\s+[A-ZÁÉÍÓÚÑ][A-ZÁÉÍÓÚÑ ]{2,60}))$", RegexOptions.Compiled);
    private static readonly Regex RxClausula = new(@"^\s*CL[AÁ]USULA\s+([A-ZÁÉÍÓÚÑ]+(?:\s+[A-ZÁÉÍÓÚÑ]+)?)\s*[:.\-–]?\s*(.{0,80})$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RxNumeral  = new(@"^\s*(\d{1,3}(?:\.\d{1,2})?)[.)]\s+\S", RegexOptions.Compiled);
    private static readonly Regex RxLiteral  = new(@"^\s*([a-zñ])\)\s+\S", RegexOptions.Compiled);

    private static List<Pasaje> Pasajes(TextoDocumento t)
    {
        var lista = new List<Pasaje>();
        string? anexo = null, clausula = null;
        var esperandoTitulo = false;

        // Encabezados y pies que se repiten en cada hoja («Código de Aprobación ACESS…»,
        // «saludsa.com»): no son texto del contrato y ensucian la cita.
        var repetidas = t.Paginas
            .SelectMany(p => p.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => Plano(l).Trim()).Distinct())
            .GroupBy(l => l).Where(g => g.Count() >= Math.Max(3, t.Paginas.Count * 0.4)).Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);

        for (var i = 0; i < t.Paginas.Count; i++)
        {
            var lineas = t.Paginas[i].Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(l => !repetidas.Contains(Plano(l).Trim())).ToArray();
            string? numeral = null;
            var buf = new StringBuilder();

            void Cerrar()
            {
                var texto = Regex.Replace(buf.ToString(), @"\s+", " ").Trim();
                if (texto.Length >= 25) lista.Add(new Pasaje(i + 1, anexo, clausula, numeral, texto));
                buf.Clear();
            }

            foreach (var l in lineas)
            {
                var mA = RxAnexo.Match(l);
                var mC = mA.Success ? Match.Empty : RxClausula.Match(l);
                var mN = RxNumeral.Match(l);
                var mL = RxLiteral.Match(l);

                // El título de la cláusula va en la misma línea («CLÁUSULA VIGÉSIMA SEGUNDA: EXCLUSIONES»)
                // o en la siguiente; sin él, «cláusula vigésima segunda» no le dice nada al afiliado.
                if (esperandoTitulo && !mA.Success && !mN.Success && l.Trim().Length is > 2 and < 70)
                {
                    clausula += ": " + Capitalizar(l.Trim().TrimEnd('.', ':', '-', '–', ' '));
                    esperandoTitulo = false;
                    buf.AppendLine(l);
                    continue;
                }
                esperandoTitulo = false;

                if (mA.Success)
                {
                    Cerrar();
                    anexo = mA.Groups[1].Success ? "Anexo No. " + mA.Groups[1].Value : "Anexo " + mA.Groups[2].Value.Trim().ToLowerInvariant();
                    clausula = null; numeral = null;
                }
                else if (mC.Success)
                {
                    Cerrar();
                    clausula = "Cláusula " + mC.Groups[1].Value.Trim().ToLowerInvariant();
                    var titulo = mC.Groups[2].Value.Trim().Trim(':', '.', '-', '–', ' ');
                    if (titulo.Length > 2) clausula += ": " + Capitalizar(titulo);
                    else esperandoTitulo = true;
                    numeral = null;
                }
                else if (mN.Success) { Cerrar(); numeral = "numeral " + mN.Groups[1].Value; }
                else if (mL.Success) { Cerrar(); numeral = (numeral?.Split(',')[0] ?? "") + (numeral == null ? "literal " : ", literal ") + mL.Groups[1].Value + ")"; }

                buf.AppendLine(l);
                // Un pasaje largo (una tabla del anexo, un párrafo sin numeral) se corta en trozos legibles.
                if (buf.Length > 900) Cerrar();
            }
            Cerrar();
        }
        return lista;
    }

    private static string Capitalizar(string s)
    {
        var bajo = s.ToLowerInvariant();
        return bajo.Length == 0 ? bajo : char.ToUpperInvariant(bajo[0]) + bajo[1..];
    }

    // ── Buscar ────────────────────────────────────────────────────────────

    private static readonly HashSet<string> Vacias = new(StringComparer.Ordinal)
    {
        "que","del","los","las","una","uno","por","para","con","sin","mas","como","donde","dice","esta","este","esto","eso",
        "contrato","plan","mi","mis","me","se","su","sus","lo","le","les","al","el","la","de","en","es","son","hay","tiene",
        "tengo","cubre","cubren","cubierto","cobertura","parte","clausula","anexo","seguro","saludsa","salud","puedo","quiero",
        "saber","sobre","cual","cuales","cuanto","cuando","porque","pero","muy","todo","toda","todos","ese","esa","usted",
        "hasta","puede","pueden","debo","tienen","ustedes","ser","algo","alguna","algun","dan","dar"
    };

    // Las palabras del afiliado no son las del contrato. Raíces, no palabras enteras.
    private static readonly Dictionary<string, string[]> Sinonimos = new(StringComparer.Ordinal)
    {
        ["miopi"] = new[] { "miopi", "refracc", "anteoj", "lentes", "gafas", "visual" },
        ["lente"] = new[] { "lentes", "anteoj", "refracc" },
        ["estet"] = new[] { "estet", "cosmet", "embelle" },
        ["embar"] = new[] { "embar", "matern", "parto", "cesar", "prenat" },
        ["matern"] = new[] { "matern", "embar", "parto", "cesar" },
        ["exter"] = new[] { "exter", "extranj", "fuera del pais" },
        ["viaj"] = new[] { "exter", "extranj", "viaj" },
        ["preex"] = new[] { "preex" },
        ["caren"] = new[] { "caren" },
        ["reembo"] = new[] { "reembo", "reclam" },
        ["factur"] = new[] { "factur", "reclam", "comprobante" },
        ["plazo"] = new[] { "plazo", "dias", "termino" },
        ["tiemp"] = new[] { "tiemp", "plazo", "dias" },
        ["presen"] = new[] { "presen", "entreg" },
        ["dient"] = new[] { "odont", "dental", "dient" },
        ["odont"] = new[] { "odont", "dental" },
        ["psico"] = new[] { "psico", "psiqui", "mental" },
        ["deduc"] = new[] { "deduc" },
        ["copag"] = new[] { "copag", "coparticip" },
        ["honor"] = new[] { "honor", "harvard", "arancel" },
        ["emerg"] = new[] { "emerg", "urgen" },
        ["excl"] = new[] { "exclu", "no cubiert", "no se cubr" },
        ["cancel"] = new[] { "cancel", "termin", "resci" },
        ["cuota"] = new[] { "cuota", "pago", "mora" }
    };

    private static string Plano(string s)
    {
        var d = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var c in d)
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    /// <summary>Por cada palabra de la consulta, las raíces que la representan en el contrato.</summary>
    /// <summary>Por cada palabra de la consulta: su raíz, que pesa más, y las raíces que la representan en el contrato.</summary>
    private sealed record Termino(string Raiz, string[] Otras);

    private static List<Termino> Terminos(string consulta)
    {
        var lista = new List<Termino>();
        // «¿Qué no me cubre?», «¿por qué no me cubrieron?», «me lo negaron»: son palabras
        // que solas no distinguen nada, pero juntas piden las EXCLUSIONES.
        if (Regex.IsMatch(Plano(consulta), @"\bno\s+(?:me\s+|le\s+|se\s+|lo\s+)?(?:cubr|cubiert|incluy|recono)|\bexclu|\bnega|\bnieg"))
            lista.Add(new Termino("exclu", new[] { "no se cubr", "no cubiert", "no tendra" }));
        foreach (Match m in Regex.Matches(Plano(consulta), @"[a-zñ]{3,}"))
        {
            var w = m.Value;
            if (Vacias.Contains(w)) continue;
            var raiz = w.Length > 6 ? w[..6] : w;
            var sin = Sinonimos.FirstOrDefault(kv => w.StartsWith(kv.Key, StringComparison.Ordinal));
            lista.Add(new Termino(raiz, (sin.Value ?? Array.Empty<string>()).Where(r => r != raiz).ToArray()));
        }
        return lista;
    }

    public async Task<string> BuscarJsonAsync(Guid caseCode, string? consulta, string? tipo, CancellationToken ct)
    {
        var docs = await DocumentosAsync(caseCode, ct);
        var plan = docs.FirstOrDefault()?.Plan;

        if (docs.Count == 0)
            return JsonSerializer.Serialize(new
            {
                sinDocumento = true,
                queDecir = "Su producto o su plan no tiene un documento de contrato en Armonix que yo pueda abrir. " +
                           "No le des el contrato de otro plan: dile que el texto de su contrato se lo da Servicio al Cliente en el 6020920."
            });

        var documentos = docs.Select(d => new
        {
            documento = d.Nombre,
            tipo = d.Tipo,
            enlace = Enlace(d.Tipo, 1, null),
            aviso = d.OtraVersion ? $"Es la versión {d.VersionDocumento} del documento; la de su contrato es la {d.Plan.Version}. Dilo al citar." : null
        }).ToList();

        var terminos = Terminos(consulta ?? string.Empty);
        if (terminos.Count == 0)
            return JsonSerializer.Serialize(new { documentos, fragmentos = Array.Empty<object>(), queDecir = "Di cuál es su documento y da el enlace." });

        var candidatos = new List<(DocumentoArmonix Doc, Pasaje P, double Puntos)>();
        foreach (var d in docs.Where(d => string.IsNullOrWhiteSpace(tipo) || d.Tipo.Equals(tipo, StringComparison.OrdinalIgnoreCase)))
        {
            TextoDocumento? texto;
            try { texto = await TextoAsync(d, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _log.LogWarning(ex, "[ContratoArmonix] No se pudo leer el texto de {Clave}.", d.Clave);
                texto = null;
            }
            if (texto == null) continue;

            var pasajes = Pasajes(texto);
            // Cuántos pasajes traen cada término: el que aparece en todos no distingue nada.
            var planos = pasajes.Select(p => Plano(p.Texto)).ToList();
            var df = terminos.Select(tm => planos.Count(pl => pl.Contains(tm.Raiz) || tm.Otras.Any(pl.Contains))).ToArray();
            for (var k = 0; k < pasajes.Count; k++)
            {
                var p = pasajes[k];
                var plano = planos[k];
                double puntos = 0; var hallados = 0;
                for (var i = 0; i < terminos.Count; i++)
                {
                    // La palabra que usó el afiliado cuenta entera; un sinónimo, algo menos.
                    var veces = Regex.Matches(plano, Regex.Escape(terminos[i].Raiz)).Count
                              + 0.6 * terminos[i].Otras.Sum(r => Regex.Matches(plano, Regex.Escape(r)).Count);
                    if (veces <= 0) continue;
                    hallados++;
                    puntos += (1 + Math.Log(1 + veces)) * Math.Log(1 + (pasajes.Count + 1.0) / (df[i] + 0.5));
                }
                if (hallados == 0) continue;
                puntos *= (double)hallados / terminos.Count;          // los que tienen TODAS las palabras, primero
                if (p.Anexo?.Contains("4") == true || p.Anexo?.Contains("5") == true) puntos *= 1.05; // anexos de exclusiones
                candidatos.Add((d, p, puntos));
            }
        }

        // Solo lo que de verdad responde: un pasaje muy por debajo del mejor es ruido que el modelo citaría.
        var mejor = candidatos.Count == 0 ? 0 : candidatos.Max(c => c.Puntos);
        var fragmentos = candidatos.Where(c => c.Puntos >= mejor * 0.45)
            .OrderByDescending(c => c.Puntos).Take(4).Select(c => new
        {
            documento = c.Doc.Nombre,
            anexo = c.P.Anexo,
            clausula = c.P.Clausula,
            numeral = c.P.Numeral,
            pagina = c.P.Pagina,
            textoLiteral = c.P.Texto.Length > 700 ? c.P.Texto[..700] + "…" : c.P.Texto,
            enlace = Enlace(c.Doc.Tipo, c.P.Pagina, c.P.Texto),
            aviso = c.Doc.OtraVersion ? $"Es la versión {c.Doc.VersionDocumento} del documento, no la {c.Doc.Plan.Version} de su contrato." : null
        }).ToList();

        return JsonSerializer.Serialize(new
        {
            documentos,
            fragmentos,
            queDecir = fragmentos.Count == 0
                ? "No encontré ese tema en su contrato. Dilo así y da el enlace al documento entero; no lo deduzcas."
                : "Cita textoLiteral entre comillas tal cual, con su ubicación (anexo, cláusula, numeral, página) y pon el enlace del fragmento. Si trae aviso, dilo."
        });
    }

    /// <summary>
    /// El enlace que abre el visor del chat en la página, con el comienzo del texto para resaltarlo.
    /// La pantalla solo dibuja enlaces que calcen con esta forma y les añade el caso.
    /// </summary>
    public static string Enlace(string tipo, int pagina, string? texto)
    {
        var url = $"/Studio/ChatCliente/Documento?doc={tipo}&pagina={pagina}";
        if (string.IsNullOrWhiteSpace(texto)) return url;
        var palabras = Regex.Replace(texto, @"\s+", " ").Trim().Split(' ').Take(14);
        return url + "&texto=" + Uri.EscapeDataString(string.Join(' ', palabras));
    }
}
