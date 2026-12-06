using System.Data;
using System.Text.Json;
using System.Text.RegularExpressions;
using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.Documents;
using app_tramites.Services.Ai;
using app_tramites.Services.Zendesk;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.TipoReembolso;

// =============================================================================
// Clasificador de tipo de reembolso: lee el sobre, su ticket y su OCR, corre el embudo (reglas → OCR → IA) y guarda la evaluación.
//   · El sobre sale de bdd_MessageBroker.dbo.Sobre (SOLO LECTURA, NOLOCK): monto, categorías que marcó el cliente,
//     diagnósticos, marcas, producto (InformacionCliente) y el número de ticket de Zendesk.
//   · El ticket se LEE (GET) para saber qué tipo le puso el agente; Nexus no escribe en Zendesk.
//   · El OCR es el del caso en Nexus (DataFile.Text) si el sobre está cargado; si no, el que leyó el propio
//     clasificador (TipoReembolsoDocumento), que se lee UNA vez de M-Files con Document Intelligence.
//   · Lo que no deciden las reglas ni las fechas del OCR va a la IA (IaTipoReembolso), si se pidió.
//   · ¿Ya se evaluó? Hay una evaluación vigente con la misma huella (mismos datos de entrada, misma versión de
//     reglas y de motor): se devuelve esa y no se vuelve a evaluar. Si algo cambió, se guarda una versión nueva y la
//     anterior queda como historia.
// =============================================================================

public sealed class OpcionesEvaluacion
{
    /// <summary>Si las reglas no deciden y el sobre no tiene texto, leer sus documentos (M-Files + Document Intelligence).</summary>
    public bool LeerOcr { get; init; }
    /// <summary>Si tampoco deciden las fechas del OCR, preguntarle a la IA.</summary>
    public bool UsarIa { get; init; }
    /// <summary>El lote ya trae el tipo del ticket (de la vista o del CSV): no se vuelve a pedir a Zendesk.</summary>
    public bool ZendeskConocido { get; init; }
    public string? CategoriaZendesk { get; init; }
    public bool Forzar { get; init; }
}

/// <summary>La evaluación y lo que costó: para contar en la corrida qué hizo.</summary>
public sealed class ResultadoEvaluacion
{
    public TipoReembolsoEvaluacion? Evaluacion { get; set; }
    /// <summary>Ya estaba evaluado con los mismos datos: se devolvió la vigente.</summary>
    public bool SinCambio { get; set; }
    public int OcrLeidos { get; set; }
    public bool IaLlamada { get; set; }
    public int IaTokensEntrada { get; set; }
    public int IaTokensSalida { get; set; }
}

public sealed class TipoReembolsoService
{
    private readonly ApplicationDbContext _db;
    private readonly OCRDbContext _ocr;
    private readonly IConfiguration _config;
    private readonly ParametrosZendesk _zendesk;
    private readonly IHttpClientFactory _http;
    private readonly IMemoryCache _cache;
    private readonly ILogger<TipoReembolsoService> _log;
    private readonly IServiceScopeFactory _scopes;
    private readonly AiCompletionServiceFactory _ia;
    private readonly EnviosZendeskTipo _envios;

    private const string ClaveConfig = "tipo-reembolso:config";
    private static readonly TimeSpan VidaConfig = TimeSpan.FromMinutes(5);
    public static readonly string[] Origenes = { "AL_ABRIR", "RECALIFICAR", "LOTE", "AUTOMATICO" };

