using Anthropic;
using Anthropic.Models.Messages;
using app_tramites.Models.ModelAi;
using app_tramites.Services.Ai.Tools;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace app_tramites.Services.Ai;

/// <summary>
/// Implementación de <see cref="IAiCompletionService"/> para Anthropic Claude
/// usando el SDK oficial <c>Anthropic</c> (NuGet, v10+).
/// </summary>
/// <remarks>
/// <para>
/// Resolución de la API key en orden de prioridad:
/// <list type="number">
///   <item><description>
///     <see cref="OPAIConfiguration.SecretRef"/> → Azure Key Vault
///     (si el vault está configurado en el ambiente). Pendiente integración B-serie;
///     por ahora se omite y se cae al siguiente.
///   </description></item>
///   <item><description>
///     Variable de entorno <c>ANTHROPIC_API_KEY</c> (estándar del SDK; el
///     <see cref="AnthropicClient"/> la resuelve automáticamente cuando ApiKey es vacío/null).
///   </description></item>
///   <item><description>
///     <see cref="OPAIConfiguration.ApiKey"/> — solo fallback para entornos de prueba
///     (db-nexus-test). NUNCA hardcodear; vendrá del appsettings de dev, nunca en código.
///   </description></item>
/// </list>
/// </para>
/// <para>
/// El campo <see cref="OPAIConfiguration.ApiKey"/> que llega de la BD en producción
/// debe estar vacío o apuntar a una referencia de Key Vault, no a un valor en claro.
/// </para>
/// </remarks>
public sealed class ClaudeCompletionService : IAiCompletionService
{
    private readonly OPAIConfiguration _config;
    private readonly ILogger<ClaudeCompletionService> _logger;

    // REQ-019: cachear el AnthropicClient para evitar socket-churn.
    // La clave de caché distingue el origen de la API key (env vs BD) para no mezclar credenciales.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, AnthropicClient>
        _clientCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Crea el servicio con la configuración del agente.
    /// </summary>
    /// <param name="config">Configuración del modelo (ApiKey / SecretRef).</param>
    /// <param name="logger">Logger para advertencias de schema de tools.</param>
    public ClaudeCompletionService(OPAIConfiguration config, ILogger<ClaudeCompletionService> logger)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<AiCompletionResult> CompleteAsync(
        AiCompletionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var client = BuildClient();

        var parameters = new MessageCreateParams
        {
            // claude-opus-4-8 — se pasa como string porque el enum del SDK v10.4.0
            // no incluye aún este identificador (Model.ClaudeOpus4_8 no existe en esa versión).
            Model     = ModelosClaude.Resolver(request.Model),   // el del agente; sin modelo, Opus
            MaxTokens = request.MaxTokens,
            System    = SystemCacheable(request.SystemPrompt),
            // TEMPERATURE NO SE MANDA. La API la rechaza con este modelo:
            //   "`temperature` is deprecated for this model." (BadRequest)
            // Se cablearon las cuatro columnas de dbo.Agent dandolas por buenas
            // porque el SDK las expone; el SDK las expone, pero claude-opus-4-8
            // no las acepta. Rompio TODAS las llamadas hasta que las ejecuciones
            // Failed -que existen desde el commit anterior- lo enseñaron.
            // Se deja request.Temperature sin usar a proposito: quitarla del DTO
            // es otro cambio y se usa en otros proveedores.
            Thinking    = PensamientoDe(request.ThinkingMode, request.MaxTokens),
            Messages  =
            [
                new() { Role = Role.User, Content = request.UserMessage }
            ]
        };

        var message = await client.Messages.Create(parameters, cancellationToken);

        // Extraer texto: TODOS los bloques de texto, concatenados.
        // BUG CORREGIDO: antes se tomaba solo el PRIMER bloque (FirstOrDefault), asi que
        // cuando el modelo respondia en varios bloques la respuesta llegaba TRUNCADA
        // (y un JSON quedaba incompleto o solo llegaba el preambulo). ContentBlock es un
        // union type del SDK: se usa TryPickText, igual que en CompleteWithToolsAsync.
        var sbTexto = new System.Text.StringBuilder();
        foreach (var block in message.Content)
        {
            if (block.TryPickText(out var tb) && !string.IsNullOrEmpty(tb.Text))
                sbTexto.Append(tb.Text);
        }
        var text = sbTexto.ToString();

        // Tokens estándar — InputTokens/OutputTokens son long en el SDK; cast explícito a int.
        int promptTokens     = (int)(message.Usage?.InputTokens  ?? 0L);
        int completionTokens = (int)(message.Usage?.OutputTokens ?? 0L);

        // Tokens adicionales de Claude (cache / thinking) — nullable para compatibilidad
        int? thinkingTokens      = null;
        int? cacheReadTokens     = null;
        int? cacheCreationTokens = null;

        // El SDK v10+ expone propiedades de caché en Usage cuando se activó prompt caching.
        // Se leen con reflexión defensiva: los tipos pueden ser long? o int? según la versión
        // del SDK; Convert.ToInt32 maneja ambos sin lanzar para valores nulos.
        if (message.Usage is { } usage)
        {
            var usageType = usage.GetType();

            var cacheReadProp = usageType.GetProperty("CacheReadInputTokens");
            if (cacheReadProp != null)
            {
                var val = cacheReadProp.GetValue(usage);
                if (val != null) cacheReadTokens = Convert.ToInt32(val);
            }

            var cacheCreationProp = usageType.GetProperty("CacheCreationInputTokens");
            if (cacheCreationProp != null)
            {
                var val = cacheCreationProp.GetValue(usage);
                if (val != null) cacheCreationTokens = Convert.ToInt32(val);
            }
        }

        return new AiCompletionResult
        {
            Text                = text.Trim(),
            PromptTokens        = promptTokens,
            CompletionTokens    = completionTokens,
            ThinkingTokens      = thinkingTokens,
            CacheReadTokens     = cacheReadTokens,
            CacheCreationTokens = cacheCreationTokens,
            Modelo              = ModelosClaude.Resolver(request.Model)
        };
    }

