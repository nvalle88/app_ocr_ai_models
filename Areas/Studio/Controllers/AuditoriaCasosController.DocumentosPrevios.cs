using Microsoft.Extensions.Caching.Memory;
using app_ocr_ai_models.Services.Sobres;
using app_tramites.Models.ModelAi;
using app_tramites.Services.Ai;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// Los soportes que el paciente envió en sus sobres de los últimos 12 meses, por todas sus fichas de la misma cédula
// (DocumentosPreviosService): el chip y el cajón del caso, agrupados por diagnóstico; cada soporte en el visor (desde M-Files, sin
// las facturas); «Buscar en reembolsos anteriores» el documento que falta; y el aviso para el dictamen y el chat, para que no
// pidan devolver un documento que el cliente ya mandó.
// =============================================================================
public sealed partial class AuditoriaCasosController
{
    /// <summary>Las fichas de Armonix del paciente: la del caso y las de su misma cédula (sus sobres pueden estar en cualquiera).</summary>
    private async Task<IReadOnlyCollection<int>> FichasDelPacienteAsync(int persona, CancellationToken ct)
    {
        if (_recorrido == null) return new[] { persona };
        try { var f = await _recorrido.FichasDeLaMismaCedulaAsync(persona, ct); f.Add(persona); return f; }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Sin las otras fichas de la persona {Persona}: solo la del caso.", persona);
            return new[] { persona };
        }
    }

    /// <summary>Los sobres anteriores del paciente del caso con soportes. Null si no hay paciente o el broker no responde.</summary>
    private async Task<DocumentosPrevios?> LeerDocumentosPreviosAsync(ProcessCase caso, CancellationToken ct, bool forzar = false)
    {
        if (_documentosPrevios == null || LeerFicha(caso) is not { PacienteNumero: int persona, PacientePorIdentificar: not true }) return null;
        HistorialPaciente? historial = null;
        try { historial = await LeerHistorialAsync(caso, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        { _logger.LogWarning(ex, "Sin historial para los documentos anteriores de {CaseCode}.", caso.CaseCode); }
        return await _documentosPrevios.DelPacienteAsync(await FichasDelPacienteAsync(persona, ct),
                                                         OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre"), historial, ct, forzar);
    }

    // GET /Studio/AuditoriaCasos/DocumentosPrevios?caseCode=&forzar= — el chip y el cajón, en segundo plano al abrir el caso.
    // 204 si no hay sobres con soportes en 90 días (no se dice nada); 503 si el broker no responde (la pantalla ofrece «Reintentar»).
    [HttpGet]
    public async Task<IActionResult> DocumentosPrevios(Guid caseCode, bool forzar = false)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_documentosPrevios == null) return NoContent();
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return NotFound();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(40));
        DocumentosPrevios? d;
        // Si Armonix o el broker no responden a tiempo (un corte de la VPN): 503, y la pantalla ofrece «Reintentar».
        try { d = await LeerDocumentosPreviosAsync(caso, cts.Token, forzar); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(503); }
        if (d == null) return LeerFicha(caso)?.PacienteNumero is int ? StatusCode(503) : NoContent();
        if (d.Sobres.Count == 0) return NoContent();
        // Cada soporte se llama como en M-Files. Con su propio límite: si M-Files tarda, el cajón sale igual, con el sobre y el número.
        using (var nombres = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
        {
            nombres.CancelAfter(TimeSpan.FromSeconds(12));
            try { await _documentosPrevios.PonerNombresAsync(d, nombres.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            { _logger.LogWarning("M-Files tardó más de 12 s en dar los nombres de los soportes de {CaseCode}.", caseCode); }
        }
        ViewData["caseCode"] = caseCode;
        var busquedas = DocumentosPreviosService.LeerGuardadas(caso.Notes.FirstOrDefault(n => n.Title == DocumentosPreviosService.NotaBusquedas)?.Detail);
        ViewData["busquedas"] = busquedas;
        ViewData["yaEnElCaso"] = await NombresDocumentosDelCasoAsync(caseCode, cts.Token);
        ViewData["tickets"] = await _vinculo.TicketsDeSobresAsync(d.Sobres.Select(x => x.NumeroSobre)
            .Concat(busquedas.SelectMany(g => g.Pedidos).SelectMany(p => p.Hallazgos).Select(h => h.Sobre)).Distinct().ToList(), cts.Token);
        return PartialView("_DocumentosPrevios", d);
    }

    // GET /Studio/AuditoriaCasos/SoportePrevio?caseCode=&sobre=&n= — un soporte de un sobre anterior, para el visor del caso. Solo
    // si el sobre es del paciente de este caso y en esa posición hay un soporte (las facturas no se sirven).
    [HttpGet]
    public async Task<IActionResult> SoportePrevio(Guid caseCode, string sobre, int n)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_documentosPrevios == null) return NotFound();
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null || LeerFicha(caso)?.PacienteNumero is not int persona) return NotFound();
        (byte[] Bytes, string Nombre)? r;
        try { r = await _documentosPrevios.AbrirSoporteAsync(await FichasDelPacienteAsync(persona, ct), sobre, n, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // M-Files (o su autorización) falló: se dice, sin la página de error. El visor y la miniatura lo muestran.
            _logger.LogWarning(ex, "M-Files no devolvió el soporte {N} del sobre {Sobre}.", n, sobre);
            return StatusCode(502, "M-Files no respondió: vuelve a intentar.");
        }
        if (r == null) return NotFound("El documento no es de un sobre de este paciente o ya no está en M-Files.");
        return ServirArchivo(r.Value.Bytes, r.Value.Nombre);
    }

    /// <summary>Lo que pide «Buscar en reembolsos anteriores»: el caso y los documentos que faltan (uno o varios).</summary>
    public sealed class BuscarSoportePrevioRequest
    {
        public Guid CaseCode { get; set; }
        public List<string>? Pedidos { get; set; }
        /// <summary>Con IA (el auditor la pidió sobre un resultado por palabras); si no, por palabras, sin costo.</summary>
        public bool ConIa { get; set; }
    }

    /// <summary>Lo que pide «Agregar al caso»: el soporte de un sobre anterior.</summary>
    public sealed class AgregarSoportePrevioRequest
    {
        public Guid CaseCode { get; set; }
        public string? Sobre { get; set; }
        public int N { get; set; }
    }

    /// <summary>El modelo de la búsqueda: Sonnet (leer y comparar textos cortos no necesita Opus; cuesta 40 % menos).</summary>
    private const string ModeloBusquedaSoporte = "claude-sonnet-4-6-gt";

    // POST /Studio/AuditoriaCasos/BuscarSoportePrevio — «Buscar en reembolsos anteriores»: uno o varios documentos que faltan (los
    // «Falta: …» del dictamen marcados, los atajos o lo que escribió el auditor) entre los soportes de los sobres anteriores. Solo
    // cuando el auditor pulsa «Buscar». Cada documento se lee una vez (PDF con texto gratis; escaneado o foto con el OCR de la app) y
    // queda guardado; la IA (Sonnet) decide cuál cumple cada pedido y por qué. Si la IA no responde, van las reglas sobre el texto.
    // 204 si no hay sobres; 503 si no se pudieron leer.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> BuscarSoportePrevio([FromBody] BuscarSoportePrevioRequest req)
    {
        if (req == null || req.CaseCode == Guid.Empty) return BadRequest();
        { var a = await AccesoAsync(req.CaseCode); if (!a.puede) return SinAcceso(a.dueno); }
        var pedidos = (req.Pedidos ?? new()).Select(p => (p ?? "").Trim()).Where(p => p.Length > 0)
                                            .Select(p => p.Length > 300 ? p[..300] : p).Distinct().Take(8).ToList();
        if (_documentosPrevios == null || pedidos.Count == 0) return NoContent();
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes)
                                        .FirstOrDefaultAsync(c => c.CaseCode == req.CaseCode, ct);
        if (caso == null) return NotFound();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(110));
        try
        {
            var d = await LeerDocumentosPreviosAsync(caso, cts.Token);
            if (d == null) return StatusCode(503);
            if (d.Sobres.Count == 0) return NoContent();
            var lectura = await _documentosPrevios.LeerAsync(d, cts.Token);
            await _documentosPrevios.PonerNombresAsync(d, cts.Token);
            var b = !req.ConIa || lectura.Candidatos.Count == 0 ? DocumentosPreviosService.PorReglas(lectura, pedidos)
                  : await BuscarConIaAsync(caso, lectura, pedidos, string.Join(", ", d.DxDelCaso.Take(4).Select(d.NombreDx)), cts.Token);
            ViewData["guardada"] = await GuardarBusquedaAsync(req.CaseCode, b);
            ViewData["caseCode"] = req.CaseCode;
            ViewData["tickets"] = await _vinculo.TicketsDeSobresAsync(b.Pedidos.SelectMany(x => x.Hallazgos).Select(h => h.Sobre.NumeroSobre).Distinct().ToList(), cts.Token);
            ViewData["yaEnElCaso"] = await NombresDocumentosDelCasoAsync(req.CaseCode, cts.Token);
            return PartialView("_DocumentosPreviosBusqueda", b);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return StatusCode(504, "La búsqueda tardó demasiado: vuelve a intentar (lo ya leído queda guardado)."); }
    }

    /// <summary>Los nombres de los documentos del caso (sin su texto, que pesa): para decir «Ya está en el caso».</summary>
    private async Task<HashSet<string>> NombresDocumentosDelCasoAsync(Guid caseCode, CancellationToken ct) =>
        (await _db.DataFile.AsNoTracking().Where(f => f.CaseCode == caseCode).Select(f => f.OriginalName).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Guarda la búsqueda en el caso (nota «BusquedasSoportesPrevios», la más nueva primero): aunque el auditor la limpie de la
    /// pantalla, queda y se ve en «Búsquedas guardadas». False si no se pudo (la app local no escribe en la base).
    /// </summary>
    private async Task<bool> GuardarBusquedaAsync(Guid caseCode, BusquedaPrevia b)
    {
        try
        {
            var g = DocumentosPreviosService.ParaGuardar(b, User?.Identity?.Name ?? "", DateTime.UtcNow);
            var nota = await _db.Note.FirstOrDefaultAsync(n => n.CaseCode == caseCode && n.Title == DocumentosPreviosService.NotaBusquedas);
            if (nota != null) nota.Detail = DocumentosPreviosService.AgregarGuardada(nota.Detail, g);
            else _db.Note.Add(new Note
            {
                CaseCode = caseCode, Title = DocumentosPreviosService.NotaBusquedas, CreatedAt = DateTime.UtcNow,
                CreatedBy = $"documentos-anteriores|{User?.Identity?.Name}", Detail = DocumentosPreviosService.AgregarGuardada(null, g),
            });
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "No se pudo guardar la búsqueda de soportes de {CaseCode}.", caseCode);
            SoltarCambios();
            return false;
        }
    }

    /// <summary>
    /// La IA decide qué documento anterior cumple cada pedido: Sonnet, con la configuración del agente auditor y sus propias
    /// instrucciones, sobre los 20 documentos que más se acercan por reglas. Se apunta como una ejecución del caso
    /// («[buscar-soporte] …») para que su costo se cuente. Si falla, el resultado sale de las reglas y se dice.
    /// </summary>
    private async Task<BusquedaPrevia> BuscarConIaAsync(ProcessCase caso, LecturaPrevia lectura, List<string> pedidos, string diagnosticosDelCaso, CancellationToken ct)
    {
        var agent = await _db.Agent.AsNoTracking().Include(a => a.AgentConfig).FirstOrDefaultAsync(a => a.Code == AgenteAuditorCasos && a.IsActive, ct);
        if (agent?.AgentConfig == null) return DocumentosPreviosService.PorReglas(lectura, pedidos, "La IA no está configurada: el resultado sale de las palabras de cada documento.");
        var candidatos = DocumentosPreviosService.ParaIa(lectura, pedidos);
        var aiRequest = new AiCompletionRequest
        {
            Model = ModeloBusquedaSoporte,
            SystemPrompt = DocumentosPreviosService.InstruccionIa,
            UserMessage = DocumentosPreviosService.MensajeIa(pedidos, candidatos, diagnosticosDelCaso),
            MaxTokens = 2000,
            Temperature = 0,
        };
        var claveIa = "docprev-ia:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(aiRequest.SystemPrompt + "\n" + aiRequest.UserMessage)));
        if (Cache.TryGetValue(claveIa, out string? guardada) && guardada != null)
            return DocumentosPreviosService.ConIa(lectura, pedidos, candidatos, guardada)
                   ?? DocumentosPreviosService.PorReglas(lectura, pedidos, "La respuesta de la IA no se pudo leer: el resultado sale de las palabras de cada documento.");
        StepExecution? exec = null;
        try
        {
            exec = new StepExecution
            {
                CaseCode = caso.CaseCode, StepOrder = 0, ModelCode = agent.Code,
                DataFileId = await _db.DataFile.Where(f => f.CaseCode == caso.CaseCode).OrderBy(f => f.Id).Select(f => (int?)f.Id).FirstOrDefaultAsync(ct),
                RequestContent = "[buscar-soporte] " + Recortar(string.Join(" | ", pedidos), 480), Status = "Running",
                StartDate = DateTime.UtcNow, EndpointUrl = agent.AgentConfig.EndpointUrl,
            };
            _db.StepExecution.Add(exec);
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        { _logger.LogWarning(ex, "No se pudo apuntar la búsqueda de soportes de {CaseCode} (se busca igual).", caso.CaseCode); SoltarCambios(); exec = null; }

        AiCompletionResult res;
        try { res = await _factory.Create(agent.AgentConfig).CompleteAsync(aiRequest, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "La IA no respondió la búsqueda de soportes de {CaseCode}.", caso.CaseCode);
            if (exec != null) await MarcarEjecucionFallidaAsync(exec, ex.Message);
            return DocumentosPreviosService.PorReglas(lectura, pedidos, "La IA no respondió: el resultado sale de las palabras de cada documento.");
        }
        // Lo que costó: Sonnet a US$ 3 / 15 por millón (entrada / salida), lectura y escritura de caché a 0,30 / 3,75.
        var usd = (res.PromptTokens * 3m + (res.CacheReadTokens ?? 0) * 0.30m + (res.CacheCreationTokens ?? 0) * 3.75m + res.CompletionTokens * 15m) / 1_000_000m;
        _logger.LogInformation("Búsqueda de soportes con IA en {CaseCode}: {Pedidos} pedidos, {Docs} documentos, {Car} caracteres; entrada {In} + caché {Cr}/{Cw}, salida {Out} tokens ≈ US$ {Usd:0.0000}.",
            caso.CaseCode, pedidos.Count, candidatos.Count, aiRequest.UserMessage.Length, res.PromptTokens, res.CacheReadTokens ?? 0, res.CacheCreationTokens ?? 0, res.CompletionTokens, usd);
        if (exec != null)
        {
            try
            {
                exec.ResponseContent = Recortar(res.Text, 8000); exec.Status = "Completed"; exec.EndDate = DateTime.UtcNow;
                await _db.SaveChangesAsync(CancellationToken.None);
                await UsoDelModelo.ApuntarAsync(_db, exec.ExecutionId, res);
            }
            catch (Exception ex) { _logger.LogWarning(ex, "No se pudo cerrar la ejecución {Id} de la búsqueda.", exec.ExecutionId); SoltarCambios(); }
        }
        var leida = DocumentosPreviosService.ConIa(lectura, pedidos, candidatos, res.Text);
        if (leida != null) Cache.Set(claveIa, res.Text, TimeSpan.FromHours(24));
        return leida ?? DocumentosPreviosService.PorReglas(lectura, pedidos, "La respuesta de la IA no se pudo leer: el resultado sale de las palabras de cada documento.");
    }

    // POST /Studio/AuditoriaCasos/AgregarSoportePrevio — «Agregar al caso»: trae el soporte de un sobre anterior (M-Files) a los
    // documentos del caso, con su OCR, como si hubiera llegado en este sobre; queda una nota de quién lo agregó y de qué sobre. El
    // dictamen lo usa cuando se regenere. Solo si el sobre es del paciente y en esa posición hay un soporte, y si no está ya en el
    // caso. En la app local no se agrega (escribiría en la base y el almacenamiento de producción).
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AgregarSoportePrevio([FromBody] AgregarSoportePrevioRequest req)
    {
        if (req == null || req.CaseCode == Guid.Empty || string.IsNullOrWhiteSpace(req.Sobre) || req.N <= 0)
            return Json(new { ok = false, error = "Falta el documento." });
        { var a = await AccesoAsync(req.CaseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_documentosPrevios == null) return Json(new { ok = false, error = "Los documentos de sobres anteriores no están activos." });
        if (HttpContext.RequestServices.GetService<IWebHostEnvironment>()?.IsDevelopment() == true)
            return Json(new { ok = false, error = "En la app local no se agregan documentos: escribiría en la base y el almacenamiento de producción. Se prueba en Nexus publicado." });
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == req.CaseCode, ct);
        if (caso == null || LeerFicha(caso)?.PacienteNumero is not int persona) return Json(new { ok = false, error = "Caso no encontrado." });
        (byte[] Bytes, string Nombre)? r;
        try { r = await _documentosPrevios.AbrirSoporteAsync(await FichasDelPacienteAsync(persona, ct), req.Sobre, req.N, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "M-Files no devolvió el soporte {N} del sobre {Sobre} para agregarlo.", req.N, req.Sobre);
            return Json(new { ok = false, error = "M-Files no respondió: vuelve a intentar." });
        }
        if (r == null) return Json(new { ok = false, error = "El documento no es de un sobre de este paciente o ya no está en M-Files." });
        var nombre = r.Value.Nombre;
        if ((await NombresDocumentosDelCasoAsync(caso.CaseCode, ct)).Contains(nombre))
            return Json(new { ok = true, ya = true, mensaje = "Ya está en los documentos del caso." });
        try
        {
            var id = await _armonix.AgregarArchivoAlCasoAsync(r.Value.Bytes, nombre, "." + Path.GetExtension(nombre).TrimStart('.'), caso, _db, ct);
            _db.Note.Add(new Note
            {
                CaseCode = caso.CaseCode, Title = "DocumentoAgregado", CreatedAt = DateTime.UtcNow, CreatedBy = $"documentos-anteriores|{User?.Identity?.Name}",
                Detail = System.Text.Json.JsonSerializer.Serialize(new { dataFileId = id, sobre = req.Sobre.Trim().ToUpperInvariant(), posicion = req.N, archivo = nombre }),
            });
            await _db.SaveChangesAsync(CancellationToken.None);
            return Json(new { ok = true, mensaje = "Agregado a los documentos del caso. Regenera el dictamen para que lo tome en cuenta." });
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "No se pudo agregar el soporte {N} del sobre {Sobre} al caso {CaseCode}.", req.N, req.Sobre, req.CaseCode);
            SoltarCambios();
            return Json(new { ok = false, error = "No se pudo agregar el documento: vuelve a intentar." });
        }
    }

    /// <summary>Los soportes de sobres anteriores para el modelo (dictamen y chat). Null si no hay.</summary>
    private async Task<string?> TextoDocumentosPreviosAsync(ProcessCase caso, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        try { return DocumentosPreviosService.TextoParaModelo(await LeerDocumentosPreviosAsync(caso, cts.Token)); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Documentos anteriores no leídos para el modelo en {CaseCode}.", caso.CaseCode);
            return null;
        }
    }
}
