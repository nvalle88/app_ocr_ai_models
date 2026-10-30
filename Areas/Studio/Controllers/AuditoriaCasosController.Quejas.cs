using app_ocr_ai_models.Services.Afiliado;
using app_tramites.Models.ModelAi;
using app_tramites.Services.Ai;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// Las quejas del cliente en Zendesk (QuejasClienteService): el chip y el cajón «Quejas» del caso. Se cargan por partes:
// · al abrir el caso, en segundo plano como los demás chips: las búsquedas (cédula del paciente, del titular y el contrato);
// · al abrir el cajón, queja por queja: lo que pasó con cada una (su conversación en Zendesk), con «Reintentar» si falla.
// =============================================================================
public sealed partial class AuditoriaCasosController
{
    /// <summary>
    /// El chip y el cajón «Quejas»; sin quejas en el periodo, solo el chip «No se detectaron quejas». 204 si no está activo o el
    /// paciente no tiene cédula; 503 si Zendesk no respondió (la pantalla ofrece «Reintentar»; forzar = sin lo guardado).
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Quejas(Guid caseCode, bool forzar = false)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_quejas == null) return NoContent();
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return NotFound();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(40));
        QuejasCliente? r;
        try { r = await QuejasDelCasoAsync(caso, cts.Token, forzar); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(503); }
        if (r == null) return StatusCode(503);
        if (!r.Buscada) return NoContent();
        ViewData["caseCode"] = caseCode;
        return PartialView("_Quejas", r);
    }

    /// <summary>Las quejas del paciente del caso: su cédula, la de su titular y su contrato (número, producto y región). Guardadas 30 min.</summary>
    private async Task<QuejasCliente?> QuejasDelCasoAsync(ProcessCase caso, CancellationToken ct, bool forzar = false)
    {
        var f = LeerFicha(caso);
        if (_quejas == null || f == null || f.PacientePorIdentificar || string.IsNullOrWhiteSpace(f.PacienteCedula)) return new QuejasCliente();
        // El sobre del caso y su ticket: para marcar la queja que habla de ESTE reembolso.
        var sobre = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre")?.Trim();
        long? ticketSobre = null;
        if (!string.IsNullOrWhiteSpace(sobre) && (await _vinculo.TicketsDeSobresAsync(new[] { sobre }, ct)).TryGetValue(sobre, out var t)) ticketSobre = t.Ticket;
        var k = ContratoDeFicha(f);
        // Las personas del contrato (Cl05 de la ficha): un ticket del contrato sin producto o región entra solo si es de una de ellas.
        var personas = f.Beneficiarios.Select(b => b.Cedula ?? "").Append(f.TitularCedula ?? "").Where(c => c.Length > 0).ToList();
        var id = new IdentidadQuejas(f.PacienteCedula!, f.TitularCedula, k?.Numero, k?.Producto, k?.Region, sobre, ticketSobre, personas);
        return await _quejas.BuscarAsync(id, ct, forzar);
    }

    /// <summary>¿El ticket es una de las quejas de este cliente? (lo que ya se buscó para el chip, guardado 30 min).</summary>
    private async Task<bool> EsQuejaDelCasoAsync(Guid caseCode, long ticket, CancellationToken ct)
    {
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return false;
        var r = await QuejasDelCasoAsync(caso, ct);
        return r != null && r.Quejas.Any(q => q.Ticket == ticket);
    }

    /// <summary>
    /// Qué pasó con una queja: las notas de personas, la respuesta al cliente y lo que llegó después (su ticket de Zendesk). Se pide
    /// al abrir el cajón, queja por queja (aud-quejas.js). 502 si Zendesk no respondió: el cajón ofrece «Reintentar».
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> QuejaDetalle(Guid caseCode, long ticket, bool forzar = false)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_quejas == null) return NotFound();
        var ct = HttpContext.RequestAborted;
        if (!await EsQuejaDelCasoAsync(caseCode, ticket, ct)) return NotFound("La queja no es de este cliente.");
        var g = await _vinculo.GestionDelTicketAsync(ticket, ct, forzar);
        if (g == null) return StatusCode(502, "Zendesk no respondió: vuelve a intentar.");
        ViewData["caseCode"] = caseCode;
        ViewData["ticket"] = ticket;
        ViewData["titulo"] = "Qué pasó con esta queja";
        ViewData["vacio"] = "En Zendesk no hay notas de personas ni respuesta al cliente para esta queja.";
        ViewData["adjuntoAccion"] = nameof(AdjuntoQueja);
        return PartialView("_GestionSobrePrevio", g);
    }

    /// <summary>Un documento del ticket de una queja (la respuesta, lo que mandó el cliente), pasando por Nexus.</summary>
    [HttpGet]
    public async Task<IActionResult> AdjuntoQueja(Guid caseCode, long ticket, long adjunto)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_quejas == null) return NotFound();
        var ct = HttpContext.RequestAborted;
        if (!await EsQuejaDelCasoAsync(caseCode, ticket, ct)) return NotFound("El documento no es de una queja de este cliente.");
        var r = await _vinculo.AbrirAdjuntoDelTicketAsync(ticket, adjunto, ct);
        if (r == null) return NotFound("El documento ya no está en Zendesk.");
        return await ServirAdjuntoAsync(r.Value, ct);
    }
}