    // ── Streaming (REQ-019 T7) ────────────────────────────────────────────

    /// <inheritdoc />
    /// <remarks>
    /// Mapeo de chunks del SDK Anthropic v10.4.0:
    /// <list type="bullet">
    ///   <item>
    ///     <c>RawMessageStreamEvent.TryPickContentBlockDelta</c> devuelve un
    ///     <see cref="RawContentBlockDeltaEvent"/> cuyo campo <c>Delta</c>
    ///     (<see cref="RawContentBlockDelta"/>) admite <c>TryPickText</c>
    ///     (<see cref="TextDelta"/>) y <c>TryPickThinking</c> (<see cref="ThinkingDelta"/>).
    ///   </item>
    ///   <item>
    ///     <c>RawMessageStreamEvent.TryPickDelta</c> devuelve un
    ///     <see cref="RawMessageDeltaEvent"/> con <c>Usage</c>
    ///     (<see cref="MessageDeltaUsage"/>): contiene <c>OutputTokens</c> (long)
    ///     e <c>InputTokens</c> (long?).
    ///   </item>
    /// </list>
    /// El chunk <see cref="AiStreamChunkType.Done"/> se emite tras el <c>message_stop</c>
    /// o al agotar el <c>await foreach</c>, usando los últimos tokens capturados.
    /// </remarks>
    public async IAsyncEnumerable<AiStreamChunk> StreamAsync(
        AiCompletionRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var client = BuildClient();

        var parameters = new MessageCreateParams
        {
            Model     = ModelosClaude.Resolver(request.Model),   // el del agente; sin modelo, Opus
            MaxTokens = request.MaxTokens,
            System    = SystemCacheable(request.SystemPrompt),
            // TEMPERATURE NO SE MANDA. La API la rechaza con este modelo:
            //   "`temperature` is deprecated for this model." (BadRequest)
            // Se cablearon las cuatro columnas de dbo.Agent dandolas por buenas
            // porque el SDK las expone; el SDK las expone, pero claude-opus-4-8
            // no las acepta. Rompio TODAS las llamadas hasta que las ejecuciones
            // Failed -que existen desde el commit anterior- lo enseñaron.
            // Se deja request.Temperature sin usar a proposito: quitarla del DTO
            // es otro cambio y se usa en otros proveedores.
            Thinking    = PensamientoDe(request.ThinkingMode, request.MaxTokens),
            Messages  =
            [
                new() { Role = Role.User, Content = request.UserMessage }
            ]
        };

        // Acumuladores de tokens para el chunk Done
        long outputTokens = 0;
        long inputTokens  = 0;

        await foreach (var ev in client.Messages.CreateStreaming(parameters, ct).ConfigureAwait(false))
        {
            // ── content_block_delta: text o thinking ─────────────────────────
            if (ev.TryPickContentBlockDelta(out var blockDeltaEvent))
            {
                var delta = blockDeltaEvent.Delta;

                if (delta.TryPickText(out var textDelta) && !string.IsNullOrEmpty(textDelta.Text))
                {
                    yield return AiStreamChunk.TextChunk(textDelta.Text);
                }
                else if (delta.TryPickThinking(out var thinkingDelta) && !string.IsNullOrEmpty(thinkingDelta.Thinking))
                {
                    yield return AiStreamChunk.ThinkingChunk(thinkingDelta.Thinking);
                }
            }

            // ── message_delta: tokens de salida ──────────────────────────────
            else if (ev.TryPickDelta(out var msgDelta) && msgDelta.Usage is { } usage)
            {
                outputTokens = usage.OutputTokens;
                if (usage.InputTokens.HasValue)
                    inputTokens = usage.InputTokens.Value;
            }
        }

        yield return AiStreamChunk.DoneChunk(
            promptTokens:     (int)inputTokens,
            completionTokens: (int)outputTokens);
    }

