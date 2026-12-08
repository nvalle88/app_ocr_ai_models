using app_ocr_ai_models.Services.Atencion;
using app_ocr_ai_models.Services.Sobres;
using app_tramites.Services.Ai.Tools;
using Microsoft.AspNetCore.Mvc;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// Los cajones PROPIOS de Atención al cliente: los que se arman para la llamada y no existen en Auditoría (o existen para el
// auditor, con otra pregunta). Mismo cajón lateral (.hp), mismo chip en la ficha y misma pestaña a la izquierda; adentro,
// cada cosa abre con «Para decirle al cliente».
//   · Reembolsos ......... cada sobre: en qué va, cuánto se pagó de lo presentado, qué no se cubrió y por qué, sus documentos,
//                          su ticket y lo que pasó en Zendesk. (El de Auditoría, «Sobres anteriores», sirve para buscar el
//                          documento que falta en un caso.)
//   · Autorizaciones ..... las solicitudes de cobertura con su estado real, el porqué y su carta.
//   · Citas médicas ...... las próximas y las anteriores.
// Cada acción devuelve [data-atn=chip] y [data-atn=panel] > .hp; los pide y los coloca atencion-cajones.js.
// 204: esa parte no está activa en este ambiente; 503: la fuente no respondió (el chip ofrece «Reintentar»).
// =============================================================================
public sealed partial class AtencionClienteController
{
    // ── Reembolsos ───────────────────────────────────────────────────────────────────────────────────────

    [HttpGet]
    public async Task<IActionResult> Reembolsos(Guid caseCode, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        var (datos, codigo) = await ReembolsosDeAsync(x, forzar, ct);
        if (datos == null) return StatusCode(codigo);
        ViewData["llave"] = caseCode;
        ViewData["conLiquidacionPdf"] = Servicio<LiquidacionPdfService>() != null;
        return PartialView("_Reembolsos", datos);
    }

