using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using app_ocr_ai_models.Data;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.Calidad;

/// <summary>Lo que la pantalla del caso necesita saber de la revisión.</summary>
public sealed class CalidadCaso
{
    public List<DictamenVersion> Versiones { get; set; } = new();
    /// <summary>La versión que se ve en pantalla. Id 0 = el dictamen todavía no se registró como versión (los de antes).</summary>
    public DictamenVersion? Vigente { get; set; }
    public List<RevisionDictamen> Revisiones { get; set; } = new();
    public List<RevisionCita> Citas { get; set; } = new();
    public List<RevisionRespuesta> Respuestas { get; set; } = new();

    public IEnumerable<RevisionDictamen> DeLaVigente => Revisiones.Where(r => Vigente != null && r.VersionId == Vigente.Id);
    public RevisionDictamen? De(string? usuario) => DeLaVigente.FirstOrDefault(r => r.Usuario == usuario);

    public ResumenRevision Resumen => Vigente == null
        ? ResumenRevision.SinDictamen
        : ResumenRevision.Calcular(Vigente.Resolucion, Vigente.RiesgoLegal,
              DeLaVigente.Select(r => (r.EsSupervisor, r.Veredicto, r.Modificado ?? r.FechaHora)).ToList());
}

/// <summary>Una sección revisada, tal como llega del formulario.</summary>
public sealed record SeccionRevisada(string Seccion, bool Acuerdo, IReadOnlyList<string>? Motivos, string? Correccion);

/// <summary>
/// Versiones del dictamen y su revisión humana. Todo va en la base de Identity
/// (<see cref="ApplicationDbContext"/>); los casos y las ejecuciones del modelo se leen de la
/// de los casos con lo que pase quien llama.
/// </summary>
public sealed class CalidadDictamenService
{
    private readonly ApplicationDbContext _db;
    private readonly ILogger<CalidadDictamenService> _log;

    public CalidadDictamenService(ApplicationDbContext db, ILogger<CalidadDictamenService> log)
    {
        _db = db; _log = log;
    }

    private static readonly JsonSerializerOptions Legible = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // ── Versiones ──────────────────────────────────────────────────────────

    /// <summary>
    /// Guarda un dictamen recién generado como la versión siguiente. Si el caso tenía un dictamen
    /// de antes de existir las versiones (<paramref name="anterior"/>), ese queda primero como la
    /// versión 1: regenerar ya no lo pierde.
    /// </summary>
    public async Task<DictamenVersion> RegistrarAsync(Guid caseCode, string json, long? executionId, string? agente,
        string? promptHuella, IReadOnlyCollection<string> fallas, string? usuario,
        (string Json, DateTime Fecha, string? Por, long? ExecutionId)? anterior = null)
    {
        var hay = await _db.DictamenVersion.Where(v => v.CaseCode == caseCode).Select(v => v.Numero).ToListAsync();
        var siguiente = hay.Count == 0 ? 1 : hay.Max() + 1;
        if (hay.Count == 0 && anterior is { } a && !string.IsNullOrWhiteSpace(a.Json))
        {
            _db.DictamenVersion.Add(Nueva(caseCode, 1, a.Json, a.ExecutionId, agente, null, null, a.Por, a.Fecha));
            siguiente = 2;
        }
        var v = Nueva(caseCode, siguiente, json, executionId, agente, promptHuella, fallas, usuario, DateTime.UtcNow);
        _db.DictamenVersion.Add(v);
        await _db.SaveChangesAsync();
        return v;
    }

    /// <summary>
    /// La versión registrada que corresponde al dictamen que se ve. Un dictamen de antes de las
    /// versiones —o uno que no se pudo registrar al generarse— se registra aquí, al revisarlo.
    /// </summary>
    public async Task<DictamenVersion> AsegurarVigenteAsync(Guid caseCode, string jsonNota, DateTime fechaNota,
        string? creadoPor, long? executionId)
    {
        var vig = await _db.DictamenVersion.Where(v => v.CaseCode == caseCode)
            .OrderByDescending(v => v.Numero).FirstOrDefaultAsync();
        if (vig != null && MismoJson(vig.Json, jsonNota)) return vig;
        var v = Nueva(caseCode, (vig?.Numero ?? 0) + 1, jsonNota, executionId, null, null, null, creadoPor, fechaNota);
        _db.DictamenVersion.Add(v);
        await _db.SaveChangesAsync();
        return v;
    }