    // ── Tool-use loop (REQ-019 T5) ────────────────────────────────────────

    /// <inheritdoc />
    /// <remarks>
    /// Tipos del SDK Anthropic v10.4.0 verificados por compilación:
    /// <list type="bullet">
    ///   <item><see cref="Tool"/> — definición de tool para <c>MessageCreateParams.Tools</c>.</item>
    ///   <item><see cref="ToolUnion"/> — union type; <c>Tool</c> convierte implícitamente.</item>
    ///   <item><see cref="ToolUseBlock"/> — bloque de respuesta con <c>ID</c>, <c>Name</c>, <c>Input</c>.</item>
    ///   <item><see cref="ToolResultBlockParam"/> — resultado enviado de vuelta, con <c>ToolUseID</c> y <c>Content</c>.</item>
    ///   <item><see cref="StopReason.ToolUse"/> — <c>Message.StopReason</c> cuando el modelo quiere invocar tools.</item>
    ///   <item><see cref="ContentBlockParam"/> — se construye implícitamente desde <see cref="ToolResultBlockParam"/>.</item>
    ///   <item><see cref="MessageParamContent"/> — acepta <c>List&lt;ContentBlockParam&gt;</c> implícitamente.</item>
    /// </list>
    /// </remarks>
    public async Task<AiCompletionResult> CompleteWithToolsAsync(
        AiCompletionRequest request,
        ToolsContext toolsContext,
        IToolExecutor toolExecutor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(toolsContext);
        ArgumentNullException.ThrowIfNull(toolExecutor);

        var client = BuildClient();

        // Mapear OPAITool → Tool del SDK Anthropic
        var sdkTools = MapToSdkTools(toolsContext.AvailableTools);

        // Construir el historial de mensajes (empieza con el user message). El mensaje del caso lleva
        // punto de cache: cada vuelta del bucle lo reenvia ENTERO, y sin la marca se cobraba a precio
        // completo en cada una (medido el 7-oct-2026: el 78% del costo de un dictamen).
        var messages = new List<MessageParam>
        {
            new() { Role = Role.User, Content = MensajeCacheable(request.UserMessage) }
        };
        // El ultimo tool_result lleva el punto de cache que avanza con el historial (ver BloquesDeResultados).
        int? idxResultadosConPunto = null;
        List<(string Id, string Contenido, bool Error)>? resultadosConPunto = null;

        // Acumuladores de tokens (se suman en cada vuelta del loop)
        int totalPromptTokens     = 0;
        int totalCompletionTokens = 0;
        // Y los de cache. Sin esto la columna se quedaba en cero por mucho que la
        // cache funcionara: el bucle de tool-use -que es justo donde la cache
        // sirve, porque el prompt de sistema y las tools se reenvian en cada
        // vuelta- no los sumaba. Habria sido imposible saber si el cambio hizo
        // algo.
        int totalCacheRead        = 0;
        int totalCacheCreation    = 0;
        string finalText          = string.Empty;

        // Tool-use loop: continúa hasta end_turn o max iteraciones de seguridad
        const int maxLoopIterations = 10;
        for (int iteration = 0; iteration < maxLoopIterations; iteration++)
        {
            var parameters = new MessageCreateParams
            {
                Model     = ModelosClaude.Resolver(request.Model),   // el del agente; sin modelo, Opus
                MaxTokens = request.MaxTokens,
                System    = SystemCacheable(request.SystemPrompt),
                // Sin Temperature: la rechaza el modelo (ver arriba).
                Thinking    = PensamientoDe(request.ThinkingMode, request.MaxTokens),
                // ToolChoice del agente: viajaba en ToolsContext desde siempre y
                // no llegaba a la peticion. "none" es el que de verdad importa.
                ToolChoice  = EleccionDeTool(toolsContext.ToolChoice),
                Messages  = messages,
                Tools     = sdkTools
            };

            var message = await client.Messages.Create(parameters, ct).ConfigureAwait(false);

            // Acumular tokens
            totalPromptTokens     += (int)(message.Usage?.InputTokens  ?? 0L);
            totalCompletionTokens += (int)(message.Usage?.OutputTokens ?? 0L);
            totalCacheRead        += (int)(message.Usage?.CacheReadInputTokens     ?? 0L);
            totalCacheCreation    += (int)(message.Usage?.CacheCreationInputTokens ?? 0L);
            // Lo gastado queda a la vista del llamador vuelta por vuelta: si despues se corta, igual se cobro.
            if (toolsContext.Consumo is { } consumo)
            {
                consumo.Vueltas++;
                consumo.PromptTokens        = totalPromptTokens;
                consumo.CompletionTokens    = totalCompletionTokens;
                consumo.CacheReadTokens     = totalCacheRead;
                consumo.CacheCreationTokens = totalCacheCreation;
                consumo.Modelo              = ModelosClaude.Resolver(request.Model);
            }

            // Extraer texto si hay bloques de texto en esta vuelta
            // Nota: ContentBlock es un union type; usar TryPickText() (no OfType<TextBlock>).
            foreach (var block in message.Content)
            {
                if (block.TryPickText(out var tb) && !string.IsNullOrEmpty(tb.Text))
                {
                    finalText = tb.Text;
                    break;
                }
            }

            // Si el modelo terminó (end_turn o sin tool_use), salir del loop
            // Value() es un método (no propiedad) en ApiEnum<string, StopReason>.
            if (!(message.StopReason.HasValue && message.StopReason.Value.Value() == StopReason.ToolUse))
                break;

            // Hay bloques tool_use: recopilar todos usando TryPick (patrón union type SDK)
            var toolUseBlocksFound = new List<ToolUseBlock>();
            var assistantContentBlocks = new List<ContentBlockParam>();
            foreach (var block in message.Content)
            {
                if (block.TryPickText(out var tb))
                    assistantContentBlocks.Add((TextBlockParam)new TextBlockParam { Text = tb.Text });
                else if (block.TryPickToolUse(out var tub))
                {
                    assistantContentBlocks.Add((ToolUseBlockParam)new ToolUseBlockParam
                    {
                        ID    = tub.ID,
                        Name  = tub.Name,
                        Input = tub.Input
                    });
                    toolUseBlocksFound.Add(tub);
                }
            }
            messages.Add(new MessageParam
            {
                Role    = Role.Assistant,
                Content = assistantContentBlocks
            });

            // Ejecutar cada tool_use y recopilar los tool_result
            var resultados = new List<(string Id, string Contenido, bool Error)>();
            foreach (var block in toolUseBlocksFound)
            {
                // Emitir evento SSE: tool_use (chip en el chat)
                if (toolsContext.StreamEventCallback != null)
                {
                    await toolsContext.StreamEventCallback(new ToolStreamEvent
                    {
                        EventType    = "tool_use",
                        ToolName     = block.Name,
                        InputSummary = BuildInputSummary(block.Input),
                        Parametros   = ConvertSdkInput(block.Input)
                    }).ConfigureAwait(false);
                }

                string toolResultJson;
                bool toolIsError;

                try
                {
                    // Convertir el Dictionary<string, JsonElement> del SDK a Dictionary<string, object?>
                    var toolInput = ConvertSdkInput(block.Input);
                    toolResultJson = await toolExecutor.ExecuteAsync(
                        block.Name,
                        toolsContext.AgentCode,
                        toolInput,
                        toolsContext.ExecutionId,
                        toolsContext.CaseIdentity,
                        ct).ConfigureAwait(false);
                    toolIsError = false;
                }
                catch (Exception ex)
                {
                    toolResultJson = JsonSerializer.Serialize(new { error = ex.Message });
                    toolIsError = true;
                }

                // Emitir evento SSE: tool_result (chip en el chat)
                if (toolsContext.StreamEventCallback != null)
                {
                    await toolsContext.StreamEventCallback(new ToolStreamEvent
                    {
                        EventType    = "tool_result",
                        ToolName     = block.Name,
                        ResultStatus = toolIsError ? "error" : "ok",
                        Respuesta    = toolResultJson
                    }).ConfigureAwait(false);
                }

                resultados.Add((block.ID, toolResultJson, toolIsError));
            }

            // Agregar los tool_result como mensaje user al historial. El punto de cache pasa a ESTE mensaje:
            // el de la vuelta anterior se rearma sin marca (la API admite cuatro y ya van tres fijos).
            if (idxResultadosConPunto is int previo && resultadosConPunto != null)
                messages[previo] = new MessageParam { Role = Role.User, Content = BloquesDeResultados(resultadosConPunto, conPunto: false) };
            messages.Add(new MessageParam
            {
                Role    = Role.User,
                Content = BloquesDeResultados(resultados, conPunto: true)
            });
            idxResultadosConPunto = messages.Count - 1;
            resultadosConPunto    = resultados;
        }

        return new AiCompletionResult
        {
            Text                = finalText.Trim(),
            PromptTokens        = totalPromptTokens,
            CompletionTokens    = totalCompletionTokens,
            CacheReadTokens     = totalCacheRead,
            CacheCreationTokens = totalCacheCreation,
            Modelo              = ModelosClaude.Resolver(request.Model)
        };
    }

