using System.Text.Json;
using app_ocr_ai_models.Services.Auditoria;
using app_tramites.Models.ModelAi;
using app_tramites.Services.Ai;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// «Validar facturas» (11-nov-2026): el chip y el cajón del caso con cada factura del sobre buscada en todos los reclamos de
// Armonix (por la clave de acceso y por número + RUC: BuscadorFacturaRepetida.ComprobarAsync), y lo que salió: pagada antes o
// después en otro sobre, en otro sin pago, anulada o en ninguno. El auditor puede agregar una factura que la lectura no captó
// (clave, o número + RUC): se guarda en el caso (nota «FacturasAgregadas») y el dictamen también la busca al regenerarse.
// Solo lee Armonix.
// =============================================================================
public sealed partial class AuditoriaCasosController
{
    private const string NotaFacturasAgregadas = "FacturasAgregadas";

    /// <summary>Una factura que agregó el auditor.</summary>
    public sealed record FacturaAgregada(string? Clave, string Numero, string Ruc, string? Usuario, string? Nombre, DateTime Fecha);

    private static List<FacturaAgregada> LeerFacturasAgregadas(ProcessCase caso)
    {
        var d = caso.Notes.FirstOrDefault(n => n.Title == NotaFacturasAgregadas)?.Detail;
        if (string.IsNullOrWhiteSpace(d)) return new();
        try { return JsonSerializer.Deserialize<List<FacturaAgregada>>(d) ?? new(); }
        catch (JsonException) { return new(); }
    }

    /// <summary>
    /// Las facturas del caso para buscar: las claves que guardó la clasificación, las del texto de cada documento (la clave aunque
    /// venga cortada; si no hay, número + RUC) y las que agregó el auditor. También cuántos documentos que parecen factura no
    /// dejaron nada que buscar. Necesita el caso con sus documentos y sus notas.
    /// </summary>
    private async Task<(List<FacturaParaBuscar> Facturas, int SinDatos)> FacturasDelCasoParaBuscarAsync(ProcessCase caso, CancellationToken ct)
    {
        var ids = caso.DataFile.Select(d => d.Id).ToList();
        var clasificadas = await _db.DocumentoClasificacion.AsNoTracking()
            .Where(dc => ids.Contains(dc.DataFileId) && dc.IsCurrent && (dc.ClaveAcceso != null || dc.NumeroAutorizacion != null))
            .Select(dc => new { dc.ClaveAcceso, dc.NumeroAutorizacion }).ToListAsync(ct);
        var lista = clasificadas.SelectMany(dc => new[] { dc.ClaveAcceso, dc.NumeroAutorizacion })
            .Select(c => new string((c ?? "").Where(char.IsDigit).ToArray()))
            .Where(FacturasEnOtrosReclamos.EsClaveDeFactura)
            .Select(c => new FacturaParaBuscar(c, FacturasEnOtrosReclamos.NumeroDeLaClave(c), FacturasEnOtrosReclamos.RucDeLaClave(c)))
            .ToList();
        var sinDatos = 0;
        foreach (var d in caso.DataFile)
        {
            var delTexto = FacturasEnOtrosReclamos.DelTexto(d.Text);
            lista.AddRange(delTexto);
            if (delTexto.Count == 0 && (d.Text ?? "").Contains("FACTURA", StringComparison.OrdinalIgnoreCase)) sinDatos++;
        }
        lista.AddRange(LeerFacturasAgregadas(caso).Select(a => new FacturaParaBuscar(a.Clave, a.Numero, a.Ruc)));
        return (lista, sinDatos);
    }

    /// <summary>El chip y el cajón «Validar facturas». 503 si Armonix no respondió (la pantalla ofrece «Reintentar»).</summary>
    [HttpGet]
    public async Task<IActionResult> ValidarFacturas(Guid caseCode)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_repetidas == null) return NoContent();
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.DataFile).Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return NotFound();
        return await PanelFacturasAsync(caso, null, ct);
    }

    private async Task<IActionResult> PanelFacturasAsync(ProcessCase caso, string? error, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(40));
        var (facturas, sinDatos) = await FacturasDelCasoParaBuscarAsync(caso, cts.Token);
        var sobre = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre");
        List<FacturaComprobada>? comprobadas;
        try { comprobadas = await _repetidas!.ComprobarAsync(facturas, sobre, cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { comprobadas = null; }
        if (comprobadas == null) return StatusCode(503);
        var agregadas = LeerFacturasAgregadas(caso);
        ViewData["caseCode"] = caso.CaseCode;
        return PartialView("_ValidarFacturas", new app_ocr_ai_models.Areas.Studio.Models.ValidacionFacturasVm
        {
            CaseCode = caso.CaseCode,
            Sobre = sobre,
            Facturas = comprobadas,
            Agregadas = agregadas,
            SinDatos = sinDatos,
            Resumen = FacturasEnOtrosReclamos.Resumir(comprobadas, sobre),
            Error = error
        });
    }

    /// <summary>
    /// «Buscar otra factura»: la clave de acceso, o el número de factura con el RUC. Se guarda en el caso (el dictamen también la
    /// busca al regenerarse) y vuelve el cajón con su resultado. Si no se puede leer, vuelve el cajón con el motivo.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AgregarFactura(Guid caseCode, string? clave, string? numero, string? ruc)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_repetidas == null) return NoContent();
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.Include(c => c.DataFile).Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return NotFound();
        var (f, error) = FacturasEnOtrosReclamos.LeerIngreso(clave, numero, ruc);
        if (f != null)
        {
            var lista = LeerFacturasAgregadas(caso);
            if (!lista.Any(x => x.Numero == f.Numero && x.Ruc == f.Ruc))
            {
                lista.Add(new FacturaAgregada(f.Clave, f.Numero, f.Ruc, app_ocr_ai_models.Services.Seguridad.AccesoCasos.Yo(User),
                                              CartaCliente.NombrePropio(MiNombre()), DateTime.UtcNow));
                if (!await GuardarFacturasAgregadasAsync(caso, lista, ct))
                    error = "No se pudo guardar la factura en el caso: vuelve a intentar.";
            }
        }
        return await PanelFacturasAsync(caso, error, ct);
    }

    /// <summary>Quita una factura que se agregó por error. Vuelve el cajón.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> QuitarFactura(Guid caseCode, string numero, string ruc)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_repetidas == null) return NoContent();
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.Include(c => c.DataFile).Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return NotFound();
        var lista = LeerFacturasAgregadas(caso);
        string? error = null;
        if (lista.RemoveAll(x => x.Numero == numero && x.Ruc == ruc) > 0 && !await GuardarFacturasAgregadasAsync(caso, lista, ct))
            error = "No se pudo quitar la factura del caso: vuelve a intentar.";
        return await PanelFacturasAsync(caso, error, ct);
    }

    private async Task<bool> GuardarFacturasAgregadasAsync(ProcessCase caso, List<FacturaAgregada> lista, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(lista);
        var nota = caso.Notes.FirstOrDefault(n => n.Title == NotaFacturasAgregadas);
        if (nota != null) nota.Detail = json;
        else
        {
            nota = new Note { CaseCode = caso.CaseCode, Title = NotaFacturasAgregadas, Detail = json, CreatedAt = DateTime.UtcNow, CreatedBy = $"validar-facturas|{User?.Identity?.Name}" };
            _db.Note.Add(nota);
            caso.Notes.Add(nota);
        }
        try { await _db.SaveChangesAsync(ct); return true; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "No se pudieron guardar las facturas agregadas de {CaseCode}.", caso.CaseCode);
            SoltarCambios();
            return false;
        }
    }
}
