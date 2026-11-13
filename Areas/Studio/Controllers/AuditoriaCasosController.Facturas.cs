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
        // (la clasificación no dice en qué documento: lo completa el texto, si la misma factura se lee ahí)
        var sinDatos = 0;
        foreach (var d in caso.DataFile)
        {
            var delTexto = FacturasEnOtrosReclamos.DelTexto(d.Text).Select(x => x with { DataFileId = d.Id, Documento = d.OriginalName }).ToList();
            lista.AddRange(delTexto);
            if (delTexto.Count == 0 && (d.Text ?? "").Contains("FACTURA", StringComparison.OrdinalIgnoreCase)) sinDatos++;
        }
        lista.AddRange(LeerFacturasAgregadas(caso).Select(a => new FacturaParaBuscar(a.Clave, a.Numero, a.Ruc)));
        return (lista, sinDatos);
    }

    /// <summary>
    /// Para el dictamen, las dos preguntas de cada factura del sobre, con su línea en la pantalla de avance (dentro de
    /// «Verificando las facturas») y lo que salió: ¿ya se pagó? (en los demás reclamos de Armonix) y ¿existe? (en el
    /// repositorio de comprobantes, solo las que tienen clave). Devuelve los dos bloques del modelo (null el que no se pudo).
    /// </summary>
    private async Task<(string? Pagos, string? Existencia, List<FacturaEnRepositorio>? EnRepositorio)> VerificarFacturasParaDictamenAsync(ProcessCase caso,
        Func<string, object, Task> emitir, Func<double> t, CancellationToken ct)
    {
        const int Paso = app_ocr_ai_models.Areas.Studio.Models.PasosDelDictamen.Facturas;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        List<FacturaParaBuscar> facturas;
        try { facturas = FacturasEnOtrosReclamos.Unir((await FacturasDelCasoParaBuscarAsync(caso, cts.Token)).Facturas); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        { _logger.LogWarning(ex, "Facturas del sobre no leídas para el dictamen de {CaseCode}.", caso.CaseCode); return (null, null, null); }
        var sobre = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre");

        string? pagos = null;
        if (_repetidas != null)
        {
            await emitir("paso", new { paso = Paso, fija = true, texto = "¿Ya se pagaron? Las facturas del sobre en los demás reclamos de Armonix", t = t(),
                                       datos = new[] { new { e = "facturas", v = facturas.Count.ToString(), c = (string?)null } } });
            var inicio = t();
            List<FacturaComprobada>? comprobadas = null;
            try { comprobadas = await _repetidas.ComprobarAsync(facturas, sobre, cts.Token); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            { _logger.LogWarning(ex, "Facturas no comprobadas en otros reclamos para {CaseCode}.", caso.CaseCode); }
            await emitir("respuesta", new { ok = comprobadas != null, seg = Math.Round(t() - inicio, 1), t = t(),
                                            nota = comprobadas == null ? null : FacturasEnOtrosReclamos.Resumir(comprobadas, sobre).Chip.Replace("Facturas: ", "") });
            if (comprobadas != null)
                pagos = comprobadas.Count == 0
                    ? "## La misma factura en OTROS reclamos de Armonix\n- En ninguna factura del sobre se leyó la clave de acceso ni el número con el RUC: no se pudo "
                      + "comprobar si alguna ya se pagó en otro reclamo. No afirmes un doble pago por ver el documento en sobres anteriores: si lo "
                      + "sospechas, pide verificarlo."
                    : FacturasEnOtrosReclamos.TextoParaModelo(comprobadas, sobre);
        }

        string? existencia = null;
        List<FacturaEnRepositorio>? enRepo = null;
        if (_repositorio != null && facturas.Count > 0)
        {
            var claves = facturas.Where(f => f.PorClave).Select(f => f.Clave!).ToList();
            await emitir("paso", new { paso = Paso, fija = true, texto = "¿Existen? Las facturas en el SRI y en el repositorio de comprobantes", t = t(),
                                       datos = new[] { new { e = "con clave de acceso", v = $"{claves.Count} de {facturas.Count}", c = (string?)null } } });
            var inicio = t();
            enRepo = await ConsultarRepositorioAsync(caso, claves, cts.Token);
            await emitir("respuesta", new { ok = enRepo != null, seg = Math.Round(t() - inicio, 1), t = t(),
                                            nota = enRepo == null ? null : RepositorioComprobantes.Resumir(enRepo).Nota });
            if (enRepo != null) existencia = RepositorioComprobantes.TextoParaModelo(enRepo, facturas.Count - claves.Count);
        }
        return (pagos, existencia, enRepo);
    }

    /// <summary>Las claves en el repositorio, con a nombre de quién está cada una frente al caso. Null si no se pudo consultar.</summary>
    private async Task<List<FacturaEnRepositorio>?> ConsultarRepositorioAsync(ProcessCase caso, List<string> claves, CancellationToken ct, bool conSri = true)
    {
        if (_repositorio == null) return null;
        if (claves.Count == 0) return new();
        try
        {
            var r = await _repositorio.ConsultarAsync(claves, ct, conSri);
            var ficha = LeerFicha(caso);
            return r?.Select(x => x with { ANombreDe = RepositorioComprobantes.QuienCompra(x.Comprador, ficha?.TitularCedula, ficha?.PacienteCedula) }).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        { _logger.LogWarning(ex, "Repositorio no consultado para {CaseCode}.", caso.CaseCode); return null; }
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
        var sobre = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre");
        List<FacturaComprobada>? comprobadas = null;
        int sinDatos = 0;
        string? fallo = null;
        try
        {
            (var facturas, sinDatos) = await FacturasDelCasoParaBuscarAsync(caso, cts.Token);
            comprobadas = await _repetidas!.ComprobarAsync(facturas, sobre, cts.Token);
            if (comprobadas == null) fallo = "Armonix no respondió a la búsqueda.";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { fallo = "Armonix tardó más de 40 segundos en responder."; }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Sin logs en el App Service: el motivo va a la pantalla (sin datos del paciente) y al log de la app.
            _logger.LogWarning(ex, "Validar facturas de {CaseCode} falló.", caso.CaseCode);
            fallo = $"Error al buscar ({ex.GetType().Name}): {Recortar(ex.Message, 160)}";
        }
        var vm = new app_ocr_ai_models.Areas.Studio.Models.ValidacionFacturasVm
        {
            CaseCode = caso.CaseCode,
            Sobre = sobre,
            Facturas = comprobadas ?? new(),
            Agregadas = LeerFacturasAgregadas(caso),
            SinDatos = sinDatos,
            Resumen = FacturasEnOtrosReclamos.Resumir(comprobadas ?? new(), sobre),
            Error = error,
            Fallo = fallo,
            Persona = LeerFicha(caso) is { PacienteNumero: int per, PacientePorIdentificar: not true } ? per : null,
            ArmonixWeb = (HttpContext.RequestServices.GetRequiredService<IConfiguration>()["Saludsa:BaseUrls:ArmonixWeb"] ?? "").TrimEnd('/') is { Length: > 0 } w ? w : null,
            LiqUrl = _liquidacionPdf != null ? Url.Action("LiquidacionPdf", new { caseCode = caso.CaseCode }) : null,
            DocBase = Url.Action("DownloadCaseDocument", "Nexus", new { area = "", caseCode = caso.CaseCode })
        };
        if (comprobadas is { Count: > 0 })
        {
            try
            {
                var paginas = await _citas.PaginasDelCasoAsync(caso, cts.Token);
                foreach (var f in comprobadas) if (DondeSeLeyo(f, paginas) is { } d) vm.Donde[f] = d;
                var otros = comprobadas.SelectMany(f => f.Otros).Select(o => FacturasEnOtrosReclamos.SobreParaMostrar(o.Sobre))
                    .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).Distinct().ToList();
                if (otros.Count > 0) vm.Tickets = await _vinculo.TicketsDeSobresAsync(otros, cts.Token);
                var claves = comprobadas.Select(f => f.Origen?.Clave).Where(c => c != null).Select(c => c!).Distinct().ToList();
                var enRepo = await ConsultarRepositorioAsync(caso, claves, cts.Token);
                if (enRepo != null) { vm.Repositorio = enRepo.ToDictionary(x => x.Clave); vm.ResumenRepositorio = RepositorioComprobantes.Resumir(enRepo); }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            { _logger.LogWarning(ex, "Validar facturas de {CaseCode}: sin hojas o sin tickets.", caso.CaseCode); }
        }
        ViewData["caseCode"] = caso.CaseCode;
        return PartialView("_ValidarFacturas", vm);
    }


    /// <summary>
    /// En qué documento y hoja del sobre está la factura: la hoja donde aparece su clave (solo dígitos, aunque el OCR la corte)
    /// o, si no, su secuencial junto al RUC. Si no se ubica la hoja, el documento donde se leyó (hoja 1). Null si la agregó el
    /// auditor y no está en ningún documento.
    /// </summary>
    private static app_ocr_ai_models.Areas.Studio.Models.DondeFactura? DondeSeLeyo(FacturaComprobada f, IReadOnlyList<app_ocr_ai_models.Services.Documents.PaginaDoc> paginas)
    {
        string Dig(string s) => new string(s.Where(char.IsDigit).ToArray());
        var clave = f.Origen?.Clave;
        var partes = f.Numero.Split('-');
        var sec = partes.Length == 3 ? partes[2].TrimStart('0') : "";
        var ruc = f.Ruc ?? "";
        app_ocr_ai_models.Services.Documents.PaginaDoc? hoja = null;
        if (clave != null) hoja = paginas.FirstOrDefault(p => Dig(p.Norm).Contains(clave));
        if (hoja == null && sec.Length > 0)
            hoja = paginas.Where(p => f.Origen?.DataFileId == null || p.DataFileId == f.Origen.DataFileId)
                          .FirstOrDefault(p => System.Text.RegularExpressions.Regex.IsMatch(p.Norm, $@" 0*{sec} ") && (ruc.Length == 0 || Dig(p.Norm).Contains(ruc)));
        if (hoja != null) return new(hoja.DataFileId, hoja.Nombre, hoja.Pagina, clave ?? sec);
        if (f.Origen?.DataFileId is int id) return new(id, f.Origen.Documento ?? "documento", null, null);
        return null;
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