    // ── Helpers de tool-use ───────────────────────────────────────────────

    /// <summary>
    /// Mapea las <see cref="OPAITool"/> del catálogo a los tipos del SDK Anthropic.
    /// </summary>
    private List<ToolUnion> MapToSdkTools(IReadOnlyList<OPAITool> tools)
    {
        var result = new List<ToolUnion>(tools.Count);
        for (var i = 0; i < tools.Count; i++)
        {
            var tool = tools[i];
            var inputSchema = BuildInputSchema(tool.InputSchema, tool.Name);
            // Un solo punto de corte de cache, en la ULTIMA tool: la marca cubre
            // todo lo que va antes, o sea las definiciones de las 22 tools
            // enteras. Marcarlas una por una gastaria puntos de corte -solo hay
            // cuatro- sin ganar nada.
            //
            // Por que importa aqui y no en otro sitio: esto es un bucle de
            // tool-use. Medido en dbo.Usage, AGENTE_CLAUDE gasta 80.381 tokens
            // de ENTRADA por llamada y 2,17 millones en 27 llamadas, con
            // CacheReadTokens = 0. Las definiciones de tools y el prompt de
            // sistema viajan enteros en CADA vuelta del bucle -medido: 5 tools
            // de media por paso, hasta 11, o sea entre 6 y 12 envios del mismo
            // texto- y son la parte que NUNCA cambia entre vueltas.
            var esUltima = i == tools.Count - 1;

            ToolUnion sdk = new Tool
            {
                Name         = tool.Name,
                Description  = tool.Description,
                InputSchema  = inputSchema,
                CacheControl = esUltima ? new CacheControlEphemeral() : null
            };

            result.Add(sdk);
        }
        return result;
    }

