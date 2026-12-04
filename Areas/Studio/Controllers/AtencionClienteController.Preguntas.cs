using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.Atencion;
using app_tramites.Services.Ai;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// «Pregúntale a Nexus»: el chat del ASESOR en la ficha. Pregunta en sus palabras («¿por qué no le pagaron el último reembolso?»,
// «¿ya puede operarse?») y la IA responde SOLO con lo que muestran los cajones de esta ficha (los mismos datos del resumen) y el
// ticket de Zendesk que se atiende, diciendo en qué cajón se verifica. No escribe ni envía nada fuera de Nexus. Cada pregunta queda
// en atencion.Pregunta con su atención: al volver a la ficha, la conversación sigue ahí.
// =============================================================================

public sealed record RespuestaChat(string Texto, string? Cajon, DateTime Fecha, bool EsPregunta);

public sealed partial class AtencionClienteController
{
    private const string PromptChat = """
        Eres el copiloto del ASESOR de servicio al cliente de Saludsa (medicina prepagada, Ecuador). El asesor está atendiendo a un
        cliente y te pregunta algo de él. Te doy los datos del cliente tal como están en los sistemas (los mismos que ve en su
        pantalla), el ticket de Zendesk que está atendiendo y lo que ya conversaron.

        Responde la ÚLTIMA pregunta del asesor. Devuelve SOLO un JSON, sin texto alrededor:
        {"respuesta":"...","cajon":"Reembolsos|Autorizaciones|QuejasLlamada|Citas|Pagos|Preexistencias|Ticket|"}

        Reglas:
        - Solo lo que está en los datos. No inventes montos, fechas, motivos, coberturas ni plazos. Si la respuesta no está en los
          datos, dilo claro («No lo veo en lo que muestra la ficha») y di dónde buscarlo.
        - Corto: 1 a 4 frases, o una lista de hasta 5 puntos con "- " si son varias cosas. Primero la respuesta, luego el porqué.
        - Montos como US$ 1.234,56 y fechas como dd/mm/aaaa, copiados de los datos. Números de sobre, autorización, reclamo y
          ticket, exactos.
        - Le hablas al asesor (tú), no al cliente. Si te pide qué decirle al cliente, dale la frase en usted, cálida, sin códigos
          internos ni nombres de sistemas.
        - No des opiniones médicas ni prometas coberturas: lo que cubre lo dice el contrato; si no está en los datos, que lo
          consulte en el cajón o con auditoría.
        - "cajon" es dónde el asesor lo verifica en la ficha ("Ticket" si sale del ticket de Zendesk); vacío si no aplica.
        - Si la pregunta no es sobre este cliente o su atención, responde en una frase que solo ayudas con esta atención.
        """;

    private static readonly HashSet<string> CajonesChat = new(StringComparer.OrdinalIgnoreCase)
        { "Reembolsos", "Autorizaciones", "QuejasLlamada", "Citas", "Pagos", "Preexistencias", "Ticket" };

    /// <summary>La conversación del chat de esta atención (para pintarla al abrir el panel).</summary>
    [HttpGet]
    public async Task<IActionResult> Preguntas(Guid caseCode)
    {
        var x = await ContextoAsync(caseCode, HttpContext.RequestAborted);
        if (x == null) return NotFound();
        var lista = await HttpContext.RequestServices.GetRequiredService<AtencionesService>()
            .ConversacionAsync(User.Identity?.Name, x.Cliente.Persona, HttpContext.RequestAborted);
        var turnos = new List<RespuestaChat>();
        foreach (var p in lista)
        {
            turnos.Add(new RespuestaChat(p.Texto, null, app_ocr_ai_models.Services.HoraEcuador.DeUtc(p.Fecha), true));
            if (!string.IsNullOrWhiteSpace(p.Respuesta)) turnos.Add(new RespuestaChat(p.Respuesta, p.Cajon, app_ocr_ai_models.Services.HoraEcuador.DeUtc(p.Fecha), false));
        }
        return PartialView("_ChatTurnos", turnos);
    }

