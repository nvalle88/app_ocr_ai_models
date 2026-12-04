using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using app_ocr_ai_models.Data;
using app_tramites.Services.Zendesk;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.TipoReembolso;

// =============================================================================
// Clasificador de tipo de reembolso: lee el sobre, su ticket y su OCR, corre el motor y guarda la evaluación.
//   · El sobre sale de bdd_MessageBroker.dbo.Sobre (SOLO LECTURA, NOLOCK): monto, categorías que marcó el cliente,
//     diagnósticos, marcas, producto (InformacionCliente) y el número de ticket de Zendesk.
//   · El ticket se LEE (GET) para saber qué tipo le puso el agente; Nexus no escribe en Zendesk.
//   · El OCR es el de los documentos del caso en Nexus (DataFile.Text), cuando el sobre está cargado en un caso.
//   · ¿Ya se evaluó? Hay una evaluación vigente con la misma huella (mismos datos de entrada, misma versión de
//     reglas y de motor): se devuelve esa y no se vuelve a evaluar. Si algo cambió, se guarda una versión nueva y la
//     anterior queda como historia.
// =============================================================================

public sealed class TipoReembolsoService
{
    private readonly ApplicationDbContext _db;
    private readonly OCRDbContext _ocr;
    private readonly IConfiguration _config;
    private readonly ParametrosZendesk _zendesk;
    private readonly IHttpClientFactory _http;
    private readonly IMemoryCache _cache;
    private readonly ILogger<TipoReembolsoService> _log;

    private const string ClaveConfig = "tipo-reembolso:config";
    private static readonly TimeSpan VidaConfig = TimeSpan.FromMinutes(5);
    public static readonly string[] Origenes = { "AL_ABRIR", "RECALIFICAR", "LOTE" };

    // Códigos de CategoriaReembolso del broker (mismo mapa que modelo2.CATM).
    private static readonly Dictionary<string, string> CategoriaBroker = new()
    {
        ["1"] = "CON_MED", ["2"] = "MED", ["3"] = "LAB_CLI", ["4"] = "TER", ["5"] = "PRO", ["6"] = "ATE_HOS", ["7"] = "LAB_IMA", ["11"] = "BEN_ADI",
    };
    private static readonly Regex RxDx = new(@"\b([A-Z]\d{2})\d?\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public TipoReembolsoService(ApplicationDbContext db, OCRDbContext ocr, IConfiguration config, ParametrosZendesk zendesk,
                                IHttpClientFactory http, IMemoryCache cache, ILogger<TipoReembolsoService> log)
    {
        _db = db; _ocr = ocr; _config = config; _zendesk = zendesk; _http = http; _cache = cache; _log = log;
    }

    // ------------------------------------------------------------------ evaluar

    /// <summary>
    /// Evalúa el sobre. Si ya tiene una evaluación vigente con la misma huella y no se pide <paramref name="forzar"/>,
    /// devuelve esa (no se vuelve a evaluar). Devuelve null si el sobre no existe en el broker.
    /// </summary>
    public async Task<TipoReembolsoEvaluacion?> EvaluarAsync(string numeroSobre, Guid? caseCode, string origen, string usuario,
                                                            bool forzar = false, CancellationToken ct = default)
    {
        numeroSobre = (numeroSobre ?? "").Trim().ToUpperInvariant();
        if (numeroSobre.Length == 0) return null;
        if (!Origenes.Contains(origen)) throw new ArgumentException("Origen no válido.", nameof(origen));

        var leido = await LeerSobreAsync(numeroSobre, ct);
        if (leido is null) return null;
        var (datos, ticket) = leido.Value;
        if (caseCode is Guid cc)
            datos.Documentos = (await _ocr.DataFile.AsNoTracking().Where(d => d.CaseCode == cc)
                                   .Select(d => new { d.Id, d.OriginalName, d.Text }).ToListAsync(ct))
                               .Select(d => ($"{d.Id} · {d.OriginalName}", d.Text ?? "")).ToList();

        var cfg = await ConfiguracionAsync(ct);
        var huella = MotorTipoReembolso.Huella(datos, cfg.VersionReglas);
        var vigente = await VigenteAsync(numeroSobre, ct);
        if (!forzar && vigente != null && vigente.Huella == huella) return vigente;

        var res = MotorTipoReembolso.Evaluar(datos, cfg);
        var zd = ticket is long tk ? await CategoriaZendeskAsync(tk, ct) : null;
        var nueva = new TipoReembolsoEvaluacion
        {
            NumeroSobre = numeroSobre, CaseCode = caseCode ?? vigente?.CaseCode, TicketZendesk = ticket,
            Numero = (await _db.Set<TipoReembolsoEvaluacion>().Where(e => e.NumeroSobre == numeroSobre).MaxAsync(e => (int?)e.Numero, ct) ?? 0) + 1,
            Vigente = true, Categoria = res.Categoria, Paso = res.Paso, Explicacion = Cortar(res.Explicacion, 600),
            EvidenciaJson = MotorTipoReembolso.EvidenciaJson(res.Evidencia), Huella = huella,
            VersionReglas = cfg.VersionReglas, VersionMotor = MotorTipoReembolso.VersionMotor, Origen = origen,
            CategoriaZendesk = zd, EvaluadoPor = usuario, FechaHora = DateTime.UtcNow,
        };
        await using var tx = await _db.Database.BeginTransactionAsync(ct);
        try
        {
            if (vigente != null)
                await _db.Set<TipoReembolsoEvaluacion>().Where(e => e.NumeroSobre == numeroSobre && e.Vigente)
                         .ExecuteUpdateAsync(u => u.SetProperty(e => e.Vigente, false), ct);
            _db.Add(nueva);
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return nueva;
        }
        catch (DbUpdateException ex)
        {
            // Dos personas abrieron el mismo sobre a la vez: gana la que guardó primero.
            await tx.RollbackAsync(ct);
            _db.ChangeTracker.Clear();
            _log.LogInformation(ex, "Evaluación concurrente del sobre {Sobre}; se usa la que ya quedó vigente.", numeroSobre);
            return await VigenteAsync(numeroSobre, ct);
        }
    }