    /// <summary>
    /// El pensamiento extendido, si el agente lo pide.
    ///
    /// Estas columnas de dbo.Agent -ThinkingMode, Temperature, ToolChoice- se
    /// escribian y NADIE las leia aqui, que es donde se construye la peticion.
    /// Los tres agentes lentos estaban en "adaptive" y dbo.Usage marcaba
    /// ThinkingTokens = 0: el pensamiento no se estaba usando. Configuracion que
    /// aparenta funcionar y no hace nada es peor que no tenerla, porque quien la
    /// toca cree que ajusto algo.
    ///
    /// Se devuelve null salvo que se pida explicitamente, para que encender esto
    /// sea una decision con su medicion detras y no un efecto colateral: el
    /// pensamiento extendido multiplica latencia y coste, justo lo contrario de
    /// lo que se acaba de optimizar con la cache.
    ///
    /// El presupuesto sale de MaxTokens porque la API exige que sea MENOR: la
    /// mitad deja sitio de sobra para la respuesta.
    /// </summary>
    private static ThinkingConfigParam? PensamientoDe(string? modo, int maxTokens)
    {
        var m = (modo ?? string.Empty).Trim().ToLowerInvariant();
        if (m is not ("adaptive" or "enabled" or "on" or "extended")) return null;

        // Minimo de la API: 1024. Si no cabe, no se enciende.
        var presupuesto = Math.Max(1024, maxTokens / 2);
        if (presupuesto >= maxTokens) return null;

        return new ThinkingConfigEnabled { BudgetTokens = presupuesto };
    }

    /// <summary>
    /// Que puede hacer el modelo con las herramientas. "none" es util de verdad:
    /// hay pasos -el clasificador- que no deben llamar a ninguna.
    /// </summary>
    private static ToolChoice? EleccionDeTool(string? modo) =>
        (modo ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "none" => new ToolChoiceNone(),
            "any"  => new ToolChoiceAny(),
            "auto" => new ToolChoiceAuto(),
            _      => null      // sin configurar: el default del SDK
        };