    private static DictamenVersion Nueva(Guid caseCode, int numero, string json, long? exec, string? agente,
        string? huella, IReadOnlyCollection<string>? fallas, string? por, DateTime fecha)
    {
        var (res, conf, riesgo) = LeerRecomendacion(json);
        return new DictamenVersion
        {
            CaseCode = caseCode, Numero = numero, ExecutionId = exec, Json = json,
            Resolucion = Cortar(res, 80), Confianza = Cortar(conf, 20), RiesgoLegal = Cortar(riesgo, 20),
            Agente = Cortar(agente, 60), PromptHuella = huella,
            HerramientasConFalla = fallas is { Count: > 0 } ? JsonSerializer.Serialize(fallas) : null,
            GeneradoPor = Cortar(por, 256), FechaHora = fecha
        };
    }

    /// <summary>Todo lo de la revisión de un caso. Si el dictamen que se ve aún no es una versión, la vigente es virtual (Id 0).</summary>
    public async Task<CalidadCaso> DelCasoAsync(Guid caseCode, string? jsonNota, DateTime? fechaNota, CancellationToken ct = default)
    {
        var c = new CalidadCaso();
        try
        {
            c.Versiones = await _db.DictamenVersion.AsNoTracking().Where(v => v.CaseCode == caseCode)
                .OrderBy(v => v.Numero).ToListAsync(ct);
            c.Revisiones = await _db.RevisionDictamen.AsNoTracking().Include(r => r.Secciones)
                .Where(r => r.CaseCode == caseCode).OrderBy(r => r.FechaHora).ToListAsync(ct);
            c.Citas = await _db.RevisionCita.AsNoTracking().Where(r => r.CaseCode == caseCode).ToListAsync(ct);
            c.Respuestas = await _db.RevisionRespuesta.AsNoTracking().Where(r => r.CaseCode == caseCode)
                .OrderBy(r => r.Turno).ThenBy(r => r.FechaHora).ToListAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Sin las tablas (falta el script) la pantalla del caso sigue funcionando, sin revisión.
            _log.LogWarning(ex, "[Calidad] No se pudo leer la revisión de {Caso}.", caseCode);
        }

        var ultima = c.Versiones.LastOrDefault();
        if (!string.IsNullOrWhiteSpace(jsonNota))
            c.Vigente = ultima != null && MismoJson(ultima.Json, jsonNota)
                ? ultima
                : Nueva(caseCode, (ultima?.Numero ?? 0) + 1, jsonNota, null, null, null, null, null, fechaNota ?? DateTime.UtcNow);
        return c;
    }

