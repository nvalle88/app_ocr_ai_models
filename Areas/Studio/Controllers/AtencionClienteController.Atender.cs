using app_ocr_ai_models.Services.Afiliado;
using app_ocr_ai_models.Services.Atencion;
using Microsoft.AspNetCore.Mvc;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// INICIAR LA ATENCIÓN. Entre «Buscar cliente» y la ficha de análisis hay un paso: el asesor elige QUÉ va a atender.
//   · La pantalla «Atender» muestra a la persona y sus tickets de Zendesk (los de su cédula, 90 días), cada uno completo al
//     abrirlo (campos, notas internas y públicas, documentos). «Atender este ticket» —o «Atender sin ticket»— abre la ficha.
//   · Desde ahí la ficha queda atada a ese ticket: es la atención. Arriba de la ficha solo va ese ticket (con su detalle a un
//     clic y «Cambiar de ticket»), no la lista. Quién atiende qué ticket se anota en la bitácora de seguridad (hasta que exista
//     atencion.Atencion) y, si otro asesor atiende el mismo, se avisa.
// =============================================================================
public sealed class AtenderVm
{
    public ClienteHallado Cliente { get; init; } = default!;
    public FilaRecorrido? Fila { get; init; }
    public bool Contrata { get; init; }
    public string? Texto { get; init; }
    public Guid Llave { get; init; }
    /// <summary>La ficha de análisis sin ticket (el ticket elegido se agrega a esta dirección).</summary>
    public string UrlFicha { get; init; } = "";
    public string UrlSinTicket { get; init; } = "";
}

public sealed partial class AtencionClienteController
{
    /// <summary>La pantalla para elegir qué se atiende: la persona y sus tickets de Zendesk.</summary>
    [HttpGet]
    public async Task<IActionResult> Atender(int persona, string? q, int? contrato = null, bool cambiar = false, CancellationToken ct = default)
    {
        ClienteHallado? c;
        try { c = await ClienteAsync(persona, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[Atención] No se pudo abrir la persona {Persona} para atenderla.", persona);
            return RedirectToAction(nameof(Index), new { q, volver = true });
        }
        if (c == null) return RedirectToAction(nameof(Index), new { q });
        // Ya la está atendiendo (eligió un ticket, o «sin ticket», y no cerró la atención): vuelve a su atención.
        if (!cambiar && await HttpContext.RequestServices.GetRequiredService<AtencionesService>().AbiertaAsync(User.Identity?.Name, c.Persona, ct) is { } abierta)
            return RedirectToAction(nameof(Cliente), new { persona, q, contrato });
        // Sin ticket de Zendesk activo en este ambiente no hay nada que elegir: directo a la ficha.
        if (Servicio<LlamadaZendeskService>() == null) return RedirectToAction(nameof(Cliente), new { persona, q, contrato });
        var (fila, contrata) = ContratoDe(c, contrato ?? 0);
        return View(new AtenderVm
        {
            Cliente = c, Fila = fila, Contrata = contrata, Texto = q, Llave = LlaveDe(c.Persona, fila?.C.Numero ?? 0),
            UrlFicha = Url.Action(nameof(Cliente), new { persona = c.Persona, q, contrato })!,
            UrlSinTicket = Url.Action(nameof(Cliente), new { persona = c.Persona, q, contrato, ticket = 0 })!,
        });
    }

    /// <summary>El ticket que se atiende, arriba de la ficha: su cabecera; el detalle completo se pide al abrirlo.</summary>
    [HttpGet]
    public async Task<IActionResult> Atencion(Guid caseCode, long? ticket = null, bool forzar = false, bool sin = false, long? atencion = null)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        var servicio = HttpContext.RequestServices.GetRequiredService<AtencionesService>();
        // Una atención de la lista que ya no está en curso (cerrada, vencida o de otro asesor): se muestra como quedó; no se cierra
        // ni se cambia de ticket, y «Atender de nuevo» la retoma con el mismo ticket (eso sí crea la atención nueva).
        var vista = atencion is long aid ? await servicio.PorIdAsync(aid, ct) : null;
        if (vista != null && (vista.Persona == x.Cliente.Persona || x.Cliente.Fichas.Contains(vista.Persona)))
        {
            ViewData["vista"] = true;
            ViewData["urlRetomar"] = Url.Action(nameof(Cliente), new { persona = x.Cliente.Persona, contrato = vista.Contrato ?? x.Contrato?.Numero, ticket = vista.Ticket ?? 0 });
            ViewData["urlCerrar"] = null;
            ViewData["urlAtender"] = null;
        }
        else
        {
            vista = null;
            ViewData["urlAtender"] = Url.Action(nameof(Atender), new { persona = x.Cliente.Persona, contrato = x.Contrato?.Numero, cambiar = true });
            ViewData["urlCerrar"] = ticket != null || sin ? Url.Action(nameof(CerrarAtencion), new { caseCode, ticket = ticket ?? 0 }) : null;
        }
        ViewData["llave"] = caseCode;
        ViewData["contratos"] = ContratosDe(x);
        ViewData["sinTicket"] = sin;
        ViewData["urlIniciar"] = Url.Action(nameof(Atender), new { persona = x.Cliente.Persona, contrato = x.Contrato?.Numero });
        var at = vista ?? await servicio.AbiertaAsync(User.Identity?.Name, x.Cliente.Persona, ct);
        ViewData["atencion"] = at;
        if (ticket is not long tk) return PartialView("_AtencionTicket", new LlamadaVm { Llave = caseCode });
        if (Servicio<LlamadaZendeskService>() is not { } zd) return NoContent();
        using var cts = Limite(ct, 20);
        var (t, error) = await zd.TicketAsync(tk, cts.Token, forzar);
        if (t == null && error == "Zendesk no respondió.") return StatusCode(503);
        if (t != null && !TicketEsDe(x, t)) { t = null; error = $"El ticket #{tk} no es de esta persona."; }
        var otros = await HttpContext.RequestServices.GetRequiredService<AtencionesService>().OtrosEnTicketAsync(tk, User.Identity?.Name, cts.Token);
        if (otros.Count == 0) otros = await _historial.OtrosEnTicketAsync(tk, User.Identity?.Name, 3, cts.Token);
        return PartialView("_AtencionTicket", new LlamadaVm
        {
            Tickets = t == null ? new() : new() { t }, Atendiendo = tk, OtrosEnNexus = otros, Error = error, Llave = caseCode,
        });
    }

