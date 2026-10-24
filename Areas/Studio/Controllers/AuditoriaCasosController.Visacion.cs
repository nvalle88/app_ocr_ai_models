using app_ocr_ai_models.Areas.Studio.Models;
using app_ocr_ai_models.Services.Afiliado;
using app_tramites.Models.ModelAi;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// El formulario de visaciones del contrato del caso: lo que el cliente declaró al contratar (las tablas, desde jul-2025, o el
// PDF firmado del ticket de visación de Zendesk, para los contratos anteriores), sus documentos y lo que escribió quien visó.
// El chip y su panel, los documentos (se abren en el visor del caso, sin ir a Zendesk) y el texto que reciben el dictamen, el
// chat y la carta. Si no hay nada, no se dice nada.
// =============================================================================
public sealed partial class AuditoriaCasosController
{
    /// <summary>El contrato del caso como lo busca el formulario: región, producto y número. Null si la ficha no lo tiene.</summary>
    private static (string Region, string Producto, int Numero)? ContratoDeFicha(FichaAfiliado? f)
    {
        if (f == null || string.IsNullOrWhiteSpace(f.Region) || string.IsNullOrWhiteSpace(f.Producto)) return null;
        return int.TryParse(new string((f.NumeroContrato ?? "").Where(char.IsDigit).ToArray()), out var n) && n > 0
            ? (f.Region!, f.Producto!, n) : null;
    }

    /// <summary>Los beneficiarios del contrato en Armonix: por si el PDF de la declaración no trae su cabecera.</summary>
    private static List<string> NombresDelContrato(FichaAfiliado f) =>
        f.Beneficiarios.Select(b => b.Nombre ?? "").Where(n => n.Length > 0).ToList();

    /// <summary>Los mismos, por número de persona: las tablas del formulario no traen nombres.</summary>
    private static Dictionary<int, string> NombresPorPersona(FichaAfiliado f) =>
        f.Beneficiarios.Where(b => !string.IsNullOrWhiteSpace(b.Nombre)).GroupBy(b => b.PersonaNumero).ToDictionary(g => g.Key, g => g.First().Nombre!);

    /// <summary>Las tablas y el ticket de Zendesk a la vez. Lo que falle llega null (la tabla, o Zendesk).</summary>
    private async Task<(DeclaracionContrato? Tablas, List<TicketVisacionLeido>? Zendesk)> LeerVisacionAsync(
        FichaAfiliado ficha, (string Region, string Producto, int Numero) k, CancellationToken ct, bool forzar = false)
    {
        var tablas = _declaracion != null ? _declaracion.DelContratoAsync(k.Region, k.Producto, k.Numero, ct, forzar) : Task.FromResult<DeclaracionContrato?>(null);
        var zendesk = _visacionZendesk != null ? _visacionZendesk.DelContratoAsync(k.Producto, k.Numero, NombresDelContrato(ficha), ct, forzar)
                                               : Task.FromResult<List<TicketVisacionLeido>?>(null);
        DeclaracionContrato? t = null;
        List<TicketVisacionLeido>? z = null;
        try { t = await tablas; }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _logger.LogWarning(ex, "No se pudo leer el formulario de visaciones en las tablas."); }
        try { z = await zendesk; }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _logger.LogWarning(ex, "No se pudo leer el ticket de visación en Zendesk."); }
        return (t, z);
    }

    // GET /Studio/AuditoriaCasos/Visacion?caseCode=&forzar= — el formulario de visaciones del contrato, en segundo plano al abrir
    // el caso: el chip y su panel. 204 si no hay nada (ni tablas ni ticket) o el paciente no está identificado; 503 si no se pudo
    // leer ninguna de las dos fuentes (la pantalla ofrece «Reintentar»). forzar = el ↻ del chip: vuelve a leer sin lo guardado.
    [HttpGet]
    public async Task<IActionResult> Visacion(Guid caseCode, bool forzar = false)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_declaracion == null && _visacionZendesk == null) return NoContent();
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return NotFound();
        var ficha = LeerFicha(caso);
        if (ficha?.PacienteNumero is not int paciente || ficha.PacientePorIdentificar || ContratoDeFicha(ficha) is not { } k) return NoContent();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(40));
        var (tablas, zendesk) = await LeerVisacionAsync(ficha, k, cts.Token, forzar);
        // Sin formulario en las tablas y sin respuesta de Zendesk no se sabe si hay declaración: «Reintentar», no silencio.
        if (zendesk == null && tablas is not { TieneFormulario: true }) return StatusCode(503);
        var vm = VisacionVM.Armar(caseCode, $"{k.Producto} {k.Numero}", tablas, paciente, ficha.PacienteNombre, zendesk, NombresPorPersona(ficha));
        return vm == null ? NoContent() : PartialView("_Visacion", vm);
    }

    // GET /Studio/AuditoriaCasos/AdjuntoVisacion?caseCode=&ticket=&adjunto= — un documento del ticket de visación, para el visor del
    // caso. Pasa por el servidor (el token no sale al navegador) y SOLO si el ticket es de visación del contrato de este caso.
    [HttpGet]
    public async Task<IActionResult> AdjuntoVisacion(Guid caseCode, long ticket, long adjunto)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null || ContratoDeFicha(LeerFicha(caso)) is not { } k) return NotFound();
        var tickets = await _vinculo.TicketsDeVisacionAsync(k.Producto, k.Numero, ct);
        if (tickets == null || !tickets.Any(t => t.Ticket == ticket)) return NotFound("El documento no es del ticket de visación de este contrato.");
        var r = await _vinculo.AbrirAdjuntoDelTicketAsync(ticket, adjunto, ct);
        if (r == null) return NotFound("El documento ya no está en Zendesk.");
        return await ServirAdjuntoAsync(r.Value, ct);   // la miniatura y el visor no vuelven a Zendesk (caché de 30 min)
    }

    /// <summary>El formulario de visaciones para el modelo (dictamen, chat y carta). Null si no hay nada que decir.</summary>
    private async Task<string?> TextoDeclaracionAsync(ProcessCase caso, CancellationToken ct)
    {
        var ficha = LeerFicha(caso);
        if (ficha?.PacienteNumero is not int paciente || ficha.PacientePorIdentificar || ContratoDeFicha(ficha) is not { } k) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(40));
        var (tablas, zendesk) = await LeerVisacionAsync(ficha, k, cts.Token);
        if (zendesk == null && tablas is not { TieneFormulario: true })
            return "## Formulario de visaciones del contrato\n- No se pudo leer el formulario de visaciones: no afirmes nada sobre lo declarado al contratar.";
        var vm = VisacionVM.Armar(caso.CaseCode, $"{k.Producto} {k.Numero}", tablas, paciente, ficha.PacienteNombre, zendesk, NombresPorPersona(ficha));
        if (vm == null) return null;
        var partes = new List<string>();
        if (DeclaracionSaludService.TextoParaModelo(tablas, paciente) is { } t) partes.Add(t);
        if (vm.Ticket != null) partes.Add(DeclaracionSaludService.TextoZendeskParaModelo(vm.Ticket, vm.Vista is { Fuente: "pdf" } ? vm.Vista : null));
        foreach (var otro in vm.OtrosTickets) partes.Add(DeclaracionSaludService.TextoZendeskParaModelo(otro, null));
        return partes.Count == 0 ? null
            : "## Formulario de visaciones del contrato (la declaración de salud que firmó el cliente al contratar, y su visación)\n" + string.Join("\n", partes);
    }
}
