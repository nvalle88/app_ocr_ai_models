using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.Calidad;
using app_tramites.Services.Ai;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// ============================================================
// REQ-046w — Calidad de los dictámenes de Auditoría de Casos.
//   El tablero (dónde se equivoca la IA según las revisiones, qué no pudo consultar, cómo
//   terminó cada sobre en Armonix y la muestra para el supervisor) y los casos de control:
//   dictámenes cuyo veredicto correcto ya fijó una persona, para probar un prompt o un modelo
//   antes de publicarlo. La puerta es la funcionalidad CALIDAD (FiltroPermisos).
// ============================================================

[Area("Studio")]
[Authorize]
public sealed class CalidadController : Controller
{
    private readonly TableroCalidadService _tablero;
    private readonly CalidadDictamenService _calidad;
    private readonly ColaCorridasControl _cola;
    private readonly OCRDbContext _ocr;
    private readonly ConsumoClaudeService? _consumo;
    private readonly IConfiguration? _config;

    public CalidadController(TableroCalidadService tablero, CalidadDictamenService calidad, ColaCorridasControl cola, OCRDbContext ocr,
                             ConsumoClaudeService? consumo = null, IConfiguration? config = null)
    {
        _tablero = tablero; _calidad = calidad; _cola = cola; _ocr = ocr; _consumo = consumo; _config = config;
    }

    // GET /Studio/Calidad?dias=90&muestra=10
    [HttpGet]
    public async Task<IActionResult> Index(int dias = 90, int muestra = 10)
    {
        try { return View(await _tablero.ArmarAsync(dias, muestra, HttpContext.RequestAborted)); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TempData["Error"] = "No se pudo armar el tablero: " + ex.Message;
            return View(new TableroCalidadVM { Dias = dias, Desde = DateTime.UtcNow.AddDays(-dias), MuestraPorcentaje = muestra });
        }
    }

    // GET /Studio/Calidad/Fallas?dias=90 — sección del tablero que se pide aparte (la página no la espera).
    [HttpGet]
    public async Task<IActionResult> Fallas(int dias = 90) =>
        PartialView("_Fallas", await _tablero.FallasAsync(dias, HttpContext.RequestAborted));

    // GET /Studio/Calidad/Armonix?dias=90 — sección aparte: depende de la base de reclamos on-premise.
    // Si no contesta, el error queda dentro de la sección (ErrorArmonix); el resto del tablero ya se ve.
    [HttpGet]
    public async Task<IActionResult> Armonix(int dias = 90) =>
        PartialView("_Armonix", await _tablero.ArmonixAsync(dias, HttpContext.RequestAborted));

    // GET /Studio/Calidad/Consumo?dias=90 — sección aparte: cuánto cuesta Claude por caso y por dictamen, los cortes y
    // las regeneraciones (lo que se cobra aunque el auditor no lo vea).
    [HttpGet]
    public async Task<IActionResult> Consumo(int dias = 90) =>
        _consumo == null ? NotFound() : PartialView("_Consumo", await _consumo.ArmarAsync(dias, HttpContext.RequestAborted));

