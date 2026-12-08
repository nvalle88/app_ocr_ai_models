using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.Afiliado;
using app_ocr_ai_models.Services.Atencion;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// El cajón «Preexistencias y exclusiones» de Atención (propio: el de Auditoría no se toca). Junta lo del cliente (Cl07 y
// Cl32 con su detalle), lo de su plan (las coberturas que dependen del diagnóstico, Pr04 + Pr10), las exclusiones del anexo
// de su plan (Nexus, importadas de Armonix) y el buscador «¿le cubren este diagnóstico?» (ExclusionesService).
// =============================================================================
public sealed partial class AtencionClienteController
{
    /// <summary>Lo que hace falta del cliente para responder: la ficha (Cl07, inclusión, plan) y su ficha del plan (Cl32).</summary>
    private async Task<(FichaAfiliado? Ficha, FichaPlan? Plan, string? CodigoPlan, int? Version)> ExclusionesDelClienteAsync(Contexto x, CancellationToken ct)
    {
        if (x.Fila == null || x.Contrato is not { } k) return (null, null, null, null);
        FichaAfiliado? f = null;
        try { f = await FichaAsync(x.Cliente, x.Fila, x.Contrata, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _log.LogWarning(ex, "[Atención] Sin la ficha para las exclusiones."); }
        var plan = f?.CodigoPlanInterno ?? x.Fila.C.CodigoPlan;
        var version = f?.VersionPlan ?? x.Fila.C.VersionPlan;
        var docs = x.Cliente.Documento is string d ? new List<string> { d } : new List<string>();
        var fp = await HttpContext.RequestServices.GetRequiredService<FichaPlanService>()
            .DeAsync(x.Cliente.Fichas, docs, k.Region, k.Producto, k.Numero, plan, version, x.Fila.C.Inicio, ct);
        return (f, fp, plan, version);
    }

    /// <summary>Sus preexistencias y exclusiones por código, en palabras y con su color: lo que el buscador cruza con cada diagnóstico.</summary>
    private static Dictionary<string, (string Texto, string Tono)> Propios(FichaAfiliado? f, FichaPlan? fp)
    {
        var r = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        // El texto completa «No se le cubre: …» / «Todavía no se le cubre: …» y se lee solo en la fila «Registrado para el cliente».
        foreach (var p in f?.Preexistencias ?? new())
        {
            var texto = p.NoSeCubre
                ? (p.Tipo == 3 ? "lo tiene registrado como hallazgo, y un hallazgo no se liquida" : "lo tiene registrado como preexistencia no declarada")
                : $"lo tiene registrado como preexistencia ({ReglasPreexistencias.NombreTipo(p.Tipo).ToLowerInvariant()}): {ReglasPreexistencias.Detalle(p).ToLowerInvariant()}";
            r.TryAdd(p.Codigo.Trim().ToUpperInvariant(), (texto, ReglasPreexistencias.TonoDe(p, DateTime.Today)));
        }
        foreach (var e in fp?.Exclusiones ?? new())
            r.TryAdd(e.Codigo.Trim().ToUpperInvariant(), ("lo tiene excluido en su contrato" + (e.Observaciones is { Length: > 0 } o ? $" («{o}»)" : ""), "bad"));
        return r;
    }

    [HttpGet]
    public async Task<IActionResult> Exclusiones(Guid caseCode, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x?.Fila == null || x.Contrato is not { } k || x.Contrata) return NoContent();
        using var cts = Limite(ct, 40);
        var (f, fp, plan, version) = await ExclusionesDelClienteAsync(x, cts.Token);
        List<TopeCategoria>? delPlan = null;
        try { delPlan = await HttpContext.RequestServices.GetRequiredService<ExclusionesService>().DelPlanAsync(k.Region, k.Producto, plan, version, cts.Token); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _log.LogWarning(ex, "[Atención] Sin las coberturas del plan para las exclusiones."); }
        // Las exclusiones del anexo de su plan (el que la ficha casó: el oficial importado de Armonix, o el cargado a mano).
        List<app_tramites.Models.ModelAi.AnexoExclusion> anexo = new();
        string? anexoPlan = f?.AnexoCodigoPlan;
        if (f?.AnexoId is int idAnexo)
            try
            {
                var db = HttpContext.RequestServices.GetRequiredService<OCRDbContext>();
                anexo = await db.AnexoExclusion.AsNoTracking().Where(e => e.AnexoId == idAnexo).OrderBy(e => e.Pagina).ThenBy(e => e.Id).Take(200).ToListAsync(cts.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _log.LogWarning(ex, "[Atención] Sin las exclusiones del anexo."); }
        ViewData["llave"] = caseCode;
        ViewData["ficha"] = f;
        ViewData["fichaPlan"] = fp;
        ViewData["delPlan"] = delPlan;
        ViewData["anexo"] = anexo;
        ViewData["anexoPlan"] = anexoPlan;
        ViewData["nombrePlan"] = x.Fila.NombreDelPlan;
        return PartialView("_Exclusiones");
    }

    /// <summary>Las opciones del combo de diagnósticos (código o nombre, sin tildes), del catálogo en memoria.</summary>
    [HttpGet]
    public async Task<IActionResult> ExclusionesDx(Guid caseCode, string? q)
    {
        var ct = HttpContext.RequestAborted;
        if (await ContextoAsync(caseCode, ct) == null) return NotFound();
        using var cts = Limite(ct, 60);
        var r = await HttpContext.RequestServices.GetRequiredService<ExclusionesService>().BuscarAsync(q, cts.Token);
        if (r == null) return StatusCode(503);
        // Sin la marca «congénito»: Lr13.EsCongenito la tiene en 5.246 códigos, envenenamientos incluidos; no es confiable.
        static string Cap(string s) => s.Length == 0 ? s : char.ToUpper(s[0]) + s[1..].ToLowerInvariant();
        return Json(r.Select(d => new { v = d.Codigo, n = $"{d.Codigo} · {Cap(d.Nombre)}", d = (string?)null }));
    }

    /// <summary>«¿Le cubren este diagnóstico?»: lo que dicen las cuatro fuentes de cada diagnóstico elegido, para este cliente.</summary>
    [HttpGet]
    public async Task<IActionResult> ExclusionesRevisar(Guid caseCode, string[]? dx)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x?.Fila == null || x.Contrato is not { } k) return NotFound();
        var codigos = (dx ?? Array.Empty<string>()).SelectMany(v => (v ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
        if (codigos.Count == 0) return PartialView("_ExclusionesResultados", null);
        using var cts = Limite(ct, 60);
        var (f, fp, plan, version) = await ExclusionesDelClienteAsync(x, cts.Token);
        var svc = HttpContext.RequestServices.GetRequiredService<ExclusionesService>();
        var delPlan = await svc.DelPlanAsync(k.Region, k.Producto, plan, version, cts.Token) ?? new();
        DateTime? inclusion = DateTime.TryParse(f?.PacienteDesde, out var di) ? di : null;
        var r = await svc.RevisarAsync(codigos, k.Producto, delPlan, inclusion, Propios(f, fp), cts.Token);
        if (r == null) return StatusCode(503);
        ViewData["inclusion"] = inclusion;
        ViewData["sinPlan"] = string.IsNullOrWhiteSpace(plan);
        return PartialView("_ExclusionesResultados", r);
    }
}