    // Códigos de CategoriaReembolso del broker (mismo mapa que modelo2.CATM).
    private static readonly Dictionary<string, string> CategoriaBroker = new()
    {
        ["1"] = "CON_MED", ["2"] = "MED", ["3"] = "LAB_CLI", ["4"] = "TER", ["5"] = "PRO", ["6"] = "ATE_HOS", ["7"] = "LAB_IMA", ["11"] = "BEN_ADI",
    };
    private static readonly Regex RxDx = new(@"\b([A-Z]\d{2})\d?\b", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public TipoReembolsoService(ApplicationDbContext db, OCRDbContext ocr, IConfiguration config, ParametrosZendesk zendesk,
                                IHttpClientFactory http, IMemoryCache cache, ILogger<TipoReembolsoService> log,
                                IServiceScopeFactory scopes, AiCompletionServiceFactory ia, EnviosZendeskTipo envios)
    {
        _db = db; _ocr = ocr; _config = config; _zendesk = zendesk; _http = http; _cache = cache; _log = log; _scopes = scopes; _ia = ia;
        _envios = envios;
    }

    // ------------------------------------------------------------------ evaluar

    /// <summary>Evalúa con lo que ya hay (reglas + OCR del caso o el ya leído), sin leer OCR nuevo ni llamar a la IA.</summary>
    public async Task<TipoReembolsoEvaluacion?> EvaluarAsync(string numeroSobre, Guid? caseCode, string origen, string usuario,
                                                            bool forzar = false, CancellationToken ct = default)
        => (await EvaluarConDetalleAsync(numeroSobre, caseCode, origen, usuario, new OpcionesEvaluacion { Forzar = forzar }, ct)).Evaluacion;

    /// <summary>
    /// El embudo completo:
    ///   1. Reglas con los datos del sobre (pasos 0, 1, 1b, 2) y, si ya hay texto, las fechas del OCR (paso 3).
    ///   2. Si no decide y el sobre no tiene texto: lee sus documentos UNA vez (M-Files + Document Intelligence), los
    ///      guarda en TipoReembolsoDocumento y vuelve a correr el motor.
    ///   3. Si sigue sin decidir: la IA (paso 4), que decide solo si llega a la confianza mínima.
    /// ¿Ya evaluado? Vigente con la misma huella que ya pasó por las etapas que ahora se piden: no se recalcula nada.
    /// </summary>
    public async Task<ResultadoEvaluacion> EvaluarConDetalleAsync(string numeroSobre, Guid? caseCode, string origen, string usuario,
                                                                 OpcionesEvaluacion op, CancellationToken ct = default)
    {
        var res = new ResultadoEvaluacion();
        numeroSobre = (numeroSobre ?? "").Trim().ToUpperInvariant();
        if (numeroSobre.Length == 0) return res;
        if (!Origenes.Contains(origen)) throw new ArgumentException("Origen no válido.", nameof(origen));

        var leido = await LeerSobreAsync(numeroSobre, ct);
        if (leido is null) return res;
        var (datos, ticket) = leido.Value;
        var vigente = await VigenteAsync(numeroSobre, ct);
        caseCode ??= vigente?.CaseCode;
        datos.Documentos = await DocumentosAsync(numeroSobre, caseCode, ct);

        var cfg = await ConfiguracionAsync(ct);
        var huella = MotorTipoReembolso.Huella(datos, cfg.VersionReglas);
        if (!op.Forzar && vigente != null && vigente.Huella == huella
            && (vigente.Categoria != null || ((!op.LeerOcr || vigente.Etapas.Contains('O')) && (!op.UsarIa || vigente.Etapas.Contains('I')))))
        {
            res.Evaluacion = vigente; res.SinCambio = true;
            return res;
        }

        bool HayTexto() => datos.Documentos.Any(d => !string.IsNullOrWhiteSpace(d.Texto));
        var etapas = "R" + (HayTexto() ? "O" : "");
        var motor = MotorTipoReembolso.Evaluar(datos, cfg);

        // 2 · OCR: solo si no decidió, no hay texto (leerlo otra vez no cambia nada) y algún tipo decide con documentos.
        var algunoConDocumentos = cfg.Tipos.Values.Any(t => t.Documentos);
        var algunoConIa = cfg.Tipos.Values.Any(t => t.Ia);
        if (motor.Categoria is null && op.LeerOcr && algunoConDocumentos && !HayTexto() && !datos.Documentos.Any())
        {
            res.OcrLeidos = await LeerDocumentosAsync(numeroSobre, usuario, ct);
            datos.Documentos = await DocumentosAsync(numeroSobre, caseCode, ct);
            motor = MotorTipoReembolso.Evaluar(datos, cfg);
            huella = MotorTipoReembolso.Huella(datos, cfg.VersionReglas);
        }
        if (op.LeerOcr && algunoConDocumentos && !etapas.Contains('O')) etapas += "O";

        // 3 · IA
        string? iaModelo = null; int? iaPromptVersion = null;
        if (motor.Categoria is null && op.UsarIa && algunoConIa)
        {
            etapas += "I";
            if (!HayTexto())
                motor.Explicacion += " No se le preguntó a la IA: no hay texto que leer.";
            else
            {
                var ll = await PreguntarIaAsync(datos, motor, cfg, ct);
                var (ev, modelo, tin, tout) = (ll.Ev, ll.Modelo, ll.TokIn, ll.TokOut);
                res.IaLlamada = modelo != null; res.IaTokensEntrada = tin; res.IaTokensSalida = tout; iaModelo = modelo;
                iaPromptVersion = ll.PromptVersion;
                motor.Evidencia.Ia = ev;
                if (ev.Error == null)
                {
                    var tipoIa = cfg.Tipo(ev.Categoria);
                    motor.Evidencia.Votos.Add(new VotoRegla(ReglaFija.Ia, ev.Categoria ?? IaTipoReembolso.Ninguna, ev.Confianza, ev.Decidio,
                        ev.Decidio ? null : tipoIa is null ? "no dice un tipo" : $"tiene {ev.Confianza:P0} y el mínimo del tipo es {tipoIa.ConfianzaMinima:P0}",
                        "4 IA", ev.Razon ?? ""));
                }
                if (ev.Decidio)
                {
                    motor.Categoria = ev.Categoria; motor.Paso = "4 IA"; motor.Confianza = ev.Confianza; motor.Regla = ReglaFija.Ia;
                    motor.Explicacion = $"{ev.Razon} (IA, confianza {ev.Confianza:P0}).";
                }
                else if (ev.Error != null) motor.Explicacion += $" La IA no respondió: {ev.Error}";
                else if (ev.Categoria is { } sug && sug != IaTipoReembolso.Ninguna)
                    motor.Explicacion += $" La IA sugiere {cfg.NombreCategoria.GetValueOrDefault(sug, sug)} con {ev.Confianza:P0} de confianza: no alcanza para decidir.";
                else motor.Explicacion += " La IA tampoco puede decidir con lo que hay.";
            }
        }

        MotorTipoReembolso.Sugerir(motor, cfg);
        var zd = op.ZendeskConocido ? op.CategoriaZendesk : ticket is long tk ? await CategoriaZendeskAsync(tk, ct) : null;
        var nueva = new TipoReembolsoEvaluacion
        {
            NumeroSobre = numeroSobre, CaseCode = caseCode, TicketZendesk = ticket,
            Numero = (await _db.Set<TipoReembolsoEvaluacion>().Where(e => e.NumeroSobre == numeroSobre).MaxAsync(e => (int?)e.Numero, ct) ?? 0) + 1,
            Vigente = true, Categoria = motor.Categoria, Paso = motor.Paso, Explicacion = Cortar(motor.Explicacion, 600),
            EvidenciaJson = MotorTipoReembolso.EvidenciaJson(motor.Evidencia), Huella = huella,
            VersionReglas = cfg.VersionReglas, VersionMotor = MotorTipoReembolso.VersionMotor, Origen = origen,
            CategoriaZendesk = zd, EvaluadoPor = usuario, FechaHora = DateTime.UtcNow,
            Etapas = etapas, DocumentosOcr = datos.Documentos.Count(d => !string.IsNullOrWhiteSpace(d.Texto)),
            IaModelo = Cortar(iaModelo, 80), IaConfianza = motor.Evidencia.Ia?.Confianza,
            IaTokensEntrada = res.IaLlamada ? res.IaTokensEntrada : null, IaTokensSalida = res.IaLlamada ? res.IaTokensSalida : null,
            IaPromptVersion = res.IaLlamada ? iaPromptVersion : null,
            Confianza = motor.Confianza, Regla = Cortar(motor.Regla, 60), Sugerencia = motor.Sugerencia,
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
            res.Evaluacion = nueva;
            // Lo que Nexus decide solo va a Zendesk solo si ZD_ESCRIBIR_NEXUS está prendido (y la escritura también).
            if (nueva.Categoria != null && nueva.Categoria != nueva.CategoriaZendesk)
                await _envios.EncolarAsync(numeroSobre, nueva.TicketZendesk, nueva.Categoria, EnviosZendeskTipo.OrigenNexus, nueva.Id, null, usuario, ct);
        }
        catch (DbUpdateException ex)
        {
            // Dos procesos evaluaron el mismo sobre a la vez: gana el que guardó primero.
            await tx.RollbackAsync(ct);
            _db.ChangeTracker.Clear();
            _log.LogInformation(ex, "Evaluación concurrente del sobre {Sobre}; se usa la que ya quedó vigente.", numeroSobre);
            res.Evaluacion = await VigenteAsync(numeroSobre, ct);
        }
        return res;
    }

    /// <summary>
    /// Texto del sobre: el de su caso en Auditoría si está cargado; si no, lo que ya leyó el clasificador (incluida la
    /// constancia de «sin documentos», para no volver a buscar en M-Files en cada corrida).
    /// </summary>
    private async Task<List<(string Nombre, string Texto)>> DocumentosAsync(string numeroSobre, Guid? caseCode, CancellationToken ct)
    {
        if (caseCode is Guid cc)
        {
            var delCaso = await _ocr.DataFile.AsNoTracking().Where(d => d.CaseCode == cc)
                                .Select(d => new { d.Id, d.OriginalName, d.Text }).ToListAsync(ct);
            if (delCaso.Count > 0) return delCaso.Select(d => ($"{d.Id} · {d.OriginalName}", d.Text ?? "")).ToList();
        }
        return (await _db.Set<TipoReembolsoDocumento>().AsNoTracking().Where(d => d.NumeroSobre == numeroSobre)
                         .Select(d => new { d.Nombre, d.Texto }).ToListAsync(ct))
               .Select(d => (d.Nombre, d.Texto ?? "")).ToList();
    }

    /// <summary>Lee los documentos del sobre de M-Files con Document Intelligence y los guarda. Devuelve cuántos trajeron texto.</summary>
    private async Task<int> LeerDocumentosAsync(string numeroSobre, string usuario, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var armonix = scope.ServiceProvider.GetRequiredService<ArmonixDocumentProvider>();
        LecturaSobreResult lectura;
        try { lectura = await armonix.LeerDocumentosSobreAsync(numeroSobre, _scopes, null, null, 4, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "No se pudieron leer los documentos del sobre {Sobre} para clasificarlo.", numeroSobre);
            return 0;
        }
        var ahora = DateTime.UtcNow; var n = 0;
        var nombres = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in lectura.Leidos)
        {
            var nombre = Cortar(d.Nombre, 300)!;
            if (!nombres.Add(nombre)) nombre = Cortar($"{d.Orden} · {d.Nombre}", 300)!;
            _db.Add(new TipoReembolsoDocumento
            {
                NumeroSobre = numeroSobre, Nombre = nombre, Url = Cortar(d.Url, 1000), Texto = d.Texto,
                Error = Cortar(d.Error, 400), LeidoPor = usuario, FechaHora = ahora,
            });
            if (!string.IsNullOrWhiteSpace(d.Texto)) n++;
        }
        if (lectura.Leidos.Count == 0)
            _db.Add(new TipoReembolsoDocumento
            {
                NumeroSobre = numeroSobre, Nombre = "(sin documentos en M-Files)",
                Error = Cortar(string.Join(" ", lectura.Advertencias), 400), LeidoPor = usuario, FechaHora = ahora,
            });
        try { await _db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) { _db.ChangeTracker.Clear(); _log.LogInformation(ex, "Los documentos del sobre {Sobre} ya los guardó otro proceso.", numeroSobre); }
        return n;
    }