    /// <summary>Los reembolsos y las atenciones en la red de la persona. Null con 204 (no está activo aquí) o 503 (la fuente no respondió).</summary>
    private async Task<(ReembolsosCliente? Datos, int Codigo)> ReembolsosDeAsync(Contexto x, bool forzar, CancellationToken ct)
    {
        if (Servicio<DocumentosPreviosService>() is not { } docs) return (null, 204);
        using var cts = Limite(ct, 45);
        try
        {
            // Las liquidaciones primero (dicen en qué va cada sobre); si Armonix no las da, los sobres salen igual y se avisa.
            HistorialPaciente? historial = null;
            var sinLiquidaciones = false;
            try { historial = await HistorialAsync(x.Cliente.Persona, cts.Token, forzar); sinLiquidaciones = historial == null; }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            { sinLiquidaciones = true; _log.LogWarning(ex, "[Atención] Sin las liquidaciones para los reembolsos de la persona {Persona}.", x.Cliente.Persona); }
            var d = await docs.DelPacienteAsync(x.Cliente.Fichas, null, historial, cts.Token, forzar);
            if (d == null) return (null, 503);
            var tickets = new Dictionary<string, (long Ticket, string Url)>(StringComparer.OrdinalIgnoreCase);
            try { tickets = await HttpContext.RequestServices.GetRequiredService<VinculoSobreService>().TicketsDeSobresAsync(d.Sobres.Select(s => s.NumeroSobre).ToList(), cts.Token); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            { _log.LogWarning(ex, "[Atención] Sin los tickets de los sobres de la persona {Persona}.", x.Cliente.Persona); }
            // Las atenciones en la red de todas sus fichas (las que no vinieron en un sobre), con la autorización de la que nacieron:
            // así el reembolso, la atención por IMED o por el Portal y la hospitalaria salen juntos, cada uno con su liquidación.
            var red = new List<AtencionPrevia>();
            var negado = new List<NegacionPrevia>();
            var nombres = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ficha in x.Cliente.Fichas.Take(app_ocr_ai_models.Services.Afiliado.RecorridoContratosService.MaxFichasPorCedula))
            {
                HistorialPaciente? h = ficha == x.Cliente.Persona ? historial : null;
                if (h == null)
                    try { h = await HistorialAsync(ficha, cts.Token, forzar); }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    { _log.LogWarning(ex, "[Atención] Sin las liquidaciones de la ficha {Ficha}.", ficha); }
                if (h == null) continue;
                red.AddRange(h.Atenciones.Where(a => a.Sobre == null));
                negado.AddRange(h.Negado);
                foreach (var (k, v) in h.Descripciones) nombres.TryAdd(k, v);
            }
            red = red.GroupBy(a => (a.Reclamo, a.Alcance)).Select(g => g.First()).OrderByDescending(a => a.Fecha).ToList();
            var conAut = new List<AtencionEnRed>();
            if (red.Count > 0 && Servicio<AutorizacionesCitasService>() is { Activo: true } auts)
            {
                var numeros = await auts.AutorizacionDeReclamosAsync(x.Cliente.Fichas, DateTime.Today.AddMonths(-HistorialPacienteService.Meses), cts.Token, forzar);
                var lista = numeros is { Count: > 0 } ? (await auts.AutorizacionesAsync(x.Cliente.Fichas, cts.Token, forzar))?.Lista : null;
                foreach (var a in red)
                {
                    string? n = numeros != null && numeros.TryGetValue((a.Reclamo, a.Alcance), out var num) ? num : null;
                    conAut.Add(new AtencionEnRed(a, n, n == null ? null : lista?.FirstOrDefault(z => z.Numero.Trim() == n)));
                }
            }
            else conAut = red.Select(a => new AtencionEnRed(a, null, null)).ToList();
            return (new ReembolsosCliente
            {
                Lista = ReembolsoDeLlamada.Armar(d, historial, tickets, DateTime.Today),
                Meses = d.Meses, Fichas = d.Fichas, SinLiquidaciones = sinLiquidaciones,
                NombreDx = c => nombres.TryGetValue(c, out var nd) && !string.IsNullOrWhiteSpace(nd) ? $"{c} {char.ToUpper(nd.Trim()[0])}{nd.Trim()[1..].ToLowerInvariant()}" : d.NombreDx(c),
                Red = conAut,
                Negado = negado.Distinct().OrderByDescending(n => n.Ultima).ToList(),
            }, 200);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (null, 503); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[Atención] No se pudieron leer los reembolsos de la persona {Persona}.", x.Cliente.Persona);
            return (null, 503);
        }
    }

    // ── Autorizaciones ───────────────────────────────────────────────────────────────────────────────────

    [HttpGet]
    public async Task<IActionResult> Autorizaciones(Guid caseCode, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        if (Servicio<AutorizacionesCitasService>() is not { Activo: true } servicio) return NoContent();
        using var cts = Limite(ct, 40);
        var r = await servicio.AutorizacionesAsync(x.Cliente.Fichas, cts.Token, forzar);
        if (r == null) return StatusCode(503);
        ViewData["llave"] = caseCode;
        return PartialView("_Autorizaciones", r);
    }

