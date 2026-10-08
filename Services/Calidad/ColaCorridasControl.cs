using System.Diagnostics;
using System.Threading.Channels;
using app_ocr_ai_models.Data;
using app_tramites.Models.ModelAi;
using app_tramites.Services.Ai;
using app_tramites.Services.Ai.Tools;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.Calidad;

/// <summary>
/// Corre las pruebas sobre los casos de control, de a una y en segundo plano: cada caso es una
/// llamada completa al modelo con herramientas (~1,5 min), así que una prueba de 20 casos no
/// puede vivir dentro de un pedido de la pantalla.
///
/// A cada caso se le da la ENTRADA EXACTA que recibió el modelo cuando generó el dictamen
/// revisado (StepExecution.RequestContent) y el prompt vigente o el candidato. Así lo que cambia
/// entre la prueba y el original es el prompt o el modelo, no el expediente. Las herramientas sí
/// consultan la base de hoy: si una factura se pagó después, el veredicto puede cambiar con razón.
/// </summary>
public sealed class ColaCorridasControl : BackgroundService
{
    public const string AgenteAuditor = "AGENTE_AUDITOR_CASOS";
    /// <summary>Marca de las ejecuciones de prueba: no son dictámenes de un caso y no cuentan como tales.</summary>
    public const string MarcaEjecucion = "[control ";

    private readonly Channel<int> _cola = Channel.CreateUnbounded<int>();
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ColaCorridasControl> _log;

    public ColaCorridasControl(IServiceScopeFactory scopes, ILogger<ColaCorridasControl> log)
    {
        _scopes = scopes; _log = log;
    }

    public void Encolar(int corridaId) => _cola.Writer.TryWrite(corridaId);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        // Lo que quedó a medias por un reinicio de la aplicación no se va a terminar solo.
        try
        {
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var colgadas = await db.CorridaControl
                .Where(c => c.Estado == EstadosCorrida.EnCola || c.Estado == EstadosCorrida.Corriendo).ToListAsync(stop);
            foreach (var c in colgadas) { c.Estado = EstadosCorrida.Interrumpida; c.Terminada = DateTime.UtcNow; }
            if (colgadas.Count > 0) await db.SaveChangesAsync(stop);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[Control] No se pudieron cerrar las corridas interrumpidas (¿falta el script Req046w?).");
        }

        await foreach (var id in _cola.Reader.ReadAllAsync(stop))
        {
            try { await CorrerAsync(id, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                _log.LogError(ex, "[Control] La corrida {Id} se cortó.", id);
                try
                {
                    using var scope = _scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                    var c = await db.CorridaControl.FirstOrDefaultAsync(x => x.Id == id, CancellationToken.None);
                    if (c != null) { c.Estado = EstadosCorrida.Interrumpida; c.Terminada = DateTime.UtcNow; await db.SaveChangesAsync(CancellationToken.None); }
                }
                catch { /* ya quedó en el log */ }
            }
        }
    }

