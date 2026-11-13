using Microsoft.Extensions.Caching.Memory;
using app_ocr_ai_models.Services.Sobres;
using app_tramites.Models.ModelAi;
using app_tramites.Services.Ai;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// Los sobres que el paciente envió en los últimos 12 meses, por todas sus fichas de la misma cédula, con sus soportes y sus
// facturas (DocumentosPreviosService): el chip y el cajón del caso, agrupados por diagnóstico; cada documento en el visor (desde
// M-Files); «Buscar en reembolsos anteriores» el documento que falta; y el aviso para el dictamen y el chat, para que no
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

    /// <summary>
    /// Los sobres que nombra un texto (lo que se busca en el cajón o la pregunta del chat) y que no están en la lista —más viejos que la
    /// ventana—: se traen del broker si son del paciente (cualquiera de sus fichas) y se ponen primero. Devuelve los que no se hallaron.
    /// </summary>
    private async Task<List<string>> AgregarSobresNombradosAsync(ProcessCase caso, DocumentosPrevios d, IEnumerable<string> textos, CancellationToken ct)
    {
        var noEstan = new List<string>();
        if (_documentosPrevios == null || LeerFicha(caso) is not { PacienteNumero: int persona, PacientePorIdentificar: not true }) return noEstan;
        var propio = (OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre") ?? "").Trim();
        var faltan = DocumentosPreviosService.NumerosDeSobreEn(textos)
            .Where(n => !n.Equals(propio, StringComparison.OrdinalIgnoreCase) && !d.Sobres.Any(s => s.NumeroSobre.Equals(n, StringComparison.OrdinalIgnoreCase)))
            .Take(3).ToList();
        if (faltan.Count == 0) return noEstan;
        var fichas = await FichasDelPacienteAsync(persona, ct);
        foreach (var n in faltan)
            if (await _documentosPrevios.SobreDelPacienteAsync(fichas, n, d.Referencia, ct) is { } s) d.Sobres.Insert(0, s);
            else noEstan.Add(n);
        return noEstan;
    }

    /// <summary>
    /// Para «Pregúntale al caso»: los sobres que nombra el auditor (en su pregunta o la anterior), sin el de este caso, y la instrucción
    /// de cómo traerlos al caso. No lee nada: ni el broker ni M-Files.
    /// </summary>
    private static string? InstruccionSobresNombrados(ProcessCase caso, string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return null;
        var propio = (OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre") ?? "").Trim();
        return DocumentosPreviosService.InstruccionSobresNombrados(DocumentosPreviosService.NumerosDeSobreEn(new[] { texto })
            .Where(n => !n.Equals(propio, StringComparison.OrdinalIgnoreCase)).Take(3).ToList());
    }

    /// <summary>El visor de documentos de un sobre del paciente en Armonix web, con «{sobre}» para que la vista ponga el número.</summary>
    private string? ArmonixSobreDelPaciente(ProcessCase caso)
    {
        var armonixWeb = (HttpContext.RequestServices.GetRequiredService<IConfiguration>()["Saludsa:BaseUrls:ArmonixWeb"] ?? "").TrimEnd('/');
        return armonixWeb.Length > 0 && LeerFicha(caso) is { PacienteNumero: int persona, PacientePorIdentificar: not true }
            ? app_ocr_ai_models.Services.EnlacesSistemas.ArmonixSobre(armonixWeb, "{sobre}", persona) : null;
    }

    /// <summary>Los otros sobres del paciente del caso (12 meses antes y los posteriores). Null si no hay paciente o el broker no responde.</summary>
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

    // GET /Studio/AuditoriaCasos/DocumentosPrevios?caseCode=&forzar= — el chip, en segundo plano al abrir el caso. Solo lo liviano:
    // la lista de sobres del broker (qué documentos trae cada uno, sin abrir ninguno) y cuántos son; el chip y el cajón vacío. Lo
    // demás (los nombres en M-Files, los tickets, Zendesk) se pide al abrir el cajón (DocumentosPreviosCajon): si nadie lo abre, no
    // se toca M-Files ni Zendesk. 204 si el paciente no está identificado; 503 si el broker no responde («Reintentar»).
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
        ViewData["caseCode"] = caseCode;
        return PartialView("_DocumentosPrevios", d);
    }

    // GET /Studio/AuditoriaCasos/DocumentosPreviosCajon?caseCode= — lo de adentro del cajón, al abrirlo: los sobres con sus
    // documentos, sus tickets (lo de Zendesk lo pide cada sobre después) y las búsquedas guardadas. Sale en ~1 s: la lista de
    // sobres es la que leyó el chip (guardada 30 min) y NO espera a M-Files (pedir el nombre de cada documento tardaba hasta 9 s;
    // el nombre se pide al abrirlo en el visor). Cada documento dice qué es si ya se leyó alguna vez («Receta»); si no, «Soporte»
    // o «Factura», hasta que la preparación lo lea. 503 si el broker no responde: el cajón ofrece «Reintentar».
    [HttpGet]
    public async Task<IActionResult> DocumentosPreviosCajon(Guid caseCode)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_documentosPrevios == null) return NoContent();
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return NotFound();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(40));
        DocumentosPrevios? d;
        try { d = await LeerDocumentosPreviosAsync(caso, cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(503); }
        if (d == null) return LeerFicha(caso)?.PacienteNumero is int ? StatusCode(503) : NoContent();
        ViewData["caseCode"] = caseCode;
        ViewData["parte"] = "cuerpo";
        ViewData["armonixSobre"] = ArmonixSobreDelPaciente(caso);
        ViewData["tipos"] = await _documentosPrevios.TiposYaLeidosAsync(d, cts.Token);
        var busquedas = DocumentosPreviosService.LeerGuardadas(caso.Notes.FirstOrDefault(n => n.Title == DocumentosPreviosService.NotaBusquedas)?.Detail);
        ViewData["busquedas"] = busquedas;
        ViewData["yaEnElCaso"] = await NombresDocumentosDelCasoAsync(caseCode, cts.Token);
        ViewData["tickets"] = await _vinculo.TicketsDeSobresAsync(d.Sobres.Select(x => x.NumeroSobre)
            .Concat(busquedas.SelectMany(g => g.Pedidos).SelectMany(p => p.Hallazgos).Select(h => h.Sobre)).Distinct().ToList(), cts.Token);
        return PartialView("_DocumentosPrevios", d);
    }

    // GET /Studio/AuditoriaCasos/PreparacionPrevios?caseCode= — al abrir el cajón: empieza (una vez por caso) a leer los soportes
    // de los sobres anteriores para que la primera búsqueda no espere, y dice cuántos van. La pantalla lo pregunta cada 2 s hasta
    // que termina. Solo los sobres del paciente del caso (la misma lista del cajón). 204 si no hay nada que preparar.
    [HttpGet]
    public async Task<IActionResult> PreparacionPrevios(Guid caseCode)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        var preparacion = HttpContext.RequestServices.GetService<PreparacionDocumentosPrevios>();
        if (_documentosPrevios == null || preparacion == null) return NoContent();
        var e = preparacion.Ver(caseCode);
        if (e == null)
        {
            var ct = HttpContext.RequestAborted;
            var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
            if (caso == null) return NotFound();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(40));
            DocumentosPrevios? d;
            try { d = await LeerDocumentosPreviosAsync(caso, cts.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return NoContent(); }
            var docs = d == null ? new() : DocumentosPreviosService.SoportesParaPreparar(d);
            if (docs.Count == 0) return NoContent();
            e = preparacion.Empezar(caseCode, docs);
        }
        return Json(new { total = e.Total, listos = e.Listos, fallidos = e.Fallidos, terminada = e.Terminada, tipos = e.Tipos });
    }

    // GET /Studio/AuditoriaCasos/SoportePrevio?caseCode=&sobre=&n= — un documento de un sobre anterior (soporte o factura), para el
    // visor del caso. Solo si el sobre es del paciente de este caso y en esa posición hay un documento.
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

    /// <summary>
    /// Lo que pasó con el reembolso de un sobre anterior, de su ticket de Zendesk: notas de personas, la respuesta al cliente y lo
    /// que llegó después. Se pide al abrir el cajón, sobre por sobre (aud-docprevios.js). 204 si el sobre no tiene ticket; 502 si
    /// Zendesk no respondió: el cajón lo dice y ofrece «Reintentar» (forzar = sin lo guardado).
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> GestionSobrePrevio(Guid caseCode, string sobre, bool forzar = false)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_documentosPrevios == null || string.IsNullOrWhiteSpace(sobre)) return NotFound();
        var ct = HttpContext.RequestAborted;
        var ticket = await TicketDeSobrePrevioAsync(caseCode, sobre, ct);
        if (ticket == null) return NotFound("El sobre no es de este paciente.");
        if (ticket == 0) return NoContent();
        var g = await _vinculo.GestionDelTicketAsync(ticket.Value, ct, forzar);
        if (g == null) return StatusCode(502, "Zendesk no respondió: vuelve a intentar.");
        ViewData["caseCode"] = caseCode;
        ViewData["sobre"] = sobre.Trim();
        return PartialView("_GestionSobrePrevio", g);
    }

    /// <summary>
    /// Lo de Zendesk de VARIOS sobres anteriores en una sola ida (el cajón pide los que se ven y, a la vez, el resto): el paciente
    /// y los tickets se comprueban una vez y los tickets se leen de a <see cref="ZendeskALaVez"/>. Pedirlo sobre por sobre tardaba
    /// 1,3–3 s cada uno aunque Zendesk ya estuviera guardado, porque cada pedido volvía a comprobar el caso (30-oct-2026). Cada
    /// sobre vuelve en su bloque («ok», «sin-ticket» o «fallo»); solo los del paciente del caso.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> GestionesSobresPrevios(Guid caseCode, string? sobres)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        var pedidos = SobresPedidos(sobres);
        if (_documentosPrevios == null || pedidos.Count == 0) return NoContent();
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return NotFound();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(40));
        DocumentosPrevios? d;
        try { d = await LeerDocumentosPreviosAsync(caso, cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(503); }
        if (d == null) return StatusCode(503);
        var delPaciente = pedidos.Where(p => d.Sobres.Any(s => s.NumeroSobre.Equals(p, StringComparison.OrdinalIgnoreCase))).ToList();
        var tickets = await _vinculo.TicketsDeSobresAsync(delPaciente, cts.Token);
        using var cupo = new SemaphoreSlim(ZendeskALaVez);
        var res = await Task.WhenAll(delPaciente.Select(async s =>
        {
            if (!tickets.TryGetValue(s, out var tk)) return new GestionDeSobre(s, "sin-ticket", null);
            await cupo.WaitAsync(cts.Token);
            try
            {
                var g = await _vinculo.GestionDelTicketAsync(tk.Ticket, cts.Token);
                return new GestionDeSobre(s, g == null ? "fallo" : "ok", g);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new GestionDeSobre(s, "fallo", null); }
            finally { cupo.Release(); }
        }));
        ViewData["caseCode"] = caseCode;
        return PartialView("_GestionesSobresPrevios", res.ToList());
    }

    /// <summary>
    /// GET — el nombre de M-Files de los documentos de varios sobres anteriores («NA-3023321-Sierra-ONC-80013396-2»): una búsqueda
    /// por sobre, 4 a la vez, que se guarda 30 min. El cajón abre sin esperarlos; aud-docprevios.js los pide al abrirlo (primero
    /// los sobres que se ven) y cada tarjeta lo pone al llegar. Devuelve { "sobre|posición": nombre }, solo del paciente del caso.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> NombresSobresPrevios(Guid caseCode, string? sobres)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        var pedidos = SobresPedidos(sobres);
        if (_documentosPrevios == null || pedidos.Count == 0) return NoContent();
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return NotFound();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            var d = await LeerDocumentosPreviosAsync(caso, cts.Token);
            if (d == null) return StatusCode(503);
            await _documentosPrevios.PonerNombresAsync(d, cts.Token, pedidos);
            var delPedido = pedidos.ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Json(d.Sobres.Where(s => delPedido.Contains(s.NumeroSobre))
                                .SelectMany(s => s.Documentos.Where(p => p.Nombre != null)
                                                             .Select(p => (Clave: DocumentosPreviosService.ClaveDocumento(s.NumeroSobre, p), p.Nombre)))
                                .ToDictionary(x => x.Clave, x => x.Nombre!));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(503); }
    }

    /// <summary>Los sobres que pide el cajón («NA-1,NA-2»), sin repetir y con tope.</summary>
    private static List<string> SobresPedidos(string? sobres) =>
        (sobres ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                      .Distinct(StringComparer.OrdinalIgnoreCase).Take(DocumentosPreviosService.MaxDocumentosBusqueda).ToList();

    /// <summary>Cuántos tickets de Zendesk se leen a la vez para los sobres anteriores (el límite de Zendesk es 700 por minuto).</summary>
    private const int ZendeskALaVez = 8;

    /// <summary>Lo de Zendesk de un sobre, para <see cref="GestionesSobresPrevios"/>.</summary>
    public sealed record GestionDeSobre(string Sobre, string Estado, GestionTicket? Gestion);

    /// <summary>Un documento del ticket de un sobre anterior (la carta de la respuesta, lo que llegó después), pasando por Nexus.</summary>
    [HttpGet]
    public async Task<IActionResult> AdjuntoSobrePrevio(Guid caseCode, string sobre, long adjunto)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_documentosPrevios == null || string.IsNullOrWhiteSpace(sobre)) return NotFound();
        var ct = HttpContext.RequestAborted;
        if (await TicketDeSobrePrevioAsync(caseCode, sobre, ct) is not long ticket || ticket == 0) return NotFound("El documento no es de un sobre de este paciente.");
        var r = await _vinculo.AbrirAdjuntoDelTicketAsync(ticket, adjunto, ct);
        if (r == null) return NotFound("El documento ya no está en Zendesk.");
        return await ServirAdjuntoAsync(r.Value, ct);
    }

    /// <summary>El ticket de Zendesk del sobre, solo si el sobre es de los anteriores del paciente del caso: null si no es suyo, 0 si no tiene ticket.</summary>
    private async Task<long?> TicketDeSobrePrevioAsync(Guid caseCode, string sobre, CancellationToken ct)
    {
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return null;
        var numero = sobre.Trim();
        var d = await LeerDocumentosPreviosAsync(caso, ct);
        if (d == null || !d.Sobres.Any(s => s.NumeroSobre.Equals(numero, StringComparison.OrdinalIgnoreCase))) return null;
        var t = await _vinculo.TicketsDeSobresAsync(new[] { numero }, ct);
        return t.TryGetValue(numero, out var x) ? x.Ticket : 0;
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
        /// <summary>Si es un documento que llegó por Zendesk: su id en el ticket del sobre (y N no cuenta).</summary>
        public long? Adjunto { get; set; }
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
            // Un sobre buscado por su número que no está en la lista (más viejo que la ventana): se trae si es del paciente.
            var noEstan = await AgregarSobresNombradosAsync(caso, d, pedidos, cts.Token);
            if (d.Sobres.Count == 0) return NoContent();
            // También lo de Zendesk: las notas y respuestas de cada sobre y los documentos que llegaron después del envío.
            var reloj = System.Diagnostics.Stopwatch.StartNew();
            var zd = await ZendeskDeSobresAsync(d, cts.Token);
            var msZendesk = reloj.ElapsedMilliseconds;
            var lectura = await _documentosPrevios.LeerAsync(d, cts.Token, zd.Adjuntos, BajarAdjuntoAsync, zd.Notas, zd.SinZendesk,
                                                             DocumentosPreviosService.PidenFacturas(pedidos), DocumentosPreviosService.SobresNombrados(d, pedidos));
            var msLectura = reloj.ElapsedMilliseconds - msZendesk;
            // Sin «Usar la IA» la búsqueda es siempre por palabras, aunque la llamada pida la IA.
            var b = !req.ConIa || !UsaIa || lectura.Candidatos.Count == 0 ? DocumentosPreviosService.PorReglas(lectura, pedidos)
                  : await BuscarConIaAsync(caso, lectura, pedidos, string.Join(", ", d.DxDelCaso.Take(4).Select(d.NombreDx)), cts.Token);
            // El nombre de M-Files, solo de los sobres de lo encontrado (para abrirlo, saber si ya está en el caso y guardarlo).
            var antesNombres = reloj.ElapsedMilliseconds;
            await _documentosPrevios.PonerNombresAsync(d, cts.Token, b.Pedidos.SelectMany(x => x.Hallazgos).Select(h => h.Sobre.NumeroSobre));
            _logger.LogInformation("Buscar en sobres anteriores de {CaseCode}: Zendesk {Zendesk} ms · {Leidos} documentos en {Lectura} ms · nombres {Nombres} ms.",
                req.CaseCode, msZendesk, lectura.Revisados, msLectura, reloj.ElapsedMilliseconds - antesNombres);
            DocumentosPreviosService.MarcarSobresNombrados(b, d, noEstan);
            ViewData["guardada"] = await GuardarBusquedaAsync(req.CaseCode, b);
            ViewData["caseCode"] = req.CaseCode;
            ViewData["armonixSobre"] = ArmonixSobreDelPaciente(caso);
            ViewData["tickets"] = await _vinculo.TicketsDeSobresAsync(b.Pedidos.SelectMany(x => x.Hallazgos).Select(h => h.Sobre.NumeroSobre)
                .Concat(b.Pedidos.SelectMany(x => x.Notas).Select(n => n.Sobre)).Distinct().ToList(), cts.Token);
            ViewData["yaEnElCaso"] = await NombresDocumentosDelCasoAsync(req.CaseCode, cts.Token);
            return PartialView("_DocumentosPreviosBusqueda", b);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return StatusCode(504, "La búsqueda tardó demasiado: vuelve a intentar (lo ya leído queda guardado)."); }
    }

    /// <summary>
    /// Lo de Zendesk de los sobres anteriores, para buscar en ello: las notas y respuestas de sus tickets y los documentos que
    /// llegaron después del envío. Casi siempre ya está guardado (se leyó al abrir el cajón); si no, se lee de a <see cref="ZendeskALaVez"/>.
    /// </summary>
    private async Task<(List<AdjuntoPrevio> Adjuntos, List<NotaPrevia> Notas, int SinZendesk)> ZendeskDeSobresAsync(DocumentosPrevios d, CancellationToken ct)
    {
        var adjuntos = new List<AdjuntoPrevio>();
        var notas = new List<NotaPrevia>();
        var sin = 0;
        var tickets = await _vinculo.TicketsDeSobresAsync(d.Sobres.Select(s => s.NumeroSobre).ToList(), ct);
        using var cupo = new SemaphoreSlim(ZendeskALaVez);
        var leidas = await Task.WhenAll(d.Sobres.Where(s => tickets.ContainsKey(s.NumeroSobre)).Select(async s =>
        {
            await cupo.WaitAsync(ct);
            try { return (Sobre: s, Ticket: tickets[s.NumeroSobre].Ticket, Gestion: await _vinculo.GestionDelTicketAsync(tickets[s.NumeroSobre].Ticket, ct)); }
            finally { cupo.Release(); }
        }));
        foreach (var (s, ticket, g) in leidas)
        {
            if (g == null) { sin++; continue; }
            foreach (var n in g.Notas.Where(n => !string.IsNullOrWhiteSpace(n.Texto)))
                notas.Add(new NotaPrevia(s, $"Nota de {(string.IsNullOrWhiteSpace(n.Autor) ? "un ejecutivo" : n.Autor)}", n.Autor, n.Cuando, n.Texto!));
            if (g.Respuesta is { Texto.Length: > 0 } r) notas.Add(new NotaPrevia(s, "Respuesta al cliente", r.Autor, r.Cuando, r.Texto!));
            if (g.PidioDocumentos is { } pd)
                notas.Add(new NotaPrevia(s, "Se le pidieron documentos", pd.Autor, pd.Cuando, string.Join("\n", new[] { pd.Frase }.Concat(pd.Items))));
            foreach (var l in g.Llegaron)
                foreach (var a in l.Adjuntos)
                    adjuntos.Add(new AdjuntoPrevio(s, ticket, a.Id, $"{s.NumeroSobre}-{Path.GetFileNameWithoutExtension(a.Nombre ?? a.Id.ToString())}",
                                                   ExtensionDe(a), l.DelAfiliado));
        }
        return (adjuntos, notas, sin);
    }

    /// <summary>La extensión de un documento de Zendesk: la de su nombre o, si no tiene, la de su tipo.</summary>
    private static string ExtensionDe(AdjuntoZendesk a)
    {
        var e = Path.GetExtension(a.Nombre ?? "").TrimStart('.').ToLowerInvariant();
        return e.Length > 0 ? e : (a.Tipo ?? "").ToLowerInvariant() switch
        {
            "application/pdf" => "pdf", "image/jpeg" => "jpg", "image/png" => "png", _ => "",
        };
    }

    /// <summary>Baja un documento que llegó por Zendesk (el ticket ya se comprobó: es el de un sobre del paciente).</summary>
    private async Task<byte[]?> BajarAdjuntoAsync(AdjuntoPrevio a, CancellationToken ct)
    {
        var r = await _vinculo.AbrirAdjuntoDelTicketAsync(a.Ticket, a.Id, ct);
        if (r == null) return null;
        using var respuesta = r.Value.Respuesta;
        return await respuesta.Content.ReadAsByteArrayAsync(ct);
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
        if (req == null || req.CaseCode == Guid.Empty || string.IsNullOrWhiteSpace(req.Sobre) || (req.N <= 0 && req.Adjunto is not > 0))
            return Json(new { ok = false, error = "Falta el documento." });
        { var a = await AccesoAsync(req.CaseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_documentosPrevios == null) return Json(new { ok = false, error = "Los documentos de sobres anteriores no están activos." });
        if (HttpContext.RequestServices.GetService<IWebHostEnvironment>()?.IsDevelopment() == true)
            return Json(new { ok = false, error = "En la app local no se agregan documentos: escribiría en la base y el almacenamiento de producción. Se prueba en Nexus publicado." });
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == req.CaseCode, ct);
        if (caso == null || LeerFicha(caso)?.PacienteNumero is not int persona) return Json(new { ok = false, error = "Caso no encontrado." });
        (byte[] Bytes, string Nombre)? r;
        if (req.Adjunto is long adj && adj > 0)
        {
            // Llegó por Zendesk: el ticket tiene que ser el de un sobre del paciente; se llama como en la búsqueda («NA-…-historia»).
            if (await TicketDeSobrePrevioAsync(req.CaseCode, req.Sobre, ct) is not long ticket || ticket == 0)
                return Json(new { ok = false, error = "El documento no es de un sobre de este paciente." });
            var z = await _vinculo.AbrirAdjuntoDelTicketAsync(ticket, adj, ct);
            if (z == null) return Json(new { ok = false, error = "El documento ya no está en Zendesk." });
            using var respuesta = z.Value.Respuesta;
            var ext = ExtensionDe(new AdjuntoZendesk { Nombre = z.Value.Nombre, Tipo = z.Value.Tipo });
            r = (await respuesta.Content.ReadAsByteArrayAsync(ct), $"{req.Sobre.Trim()}-{Path.GetFileNameWithoutExtension(z.Value.Nombre)}.{ext}");
        }
        else
        {
            try { r = await _documentosPrevios.AbrirSoporteAsync(await FichasDelPacienteAsync(persona, ct), req.Sobre, req.N, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "M-Files no devolvió el soporte {N} del sobre {Sobre} para agregarlo.", req.N, req.Sobre);
                return Json(new { ok = false, error = "M-Files no respondió: vuelve a intentar." });
            }
            if (r == null) return Json(new { ok = false, error = "El documento no es de un sobre de este paciente o ya no está en M-Files." });
        }
        var nombre = r.Value.Nombre;
        if ((await NombresDocumentosDelCasoAsync(caso.CaseCode, ct)).Contains(nombre))
            return Json(new { ok = true, ya = true, mensaje = "Ya está en los documentos del caso." });
        try
        {
            var id = await _armonix.AgregarArchivoAlCasoAsync(r.Value.Bytes, nombre, "." + Path.GetExtension(nombre).TrimStart('.'), caso, _db, ct);
            _db.Note.Add(new Note
            {
                CaseCode = caso.CaseCode, Title = "DocumentoAgregado", CreatedAt = DateTime.UtcNow, CreatedBy = $"documentos-anteriores|{User?.Identity?.Name}",
                Detail = System.Text.Json.JsonSerializer.Serialize(new { dataFileId = id, sobre = req.Sobre.Trim().ToUpperInvariant(), posicion = req.N, adjuntoZendesk = req.Adjunto, archivo = nombre }),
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
    /// <summary>
    /// Lo que el cajón «Previos» lee al abrirse, empezado por detrás cuando el dictamen ya consultó los sobres anteriores: los
    /// soportes (de M-Files, y el OCR de los escaneados; se leen UNA vez y quedan guardados) y lo de Zendesk de cada sobre (se
    /// guarda 30 min). Así, al abrir el caso, el cajón está listo o casi. No espera nada ni falla el dictamen: si algo no se pudo,
    /// el cajón lo lee al abrirse, como antes, con su «Reintentar».
    /// </summary>
    private void AdelantarCajonPrevios(Guid caseCode, DocumentosPrevios? d)
    {
        if (d == null || d.Sobres.Count == 0) return;
        try
        {
            var preparacion = HttpContext.RequestServices.GetService<PreparacionDocumentosPrevios>();
            var docs = DocumentosPreviosService.SoportesParaPreparar(d);
            if (preparacion != null && docs.Count > 0 && preparacion.Ver(caseCode) == null) preparacion.Empezar(caseCode, docs);
            var scopes = HttpContext.RequestServices.GetRequiredService<IServiceScopeFactory>();
            var sobres = d.Sobres.Select(s => s.NumeroSobre).Distinct().Take(40).ToList();
            var log = _logger;
            _ = Task.Run(async () =>
            {
                try
                {
                    using var scope = scopes.CreateScope();
                    var vinculo = scope.ServiceProvider.GetRequiredService<VinculoSobreService>();
                    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                    var tickets = await vinculo.TicketsDeSobresAsync(sobres, cts.Token);
                    using var cupo = new SemaphoreSlim(3);   // como el cajón: de a 3, para no cargar a Zendesk
                    await Task.WhenAll(tickets.Values.Select(t => t.Ticket).Distinct().Select(async t =>
                    {
                        await cupo.WaitAsync(cts.Token);
                        try { await vinculo.GestionDelTicketAsync(t, cts.Token); }
                        finally { cupo.Release(); }
                    }));
                }
                catch (Exception ex) { log.LogInformation(ex, "Zendesk de los sobres anteriores de {CaseCode} no adelantado: se lee al abrir el cajón.", caseCode); }
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { _logger.LogInformation(ex, "El cajón «Previos» de {CaseCode} no se adelantó: se lee al abrirlo.", caseCode); }
    }

    private async Task<string?> TextoDocumentosPreviosAsync(ProcessCase caso, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var d = await LeerDocumentosPreviosAsync(caso, cts.Token);
            AdelantarCajonPrevios(caso.CaseCode, d);
            return DocumentosPreviosService.TextoParaModelo(d);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Documentos anteriores no leídos para el modelo en {CaseCode}.", caso.CaseCode);
            return null;
        }
    }
}