    /// <summary>
    /// El prompt de sistema como bloque cacheable.
    ///
    /// Es el mismo texto en todas las vueltas del bucle y en todas las
    /// ejecuciones del mismo agente: el del auditor son ~12.300 caracteres que
    /// hoy se pagan completos cada vez. Se manda como un unico bloque de texto
    /// con punto de corte de cache en vez de como cadena suelta.
    ///
    /// Si viene vacio se devuelve null y el SDK omite el campo: un bloque de
    /// texto vacio es un error de la API.
    /// </summary>
    private static List<TextBlockParam>? SystemCacheable(string? systemPrompt)
    {
        if (string.IsNullOrWhiteSpace(systemPrompt)) return null;

        return new List<TextBlockParam>
        {
            new()
            {
                Text         = systemPrompt!,
                CacheControl = new CacheControlEphemeral()
            }
        };
    }

    /// <summary>
    /// El mensaje del caso como bloque cacheable (tercer punto de cache, despues de las tools y el sistema).
    ///
    /// En el bucle de tool-use el mensaje viaja entero en CADA vuelta: medido el 7-oct-2026, un dictamen da
    /// 4 vueltas de mediana y el mensaje (el OCR del sobre) pesa ~10.000 tokens de mediana y hasta ~320.000.
    /// Marcado, la primera vuelta lo escribe en cache (1,25x) y las siguientes lo leen (0,1x) en vez de
    /// pagarlo completo. El texto que se manda es EXACTAMENTE el mismo: solo cambia como se cobra.
    /// Vacio, va como cadena: un bloque de texto vacio es un error de la API.
    /// </summary>
    public static MessageParamContent MensajeCacheable(string? mensaje)
    {
        if (string.IsNullOrEmpty(mensaje)) return mensaje ?? string.Empty;
        return new List<ContentBlockParam>
        {
            (TextBlockParam)new TextBlockParam { Text = mensaje, CacheControl = new CacheControlEphemeral() }
        };
    }

    /// <summary>
    /// Los tool_result de una vuelta. Con <paramref name="conPunto"/>, el ULTIMO lleva el cuarto punto de cache:
    /// asi la vuelta siguiente lee de cache todo el historial hasta aqui (las respuestas de las tools se
    /// acumulan y tambien viajaban enteras en cada vuelta). Solo el ultimo mensaje lleva la marca: la API admite
    /// cuatro puntos y ya hay tres fijos (tools, sistema, mensaje del caso); al leer, la API busca hacia atras
    /// lo ya guardado por la vuelta anterior.
    /// </summary>
    public static List<ContentBlockParam> BloquesDeResultados(IReadOnlyList<(string Id, string Contenido, bool Error)> resultados, bool conPunto) =>
        resultados.Select((r, i) => (ContentBlockParam)new ToolResultBlockParam
        {
            ToolUseID    = r.Id,
            Content      = r.Contenido,
            IsError      = r.Error ? true : null,
            CacheControl = conPunto && i == resultados.Count - 1 ? new CacheControlEphemeral() : null
        }).ToList();

    /// <summary>
    /// Construye un <see cref="InputSchema"/> a partir del JSON Schema de la tool.
    /// Si el schema es inválido, degrada a schema vacío y emite una advertencia en el log.
    /// </summary>
    /// <param name="inputSchemaJson">JSON Schema de entrada de la tool.</param>
    /// <param name="toolName">Nombre de la tool, para identificarla en el log.</param>
    private InputSchema BuildInputSchema(string? inputSchemaJson, string? toolName)
    {
        if (string.IsNullOrWhiteSpace(inputSchemaJson))
        {
            return new InputSchema
            {
                Type = JsonSerializer.SerializeToElement("object"),
                Properties = new Dictionary<string, JsonElement>()
            };
        }

        try
        {
            using var doc = JsonDocument.Parse(inputSchemaJson);
            var root = doc.RootElement;

            var properties = new Dictionary<string, JsonElement>();
            if (root.TryGetProperty("properties", out var propsEl))
            {
                foreach (var prop in propsEl.EnumerateObject())
                    properties[prop.Name] = prop.Value.Clone();
            }

            var required = new List<string>();
            if (root.TryGetProperty("required", out var reqEl))
            {
                foreach (var item in reqEl.EnumerateArray())
                    required.Add(item.GetString() ?? string.Empty);
            }

            return new InputSchema
            {
                Type       = JsonSerializer.SerializeToElement("object"),
                Properties = properties,
                Required   = required
            };
        }
        catch (Exception ex)
        {
            // REQ-019: JSON Schema malformado — loguear advertencia y devolver schema vacío válido
            _logger.LogWarning(ex, "Tool '{ToolName}' tiene un InputSchema JSON inválido; se usará schema vacío.", toolName ?? "(desconocido)");
            return new InputSchema
            {
                Type       = JsonSerializer.SerializeToElement("object"),
                Properties = new Dictionary<string, JsonElement>()
            };
        }
    }