    /// <summary>
    /// La carta de una autorización (el PDF que emite Armonix), solo si la autorización es de la persona. La plantilla es la
    /// misma que elige la pantalla de Armonix: las electrónicas de IMED y del Portal Prestador tienen la suya (con el detalle
    /// por prestación); las demás, la hospitalaria.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> CartaAutorizacion(Guid caseCode, int id)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null || id <= 0 || Servicio<AutorizacionesCitasService>() is not { } servicio) return NotFound();
        var config = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var baseUrl = (config["Saludsa:BaseUrls:ApiArmonix"] ?? "").TrimEnd('/');
        if (baseUrl.Length == 0) return StatusCode(503, "Falta la dirección de Armonix.");
        using var cts = Limite(ct, 60);
        try
        {
            if (await servicio.DeLaPersonaAsync(id, x.Cliente.Fichas, cts.Token) is not { } a) return NotFound("Esa autorización no es de este cliente.");
            var estado = Uri.EscapeDataString(string.IsNullOrWhiteSpace(a.Estado) ? "Cubierto" : a.Estado);
            var ciudad = Uri.EscapeDataString(string.IsNullOrWhiteSpace(a.Ciudad) ? "QUITO" : a.Ciudad);   // solo sale impresa en la carta
            var esImed = a.AutorizadoPor == "Autorización Electronica IMED" && a.TipoSolicitud == "Autorización IMED";
            var esPortal = a.AutorizadoPor == "Autorización Electronica Portal Prestador" && a.TipoSolicitud == "Portal Prestador";
            var url = esImed ? $"{baseUrl}/api/autorizacion/getLetterImed/{id}/{estado}/{ciudad}"
                    : esPortal ? $"{baseUrl}/api/autorizacion/getLetterPortal/{Uri.EscapeDataString(a.Numero)}/{estado}"
                    : $"{baseUrl}/api/autorizacion/getLetterBase64/{id}/{estado}/{ciudad}";
            var cabeceras = await HttpContext.RequestServices.GetRequiredService<ISaludsaTokenProvider>().GetAuthHeadersAsync(cts.Token);
            using var http = HttpContext.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient("SaludsaInternalApi");
            using var msg = new HttpRequestMessage(HttpMethod.Get, url);
            foreach (var (nombre, valor) in cabeceras) msg.Headers.TryAddWithoutValidation(nombre, valor);
            using var resp = await http.SendAsync(msg, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                _log.LogWarning("[Atención] Armonix respondió {Codigo} a la carta de la autorización {Id} ({Plantilla}).", (int)resp.StatusCode, id,
                                esImed ? "IMED" : esPortal ? "Portal" : "hospitalaria");
                return StatusCode(502, "Armonix no devolvió la carta: vuelve a intentar.");
            }
            byte[]? pdf;
            if (esImed || esPortal) pdf = await resp.Content.ReadAsByteArrayAsync(cts.Token);   // estas dos llegan como PDF
            else
            {
                // La hospitalaria llega en base64, como cadena JSON y a veces con el prefijo «data:…;base64,».
                var cuerpo = (await resp.Content.ReadAsStringAsync(cts.Token)).Trim();
                if (cuerpo.Length > 0 && cuerpo[0] == '"') cuerpo = System.Text.Json.JsonSerializer.Deserialize<string>(cuerpo) ?? "";
                var marca = cuerpo.IndexOf("base64,", StringComparison.OrdinalIgnoreCase);
                if (marca >= 0) cuerpo = cuerpo[(marca + 7)..];
                try { pdf = Convert.FromBase64String(cuerpo); } catch (FormatException) { pdf = null; }
            }
            if (pdf == null || pdf.Length < 5 || pdf[0] != 0x25)   // 0x25 = «%» de %PDF
            {
                _log.LogWarning("[Atención] La carta de la autorización {Id} no llegó como PDF ({Bytes} bytes).", id, pdf?.Length ?? 0);
                return StatusCode(502, "Armonix no devolvió la carta: vuelve a intentar.");
            }
            return ServirArchivo(pdf, $"Carta_Autorizacion_{a.Numero}.pdf");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "[Atención] No se pudo traer la carta de la autorización {Id}.", id);
            return StatusCode(502, "Armonix no devolvió la carta: vuelve a intentar.");
        }
    }

    // ── Quejas, liquidaciones y crédito de farmacia, dichos para la llamada ──────────────────────────────

    [HttpGet]
    public async Task<IActionResult> QuejasLlamada(Guid caseCode, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        if (Servicio<app_ocr_ai_models.Services.Afiliado.QuejasClienteService>() == null) return NoContent();
        using var cts = Limite(ct, 40);
        app_ocr_ai_models.Services.Afiliado.QuejasCliente? r;
        try { r = await QuejasAsync(x, cts.Token, forzar); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(503); }
        if (r == null) return StatusCode(503);
        if (!r.Buscada) return NoContent();
        ViewData["llave"] = caseCode;
        return PartialView("_QuejasLlamada", r);
    }

    /// <summary>Las liquidaciones de todas sus fichas (12 meses), de la más nueva a la más vieja, y lo que se le negó con su motivo.</summary>
    [HttpGet]
    public async Task<IActionResult> Liquidaciones(Guid caseCode, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        if (Servicio<HistorialPacienteService>() == null) return NoContent();
        using var cts = Limite(ct, 45);
        try
        {
            var atenciones = new List<AtencionPrevia>();
            var negado = new List<NegacionPrevia>();
            var nombres = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var meses = HistorialPacienteService.Meses;
            var alguna = false;
            foreach (var ficha in x.Cliente.Fichas.Take(app_ocr_ai_models.Services.Afiliado.RecorridoContratosService.MaxFichasPorCedula))
            {
                var h = await HistorialAsync(ficha, cts.Token, forzar);
                if (h == null) continue;
                alguna = true;
                meses = h.Meses;
                atenciones.AddRange(h.Atenciones);
                negado.AddRange(h.Negado);
                foreach (var (k, v) in h.Descripciones) nombres.TryAdd(k, v);
            }
            if (!alguna) return StatusCode(503);
            ViewData["llave"] = caseCode;
            ViewData["conPdf"] = Servicio<LiquidacionPdfService>() != null;
            ViewData["negado"] = negado.Distinct().OrderByDescending(n => n.Ultima).ToList();
            ViewData["nombresDx"] = nombres;
            ViewData["meses"] = meses;
            return PartialView("_Liquidaciones", atenciones.GroupBy(a => (a.Reclamo, a.Alcance)).Select(g => g.First()).OrderByDescending(a => a.Fecha).ToList());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(503); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[Atención] No se pudieron leer las liquidaciones de la persona {Persona}.", x.Cliente.Persona);
            return StatusCode(503);
        }
    }

    /// <summary>
    /// La liquidación de una autorización (de IMED, del portal o hospitalaria): el reclamo que nació de ella, con lo que pagó
    /// Saludsa, lo que le corresponde al cliente y, línea por línea, los honorarios y beneficios con sus motivos. Solo de una
    /// autorización de la persona. 204 si todavía no tiene liquidación.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> AutorizacionLiquidacion(Guid caseCode, int id)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null || Servicio<AutorizacionesCitasService>() is not { } servicio) return NotFound();
        using var cts = Limite(ct, 40);
        var aut = (await servicio.AutorizacionesAsync(x.Cliente.Fichas, cts.Token))?.Lista.FirstOrDefault(a => a.Id == id);
        if (aut == null) return NotFound("Esa autorización no es de este cliente.");
        var filas = await HttpContext.RequestServices.GetRequiredService<DatosDelClienteService>()
            .LiquidacionDeAutorizacionAsync(aut.Numero, aut.Contrato, new[] { aut.Persona }, cts.Token);
        if (filas == null) return StatusCode(503);
        if (filas.Count == 0) return NoContent();
        ViewData["llave"] = caseCode;
        ViewData["conPdf"] = Servicio<LiquidacionPdfService>() != null;
        return PartialView("_AutorizacionLiquidacion", filas);
    }

    // ── Los movimientos de una autorización (se traen al abrir «Ver movimientos» en su tarjeta) ──

    [HttpGet]
    public async Task<IActionResult> AutorizacionMovimientos(Guid caseCode, int id, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null || Servicio<AutorizacionesCitasService>() is not { } servicio) return NotFound();
        using var cts = Limite(ct, 40);
        var aut = (await servicio.AutorizacionesAsync(x.Cliente.Fichas, cts.Token))?.Lista.FirstOrDefault(a => a.Id == id);
        if (aut == null) return NotFound("Esa autorización no es de este cliente.");
        var filas = await Datos.MovimientosAutorizacionAsync(aut.Numero, cts.Token, forzar);
        if (filas == null) return StatusCode(503);
        if (filas.Count == 0) return NoContent();
        return PartialView("_AutorizacionMovimientos", filas);
    }

    // ── Citas médicas ────────────────────────────────────────────────────────────────────────────────────

    [HttpGet]
    public async Task<IActionResult> Citas(Guid caseCode, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        if (Servicio<AutorizacionesCitasService>() is not { Activo: true } servicio) return NoContent();
        using var cts = Limite(ct, 40);
        var r = await servicio.CitasAsync(x.Cliente.Fichas, cts.Token, forzar);
        if (r == null) return StatusCode(503);
        return PartialView("_Citas", r);
    }
}