    /// <summary>Cerrar la atención: el ticket deja de estar atado a esta persona para este asesor; vuelve a Buscar cliente.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CerrarAtencion(Guid caseCode, long ticket = 0)
    {
        var x = await ContextoAsync(caseCode, HttpContext.RequestAborted);
        if (x == null) return NotFound();
        await _historial.FinAsync(ticket, x.Cliente.Persona);
        await HttpContext.RequestServices.GetRequiredService<AtencionesService>().CerrarAsync(User.Identity?.Name, x.Cliente.Persona, HttpContext.RequestAborted);
        return RedirectToAction(nameof(Index));
    }

    /// <summary>Las preexistencias de la ficha (chip y panel), cuando la página salió sin esperar a Armonix.</summary>
    [HttpGet]
    public async Task<IActionResult> PreexFicha(Guid caseCode)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x?.Fila == null) return NoContent();
        using var cts = Limite(ct, 25);
        var f = await FichaAsync(x.Cliente, x.Fila, x.Contrata, cts.Token);
        if (f == null) return StatusCode(503);
        if (x.Contrata || f.PacienteEsBeneficiario == false) return NoContent();
        ViewData["llave"] = caseCode;
        return PartialView("_PreexFicha", f);
    }

    /// <summary>El contrato del ticket, si la persona lo tiene: la ficha se abre con ese contrato.</summary>
    private async Task<int?> ContratoDelTicketAsync(ClienteHallado c, long ticket, CancellationToken ct)
    {
        if (Servicio<LlamadaZendeskService>() is not { } zd) return null;
        var (t, _) = await zd.TicketAsync(ticket, ct);
        return t?.Contrato is int k && c.Salud.Concat(c.SaludContratada).Any(f => f.C.Numero == k) ? k : null;
    }
}
