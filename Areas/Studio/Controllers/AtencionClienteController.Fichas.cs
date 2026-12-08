using app_ocr_ai_models.Areas.Studio.Models;
using app_ocr_ai_models.Services;
using app_ocr_ai_models.Services.Afiliado;
using app_ocr_ai_models.Services.Atencion;
using app_ocr_ai_models.Services.Sobres;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// Las partes de la ficha que usan vistas de Auditoría de Casos, pedidas por la PERSONA: los contratos (aud-contratos.js), el
// formulario de visaciones (aud-visacion.js) y, desde los cajones propios, lo de Zendesk de un sobre o de una queja, los
// documentos de los sobres y la carta de liquidación.
//
// Cada acción se llama como la de AuditoriaCasosController y devuelve su misma vista, porque esas vistas y scripts arman los
// enlaces con esos nombres. El parámetro «caseCode» lleva aquí la llave de la persona y del contrato que muestra la ficha
// (LlaveDe), no el código de un caso. A contratos y visación se les pone arriba «Para decirle al cliente» (ParteAsync).
// No hay sobre del caso: nada se compara «con este sobre». Nada se agrega ni se guarda en un caso.
// 204: esa parte no aplica o no está activa; 503: la fuente no respondió (el chip ofrece «Reintentar»).
// =============================================================================
public sealed partial class AtencionClienteController
{
    private static CancellationTokenSource Limite(CancellationToken ct, int segundos)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(segundos));
        return cts;
    }

    private string? ArmonixSobre(int persona)
    {
        var web = (HttpContext.RequestServices.GetRequiredService<IConfiguration>()["Saludsa:BaseUrls:ArmonixWeb"] ?? "").TrimEnd('/');
        return web.Length > 0 ? EnlacesSistemas.ArmonixSobre(web, "{sobre}", persona) : null;   // la vista pone el sobre
    }

    // ── Contratos ────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Todos los contratos en los que la persona es o fue beneficiaria: parte=resumen, el chip y el cajón vacío; sin parte, lo de adentro.</summary>
    [HttpGet]
    public async Task<IActionResult> RecorridoContratos(Guid caseCode, string? parte = null)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        if (Servicio<RecorridoContratosService>() is not { } recorrido) return NoContent();
        using var cts = Limite(ct, 40);
        try
        {
            var resumen = parte == "resumen";
            var r = await recorrido.DeLaPersonaAsync(x.Cliente.Persona, null, x.Contrata ? null : x.Contrato, cts.Token, completo: !resumen);
            if (r == null || r.Filas.Count == 0) return NoContent();
            // La vista toma de la ficha el nombre del paciente; si Armonix no la dio, va el que ya se sabe.
            FichaAfiliado? ficha = null;
            if (x.Fila != null && !x.Contrata)
                try { ficha = await FichaAsync(x.Cliente, x.Fila, false, cts.Token); }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _log.LogWarning(ex, "[Atención] Sin la ficha del contrato para el cajón de contratos."); }
            ViewData["ficha"] = ficha ?? new FichaAfiliado { PacienteNombre = x.Cliente.Nombre };
            if (resumen)
            {
                ViewData["cuerpoUrl"] = Url.Action(nameof(RecorridoContratos), new { caseCode });
                return await ParteAsync("_RecorridoContratosResumen", r);
            }
            ViewData["fichaUrl"] = Url.Action(nameof(ContratoFicha), new { caseCode });
            return await ParteAsync("_RecorridoContratos", r, DecirContratos(r));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "[Atención] No se pudieron leer los contratos de la persona {Persona}.", x.Cliente.Persona);
            return StatusCode(503);
        }
    }

    /// <summary>La ficha de UNO de sus contratos (plan, deducible, carencias, preexistencias, quiénes están), al desplegarlo en el cajón.</summary>
    [HttpGet]
    public async Task<IActionResult> ContratoFicha(Guid caseCode, string region, string producto, int numero, int? persona = null)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        if (numero <= 0) return NoContent();
        var quien = persona ?? x.Cliente.Persona;
        if (!x.Cliente.Fichas.Contains(quien)) return NoContent();   // solo sus propias fichas de Armonix
        using var cts = Limite(ct, 40);
        try
        {
            var otra = await HttpContext.RequestServices.GetRequiredService<FichaAfiliadoService>()
                .ResolverAsync(null, numero.ToString(), producto, region, quien, cts.Token);
            if (otra == null || otra.PacienteEsBeneficiario != true) return NoContent();
            var esElDeLaFicha = x.Fila != null && !x.Contrata && x.Fila.C.Numero == numero
                                && string.Equals(producto, x.Fila.C.Producto, StringComparison.OrdinalIgnoreCase)
                                && string.Equals(region, x.Fila.C.Region, StringComparison.OrdinalIgnoreCase);
            var deLaFicha = esElDeLaFicha || x.Fila == null || x.Contrata ? null : await FichaAsync(x.Cliente, x.Fila, false, cts.Token);
            return await ParteAsync("_ContratoFicha", new ContratoFichaVm(otra, deLaFicha, DateTime.Today, false, esElDeLaFicha,
                deLaFicha == null ? new List<string>() : RecorridoContratosService.Diferencias(otra, deLaFicha, DateTime.Today)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "[Atención] No se pudo leer el contrato {Producto} {Numero} de la persona {Persona}.", producto, numero, quien);
            return StatusCode(503);
        }
    }

    /// <summary>La frase de los contratos: cuántos tiene, cuántos activos y desde cuándo está cubierto sin cortes.</summary>
    private static string DecirContratos(RecorridoContratos r)
    {
        var salud = r.Filas.Where(f => f.Clase == "salud").ToList();
        var activos = salud.Where(f => f.Abierto).ToList();
        string F(DateTime d) => d.ToString("dd/MM/yyyy");
        var cuales = string.Join(", ", activos.Select(a => $"{a.NombreDelPlan} (contrato {a.C.Numero}, desde el {F(a.Desde)})"));
        var cuantos = activos.Count == 1 ? "1 contrato de salud activo" : $"{activos.Count} contratos de salud activos";
        var s = activos.Count == 0 ? $"Hoy no tiene un contrato de salud activo ({salud.Count} anteriores)." : $"Tiene {cuantos}: {cuales}.";
        if (activos.Count > 0 && r.SinInterrupcionDesde is DateTime sin) s += $" Está cubierto sin cortes desde el {F(sin)}.";
        return s;
    }

    // ── Liquidaciones (el historial del paciente en Armonix, 12 meses) ───────────────────────────────────

    private Task<HistorialPaciente?> HistorialAsync(int persona, CancellationToken ct, bool forzar = false) =>
        Servicio<HistorialPacienteService>() is { } h
            ? h.DelPacienteAsync(persona, null, Array.Empty<string>(), Array.Empty<FacturaDelSobre>(), ct, forzar)
            : Task.FromResult<HistorialPaciente?>(null);

    /// <summary>La liquidación de un reclamo en PDF (la carta que recibe el afiliado). El servicio comprueba que el reclamo sea de la persona.</summary>
    [HttpGet]
    public async Task<IActionResult> LiquidacionPdf(Guid caseCode, long reclamo, int alcance)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null || Servicio<LiquidacionPdfService>() is not { } servicio || reclamo <= 0 || alcance < 0) return NotFound();
        using var cts = Limite(ct, 60);
        try
        {
            byte[]? pdf = null;
            foreach (var ficha in x.Cliente.Fichas.OrderByDescending(f => f == x.Cliente.Persona))
                if ((pdf = await servicio.DelPacienteAsync(ficha, reclamo, alcance, cts.Token)) != null) break;
            if (pdf == null) return NotFound("Armonix no devolvió la liquidación de este reclamo.");
            var cd = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("inline");
            cd.SetHttpFileName($"Liquidacion-{reclamo}-{alcance}.pdf");
            Response.Headers["Content-Disposition"] = cd.ToString();
            Response.Headers["Cache-Control"] = "private, max-age=1800";
            return File(pdf, "application/pdf");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "[Atención] No se pudo traer la liquidación {Reclamo}-{Alcance}.", reclamo, alcance);
            return StatusCode(503, "Armonix no respondió.");
        }
    }

    // ── Sobres (sus reembolsos de 12 meses: documentos, ticket y lo que pasó en Zendesk) ──────────────────

    /// <summary>Los sobres de la persona, por todas sus fichas. Null si el servicio no está activo o el broker no responde.</summary>
    private async Task<DocumentosPrevios?> SobresAsync(Contexto x, CancellationToken ct, bool forzar = false)
    {
        if (Servicio<DocumentosPreviosService>() is not { } docs) return null;
        HistorialPaciente? historial = null;
        try { historial = await HistorialAsync(x.Cliente.Persona, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        { _log.LogWarning(ex, "[Atención] Sin historial para los sobres de la persona {Persona}.", x.Cliente.Persona); }
        return await docs.DelPacienteAsync(x.Cliente.Fichas, null, historial, ct, forzar);
    }

    /// <summary>Un documento de un sobre de la persona (soporte o factura, de M-Files), para el visor.</summary>
    [HttpGet]
    public async Task<IActionResult> SoportePrevio(Guid caseCode, string sobre, int n)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null || Servicio<DocumentosPreviosService>() is not { } docs || string.IsNullOrWhiteSpace(sobre)) return NotFound();
        (byte[] Bytes, string Nombre)? r;
        try { r = await docs.AbrirSoporteAsync(x.Cliente.Fichas, sobre, n, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "[Atención] M-Files no devolvió el documento {N} del sobre {Sobre}.", n, sobre);
            return StatusCode(502, "M-Files no respondió: vuelve a intentar.");
        }
        if (r == null) return NotFound("El documento no es de un sobre de este cliente o ya no está en M-Files.");
        return ServirArchivo(r.Value.Bytes, r.Value.Nombre);
    }

    /// <summary>El ticket de Zendesk del sobre, solo si el sobre es de la persona: null si no es suyo, 0 si no tiene ticket.</summary>
    private async Task<long?> TicketDeSobreAsync(Contexto x, string sobre, CancellationToken ct)
    {
        var numero = sobre.Trim();
        var d = await SobresAsync(x, ct);
        if (d == null || !d.Sobres.Any(s => s.NumeroSobre.Equals(numero, StringComparison.OrdinalIgnoreCase))) return null;
        var t = await HttpContext.RequestServices.GetRequiredService<VinculoSobreService>().TicketsDeSobresAsync(new[] { numero }, ct);
        return t.TryGetValue(numero, out var tk) ? tk.Ticket : 0;
    }

    /// <summary>Lo que pasó con el reembolso de un sobre (su ticket de Zendesk): notas, la respuesta al cliente y lo que llegó después.</summary>
    [HttpGet]
    public async Task<IActionResult> GestionSobrePrevio(Guid caseCode, string sobre, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null || string.IsNullOrWhiteSpace(sobre)) return NotFound();
        var ticket = await TicketDeSobreAsync(x, sobre, ct);
        if (ticket == null) return NotFound("El sobre no es de este cliente.");
        if (ticket == 0) return NoContent();
        var g = await HttpContext.RequestServices.GetRequiredService<VinculoSobreService>().GestionDelTicketAsync(ticket.Value, ct, forzar);
        if (g == null) return StatusCode(502, "Zendesk no respondió: vuelve a intentar.");
        ViewData["caseCode"] = caseCode;
        ViewData["sobre"] = sobre.Trim();
        ViewData["adjuntoControlador"] = "AtencionCliente";   // sus documentos los sirve AdjuntoSobrePrevio de aquí, no el de Auditoría
        return await ParteAsync("_GestionSobrePrevio", g);
    }

    /// <summary>Un documento del ticket de un sobre (la carta de la respuesta, lo que llegó después), pasando por Nexus.</summary>
    [HttpGet]
    public async Task<IActionResult> AdjuntoSobrePrevio(Guid caseCode, string sobre, long adjunto)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null || string.IsNullOrWhiteSpace(sobre)) return NotFound();
        if (await TicketDeSobreAsync(x, sobre, ct) is not long ticket || ticket == 0) return NotFound("El documento no es de un sobre de este cliente.");
        var r = await HttpContext.RequestServices.GetRequiredService<VinculoSobreService>().AbrirAdjuntoDelTicketAsync(ticket, adjunto, ct);
        if (r == null) return NotFound("El documento ya no está en Zendesk.");
        return await ServirAdjuntoAsync(r.Value, ct);
    }

    // ── Quejas (Zendesk) ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>Las quejas del cliente: por su cédula, la del titular y el contrato que muestra la ficha. Guardadas 30 min.</summary>
    private async Task<QuejasCliente?> QuejasAsync(Contexto x, CancellationToken ct, bool forzar = false)
    {
        var c = x.Cliente;
        if (Servicio<QuejasClienteService>() is not { } quejas || string.IsNullOrWhiteSpace(c.Documento)) return new QuejasCliente();
        var k = x.Contrato;
        var delContrato = x.Fila != null && c.Beneficiarios.TryGetValue(BuscadorClientesService.Clave(x.Fila.C), out var bs) ? bs : new List<BeneficiarioHallado>();
        var titular = delContrato.FirstOrDefault(b => b.EsTitular)?.Documento;
        var id = new IdentidadQuejas(c.Documento!, titular, k?.Numero, k?.Producto, k?.Region, null, null,
                                     delContrato.Select(b => b.Documento ?? "").Where(d => d.Length > 0).ToList());
        return await quejas.BuscarAsync(id, ct, forzar);
    }

    private async Task<bool> EsQuejaSuyaAsync(Contexto x, long ticket, CancellationToken ct) =>
        await QuejasAsync(x, ct) is { } r && r.Quejas.Any(q => q.Ticket == ticket);

    /// <summary>Qué pasó con una queja (su ticket de Zendesk). Se pide al abrir el cajón, queja por queja.</summary>
    [HttpGet]
    public async Task<IActionResult> QuejaDetalle(Guid caseCode, long ticket, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null || Servicio<QuejasClienteService>() == null) return NotFound();
        if (!await EsQuejaSuyaAsync(x, ticket, ct)) return NotFound("La queja no es de este cliente.");
        var g = await HttpContext.RequestServices.GetRequiredService<VinculoSobreService>().GestionDelTicketAsync(ticket, ct, forzar);
        if (g == null) return StatusCode(502, "Zendesk no respondió: vuelve a intentar.");
        ViewData["caseCode"] = caseCode;
        ViewData["ticket"] = ticket;
        ViewData["titulo"] = "Qué pasó con esta queja";
        ViewData["vacio"] = "En Zendesk no hay notas de personas ni respuesta al cliente para esta queja.";
        ViewData["adjuntoAccion"] = nameof(AdjuntoQueja);
        ViewData["adjuntoControlador"] = "AtencionCliente";
        ViewData["conInicio"] = true;   // lo que el cliente mandó al quejarse (el presupuesto, la captura)
        return await ParteAsync("_GestionSobrePrevio", g);
    }

    [HttpGet]
    public async Task<IActionResult> AdjuntoQueja(Guid caseCode, long ticket, long adjunto)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null || Servicio<QuejasClienteService>() == null) return NotFound();
        if (!await EsQuejaSuyaAsync(x, ticket, ct)) return NotFound("El documento no es de una queja de este cliente.");
        var r = await HttpContext.RequestServices.GetRequiredService<VinculoSobreService>().AbrirAdjuntoDelTicketAsync(ticket, adjunto, ct);
        if (r == null) return NotFound("El documento ya no está en Zendesk.");
        return await ServirAdjuntoAsync(r.Value, ct);
    }

    // ── Crédito de farmacia ──────────────────────────────────────────────────────────────────────────────

    // ── Crédito de farmacia: la MISMA ventana de Auditoría (_CreditoFarmacia, aud-credito-farmacia.js), con la frase arriba ──

    /// <summary>Lo que el crédito le despachó y le negó en 12 meses. Sin sobre con el que cruzar: va todo, sin coincidencias.</summary>
    [HttpGet]
    public async Task<IActionResult> CreditoFarmacia(Guid caseCode, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        if (Servicio<CreditoFarmaciaService>() is not { } credito) return NoContent();
        using var cts = Limite(ct, 45);
        try
        {
            var c = x.Cliente;
            var compras = await credito.DelPacienteAsync(c.Persona, c.TipoDocumento == "C.I." ? c.Documento : null, cts.Token, forzar);
            if (compras == null) return StatusCode(503);
            var r = CreditoFarmaciaService.Cruzar(compras.Value.Compras, compras.Value.SinDespachar,
                                                  CreditoFarmaciaService.LeerDocumentos(Array.Empty<string?>()), DateTime.Today, compras.Value.Leido);
            ViewData["caseCode"] = caseCode;
            if (Servicio<LiquidacionPdfService>() != null) ViewData["liqUrl"] = Url.Action(nameof(LiquidacionPdf), new { caseCode });
            var pagado = r.Compras.Where(k => k.Despachada).Sum(k => k.Cubierto ?? 0);
            var decir = r.Compras.Count == 0 ? "No ha usado el crédito de farmacia en los últimos 12 meses."
                : $"En los últimos 12 meses usó el crédito {r.Compras.Count} {(r.Compras.Count == 1 ? "vez" : "veces")}: {r.Despachos} con venta por crédito "
                  + $"(Saludsa pagó {ReembolsoDeLlamada.Usd(pagado)}) y {r.Negativas} con alguna medicina negada. Cada negativa dice abajo su motivo.";
            return await ParteAsync("_CreditoFarmacia", r, decir);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(503); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[Atención] Crédito de farmacia no leído de la persona {Persona}.", x.Cliente.Persona);
            return StatusCode(503);
        }
    }

    // ── Formulario de visaciones (la declaración de salud del contrato que muestra la ficha) ─────────────

    [HttpGet]
    public async Task<IActionResult> Visacion(Guid caseCode, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        var declaracion = Servicio<DeclaracionSaludService>();
        var zendesk = Servicio<VisacionZendeskService>();
        if ((declaracion == null && zendesk == null) || x.Fila == null || x.Contrata || x.Contrato is not { } k) return NoContent();
        using var cts = Limite(ct, 40);
        FichaAfiliado? ficha;
        try { ficha = await FichaAsync(x.Cliente, x.Fila, false, cts.Token); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { ficha = null; }
        if (ficha?.PacienteNumero is not int paciente) return ficha == null ? StatusCode(503) : NoContent();

        // A la vez: las tablas del contrato, sus tickets de visación y los de la persona en otros contratos. Lo que falle llega null.
        var nombres = ficha.Beneficiarios.Select(b => b.Nombre ?? "").Where(n => n.Length > 0).ToList();
        var tTablas = declaracion != null ? declaracion.DelContratoAsync(k.Region, k.Producto, k.Numero, cts.Token, forzar) : Task.FromResult<DeclaracionContrato?>(null);
        var tZendesk = zendesk != null ? zendesk.DelContratoAsync(k.Producto, k.Numero, nombres, cts.Token, forzar) : Task.FromResult<List<TicketVisacionLeido>?>(null);
        var tOtras = zendesk != null ? zendesk.DeOtrosContratosAsync(ficha.PacienteCedula, k.Numero, cts.Token, forzar)
                                     : Task.FromResult<(List<TicketVisacionLeido> Leidos, int Total)?>(null);
        DeclaracionContrato? tablas = null;
        List<TicketVisacionLeido>? delContrato = null;
        (List<TicketVisacionLeido> Leidos, int Total)? otras = null;
        try { tablas = await tTablas; }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _log.LogWarning(ex, "[Atención] No se pudo leer el formulario de visaciones en las tablas."); }
        try { delContrato = await tZendesk; }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _log.LogWarning(ex, "[Atención] No se pudo leer el ticket de visación en Zendesk."); }
        try { otras = await tOtras; }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _log.LogWarning(ex, "[Atención] No se pudieron buscar las visaciones en otros contratos."); }
        // Sin formulario en las tablas y sin respuesta de Zendesk no se sabe si el contrato tiene declaración.
        if (delContrato == null && tablas is not { TieneFormulario: true } || tablas == null && delContrato is { Count: 0 }) return StatusCode(503);

        var porPersona = ficha.Beneficiarios.Where(b => !string.IsNullOrWhiteSpace(b.Nombre)).GroupBy(b => b.PersonaNumero).ToDictionary(g => g.Key, g => g.First().Nombre!);
        var vm = VisacionVM.Armar(caseCode, $"{k.Producto} {k.Numero}", tablas, paciente, ficha.PacienteNombre, delContrato, otras?.Leidos, otras?.Total ?? 0, porPersona);
        if (vm == null) return StatusCode(503);
        if (!vm.NoEncontrado)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            vm.DetalleCaso = VisacionVM.Describir(k.Producto, k.Numero.ToString(inv), ficha.CodigoPlanInterno, ficha.VersionPlan);
            // Cómo se relaciona cada contrato de las otras declaraciones con el de la ficha: de los contratos que ya se leyeron.
            vm.Relacionar(x.Cliente.Recorrido.Filas.Where(f => f.Clase == "salud").GroupBy(f => f.C.Numero).Select(g => g.First())
                .Select(f => new VisacionVM.ContratoDelPaciente(f.C.Numero, VisacionVM.Describir(f.C.Producto, f.C.Numero.ToString(inv), f.C.CodigoPlan, f.C.VersionPlan),
                                                               f.Desde, f.Hasta, f.C.Numero == k.Numero, f.EsTitular ? null : f.Relacion.ToLowerInvariant()))
                .ToList());
        }
        return await ParteAsync("_Visacion", vm, vm.NoEncontrado || vm.CasoSinDeclaracion
            ? "Para este contrato no hay una declaración de salud registrada. Si pregunta por una preexistencia o una negativa por preexistencia, lo revisa Auditoría Médica."
            : "Al contratar firmó una declaración de salud (está abajo). Si pregunta por una preexistencia o una negativa por preexistencia, lo revisa Auditoría Médica: no le confirme diagnósticos por teléfono.");
    }

    /// <summary>Un documento de un ticket de visación, solo si el ticket es del contrato de la ficha o de la persona (por su cédula).</summary>
    [HttpGet]
    public async Task<IActionResult> AdjuntoVisacion(Guid caseCode, long ticket, long adjunto)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null || x.Contrato is not { } k) return NotFound();
        var vinculo = HttpContext.RequestServices.GetRequiredService<VinculoSobreService>();
        var tickets = await vinculo.TicketsDeVisacionAsync(k.Producto, k.Numero, ct);
        if (tickets == null || !tickets.Any(t => t.Ticket == ticket))
            tickets = await vinculo.TicketsDeVisacionPorCedulaAsync(x.Cliente.TipoDocumento == "C.I." ? x.Cliente.Documento : null, ct);
        if (tickets == null || !tickets.Any(t => t.Ticket == ticket)) return NotFound("El documento no es del ticket de visación de este contrato ni de este cliente.");
        var r = await vinculo.AbrirAdjuntoDelTicketAsync(ticket, adjunto, ct);
        if (r == null) return NotFound("El documento ya no está en Zendesk.");
        return await ServirAdjuntoAsync(r.Value, ct);
    }

    // ── Servir documentos (las mismas reglas de Auditoría: solo PDF e imágenes van en línea) ─────────────

    private static readonly HashSet<string> TiposEnLinea = new(StringComparer.OrdinalIgnoreCase)
    { "application/pdf", "image/png", "image/jpeg", "image/gif", "image/webp", "image/bmp", "image/tiff" };

    private IActionResult ServirArchivo(byte[] bytes, string nombre)
    {
        var tipo = Path.GetExtension(nombre).TrimStart('.').ToLowerInvariant() switch
        {
            "pdf" => "application/pdf", "jpg" or "jpeg" => "image/jpeg", "png" => "image/png", "gif" => "image/gif",
            "webp" => "image/webp", "bmp" => "image/bmp", "tif" or "tiff" => "image/tiff", _ => "application/octet-stream"
        };
        var enLinea = TiposEnLinea.Contains(tipo);
        var cd = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue(enLinea ? "inline" : "attachment");
        cd.SetHttpFileName(nombre);
        Response.Headers["Content-Disposition"] = cd.ToString();
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (tipo != "application/pdf") Response.Headers["Content-Security-Policy"] = "sandbox";
        Response.Headers["Cache-Control"] = "private, max-age=1800";
        return File(bytes, enLinea ? tipo : "application/octet-stream");
    }

    /// <summary>Un adjunto de Zendesk lo subió un tercero: solo PDF e imágenes van en línea; lo demás se descarga, sin adivinar el tipo.</summary>
    private async Task<IActionResult> ServirAdjuntoAsync((HttpResponseMessage Respuesta, string Tipo, string Nombre) adj, CancellationToken ct)
    {
        var (resp, tipo, nombre) = adj;
        HttpContext.Response.RegisterForDispose(resp);
        var limpio = (tipo ?? "").Split(';')[0].Trim();
        var enLinea = TiposEnLinea.Contains(limpio);
        var cd = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue(enLinea ? "inline" : "attachment");
        cd.SetHttpFileName(nombre);
        Response.Headers["Content-Disposition"] = cd.ToString();
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (limpio != "application/pdf") Response.Headers["Content-Security-Policy"] = "sandbox";
        Response.Headers["Cache-Control"] = "private, max-age=1800";
        return File(await resp.Content.ReadAsStreamAsync(ct), enLinea ? limpio : "application/octet-stream");
    }
}