    /// <summary>Una pregunta del asesor: responde con lo que muestran los cajones y el ticket que se atiende.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Preguntar(Guid caseCode, string? texto)
    {
        var ct = HttpContext.RequestAborted;
        texto = (texto ?? "").Trim();
        if (texto.Length == 0) return BadRequest("Escribe la pregunta.");
        if (texto.Length > 600) texto = texto[..600];
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        var acceso = Servicio<app_ocr_ai_models.Services.Seguridad.AccesoCasos>();
        if (acceso != null && !acceso.UsaIa(User)) return StatusCode(403, "Tu rol consulta sin usar la IA.");
        var reloj = Stopwatch.StartNew();
        var usuario = User.Identity?.Name ?? "";
        var atenciones = HttpContext.RequestServices.GetRequiredService<AtencionesService>();

        using var cts = Limite(ct, 90);
        // Los datos de la ficha: los mismos del resumen, armados una vez cada 10 minutos por persona y contrato.
        var claveDatos = $"atn:chat-datos:{x.Cliente.Persona}:{x.Contrato?.Numero}";
        if (!_cache.TryGetValue(claveDatos, out string? datos) || datos == null)
        {
            var sinLeer = new List<string>();
            try { datos = await DatosParaElResumenAsync(x, sinLeer, cts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(503, "Las fuentes de la ficha tardaron demasiado: vuelve a preguntar."); }
            _cache.Set(claveDatos, datos, TimeSpan.FromMinutes(10));
        }

        var sb = new StringBuilder(datos);
        // El ticket que se atiende: lo que pidió el cliente y lo que ya le respondieron (Zendesk).
        var at = await atenciones.AbiertaAsync(usuario, x.Cliente.Persona, cts.Token);
        if (at?.Ticket is long tk && Servicio<LlamadaZendeskService>() is { } zd)
        {
            try
            {
                var conv = await zd.ConversacionAsync(tk, cts.Token);
                if (conv != null) sb.AppendLine().Append(TicketParaElChat(conv));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "[Atención] Chat sin el ticket {Ticket}.", tk); }
        }
        // Lo que ya conversaron en esta atención (las últimas 6 preguntas).
        var antes = await atenciones.ConversacionAsync(usuario, x.Cliente.Persona, cts.Token);
        if (antes.Count > 0)
        {
            sb.AppendLine().AppendLine("## Lo que ya te preguntó el asesor en esta atención");
            foreach (var p in antes.TakeLast(6))
                sb.AppendLine($"- Asesor: {Recorte(p.Texto, 400)}").AppendLine($"  Tú: {Recorte(p.Respuesta, 700)}");
        }
        sb.AppendLine().AppendLine("## La pregunta del asesor (respóndela)").AppendLine(texto);

        var db = HttpContext.RequestServices.GetRequiredService<OCRDbContext>();
        var agente = await db.Agent.AsNoTracking().Include(a => a.AgentConfig).FirstOrDefaultAsync(a => a.Code == AgenteDelResumen && a.IsActive, cts.Token);
        if (agente?.AgentConfig == null) return StatusCode(503, "El agente de IA no está configurado en este ambiente.");

        string respuesta; string? cajon = null; int? tokEntrada = null, tokSalida = null;
        try
        {
            var servicio = HttpContext.RequestServices.GetRequiredService<AiCompletionServiceFactory>().Create(agente.AgentConfig);
            var r = await servicio.CompleteAsync(new AiCompletionRequest
            {
                Model = agente.ModelId, SystemPrompt = PromptChat, UserMessage = sb.ToString(), MaxTokens = 900, Temperature = agente.Temperature,
            }, cts.Token);
            tokEntrada = r.PromptTokens; tokSalida = r.CompletionTokens;
            (respuesta, cajon) = LeerRespuestaChat(r.Text);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "[Atención] La IA no respondió la pregunta del chat de la persona {Persona}.", x.Cliente.Persona);
            return StatusCode(502, "La IA no respondió: vuelve a preguntar en un momento.");
        }
        if (string.IsNullOrWhiteSpace(respuesta)) return StatusCode(502, "La IA respondió algo que no se pudo leer: vuelve a preguntar.");
        _log.LogInformation("[Atención] Chat de la persona {Persona}: {Entrada} tokens de entrada, {Salida} de salida, {Ms} ms.",
                            x.Cliente.Persona, tokEntrada, tokSalida, reloj.ElapsedMilliseconds);

        await atenciones.GuardarPreguntaAsync(new PreguntaAtencion
        {
            AtencionId = at?.Id, Usuario = usuario, Persona = x.Cliente.Persona, Contrato = x.Contrato?.Numero, Texto = texto,
            Respuesta = respuesta, Cajon = cajon, Modelo = agente.ModelId, TokensEntrada = tokEntrada, TokensSalida = tokSalida,
            DuracionMs = (int)reloj.ElapsedMilliseconds,
        }, ct);
        return PartialView("_ChatTurnos", new List<RespuestaChat> { new(respuesta, cajon, DateTime.Now, false) });
    }

    private static (string Texto, string? Cajon) LeerRespuestaChat(string? texto)
    {
        texto ??= "";
        var ini = texto.IndexOf('{');
        var fin = texto.LastIndexOf('}');
        if (ini >= 0 && fin > ini)
        {
            try
            {
                using var doc = JsonDocument.Parse(texto[ini..(fin + 1)]);
                var raiz = doc.RootElement;
                var r = raiz.TryGetProperty("respuesta", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                var c = raiz.TryGetProperty("cajon", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
                if (!string.IsNullOrWhiteSpace(r)) return (r.Trim(), c != null && CajonesChat.Contains(c.Trim()) ? c.Trim() : null);
            }
            catch (JsonException) { }
        }
        // Si no vino como JSON, el texto tal cual (sin las llaves sueltas).
        return (texto.Trim().Trim('{', '}').Trim(), null);
    }

    /// <summary>El ticket que se atiende, en texto para el chat: sus campos principales y la conversación (lo último primero, recortado).</summary>
    private static string TicketParaElChat(ConversacionTicket c)
    {
        var t = c.Ticket;
        var sb = new StringBuilder();
        sb.AppendLine($"## El ticket de Zendesk que se atiende: #{t.Id}");
        sb.AppendLine($"- {t.FormularioNombre}. Asunto: {t.Asunto}. Estado: {t.EstadoTexto}. Creado el {t.Creado.ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)}."
                      + (t.Asignado != null ? $" Lo tiene {t.Asignado}." : " Sin asignar."));
        foreach (var f in c.Campos.Where(f => f.Principal).Take(10)) sb.AppendLine($"- {f.Titulo}: {Recorte(f.Valor, 400)}");
        var largo = 0;
        foreach (var m in c.Comentarios.OrderByDescending(m => m.Fecha))
        {
            var linea = $"- {m.Fecha:dd/MM/yyyy HH:mm} · {(m.EsAgente ? "Agente" : "Cliente")} {m.Autor} · {(m.Publico ? "público" : "nota interna")}: {Recorte(m.Texto, 900)}";
            if ((largo += linea.Length) > 6000) { sb.AppendLine("- (hay comentarios más antiguos que no se incluyen)"); break; }
            sb.AppendLine(linea);
        }
        return sb.ToString();
    }

    private static string Recorte(string? t, int n)
    {
        var s = (t ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= n ? s : s[..n] + "…";
    }
}
