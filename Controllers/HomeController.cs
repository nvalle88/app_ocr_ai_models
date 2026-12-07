#region Using

using System.Diagnostics;
using System.Text.Json;
using app_ocr_ai_models.Areas.Studio.Models;
using app_ocr_ai_models.Data;
using app_ocr_ai_models.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

#endregion

namespace app_ocr_ai_models.Controllers
{
    [Authorize]
    public class HomeController : Controller
    {
        private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

        private readonly OCRDbContext _db;

        private readonly app_ocr_ai_models.Services.Seguridad.AccesoCasos? _acceso;
        private readonly app_ocr_ai_models.Services.Seguridad.MenuNexus? _menu;

        public HomeController(OCRDbContext db, app_ocr_ai_models.Services.Seguridad.AccesoCasos? acceso = null,
                              app_ocr_ai_models.Services.Seguridad.MenuNexus? menu = null)
        {
            _db = db; _acceso = acceso; _menu = menu;
        }

        /// <summary>
        /// La portada ES el espacio de trabajo de la Auditoría de Casos: buscar el
        /// sobre y retomar los casos recientes, sin pasar por menús intermedios.
        /// Los demás módulos quedan como accesos secundarios.
        ///
        /// Los contadores son reales y salen de la base. Un número inventado en
        /// una portada es peor que ninguno: enseña a no mirarla.
        /// </summary>
        [Authorize]
        public async Task<IActionResult> Index()
        {
            // La portada es de quien audita: trae contadores y casos de la Auditoría. Quien no audita (p. ej. quien solo
            // clasifica el tipo de reembolso) entra directo a su primer módulo, sin ver nada de Auditoría.
            if (_menu?.Encendido == true && !app_ocr_ai_models.Services.Seguridad.PermisosNexus.VeInicio(User))
            {
                var destino = app_ocr_ai_models.Services.Seguridad.PermisosNexus.PrimerModulo(User);
                return destino != null ? LocalRedirect(destino) : RedirectToAction("AccessDenied", "Account");
            }

            // Lo que le importa al auditor
            ViewBag.CasosAuditoria = await _db.ProcessCase.CountAsync(c => c.DefinitionCode == "AUDITORIA_MEDICINA");
            ViewBag.Dictamenes     = await _db.Note.Where(n => n.Title == "AuditoriaCasos")
                                              .Select(n => n.CaseCode).Distinct().CountAsync();
            ViewBag.Anexos         = await _db.Anexo.CountAsync(a => a.IsActive);
            ViewBag.Contratos      = await _db.AnexoContrato.CountAsync();

            // Aviso operativo: un proceso sin pasos existe y no hace nada — el
            // orquestador recorre una lista vacía y devuelve texto vacío.
            var conPasos = await _db.ProcessStep.Select(x => x.ProcessCode).Distinct().ToListAsync();
            ViewBag.ProcesosSinPasos = await _db.Process.CountAsync(p => !conPasos.Contains(p.Code));

            // Casos recientes de auditoría, con el PACIENTE del reembolso (de la
            // ficha resuelta) y no solo el titular: el reembolso es de una persona.
            var consulta = _db.ProcessCase.AsNoTracking().Where(c => c.DefinitionCode == "AUDITORIA_MEDICINA");
            if (_acceso != null && !_acceso.VeTodos(User))
                consulta = consulta.Where(app_ocr_ai_models.Services.Seguridad.AccesoCasos.DeUsuario(
                    app_ocr_ai_models.Services.Seguridad.AccesoCasos.Yo(User) ?? string.Empty));
            var casos = await consulta
                .OrderByDescending(c => c.StartDate)
                .Take(6)
                .Select(c => new
                {
                    c.CaseCode, c.State, c.StartDate,
                    Docs     = c.DataFile.Count,
                    Contexto = c.Notes.Where(n => n.Title == "ContextoSobre").Select(n => n.Detail).FirstOrDefault(),
                    Ficha    = c.Notes.Where(n => n.Title == "FichaAfiliado").Select(n => n.Detail).FirstOrDefault(),
                    TieneAud = c.Notes.Any(n => n.Title == "AuditoriaCasos")
                })
                .ToListAsync();

            var recientes = new List<CasoAuditoriaReciente>();
            foreach (var c in casos)
            {
                string? sobre = null, titular = null, paciente = null, relacion = null;
                if (!string.IsNullOrWhiteSpace(c.Contexto))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(c.Contexto);
                        if (doc.RootElement.TryGetProperty("numeroSobre", out var s)) sobre = s.GetString();
                        if (doc.RootElement.TryGetProperty("nombreTitular", out var t)) titular = t.GetString();
                    }
                    catch (JsonException) { }
                }
                if (!string.IsNullOrWhiteSpace(c.Ficha))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(c.Ficha);
                        if (doc.RootElement.TryGetProperty("PacienteNombre", out var p)) paciente = p.GetString();
                        if (doc.RootElement.TryGetProperty("PacienteRelacion", out var r)) relacion = r.GetString();
                    }
                    catch (JsonException) { }
                }
                recientes.Add(new CasoAuditoriaReciente
                {
                    CaseCode         = c.CaseCode,
                    Estado           = c.State ?? "—",
                    StartDate        = c.StartDate,
                    Documentos       = c.Docs,
                    NumeroSobre      = sobre,
                    NombreTitular    = titular,
                    NombrePaciente   = paciente,
                    PacienteRelacion = relacion,
                    TieneAuditoria   = c.TieneAud
                });
            }
            // Un sobre por tarjeta (los casos duplicados se colapsan al más reciente).
            ViewBag.Recientes = recientes
                .GroupBy(x => x.NumeroSobre ?? x.CaseCode.ToString())
                .Select(g => g.First())
                .Take(6)
                .ToList();

            return View();
        }


        [Route("dashboard-marketing")]
        public IActionResult DashboardMarketing() => View();

        [Route("dashboard-social")]
        public IActionResult SocialWall() => View();

        public IActionResult Inbox() => View();

        public IActionResult Chat() => View();

        public IActionResult Widgets() => View();
        [ResponseCache(Duration = 0, Location = ResponseCacheLocation.None, NoStore = true)]
        public IActionResult Error() => View(new ErrorViewModel
        {
            RequestId = Activity.Current?.Id ?? HttpContext.TraceIdentifier
        });
    }
}
