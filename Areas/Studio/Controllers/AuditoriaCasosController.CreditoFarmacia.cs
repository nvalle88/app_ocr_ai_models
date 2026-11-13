using app_tramites.Models.ModelAi;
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
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).Include(c => c.DataFile).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return NotFound();
        if (LeerFicha(caso) is not { PacienteNumero: int, PacientePorIdentificar: not true }) return NoContent();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            // El mismo cruce del dictamen: el crédito del paciente y del resto del contrato, medicina por medicina con las líneas del SRI.
            var r = await CreditoFarmaciaDelCasoAsync(caso, cts.Token, forzar: forzar, buscarLineas: true);
            if (r == null) return StatusCode(503);
            ViewData["caseCode"] = caseCode;
            if (_liquidacionPdf != null) ViewData["liqUrl"] = Url.Action("LiquidacionPdf", new { caseCode });
            return PartialView("_CreditoFarmacia", r);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(503); }
    }

    /// <summary>
    /// El crédito de farmacia para el modelo (dictamen y «Pregúntale al caso»): la misma lectura del cajón, que casi siempre ya está
    /// guardada 30 min porque el cajón la pidió al abrir el caso. Null si está apagado, si el paciente no está identificado o si la
    /// base no responde: el dictamen sigue sin este bloque.
    /// </summary>
    private async Task<string?> TextoCreditoFarmaciaAsync(ProcessCase caso, CancellationToken ct) =>
        CreditoFarmaciaService.TextoParaModelo(await CreditoFarmaciaDelCasoAsync(caso, ct));

    /// <summary>
    /// El crédito de farmacia (Milena) cruzado con las facturas del sobre: el del paciente y el del resto del contrato (la medicina
    /// pudo sacarse a nombre del titular o de otro beneficiario: NA-2616084), medicina por medicina con las líneas del XML del SRI.
    /// Lo usan el dictamen, «Pregúntale al caso» y el cajón «Farmacia». Con <paramref name="emitir"/> (la pantalla «Auditando el
    /// caso») cada revisión sale como una línea fija con su resultado. Sin <paramref name="enRepositorio"/>, si se pide
    /// (<paramref name="buscarLineas"/>), las líneas se traen aquí. Null si no hay paciente, está apagado o no respondió.
    /// </summary>
    private async Task<CreditoFarmaciaCaso?> CreditoFarmaciaDelCasoAsync(ProcessCase caso, CancellationToken ct,
        IReadOnlyList<app_ocr_ai_models.Services.Auditoria.FacturaEnRepositorio>? enRepositorio = null,
        Func<string, object, Task>? emitir = null, Func<double>? t = null, bool forzar = false, bool buscarLineas = false)
    {
        if (_creditoFarmacia == null || LeerFicha(caso) is not { PacienteNumero: int persona, PacientePorIdentificar: not true } ficha) return null;
        const int Paso = app_ocr_ai_models.Areas.Studio.Models.PasosDelDictamen.Medicinas;
        double T() => t?.Invoke() ?? 0;
        // Una revisión a la vista: la pregunta y, al terminar, lo que salió.
        async Task<X> Linea<X>(string texto, Func<Task<X>> trabajo, Func<X, (bool Ok, string? Nota)> resultado)
        {
            if (emitir == null) return await trabajo();
            await emitir("paso", new { paso = Paso, fija = true, texto, t = T() });
            var inicio = T();
            X r = default!;
            var ok = true; string? nota = null;
            try { r = await trabajo(); (ok, nota) = resultado(r); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { ok = false; _logger.LogInformation(ex, "Milena: {Texto}", texto); }
            await emitir("respuesta", new { ok, nota, seg = Math.Round(T() - inicio, 1), t = T() });
            return r;
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            // Lo que no depende de nada se pide ya, en paralelo con el crédito del paciente: las líneas de las facturas (solo el
            // repositorio: el cruce de medicinas no necesita el SRI) y las personas del contrato.
            // (Lo de la base del caso va primero y en orden: el DbContext no admite dos consultas a la vez. En paralelo, solo lo de afuera.)
            var docs = await DocumentosDelSobreAsync(caso.CaseCode, cts.Token);
            Task<List<app_ocr_ai_models.Services.Auditoria.FacturaEnRepositorio>?>? lineasTask = null;
            if (enRepositorio == null && buscarLineas && _repositorio != null)
            {
                var claves = app_ocr_ai_models.Services.Auditoria.FacturasEnOtrosReclamos.Unir((await FacturasDelCasoParaBuscarAsync(caso, cts.Token)).Facturas)
                    .Where(f => f.PorClave).Select(f => f.Clave!).ToList();
                lineasTask = ConsultarRepositorioAsync(caso, claves, cts.Token, conSri: false);
            }
            var codigoContrato = decimal.TryParse(ficha.CodigoContrato, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var ccd) && ccd > 0 ? (long)ccd : 0;
            var personasTask = codigoContrato > 0 ? _creditoFarmacia.PersonasDelContratoAsync(codigoContrato, cts.Token) : null;

            // 1. El crédito del paciente.
            var compras = await Linea("Crédito de farmacia (Milena) del paciente: últimos 12 meses",
                () => _creditoFarmacia.DelPacienteAsync(persona, ficha.PacienteCedula, cts.Token, forzar),
                r => r == null ? (false, null) : (true, r.Value.Compras.Count == 0 ? "no usó el crédito"
                    : $"{r.Value.Compras.Count(c => c.Despachada)} venta{(r.Value.Compras.Count(c => c.Despachada) == 1 ? "" : "s")} · {r.Value.Compras.Count(c => c.Aprobacion != CompraCredito.AprobacionTotal)} con rechazo"));
            if (compras == null) return null;

            // Las líneas de cada factura del sobre (del XML del SRI, si el repositorio la tiene): el cruce va medicina por medicina.
            if (lineasTask != null) enRepositorio = await lineasTask;
            var lineas = (enRepositorio ?? Array.Empty<app_ocr_ai_models.Services.Auditoria.FacturaEnRepositorio>())
                .Where(f => f.Existe == true && f.Lineas.Count > 0)
                .SelectMany(f => f.Lineas.Select(l => new LineaSobre(l.Descripcion, l.Cantidad,
                    f.Fecha ?? (DateTime.TryParseExact(f.Clave[..8], "ddMMyyyy", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var fc) ? fc : caso.StartDate),
                    f.Numero ?? app_ocr_ai_models.Services.Auditoria.FacturasEnOtrosReclamos.NumeroDeLaClave(f.Clave))))
                .Take(600)
                .ToList();
            var marcas = lineas.Count > 0 ? await _creditoFarmacia.PrincipioPorMarcaAsync(cts.Token) : null;

            // 2. El resto del contrato (titular, otros beneficiarios). Solo con el CodigoContrato de la ficha (nunca otro número: son
            //    claves distintas y podrían ser de otra familia), solo si el sobre trae facturas que cruzar, y solo si el contrato es
            //    el del caso: el paciente o el titular de la ficha tienen que estar entre sus personas. La ficha lo guarda como
            //    «41315543.00»: se lee como número con decimales.
            var deOtros = new List<(CompraCredito, string)>();
            int? personasOtras = null;
            var hayFacturas = lineas.Count > 0 || docs.Facturas.Count > 0;
            if (personasTask != null)
                await Linea("Crédito del resto del contrato: titular y beneficiarios", async () =>
                {
                    if (!hayFacturas) return -1;
                    var personas = await personasTask;
                    var esDelCaso = personas.Any(x => x.Persona == persona
                        || (!string.IsNullOrEmpty(x.Documento) && (x.Documento == ficha.PacienteCedula || x.Documento == ficha.TitularCedula)));
                    var otras = esDelCaso ? personas.Where(x => x.Persona != persona).Take(4).ToList() : new();
                    // Solo sus ventas, en paralelo (el turno de salud34 limita a 2 lecturas a la vez).
                    var suyas = await Task.WhenAll(otras.Select(o => _creditoFarmacia.DelPacienteAsync(o.Persona, o.Documento, cts.Token, soloVentas: true)));
                    for (var i = 0; i < otras.Count; i++)
                    {
                        if (suyas[i] == null) continue;
                        var esTitular = !string.IsNullOrEmpty(otras[i].Documento) && otras[i].Documento == ficha.TitularCedula;
                        deOtros.AddRange(suyas[i]!.Value.Compras.Select(c => (c, esTitular ? "del titular" : "de otro beneficiario del contrato")));
                    }
                    personasOtras = otras.Count;
                    return otras.Count;
                }, n => n < 0 ? (true, "no aplica: el sobre no trae facturas")
                     : (true, n == 0 ? "nadie más del contrato usó el crédito"
                        : $"{deOtros.Count(x => x.Item1.Despachada)} venta{(deOtros.Count(x => x.Item1.Despachada) == 1 ? "" : "s")} de {n} persona{(n == 1 ? "" : "s")}"));

            // 3. Medicina por medicina contra las facturas del sobre.
            var r = await Linea(lineas.Count > 0 ? $"Medicina por medicina contra las {lineas.Count} líneas de las facturas del sobre"
                                                 : "Medicinas contra el texto de las facturas del sobre",
                () => Task.FromResult(CreditoFarmaciaService.Cruzar(compras.Value.Compras, compras.Value.SinDespachar, docs, caso.StartDate, compras.Value.Leido, lineas, marcas, deOtros)),
                x => (true, CreditoFarmaciaService.Nota(x)));
            if (r != null) r.PersonasDeOtros = personasOtras;
            return r;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Crédito de farmacia no leído en {CaseCode}.", caso.CaseCode);
            return null;
        }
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