    /// <summary>El estado de la revisión de varios casos a la vez (el historial). Solo los que tienen versión registrada.</summary>
    public async Task<Dictionary<Guid, ResumenRevision>> ResumenesAsync(IReadOnlyCollection<Guid> casos, CancellationToken ct = default)
    {
        var res = new Dictionary<Guid, ResumenRevision>();
        if (casos.Count == 0) return res;
        try
        {
            // La vigente de cada caso se elige aquí y no en SQL: son pocas filas por caso.
            var vigentes = (await _db.DictamenVersion.AsNoTracking().Where(v => casos.Contains(v.CaseCode))
                    .Select(v => new { v.Id, v.CaseCode, v.Numero, v.Resolucion, v.RiesgoLegal }).ToListAsync(ct))
                .GroupBy(v => v.CaseCode).Select(g => g.OrderByDescending(v => v.Numero).First()).ToList();
            var ids = vigentes.Select(v => v.Id).ToList();
            var revs = await _db.RevisionDictamen.AsNoTracking().Where(r => ids.Contains(r.VersionId))
                .Select(r => new { r.VersionId, r.EsSupervisor, r.Veredicto, Cuando = r.Modificado ?? r.FechaHora }).ToListAsync(ct);
            foreach (var v in vigentes)
                res[v.CaseCode] = ResumenRevision.Calcular(v.Resolucion, v.RiesgoLegal,
                    revs.Where(r => r.VersionId == v.Id).Select(r => (r.EsSupervisor, r.Veredicto, r.Cuando)).ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[Calidad] No se pudieron leer los estados de revisión.");
        }
        return res;
    }

    // ── Revisión del dictamen ──────────────────────────────────────────────

    /// <summary>Crea o reemplaza la revisión de esta persona sobre esta versión.</summary>
    public async Task<RevisionDictamen> GuardarRevisionAsync(DictamenVersion version, string usuario, string? nombre,
        bool esSupervisor, string veredicto, string? comentario, IReadOnlyList<SeccionRevisada> secciones)
    {
        var r = await _db.RevisionDictamen.Include(x => x.Secciones)
            .FirstOrDefaultAsync(x => x.VersionId == version.Id && x.Usuario == usuario);
        var ahora = DateTime.UtcNow;
        if (r == null)
        {
            r = new RevisionDictamen { VersionId = version.Id, CaseCode = version.CaseCode, Usuario = usuario, FechaHora = ahora };
            _db.RevisionDictamen.Add(r);
        }
        else r.Modificado = ahora;

        r.Nombre = Cortar(nombre, 200);
        r.EsSupervisor = esSupervisor;
        r.VeredictoIa = version.Resolucion;
        r.Veredicto = Cortar(CatalogoRevision.Canonico(veredicto) ?? veredicto, 80)!;
        r.Discrepa = !CatalogoRevision.MismoVeredicto(r.Veredicto, version.Resolucion);
        r.Comentario = string.IsNullOrWhiteSpace(comentario) ? null : comentario.Trim();

        _db.RevisionSeccion.RemoveRange(r.Secciones);
        r.Secciones = secciones
            .Where(s => CatalogoRevision.Secciones.Any(c => c.Codigo == s.Seccion))
            .GroupBy(s => s.Seccion).Select(g => g.Last())
            .Select(s => new RevisionSeccion
            {
                Seccion = s.Seccion, Acuerdo = s.Acuerdo,
                Motivos = s.Acuerdo ? null : Cortar(CatalogoRevision.Unir(s.Motivos, CatalogoRevision.Motivos), 400),
                Correccion = s.Acuerdo || string.IsNullOrWhiteSpace(s.Correccion) ? null : s.Correccion.Trim()
            }).ToList();
        await _db.SaveChangesAsync();
        return r;
    }

    // ── Citas ──────────────────────────────────────────────────────────────

    /// <summary>Marca (o desmarca) una cita de la versión como «no dice eso». Devuelve si quedó marcada.</summary>
    public async Task<bool> MarcarCitaAsync(DictamenVersion version, string usuario, int? pagina, string? texto,
        string? etiqueta, bool mal, string? nota)
    {
        var clave = FirmaCita(pagina, texto, etiqueta);
        var c = await _db.RevisionCita.FirstOrDefaultAsync(x => x.VersionId == version.Id && x.Usuario == usuario && x.Clave == clave);
        if (!mal)
        {
            if (c != null) { _db.RevisionCita.Remove(c); await _db.SaveChangesAsync(); }
            return false;
        }
        if (c == null)
        {
            c = new RevisionCita { CaseCode = version.CaseCode, VersionId = version.Id, Usuario = usuario, Clave = clave };
            _db.RevisionCita.Add(c);
        }
        c.Pagina = pagina;
        c.Texto = Cortar(texto, 1000);
        c.Etiqueta = Cortar(etiqueta, 300);
        c.Nota = Cortar(nota, 1000);
        c.FechaHora = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return true;
    }

    /// <summary>
    /// La firma de una cita: su hoja, el texto que cita y su rótulo, sin espacios de más. La
    /// pantalla calcula la misma con los atributos del botón, así sabe cuáles ya marcó.
    /// </summary>
    public static string FirmaCita(int? pagina, string? texto, string? etiqueta)
    {
        static string N(string? s) => Regex.Replace((s ?? string.Empty).Trim(), @"\s+", " ");
        var crudo = $"{pagina}|{N(texto)}|{N(etiqueta)}";
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(crudo))).ToLowerInvariant();
    }

    // ── Respuestas del copiloto ────────────────────────────────────────────

    /// <summary>Cómo calificó cada persona las respuestas del copiloto de un caso (para mostrarlas en la conversación).</summary>
    public async Task<List<RevisionRespuesta>> RevisionesDeRespuestasAsync(Guid caseCode, CancellationToken ct = default)
    {
        try
        {
            return await _db.RevisionRespuesta.AsNoTracking().Where(r => r.CaseCode == caseCode)
                .OrderBy(r => r.FechaHora).ToListAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[Calidad] No se pudieron leer las revisiones de respuestas de {CaseCode}.", caseCode);
            return new();
        }
    }

    public async Task<RevisionRespuesta> GuardarRespuestaAsync(Guid caseCode, int turno, string usuario, string? nombre,
        string? pregunta, string? respuesta, bool correcta, IReadOnlyList<string>? motivos, string? comentario)
    {
        var r = await _db.RevisionRespuesta.FirstOrDefaultAsync(x => x.CaseCode == caseCode && x.Turno == turno && x.Usuario == usuario);
        var ahora = DateTime.UtcNow;
        if (r == null)
        {
            r = new RevisionRespuesta { CaseCode = caseCode, Turno = turno, Usuario = usuario, FechaHora = ahora };
            _db.RevisionRespuesta.Add(r);
        }
        else r.Modificado = ahora;
        r.Nombre = Cortar(nombre, 200);
        r.Pregunta = pregunta;
        r.Respuesta = respuesta;
        r.Correcta = correcta;
        r.Motivos = correcta ? null : Cortar(CatalogoRevision.Unir(motivos, CatalogoRevision.MotivosRespuesta), 400);
        r.Comentario = string.IsNullOrWhiteSpace(comentario) ? null : comentario.Trim();
        await _db.SaveChangesAsync();
        return r;
    }

    /// <summary>Las revisiones del caso que hoy son caso de control.</summary>
    public async Task<HashSet<int>> RevisionesEnControlAsync(Guid caseCode)
    {
        try
        {
            return (await _db.CasoControl.AsNoTracking().Where(c => c.CaseCode == caseCode && c.Activo)
                .Select(c => c.RevisionId).ToListAsync()).ToHashSet();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[Calidad] No se pudieron leer los casos de control de {Caso}.", caseCode);
            return new HashSet<int>();
        }
    }

    // ── Casos de control ───────────────────────────────────────────────────

    /// <summary>
    /// Fija una revisión como caso de control: su veredicto pasa a ser el esperado, y lo que
    /// corrigió queda como notas para leer junto al resultado. Un caso tiene un solo control activo.
    /// </summary>
    public async Task<CasoControl> AgregarControlAsync(int revisionId, string? numeroSobre, string agregadoPor)
    {
        var r = await _db.RevisionDictamen.Include(x => x.Secciones).FirstAsync(x => x.Id == revisionId);
        foreach (var viejo in await _db.CasoControl.Where(c => c.CaseCode == r.CaseCode && c.Activo).ToListAsync())
            viejo.Activo = false;
        var notas = string.Join(" · ", r.Secciones.Where(s => !s.Acuerdo).Select(s =>
            $"{CatalogoRevision.NombreSeccion(s.Seccion)}: {CatalogoRevision.NombresMotivos(s.Motivos)}"
            + (string.IsNullOrWhiteSpace(s.Correccion) ? "" : $" ({s.Correccion})")));
        if (!string.IsNullOrWhiteSpace(r.Comentario)) notas = (notas.Length > 0 ? notas + " · " : "") + r.Comentario;
        var c = new CasoControl
        {
            CaseCode = r.CaseCode, VersionId = r.VersionId, RevisionId = r.Id, NumeroSobre = Cortar(numeroSobre, 40),
            VeredictoEsperado = r.Veredicto, Notas = notas.Length == 0 ? null : notas,
            AgregadoPor = Cortar(agregadoPor, 256)!, FechaHora = DateTime.UtcNow, Activo = true
        };
        _db.CasoControl.Add(c);
        await _db.SaveChangesAsync();
        return c;
    }

    public async Task QuitarControlAsync(int id)
    {
        var c = await _db.CasoControl.FirstOrDefaultAsync(x => x.Id == id);
        if (c == null) return;
        c.Activo = false;
        await _db.SaveChangesAsync();
    }

    public Task<List<CasoControl>> ControlesActivosAsync() =>
        _db.CasoControl.AsNoTracking().Where(c => c.Activo).OrderBy(c => c.FechaHora).ToListAsync();

    /// <summary>Crea la corrida con un renglón por caso de control activo; la cola la corre en segundo plano.</summary>
    public async Task<CorridaControl?> CrearCorridaAsync(string usuario, string? agente, string? promptHuella,
        string? promptCandidato, string? nota, string? modeloCandidato = null)
    {
        var controles = await ControlesActivosAsync();
        if (controles.Count == 0) return null;
        var c = new CorridaControl
        {
            FechaHora = DateTime.UtcNow, Usuario = Cortar(usuario, 256)!, Agente = Cortar(agente, 60),
            PromptHuella = promptHuella,
            PromptCandidato = string.IsNullOrWhiteSpace(promptCandidato) ? null : promptCandidato.Trim(),
            ModeloCandidato = string.IsNullOrWhiteSpace(modeloCandidato) ? null : modeloCandidato.Trim(),
            Nota = Cortar(string.IsNullOrWhiteSpace(nota) ? null : nota.Trim(), 500),
            Total = controles.Count, Estado = EstadosCorrida.EnCola,
            Casos = controles.Select(k => new CorridaControlCaso
            {
                CasoControlId = k.Id, CaseCode = k.CaseCode, NumeroSobre = k.NumeroSobre, VeredictoEsperado = k.VeredictoEsperado
            }).ToList()
        };
        _db.CorridaControl.Add(c);
        await _db.SaveChangesAsync();
        return c;
    }

    public Task<CorridaControl?> CorridaAsync(int id) =>
        _db.CorridaControl.AsNoTracking().Include(c => c.Casos).FirstOrDefaultAsync(c => c.Id == id);

    public Task<List<CorridaControl>> CorridasAsync(int cuantas) =>
        _db.CorridaControl.AsNoTracking().OrderByDescending(c => c.Id).Take(cuantas).ToListAsync();

    /// <summary>El JSON del dictamen dentro de una respuesta del modelo (entre la primera llave y la última).</summary>
    public static string? JsonDe(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return null;
        var i = texto.IndexOf('{'); var j = texto.LastIndexOf('}');
        return i >= 0 && j > i ? texto.Substring(i, j - i + 1) : null;
    }

    // ── Utilidades ─────────────────────────────────────────────────────────

    /// <summary>Resolución, confianza y riesgo legal del JSON del dictamen (vacíos si no se puede leer).</summary>
    public static (string? Resolucion, string? Confianza, string? Riesgo) LeerRecomendacion(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (null, null, null);
        try
        {
            using var d = JsonDocument.Parse(json);
            if (!Prop(d.RootElement, "recomendacion", out var r)) return (null, null, null);
            string? S(JsonElement e, string n) => Prop(e, n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            string? riesgo = null;
            if (Prop(r, "riesgoLegal", out var rl)) riesgo = rl.ValueKind == JsonValueKind.String ? rl.GetString() : S(rl, "nivel");
            return (S(r, "resolucion"), S(r, "nivelConfianza"), riesgo);
        }
        catch (JsonException) { return (null, null, null); }
    }

    private static bool Prop(JsonElement e, string nombre, out JsonElement valor)
    {
        valor = default;
        if (e.ValueKind != JsonValueKind.Object) return false;
        foreach (var p in e.EnumerateObject())
            if (string.Equals(p.Name, nombre, StringComparison.OrdinalIgnoreCase)) { valor = p.Value; return true; }
        return false;
    }

    /// <summary>Huella corta del prompt y del modelo: dos dictámenes con la misma salieron del mismo prompt.</summary>
    public static string Huella(string? systemPrompt, string? modelo)
    {
        var h = SHA256.HashData(Encoding.UTF8.GetBytes((systemPrompt ?? string.Empty) + "|" + (modelo ?? string.Empty)));
        return Convert.ToHexString(h)[..16].ToLowerInvariant();
    }

    private static bool MismoJson(string? a, string? b) =>
        string.Equals((a ?? string.Empty).Trim(), (b ?? string.Empty).Trim(), StringComparison.Ordinal);

    private static string? Cortar(string? s, int n) => s == null ? null : s.Length <= n ? s : s[..n];
}