    /// <summary>
    /// Convierte el <c>Dictionary&lt;string, JsonElement&gt;</c> del SDK Anthropic
    /// a <c>IReadOnlyDictionary&lt;string, object?&gt;</c> esperado por el executor.
    /// </summary>
    private static IReadOnlyDictionary<string, object?> ConvertSdkInput(
        Dictionary<string, JsonElement> sdkInput)
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, element) in sdkInput)
        {
            result[key] = element.ValueKind switch
            {
                JsonValueKind.String  => element.GetString(),
                JsonValueKind.Number  => element.TryGetInt64(out var l) ? (object?)l : element.GetDouble(),
                JsonValueKind.True    => true,
                JsonValueKind.False   => false,
                JsonValueKind.Null    => null,
                _                    => element.GetRawText()
            };
        }
        return result;
    }

    /// <summary>
    /// Construye un resumen corto del input de una tool para mostrar en la UI (chip).
    /// Muestra las primeras 3 claves/valores, truncado a 120 caracteres.
    /// </summary>
    private static string BuildInputSummary(Dictionary<string, JsonElement> input)
    {
        var parts = input.Take(3)
            .Select(kvp =>
            {
                var val = kvp.Value.ValueKind == JsonValueKind.String
                    ? kvp.Value.GetString()
                    : kvp.Value.GetRawText();
                return $"{kvp.Key}={val}";
            });
        var summary = string.Join(", ", parts);
        return summary.Length > 120 ? summary[..117] + "..." : summary;
    }

    // ── Construcción del cliente ──────────────────────────────────────────

    private AnthropicClient BuildClient()
    {
        // 1. SecretRef → Key Vault (no implementado hasta T0a/B-serie)
        // 2. ANTHROPIC_API_KEY del entorno → el AnthropicClient lo resuelve solo si ApiKey vacío
        // 3. ApiKey de la BD (fallback dev/test únicamente)
        //
        // REQ-019 T23: BaseUrl configurable para apuntar a endpoints Anthropic-compatibles
        // (ej. Azure AI Foundry). Si OPAIConfiguration.EndpointUrl está poblado se usa como
        // BaseUrl del SDK; de lo contrario el cliente usa el default (https://api.anthropic.com).
        //
        // Clave de caché: combina el origen de la key Y el endpoint para no mezclar clientes
        // de distintos proveedores/endpoints.
        //
        // Propiedad verificada en SDK Anthropic v10.4.0: BaseUrl (tipo Uri).

        var endpointUrl = string.IsNullOrWhiteSpace(_config.EndpointUrl) ? null : _config.EndpointUrl.Trim();

        var envKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        var hasEnvKey = !string.IsNullOrWhiteSpace(envKey);
        var hasConfigKey = !string.IsNullOrWhiteSpace(_config.ApiKey)
                           && _config.ApiKey != "PLACEHOLDER";

        // Sufijo de endpoint para aislar entradas del caché por destino.
        // Se usa hash del endpointUrl para no exponer la URL en la clave.
        var endpointSuffix = endpointUrl is null
            ? string.Empty
            : "__ep__" + Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(endpointUrl)));

        if (hasEnvKey)
        {
            var cacheKey = "__env__" + endpointSuffix;
            return _clientCache.GetOrAdd(cacheKey, _ => BuildAnthropicClient(apiKey: null, endpointUrl));
        }

        if (hasConfigKey)
        {
            // La clave de caché es el hash SHA256 de la API key para no almacenarla en texto claro.
            var cacheKey = "bd__" + Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(_config.ApiKey!))) + endpointSuffix;
            return _clientCache.GetOrAdd(cacheKey, _ => BuildAnthropicClient(_config.ApiKey, endpointUrl));
        }

        // Sin ninguna key: dejar al SDK que intente desde entorno y falle en runtime
        // (AnthropicUnauthorizedException) con mensaje claro, no en startup.
        var fallbackKey = "__env__" + endpointSuffix;
        return _clientCache.GetOrAdd(fallbackKey, _ => BuildAnthropicClient(apiKey: null, endpointUrl));
    }

    /// <summary>
    /// Instancia un <see cref="AnthropicClient"/> con la API key y, opcionalmente, un
    /// BaseUrl alternativo (p. ej. Azure AI Foundry Anthropic-compatible).
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="AnthropicClient.APIKey"/> y <see cref="AnthropicClient.BaseUrl"/> son
    /// propiedades <c>init</c>-only en el SDK v10.4.0, por lo que se asignan exclusivamente
    /// en el inicializador de objeto. Las cuatro combinaciones (key×baseUrl) se cubren
    /// explícitamente para respetar esa restricción del compilador (CS8852).
    /// </para>
    /// <para>
    /// Si <paramref name="apiKey"/> es <see langword="null"/>, el SDK toma la key desde la
    /// variable de entorno <c>ANTHROPIC_API_KEY</c> automáticamente.
    /// </para>
    /// <para>
    /// Si <paramref name="baseUrl"/> es <see langword="null"/>, el SDK apunta al default
    /// <c>https://api.anthropic.com</c> y agrega <c>/v1/messages</c> internamente.
    /// Para Azure AI Foundry usar <c>https://&lt;recurso&gt;.services.ai.azure.com/anthropic</c>.
    /// </para>
    /// </remarks>
    /// <param name="apiKey">API key explícita, o <see langword="null"/> para resolución por entorno.</param>
    /// <param name="baseUrl">URL base Anthropic-compatible, o <see langword="null"/> para el default del SDK.</param>
    /// <summary>
    /// Cuánto se le da al modelo antes de cortar.
    ///
    /// El SDK no trae timeout propio, así que heredaba los 100 segundos por
    /// defecto de HttpClient. Y eso NO era un margen holgado: medido sobre los
    /// casos del portal, la clasificación de documentos tarda 68 s de media y
    /// llega a 101 s, con peticiones de 40.000 a 48.000 caracteres. Cinco
    /// ejecuciones murieron exactamente así:
    ///
    ///     The request was canceled due to the configured
    ///     HttpClient.Timeout of 100 seconds elapsing.
    ///
    /// Por eso "con cinco o seis documentos se muere": más documentos, petición
    /// más grande, y se cruza el muro. No era una caída aleatoria.
    ///
    /// Subirlo NO arregla la lentitud —eso se arregla mandando menos— pero
    /// convierte una caída en una espera, que es otra cosa.
    /// </summary>
    private static readonly TimeSpan TiempoDelModelo = TimeSpan.FromMinutes(5);

    private static AnthropicClient BuildAnthropicClient(string? apiKey, string? baseUrl)
    {
        var hasKey     = !string.IsNullOrWhiteSpace(apiKey);
        var hasBaseUrl = !string.IsNullOrWhiteSpace(baseUrl);

        // El Timeout del AnthropicClient (5 min) NO basta por si solo. Medido y
        // decompilado el SDK v10.4.0: el cliente acota la peticion con SU Timeout
        // -una CancellationTokenSource-, PERO por debajo hace
        // HttpClient.SendAsync sobre un HttpClient que, si no se le entrega uno,
        // trae el timeout POR DEFECTO de 100 s. Ese corta ANTES que la CTS de 5
        // min: el clasificador de un sobre de 71 paginas moria con "The request
        // was canceled due to the configured HttpClient.Timeout of 100 seconds".
        //
        // La solucion es darle un HttpClient SIN limite propio
        // (InfiniteTimeSpan) y dejar que gobierne el Timeout del cliente. El
        // HttpClient vive tanto como el AnthropicClient, que esta cacheado, asi
        // que no hay churn de sockets.
        //
        // APIKey, BaseUrl y Timeout son init-only en v10.4.0 (CS8852): van en el
        // inicializador. HttpClient tiene setter normal y tambien va ahi.
        static HttpClient SinCorte() => new() { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        return (hasKey, hasBaseUrl) switch
        {
            (true,  true)  => new AnthropicClient
                              { APIKey = apiKey!, BaseUrl = new Uri(baseUrl!), Timeout = TiempoDelModelo, HttpClient = SinCorte() },
            (true,  false) => new AnthropicClient { APIKey = apiKey!, Timeout = TiempoDelModelo, HttpClient = SinCorte() },
            (false, true)  => new AnthropicClient { BaseUrl = new Uri(baseUrl!), Timeout = TiempoDelModelo, HttpClient = SinCorte() },
            (false, false) => new AnthropicClient { Timeout = TiempoDelModelo, HttpClient = SinCorte() }
        };
    }
}