    /// <summary>Lo que se le mandó a la IA y lo que contestó (para el simulador).</summary>
    public sealed record LlamadaIa(EvidenciaIa Ev, string? Modelo, int TokIn, int TokOut, string Sistema, string Mensaje, string? Respuesta, int? PromptVersion);

    /// <summary>
    /// Paso 4. Nunca lanza: un fallo queda en Ev.Error. Con <paramref name="prompt"/> y <paramref name="tipos"/> se prueba un
    /// borrador (simulador); sin ellos va el prompt del agente y los tipos que deciden con IA.
    /// </summary>
    private async Task<LlamadaIa> PreguntarIaAsync(DatosSobreTipo datos, ResultadoTipo motor, ConfiguracionTipoReembolso cfg, CancellationToken ct,
                                                   string? prompt = null, List<ConfiguracionTipoReembolso.TipoEmbudo>? tipos = null, bool llamar = true)
    {
        var permitidos = tipos ?? cfg.Tipos.Values.Where(t => t.Ia).ToList();
        string sistema = "", mensaje = ""; int? version = null;
        try
        {
            var agente = await _ocr.Agent.AsNoTracking().Where(a => a.Code == IaTipoReembolso.AgenteCode && a.IsActive)
                                   .Select(a => new { a.ConfigCode, a.ModelId, a.MaxTokens, a.SystemPrompt }).FirstOrDefaultAsync(ct);
            var texto = prompt ?? agente?.SystemPrompt;
            sistema = IaTipoReembolso.Prompt(texto, permitidos);
            mensaje = IaTipoReembolso.ArmarMensaje(datos, motor, cfg, cfg.IaMaxCaracteres, permitidos);
            version = await VersionDeTextoAsync(string.IsNullOrWhiteSpace(texto) ? IaTipoReembolso.PromptPorDefecto : texto!, ct);
            if (!llamar) return new LlamadaIa(new EvidenciaIa(), null, 0, 0, sistema, mensaje, null, version);
            var opai = await _ocr.OPAIConfiguration.AsNoTracking()
                                 .FirstOrDefaultAsync(c => c.IsActive && (agente == null ? c.Provider == "Anthropic" : c.Code == agente.ConfigCode), ct);
            if (opai == null) return new LlamadaIa(new EvidenciaIa { Error = "no hay configuración de IA activa" }, null, 0, 0, sistema, mensaje, null, version);
            // Sin fila propia se usa el modelo más barato del catálogo (Sonnet), no Opus: es una pregunta corta.
            var modelo = agente?.ModelId
                         ?? ModelosClaude.Catalogo(_config).FirstOrDefault(m => m.Id.Contains("sonnet", StringComparison.OrdinalIgnoreCase))?.Id;
            // Solo los tipos que deciden con IA, cada uno con cómo se le explica.
            var r = await _ia.Create(opai).CompleteAsync(new AiCompletionRequest
            {
                Model = modelo,
                SystemPrompt = sistema,
                UserMessage = mensaje,
                MaxTokens = Math.Clamp(agente?.MaxTokens ?? 800, 300, 2000),
                Temperature = 0,
            }, ct);
            var ev = IaTipoReembolso.Interpretar(r.Text, permitidos) ?? new EvidenciaIa { Error = "la respuesta no trae el JSON pedido" };
            if (ev.Error == null)
            {
                IaTipoReembolso.VerificarCitas(ev, datos);
                // HH solo con diagnóstico de la lista; si no, es hospital del día.
                if (ev.Categoria == MotorTipoReembolso.HH && !datos.Diagnosticos.Any(cfg.DxHH.Contains)) ev.Categoria = MotorTipoReembolso.HospitalDia;
                var tipo = permitidos.FirstOrDefault(t => t.Codigo == ev.Categoria);
                ev.Decidio = tipo != null && ev.Confianza >= tipo.ConfianzaMinima;
            }
            return new LlamadaIa(ev, r.Modelo ?? modelo ?? "?", r.PromptTokens, r.CompletionTokens, sistema, mensaje, r.Text, version);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "La IA no pudo clasificar el sobre {Sobre}.", datos.NumeroSobre);
            return new LlamadaIa(new EvidenciaIa { Error = Cortar(ex.Message, 200) }, null, 0, 0, sistema, mensaje, null, version);
        }
    }

    // ------------------------------------------------------------------ prompt de la IA: versiones y simulador

    /// <summary>Número de la versión guardada cuyo texto es este (null si es un texto que no se guardó como versión).</summary>
    private async Task<int?> VersionDeTextoAsync(string texto, CancellationToken ct)
    {
        var t = Normal(texto);
        var vigente = await _db.Set<TipoReembolsoPrompt>().AsNoTracking().Where(x => x.Vigente).Select(x => new { x.Version, x.Texto }).FirstOrDefaultAsync(ct);
        if (vigente != null && Normal(vigente.Texto) == t) return vigente.Version;
        var todas = await _db.Set<TipoReembolsoPrompt>().AsNoTracking().OrderByDescending(x => x.Version).Select(x => new { x.Version, x.Texto }).Take(50).ToListAsync(ct);
        return todas.FirstOrDefault(x => Normal(x.Texto) == t)?.Version;
    }

    /// <summary>Saltos de línea y espacios al final no cuentan como cambio.</summary>
    public static string Normal(string? t) => string.Join("\n", (t ?? "").Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd())).Trim();

    public sealed record EstadoPrompt(TipoReembolsoPrompt Vigente, List<TipoReembolsoPrompt> Versiones, string? DelAgente, DateTime? AgenteModificado,
                                      bool AgenteExiste)
    {
        /// <summary>El prompt del agente se cambió fuera del simulador (Mantenedores › Agentes).</summary>
        public bool CambiadoFuera => AgenteExiste && Normal(DelAgente ?? IaTipoReembolso.PromptPorDefecto) != Normal(Vigente.Texto);
    }

    /// <summary>Versiones del prompt. La primera vez crea la versión 1 con lo que tenga el agente (o el prompt de respaldo).</summary>
    public async Task<EstadoPrompt> PromptAsync(string usuario, CancellationToken ct = default)
    {
        var agente = await _ocr.Agent.AsNoTracking().Where(a => a.Code == IaTipoReembolso.AgenteCode)
                               .Select(a => new { a.SystemPrompt, a.ModifiedDate }).FirstOrDefaultAsync(ct);
        if (!await _db.Set<TipoReembolsoPrompt>().AnyAsync(ct))
        {
            _db.Add(new TipoReembolsoPrompt
            {
                Version = 1, Texto = string.IsNullOrWhiteSpace(agente?.SystemPrompt) ? IaTipoReembolso.PromptPorDefecto : agente!.SystemPrompt!,
                Nota = string.IsNullOrWhiteSpace(agente?.SystemPrompt) ? "El prompt de respaldo de Nexus (el agente no tenía prompt en esta base)."
                       : "El prompt que tenía el agente al empezar el control de versiones.", Vigente = true, Usuario = usuario, FechaHora = DateTime.UtcNow,
            });
            try { await _db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { _db.ChangeTracker.Clear(); }   // otro la creó al mismo tiempo
        }
        var versiones = await _db.Set<TipoReembolsoPrompt>().AsNoTracking().OrderByDescending(x => x.Version).ToListAsync(ct);
        var vigente = versiones.FirstOrDefault(x => x.Vigente) ?? versiones[0];
        return new EstadoPrompt(vigente, versiones, agente?.SystemPrompt, agente?.ModifiedDate, agente != null);
    }

    /// <summary>
    /// Guarda el texto como versión nueva y vigente, y lo copia al agente (es lo que usa la corrida). Exige {TIPOS}: la lista de
    /// tipos sale de la configuración de cada tipo, no del prompt.
    /// </summary>
    public async Task<TipoReembolsoPrompt> GuardarPromptAsync(string texto, string? nota, string usuario, CancellationToken ct = default)
    {
        texto = (texto ?? "").Replace("\r\n", "\n").Trim();
        if (texto.Length < 50) throw new ArgumentException("El prompt está casi vacío.");
        if (!texto.Contains("{TIPOS}", StringComparison.Ordinal))
            throw new ArgumentException("Falta {TIPOS}: ahí Nexus pone los tipos que deciden con IA, cada uno con su explicación.");
        var estado = await PromptAsync(usuario, ct);
        if (Normal(texto) == Normal(estado.Vigente.Texto) && !estado.CambiadoFuera)
            throw new ArgumentException($"No hay cambios frente a la versión {estado.Vigente.Version}.");
        var agente = await _ocr.Agent.FirstOrDefaultAsync(a => a.Code == IaTipoReembolso.AgenteCode, ct)
                     ?? throw new ArgumentException("No existe el agente «Tipo de reembolso» (AGENTE_TIPO_REEMBOLSO) en Mantenedores › Agentes de esta base: créalo primero, que es lo que usan las corridas.");
        var nueva = new TipoReembolsoPrompt
        {
            Version = estado.Versiones.Max(x => x.Version) + 1, Texto = texto, Nota = Cortar(string.IsNullOrWhiteSpace(nota) ? null : nota.Trim(), 400),
            Vigente = true, Usuario = usuario, FechaHora = DateTime.UtcNow,
        };
        await using (var tx = await _db.Database.BeginTransactionAsync(ct))
        {
            await _db.Set<TipoReembolsoPrompt>().Where(x => x.Vigente).ExecuteUpdateAsync(u => u.SetProperty(x => x.Vigente, false), ct);
            _db.Add(nueva);
            _db.Add(new TipoReembolsoCambio
            {
                Tabla = "TipoReembolsoPrompt", Clave = $"Prompt de la IA v{nueva.Version}",
                Antes = estado.CambiadoFuera ? $"v{estado.Vigente.Version} (el agente tenía un texto cambiado fuera del simulador)" : $"v{estado.Vigente.Version}",
                Despues = $"v{nueva.Version}" + (nueva.Nota != null ? $": {nueva.Nota}" : ""), Usuario = usuario, FechaHora = nueva.FechaHora,
            });
            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        agente.SystemPrompt = texto; agente.VersionNumber = nueva.Version; agente.ModifiedDate = DateTime.UtcNow;
        await _ocr.SaveChangesAsync(ct);
        return nueva;
    }

    public sealed class Simulacion
    {
        public string NumeroSobre { get; set; } = "";
        public bool Encontrado { get; set; }
        public DatosSobreTipo? Datos { get; set; }
        public ResultadoTipo? Motor { get; set; }
        public int DocumentosConTexto { get; set; }
        public List<ConfiguracionTipoReembolso.TipoEmbudo> Tipos { get; set; } = new();
        public LlamadaIa? Llamada { get; set; }
        public bool Llamo { get; set; }
    }

    /// <summary>
    /// Simulador: arma lo que se le mandaría a la IA con un borrador de prompt y unos tipos, y si se pide, pregunta.
    /// No guarda nada: ni evaluación, ni documentos (no lee OCR nuevo: usa lo ya leído), ni escribe en Zendesk.
    /// </summary>
    public async Task<Simulacion> SimularIaAsync(string numeroSobre, string prompt, IReadOnlyCollection<string> tipos, bool llamar, CancellationToken ct = default)
    {
        var sim = new Simulacion { NumeroSobre = (numeroSobre ?? "").Trim().ToUpperInvariant() };
        var leido = sim.NumeroSobre.Length == 0 ? null : await LeerSobreAsync(sim.NumeroSobre, ct);
        if (leido is null) return sim;
        sim.Encontrado = true;
        var (datos, _) = leido.Value;
        var vigente = await VigenteAsync(sim.NumeroSobre, ct);
        datos.Documentos = await DocumentosAsync(sim.NumeroSobre, vigente?.CaseCode, ct);
        var cfg = await ConfiguracionAsync(ct);
        sim.Datos = datos;
        sim.Motor = MotorTipoReembolso.Evaluar(datos, cfg);
        sim.DocumentosConTexto = datos.Documentos.Count(d => !string.IsNullOrWhiteSpace(d.Texto));
        // Los tipos elegidos, como si decidieran con IA (con su confianza mínima y su explicación).
        sim.Tipos = cfg.Tipos.Values.Where(t => tipos.Contains(t.Codigo)).Select(t => t with { Ia = true }).ToList();
        sim.Llamo = llamar && sim.DocumentosConTexto > 0 && sim.Tipos.Count > 0;
        sim.Llamada = await PreguntarIaAsync(datos, sim.Motor, cfg, ct, prompt, sim.Tipos, sim.Llamo);
        return sim;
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
        // Lo que dijo Nexus: el tipo que decidió o, si lo dejó para revisión, su sugerencia. Aceptarlo es confirmar; cambiarlo
        // es corregir y pide el motivo.
        var dijo = ev.Categoria ?? ev.Sugerencia;
        if (categoria != dijo && string.IsNullOrWhiteSpace(motivo))
            throw new ArgumentException("Para corregir a Nexus hay que decir por qué.", nameof(motivo));
        var r = new TipoReembolsoRevision
        {
            EvaluacionId = ev.Id, NumeroSobre = ev.NumeroSobre, Categoria = categoria, CategoriaMotor = dijo,
            CategoriaZendesk = ev.CategoriaZendesk, Motivo = Cortar(motivo?.Trim(), 600), Usuario = usuario,
            Nombre = Cortar(nombre, 200), FechaHora = DateTime.UtcNow,
        };
        _db.Add(r);
        await _db.SaveChangesAsync(ct);
        // Zendesk: si la escritura está prendida y el tipo no es el que ya tiene el ticket, queda anotado para enviarse.
        if (categoria != ev.CategoriaZendesk)
            await _envios.EncolarAsync(ev.NumeroSobre, ev.TicketZendesk, categoria, EnviosZendeskTipo.OrigenRevision, ev.Id, r.Id, usuario, ct);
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
        var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().Where(x => x.Activa).OrderBy(x => x.Orden).ToListAsync(ct);
        HashSet<string> Lista(string n) => listas.Where(x => x.Lista == n).Select(x => x.Valor.Trim().ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);

        c = new ConfiguracionTipoReembolso
        {
            VersionReglas = Entero(p, "VERSION_REGLAS", 1),
            MontoAteHos = Decimal(p, "MONTO_ATE_HOS", 500m), MontoZona = Decimal(p, "MONTO_ZONA", 3000m),
            MontoAlto = Decimal(p, "MONTO_ALTO", 10000m), PrecisionMinima = Decimal(p, "PRECISION_MINIMA", 0.80m),
            FechasMaxDias = Entero(p, "FECHAS_MAX_DIAS", 30),
            ConfianzaMinima = Decimal(p, "IA_CONFIANZA_MINIMA", 0.75m), IaMaxCaracteres = Entero(p, "IA_MAX_CARACTERES", 30000),
            DxHH = Lista("DX_HH"), DxParto = Lista("DX_PARTO"), DxCancerPrefijos = Lista("DX_CANCER").ToList(),
            ProductosOnco = new HashSet<string>(Lista("PRODUCTO_ONCO"), StringComparer.OrdinalIgnoreCase),
            NombreCategoria = cats.ToDictionary(x => x.Codigo, x => x.Nombre, StringComparer.Ordinal),
        };
        foreach (var t in cats)
            c.Tipos[t.Codigo] = new ConfiguracionTipoReembolso.TipoEmbudo(t.Codigo, t.Nombre, t.DecideConDocumentos, t.DecideConIa,
                t.IaConfianzaMinima ?? c.ConfianzaMinima, t.PrecisionMinima ?? c.PrecisionMinima, t.DefinicionIa ?? t.Descripcion);
        // % de cada regla fija, puesto después de medirla (CONF_AMB_MONTO = 0.92). Sin parámetro = sin medir.
        foreach (var (k, v) in p)
            if (k.StartsWith(ReglaFija.Prefijo, StringComparison.Ordinal)
                && decimal.TryParse(v.Replace(',', '.'), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var conf))
                c.ConfianzaRegla[k[ReglaFija.Prefijo.Length..]] = Math.Clamp(conf, 0m, 1m);
        c.Votos = listas.Where(x => x.Categoria != null && c.Tipos.ContainsKey(x.Categoria)
                                    && (x.Lista is "DX" or "PRODUCTO" || (x.Lista == "FRASE" && x.Decide)))
                        .Select(x => new ConfiguracionTipoReembolso.VotoLista(x.Id, x.Lista, x.Valor.Trim().ToUpperInvariant(),
                                     x.Etiqueta ?? x.Valor, x.Categoria!))
                        .Select(v => v.Lista == "FRASE" ? v with { Valor = v.Valor.ToLowerInvariant() } : v)
                        .ToList();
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
