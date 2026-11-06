using app_ocr_ai_models.Services.Afiliado;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// El crédito de farmacia del paciente (CreditoFarmaciaService): el chip y el cajón «Farmacia» del caso, en segundo plano como
// Quejas. Para el auditor: ¿el reembolso está pagando algo que el crédito ya pagó o ya negó? Se cruza con las facturas del sobre
// de cuatro maneras, y el cajón trae todo lo del crédito (despachos y negativas de 12 meses) con un buscador.
// =============================================================================
public sealed partial class AuditoriaCasosController
{
    /// <summary>
    /// El chip y el cajón «Farmacia». 204 si no está activo o el paciente no está identificado; 503 si la base del crédito no
    /// respondió (la pantalla ofrece «Reintentar»; forzar = sin lo guardado).
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> CreditoFarmacia(Guid caseCode, bool forzar = false)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_creditoFarmacia == null) return NoContent();
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return NotFound();
        if (LeerFicha(caso) is not { PacienteNumero: int persona, PacientePorIdentificar: not true } ficha) return NoContent();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            // Con la cédula de la ficha, los créditos se buscan por índice (ver CreditoFarmaciaService).
            var compras = await _creditoFarmacia.DelPacienteAsync(persona, ficha.PacienteCedula, cts.Token, forzar);
            if (compras == null) return StatusCode(503);
            var docs = await DocumentosDelSobreAsync(caseCode, cts.Token);
            var r = CreditoFarmaciaService.Cruzar(compras.Value.Compras, compras.Value.SinDespachar, docs, caso.StartDate, compras.Value.Leido);
            ViewData["caseCode"] = caseCode;
            if (_liquidacionPdf != null) ViewData["liqUrl"] = Url.Action("LiquidacionPdf", new { caseCode });
            return PartialView("_CreditoFarmacia", r);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(503); }
    }

    /// <summary>El texto de las hojas del sobre (o del documento entero si no tiene hojas, como el XML del SRI).</summary>
    private async Task<DocumentosSobre> DocumentosDelSobreAsync(Guid caseCode, CancellationToken ct)
    {
        var archivos = await _db.DataFile.AsNoTracking().Where(f => f.CaseCode == caseCode).Select(f => new { f.Id, f.Text }).ToListAsync(ct);
        var ids = archivos.Select(a => a.Id).ToList();
        var hojas = await _db.DataFilePage.AsNoTracking().Where(p => ids.Contains(p.DataFileId))
                                          .OrderBy(p => p.DataFileId).ThenBy(p => p.PageNumber).Select(p => new { p.DataFileId, p.Text }).ToListAsync(ct);
        var conHojas = hojas.Select(h => h.DataFileId).ToHashSet();
        var textos = hojas.Select(h => h.Text).Concat(archivos.Where(a => !conHojas.Contains(a.Id)).Select(a => (string?)a.Text));
        return CreditoFarmaciaService.LeerDocumentos(textos);
    }
}
