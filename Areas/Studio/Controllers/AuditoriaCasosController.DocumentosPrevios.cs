using app_ocr_ai_models.Services.Sobres;
using app_tramites.Models.ModelAi;
using app_tramites.Services.Ai;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// Los soportes que el paciente envió en sus sobres de los últimos 90 días (DocumentosPreviosService): el chip y el cajón del
// caso, cada soporte en el visor (desde M-Files, sin las facturas) y el aviso para el dictamen y el chat, para que no pidan
// devolver un documento que el cliente ya mandó.
// =============================================================================
public sealed partial class AuditoriaCasosController
{
    /// <summary>Los sobres anteriores del paciente del caso con soportes. Null si no hay paciente o el broker no responde.</summary>
    private async Task<DocumentosPrevios?> LeerDocumentosPreviosAsync(ProcessCase caso, CancellationToken ct, bool forzar = false)
    {
        if (_documentosPrevios == null || LeerFicha(caso) is not { PacienteNumero: int persona, PacientePorIdentificar: not true }) return null;
        HistorialPaciente? historial = null;
        try { historial = await LeerHistorialAsync(caso, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        { _logger.LogWarning(ex, "Sin historial para los documentos anteriores de {CaseCode}.", caso.CaseCode); }
        return await _documentosPrevios.DelPacienteAsync(persona, OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre"),
                                                         historial?.Atenciones, ct, forzar);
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
        var d = await LeerDocumentosPreviosAsync(caso, cts.Token, forzar);
        if (d == null) return LeerFicha(caso)?.PacienteNumero is int ? StatusCode(503) : NoContent();
        if (d.Sobres.Count == 0) return NoContent();
        ViewData["caseCode"] = caseCode;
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
        var r = await _documentosPrevios.AbrirSoporteAsync(persona, sobre, n, ct);
        if (r == null) return NotFound("El documento no es de un sobre de este paciente o ya no está en M-Files.");
        return ServirArchivo(r.Value.Bytes, r.Value.Nombre);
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