    private async Task CorrerAsync(int corridaId, CancellationToken stop)
    {
        using var scope = _scopes.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var ocr = sp.GetRequiredService<OCRDbContext>();
        var factory = sp.GetRequiredService<AiCompletionServiceFactory>();
        var tools = sp.GetService<IToolExecutor>();

        var corrida = await db.CorridaControl.Include(c => c.Casos).FirstOrDefaultAsync(c => c.Id == corridaId, stop);
        if (corrida == null || corrida.Estado != EstadosCorrida.EnCola) return;

        var agent = await ocr.Agent.AsNoTracking()
            .Include(a => a.AgentConfig)
            .Include(a => a.OPAIModelTool).ThenInclude(mt => mt.ToolCodeNavigation)
            .FirstOrDefaultAsync(a => a.Code == AgenteAuditor && a.IsActive, stop);
        corrida.Estado = EstadosCorrida.Corriendo;
        await db.SaveChangesAsync(stop);

        if (agent?.AgentConfig == null)
        {
            foreach (var c in corrida.Casos) c.Error = $"El agente {AgenteAuditor} no está configurado.";
            corrida.Estado = EstadosCorrida.Terminada; corrida.Terminada = DateTime.UtcNow;
            await db.SaveChangesAsync(stop);
            return;
        }

        var systemPrompt = corrida.PromptCandidato ?? OcrPromptHelper.ResolveSystemPrompt(agent);
        var enabled = agent.OPAIModelTool.Where(mt => mt.IsEnabled && mt.ToolCodeNavigation?.IsActive == true)
            .Select(mt => mt.ToolCodeNavigation!).ToList();
        var conTools = enabled.Count > 0 && tools != null
                       && string.Equals(agent.AgentConfig.Provider, "Anthropic", StringComparison.OrdinalIgnoreCase);
        var svc = factory.Create(agent.AgentConfig);

        foreach (var fila in corrida.Casos.OrderBy(c => c.Id))
        {
            stop.ThrowIfCancellationRequested();
            var reloj = Stopwatch.StartNew();
            try
            {
                var control = await db.CasoControl.AsNoTracking().FirstOrDefaultAsync(k => k.Id == fila.CasoControlId, stop);
                var version = control == null ? null
                    : await db.DictamenVersion.AsNoTracking().FirstOrDefaultAsync(v => v.Id == control.VersionId, stop);
                if (version == null) { fila.Error = "Ya no existe la versión del dictamen de este caso de control."; continue; }

                var origen = version.ExecutionId ?? await ocr.StepExecution.AsNoTracking()
                    .Where(s => s.CaseCode == version.CaseCode && s.ModelCode == AgenteAuditor && s.Status == "Completed"
                                && s.StartDate <= version.FechaHora && s.ResponseContent != null
                                && s.ResponseContent.Contains("\"resolucion\"")
                                && (s.RequestContent == null || !s.RequestContent.StartsWith(MarcaEjecucion)))
                    .OrderByDescending(s => s.StartDate).Select(s => (long?)s.ExecutionId).FirstOrDefaultAsync(stop);
                var entrada = origen == null ? null : await ocr.StepExecution.AsNoTracking()
                    .Where(s => s.ExecutionId == origen).Select(s => s.RequestContent).FirstOrDefaultAsync(stop);
                if (string.IsNullOrWhiteSpace(entrada) || entrada.StartsWith("["))
                { fila.Error = "No quedó guardada la entrada con que se generó ese dictamen: no se puede repetir igual."; continue; }

                var notas = await ocr.Note.AsNoTracking().Where(n => n.CaseCode == version.CaseCode).ToListAsync(stop);
                var exec = new StepExecution
                {
                    CaseCode = version.CaseCode, StepOrder = 0, ModelCode = agent.Code,
                    RequestContent = $"{MarcaEjecucion}{corrida.Id}] repite la ejecución {origen}",
                    Status = "Running", StartDate = DateTime.UtcNow, EndpointUrl = agent.AgentConfig.EndpointUrl
                };
                ocr.StepExecution.Add(exec);
                await ocr.SaveChangesAsync(stop);
                fila.ExecutionId = exec.ExecutionId;

                var pedido = new AiCompletionRequest
                {
                    Model = corrida.ModeloCandidato ?? agent.ModelId,
                    SystemPrompt = systemPrompt, UserMessage = entrada,
                    MaxTokens = agent.MaxTokens ?? 16000, Temperature = agent.Temperature, ThinkingMode = agent.ThinkingMode
                };
                AiCompletionResult res;
                var consumo = new ConsumoParcial();
                try
                {
                    res = conTools
                        ? await svc.CompleteWithToolsAsync(pedido, new ToolsContext
                          {
                              AvailableTools = enabled, AgentCode = agent.Code, ExecutionId = exec.ExecutionId,
                              CaseIdentity = OcrPromptHelper.ExtractCedulaFromCaseContext(notas), ToolChoice = agent.ToolChoice,
                              Consumo = consumo
                          }, tools!, stop)
                        : await svc.CompleteAsync(pedido, stop);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
                {
                    exec.Status = "Failed"; exec.EndDate = DateTime.UtcNow; exec.ResponseContent = "ERROR: " + Cortar(ex.Message, 2000);
                    await ocr.SaveChangesAsync(CancellationToken.None);
                    // Lo que alcanzó a gastar antes de fallar también se cobró.
                    if (consumo.HayAlgo)
                        await app_ocr_ai_models.Areas.Studio.Controllers.UsoDelModelo.ApuntarAsync(ocr, exec.ExecutionId, consumo.ComoResultado());
                    fila.Error = Cortar("El modelo no respondió: " + ex.Message, 1000);
                    continue;
                }
                exec.ResponseContent = res.Text;
                exec.Status = "Completed"; exec.EndDate = DateTime.UtcNow;
                await ocr.SaveChangesAsync(stop);
                await app_ocr_ai_models.Areas.Studio.Controllers.UsoDelModelo.ApuntarAsync(ocr, exec.ExecutionId, res);

                var json = CalidadDictamenService.JsonDe(res.Text);
                var (obtenido, _, _) = CalidadDictamenService.LeerRecomendacion(json);
                fila.Json = json ?? Cortar(res.Text, 20000);
                fila.VeredictoObtenido = Cortar(CatalogoRevision.Canonico(obtenido) ?? obtenido, 80);
                fila.Coincide = CatalogoRevision.MismoVeredicto(obtenido, fila.VeredictoEsperado);
                if (obtenido == null) fila.Error = "La respuesta no traía un veredicto legible.";
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stop.IsCancellationRequested)
            {
                _log.LogWarning(ex, "[Control] Falló el caso {Caso} de la corrida {Id}.", fila.CaseCode, corridaId);
                fila.Error = Cortar(ex.Message, 1000);
            }
            finally
            {
                fila.Segundos = (int)reloj.Elapsed.TotalSeconds;
                corrida.Hechos = corrida.Casos.Count(c => c.Segundos != null);
                corrida.Coinciden = corrida.Casos.Count(c => c.Coincide);
                await db.SaveChangesAsync(CancellationToken.None);
            }
        }

        corrida.Estado = EstadosCorrida.Terminada;
        corrida.Terminada = DateTime.UtcNow;
        await db.SaveChangesAsync(CancellationToken.None);
    }

    private static string? Cortar(string? s, int n) => s == null ? null : s.Length <= n ? s : s[..n];
}