    // GET /Studio/Calidad/Control — los casos de control y las pruebas hechas.
    [HttpGet]
    public async Task<IActionResult> Control()
    {
        var vm = new ControlCalidadVM();
        vm.Modelos = ModelosClaude.Catalogo(_config).ToList();
        vm.PuedeOtroModelo = EsquemaOpcional.ModeloEnCorrida;
        try
        {
            vm.Casos = await _calidad.ControlesActivosAsync();
            vm.Corridas = await _calidad.CorridasAsync(20);
            var agente = await AgenteAsync();
            if (agente != null)
            {
                vm.PromptVigente = OcrPromptHelper.ResolveSystemPrompt(agente);
                vm.ModeloVigente = ModelosClaude.Resolver(agente.ModelId);
                vm.HuellaVigente = CalidadDictamenService.Huella(vm.PromptVigente, AuditoriaCasosController.HuellaModelo(agente));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TempData["Error"] = "No se pudieron leer los casos de control: " + ex.Message;
        }
        return View(vm);
    }

    // POST /Studio/Calidad/AgregarControl — una revisión pasa a ser caso de control.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AgregarControl(int revisionId, Guid caseCode, string? numeroSobre)
    {
        await _calidad.AgregarControlAsync(revisionId, numeroSobre, User.Identity?.Name ?? "anónimo");
        TempData["RevisionGuardada"] = "Quedó como caso de control: su veredicto es el esperado en las pruebas.";
        return RedirectToAction("Revisiones", "AuditoriaCasos", new { caseCode });
    }

    // POST /Studio/Calidad/QuitarControl
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> QuitarControl(int id)
    {
        await _calidad.QuitarControlAsync(id);
        return RedirectToAction(nameof(Control));
    }

    // POST /Studio/Calidad/Probar — corre el agente sobre todos los casos de control, en segundo plano.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Probar(string? promptCandidato, string? nota, string? modelo = null)
    {
        var agente = await AgenteAsync();
        if (agente == null)
        {
            TempData["Error"] = $"El agente {ColaCorridasControl.AgenteAuditor} no está configurado.";
            return RedirectToAction(nameof(Control));
        }
        // Otro modelo: solo uno de los desplegados, y solo si la base ya guarda el modelo de la prueba.
        var catalogo = ModelosClaude.Catalogo(_config);
        string? candidato = null;
        if (!string.IsNullOrWhiteSpace(modelo) && ModelosClaude.Resolver(modelo) != ModelosClaude.Resolver(agente.ModelId))
        {
            if (!catalogo.Any(m => m.Id == modelo.Trim()))
            { TempData["Error"] = $"El modelo «{modelo}» no está desplegado."; return RedirectToAction(nameof(Control)); }
            if (!EsquemaOpcional.ModeloEnCorrida)
            { TempData["Error"] = "Para probar otro modelo falta correr el script Req046z en la base (la columna del modelo de la prueba)."; return RedirectToAction(nameof(Control)); }
            candidato = modelo.Trim();
        }
        var prompt = string.IsNullOrWhiteSpace(promptCandidato) ? OcrPromptHelper.ResolveSystemPrompt(agente) : promptCandidato.Trim();
        var corrida = await _calidad.CrearCorridaAsync(User.Identity?.Name ?? "anónimo", agente.Code,
            CalidadDictamenService.Huella(prompt, AuditoriaCasosController.HuellaModelo(agente, candidato)), promptCandidato, nota, candidato);
        if (corrida == null)
        {
            TempData["Error"] = "No hay casos de control todavía. Se agregan desde las revisiones de un caso.";
            return RedirectToAction(nameof(Control));
        }
        _cola.Encolar(corrida.Id);
        return RedirectToAction(nameof(Corrida), new { id = corrida.Id });
    }

    // GET /Studio/Calidad/Corrida/5 — el resultado de una prueba (se refresca sola mientras corre).
    [HttpGet]
    public async Task<IActionResult> Corrida(int id)
    {
        var c = await _calidad.CorridaAsync(id);
        if (c == null) return RedirectToAction(nameof(Control));
        return View(c);
    }

    private Task<app_tramites.Models.ModelAi.Agent?> AgenteAsync() =>
        _ocr.Agent.AsNoTracking().Include(a => a.AgentConfig)
            .FirstOrDefaultAsync(a => a.Code == ColaCorridasControl.AgenteAuditor && a.IsActive);
}

public sealed class ControlCalidadVM
{
    public List<CasoControl> Casos { get; set; } = new();
    public List<CorridaControl> Corridas { get; set; } = new();
    public string? PromptVigente { get; set; }
    public string? HuellaVigente { get; set; }
    /// <summary>El modelo que usa hoy el auditor y los que se pueden probar.</summary>
    public string ModeloVigente { get; set; } = ModelosClaude.PorDefecto;
    public List<ModeloClaude> Modelos { get; set; } = new();
    public bool PuedeOtroModelo { get; set; }
}