    public Task<TipoReembolsoEvaluacion?> VigenteAsync(string numeroSobre, CancellationToken ct = default) =>
        _db.Set<TipoReembolsoEvaluacion>().AsNoTracking().FirstOrDefaultAsync(e => e.NumeroSobre == numeroSobre && e.Vigente, ct);

    /// <summary>Todas las evaluaciones del sobre (la vigente y las anteriores) con sus revisiones, de la más nueva a la más vieja.</summary>
    public async Task<(List<TipoReembolsoEvaluacion> Evaluaciones, List<TipoReembolsoRevision> Revisiones)> HistorialAsync(string numeroSobre, CancellationToken ct = default)
    {
        var e = await _db.Set<TipoReembolsoEvaluacion>().AsNoTracking().Where(x => x.NumeroSobre == numeroSobre)
                         .OrderByDescending(x => x.Numero).ToListAsync(ct);
        var r = await _db.Set<TipoReembolsoRevision>().AsNoTracking().Where(x => x.NumeroSobre == numeroSobre)
                         .OrderByDescending(x => x.FechaHora).ToListAsync(ct);
        return (e, r);
    }

    // ------------------------------------------------------------------ revisión humana

    /// <summary>
    /// Una persona confirma o corrige la categoría. No cambia lo que dijo el motor: queda al lado, para medir al motor
    /// (y a Zendesk) contra lo que dijo la persona.
    /// </summary>
    public async Task<TipoReembolsoRevision> RevisarAsync(long evaluacionId, string categoria, string? motivo, string usuario, string? nombre,
                                                          CancellationToken ct = default)
    {
        var ev = await _db.Set<TipoReembolsoEvaluacion>().AsNoTracking().FirstOrDefaultAsync(e => e.Id == evaluacionId, ct)
                 ?? throw new InvalidOperationException("La evaluación no existe.");
        var cfg = await ConfiguracionAsync(ct);
        if (!cfg.NombreCategoria.ContainsKey(categoria)) throw new ArgumentException("Categoría no válida.", nameof(categoria));
        if (categoria != ev.Categoria && string.IsNullOrWhiteSpace(motivo))
            throw new ArgumentException("Para corregir al motor hay que decir por qué.", nameof(motivo));
        var r = new TipoReembolsoRevision
        {
            EvaluacionId = ev.Id, NumeroSobre = ev.NumeroSobre, Categoria = categoria, CategoriaMotor = ev.Categoria,
            CategoriaZendesk = ev.CategoriaZendesk, Motivo = Cortar(motivo?.Trim(), 600), Usuario = usuario,
            Nombre = Cortar(nombre, 200), FechaHora = DateTime.UtcNow,
        };
        _db.Add(r);
        await _db.SaveChangesAsync(ct);
        return r;
    }

    // ------------------------------------------------------------------ configuración (lo que editan los mantenedores)

    public void InvalidarConfiguracion() => _cache.Remove(ClaveConfig);

    public async Task<ConfiguracionTipoReembolso> ConfiguracionAsync(CancellationToken ct = default)
    {
        if (_cache.TryGetValue(ClaveConfig, out ConfiguracionTipoReembolso? c) && c != null) return c;
        var p = await _db.Set<TipoReembolsoParametro>().AsNoTracking().ToDictionaryAsync(x => x.Clave, x => x.Valor, ct);
        var listas = await _db.Set<TipoReembolsoLista>().AsNoTracking().Where(x => x.Activa).ToListAsync(ct);
        var reglas = await _db.Set<TipoReembolsoRegla>().AsNoTracking().Where(x => x.Activa).ToListAsync(ct);
        var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().Where(x => x.Activa).ToListAsync(ct);
        HashSet<string> Lista(string n) => listas.Where(x => x.Lista == n).Select(x => x.Valor.Trim().ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);

        c = new ConfiguracionTipoReembolso
        {
            VersionReglas = Entero(p, "VERSION_REGLAS", 1),
            MontoAteHos = Decimal(p, "MONTO_ATE_HOS", 500m), MontoZona = Decimal(p, "MONTO_ZONA", 3000m),
            MontoAlto = Decimal(p, "MONTO_ALTO", 10000m), PrecisionMinima = Decimal(p, "PRECISION_MINIMA", 0.80m),
            FechasMaxDias = Entero(p, "FECHAS_MAX_DIAS", 30),
            DxHH = Lista("DX_HH"), DxParto = Lista("DX_PARTO"), DxCancerPrefijos = Lista("DX_CANCER").ToList(),
            ProductosOnco = new HashSet<string>(Lista("PRODUCTO_ONCO"), StringComparer.OrdinalIgnoreCase),
            NombreCategoria = cats.ToDictionary(x => x.Codigo, x => x.Nombre, StringComparer.Ordinal),
        };
        foreach (var f in listas.Where(x => x.Lista == "FRASE"))
        {
            try { c.Frases.Add((f.Etiqueta ?? f.Valor, new Regex(f.Valor, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))); }
            catch (ArgumentException ex) { _log.LogWarning(ex, "Frase {Id} del clasificador con expresión no válida; se ignora.", f.Id); }
        }
        c.Reglas = reglas.Where(r => c.NombreCategoria.ContainsKey(r.Categoria))
                         .Select(r => new ConfiguracionTipoReembolso.ReglaSenal(r.Id, r.Senal,
                             r.Senal.Split(" & ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                             r.Categoria, r.PrecisionMinima, r.Precision))
                         .OrderByDescending(r => r.PrecisionMinima ?? 1m).ToList();
        _cache.Set(ClaveConfig, c, VidaConfig);
        return c;
    }

    private static int Entero(Dictionary<string, string> p, string k, int def) =>
        p.TryGetValue(k, out var v) && int.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : def;

    private static decimal Decimal(Dictionary<string, string> p, string k, decimal def) =>
        p.TryGetValue(k, out var v) && decimal.TryParse(v.Replace(',', '.'), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : def;

    // ------------------------------------------------------------------ lecturas externas (solo lectura)

    private async Task<(DatosSobreTipo Datos, long? Ticket)?> LeerSobreAsync(string numeroSobre, CancellationToken ct)
    {
        var cs = _config.GetConnectionString("SaludMessageBroker");
        if (string.IsNullOrWhiteSpace(cs)) { _log.LogWarning("ConnectionStrings:SaludMessageBroker no configurada; no se puede clasificar el sobre."); return null; }
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = new SqlCommand(
            @"SET LOCK_TIMEOUT 5000;
              SELECT TOP 1 NumeroSobre, NULLIF(NumeroTicketZendesk, 0) Ticket, FechaCreacion, CAST(ValorPresentado AS decimal(18,2)) Valor,
                     CategoriaReembolso, GastoOncologico, MedicinaContinua, Maternidad, EsCoordinarBeneficios,
                     DiagnosticoCliente, ListaDiagnosticosIngresados, InformacionCliente
              FROM dbo.Sobre WITH (NOLOCK) WHERE NumeroSobre = @s ORDER BY FechaCreacion DESC", cn) { CommandTimeout = 20 };
        // varchar, no nvarchar: con nvarchar la columna varchar pierde el índice (ver memoria addwithvalue-nvarchar).
        cmd.Parameters.Add("@s", SqlDbType.VarChar, 20).Value = numeroSobre;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;

        string? Txt(string col) => r[col] == DBNull.Value ? null : Convert.ToString(r[col]);
        bool Si(string col) => r[col] != DBNull.Value && Convert.ToBoolean(r[col]);
        var d = new DatosSobreTipo
        {
            NumeroSobre = numeroSobre,
            FechaSobre = r["FechaCreacion"] == DBNull.Value ? null : Convert.ToDateTime(r["FechaCreacion"]),
            Valor = r["Valor"] == DBNull.Value ? 0m : Convert.ToDecimal(r["Valor"]),
        };
        foreach (var c in (Txt("CategoriaReembolso") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (CategoriaBroker.TryGetValue(c, out var cod)) d.Categorias.Add(cod);
        if (Si("GastoOncologico")) d.Marcas.Add("onco");
        if (Si("Maternidad")) d.Marcas.Add("maternidad");
        if (Si("MedicinaContinua")) d.Marcas.Add("med_continua");
        if (Si("EsCoordinarBeneficios")) d.Marcas.Add("coord_benef");
        foreach (Match m in RxDx.Matches((Txt("DiagnosticoCliente") ?? "").ToUpperInvariant())) d.Diagnosticos.Add(m.Groups[1].Value);
        try
        {
            using var lista = JsonDocument.Parse(Txt("ListaDiagnosticosIngresados") ?? "[]");
            if (lista.RootElement.ValueKind == JsonValueKind.Array)
                foreach (var q in lista.RootElement.EnumerateArray())
                    if (q.ValueKind == JsonValueKind.Object && q.TryGetProperty("Codigo", out var cod) && cod.GetString() is { Length: >= 3 } s)
                        d.Diagnosticos.Add(s.ToUpperInvariant()[..3]);
        }
        catch (JsonException) { }
        try
        {
            using var info = JsonDocument.Parse(Txt("InformacionCliente") ?? "{}");
            if (info.RootElement.ValueKind == JsonValueKind.Object && info.RootElement.TryGetProperty("Producto", out var pr) && pr.ValueKind == JsonValueKind.String)
                d.Producto = pr.GetString()?.Trim();
        }
        catch (JsonException) { }
        long? ticket = r["Ticket"] == DBNull.Value ? null : Convert.ToInt64(r["Ticket"]);
        return (d, ticket);
    }

    /// <summary>Lo que dice hoy el campo «Tipo de Reembolso» del ticket, como código de categoría. Null si está vacío o Zendesk no respondió.</summary>
    public async Task<string?> CategoriaZendeskAsync(long ticket, CancellationToken ct = default)
    {
        try
        {
            var campo =await _db.Set<TipoReembolsoParametro>().AsNoTracking().Where(x => x.Clave == "CODIGO_ZENDESK_TIPO").Select(x => x.Valor).FirstOrDefaultAsync(ct);
            if (!long.TryParse(campo, out var idCampo)) return null;
            var (token, raiz) = await _zendesk.ObtenerAsync(ParametrosZendesk.Reembolso, ct);
            using var cli = _http.CreateClient();
            cli.Timeout = TimeSpan.FromSeconds(15);
            cli.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "Bearer " + token);
            cli.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            var resp = await cli.GetAsync($"{raiz}/api/v2/tickets/{ticket}.json", ct);
            if (!resp.IsSuccessStatusCode) { _log.LogWarning("Zendesk respondió {Estado} al leer el tipo del ticket {Ticket}.", (int)resp.StatusCode, ticket); return null; }
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("ticket", out var t) || !t.TryGetProperty("custom_fields", out var cf) || cf.ValueKind != JsonValueKind.Array) return null;
            foreach (var f in cf.EnumerateArray())
                if (f.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.GetInt64() == idCampo
                    && f.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String)
                    return await CodigoDeValorZendeskAsync(v.GetString(), ct);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "No se pudo leer el tipo de reembolso del ticket {Ticket}.", ticket);
            return null;
        }
    }

    private async Task<string?> CodigoDeValorZendeskAsync(string? valor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(valor)) return null;
        var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().ToListAsync(ct);
        return cats.FirstOrDefault(c => string.Equals(c.ValorZendesk, valor, StringComparison.OrdinalIgnoreCase))?.Codigo;
    }

    private static string? Cortar(string? s, int n) => s is null ? null : s.Length <= n ? s : s[..n];
}
