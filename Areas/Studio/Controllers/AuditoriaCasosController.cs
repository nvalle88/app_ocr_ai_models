using System.Text;
using System.Text.Json;
using app_ocr_ai_models.Areas.Studio.Models;
using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.Afiliado;
using app_ocr_ai_models.Services.Anexos;
using app_ocr_ai_models.Services.Documents;
using app_ocr_ai_models.Services.Sobres;
using app_tramites.Models.ModelAi;
using app_tramites.Services.Ai;
using app_tramites.Services.Ai.Tools;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// ============================================================
// REQ-046 — Pantalla "Auditoría Casos" (rol Auditor Saludsa), INDEPENDIENTE
//   del workspace de la bandeja (Sobres). Flujo propio:
//     buscar sobre en Armonix → importar (M-Files) → CASO PROPIO →
//     generar el DICTAMEN con AGENTE_AUDITOR_CASOS (6 secciones) y mostrarlo
//     aquí mismo (no redirige a la bandeja).
//   Reusa: ArmonixDocumentProvider, motor Claude, tools de la biblioteca de anexos.
// ============================================================

/// <summary>Auditoría de casos de reembolso asistida por IA, con dictamen propio de 6 secciones.</summary>
[Area("Studio")]
[Authorize]
public sealed partial class AuditoriaCasosController : Controller
{
    private const string ProcesoAuditoria = "AUDITORIA_MEDICINA";
    private const string AgenteAuditorCasos = "AGENTE_AUDITOR_CASOS";
    private const string NoteAuditoriaCasos = "AuditoriaCasos";
    private const string NoteFichaAfiliado  = "FichaAfiliado";
    private const string NoteChatCaso       = "ChatCaso";
    private const string NoteVinculoSobre   = "VinculoSobre";
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    private readonly OCRDbContext _db;
    private readonly ArmonixDocumentProvider _armonix;
    private readonly AiCompletionServiceFactory _factory;
    private readonly FichaAfiliadoService _ficha;
    private readonly VinculoSobreService _vinculo;
    private readonly CitasDocumentoService _citas;
    private readonly IToolExecutor? _toolExecutor;
    private readonly ILogger<AuditoriaCasosController> _logger;
    private readonly app_ocr_ai_models.Services.Prestadores.VerificacionPrestadorService? _prestadores;

    public AuditoriaCasosController(
        OCRDbContext db,
        ArmonixDocumentProvider armonix,
        AiCompletionServiceFactory factory,
        FichaAfiliadoService ficha,
        VinculoSobreService vinculo,
        CitasDocumentoService citas,
        ILogger<AuditoriaCasosController> logger,
        IToolExecutor? toolExecutor = null,
        app_ocr_ai_models.Services.Seguridad.AccesoCasos? acceso = null,
        app_ocr_ai_models.Services.Seguridad.SeguridadNexus? seguridad = null,
        app_ocr_ai_models.Services.Seguridad.BitacoraSeguridadService? bitacora = null,
        app_ocr_ai_models.Services.Calidad.CalidadDictamenService? calidad = null,
        app_ocr_ai_models.Services.Prestadores.VerificacionPrestadorService? prestadores = null,
        app_ocr_ai_models.Services.Auditoria.GeneracionesDictamen? generaciones = null,
        app_ocr_ai_models.Services.Sobres.LiquidacionesReclamoService? liquidaciones = null,
        app_ocr_ai_models.Services.Sobres.HistorialPacienteService? historial = null,
        app_ocr_ai_models.Services.Sobres.LiquidacionPdfService? liquidacionPdf = null,
        app_ocr_ai_models.Services.Afiliado.RecorridoContratosService? recorrido = null,
        app_ocr_ai_models.Services.Afiliado.DeclaracionSaludService? declaracion = null,
        app_ocr_ai_models.Services.Afiliado.VisacionZendeskService? visacionZendesk = null,
        app_ocr_ai_models.Services.Sobres.DocumentosPreviosService? documentosPrevios = null,
        app_ocr_ai_models.Services.Afiliado.QuejasClienteService? quejas = null,
        app_ocr_ai_models.Services.Afiliado.CreditoFarmaciaService? creditoFarmacia = null,
        app_ocr_ai_models.Services.IBuscadorFacturaRepetida? repetidas = null,
        app_ocr_ai_models.Services.Auditoria.RepositorioComprobantes? repositorio = null)
    {
        _repetidas = repetidas;
        _repositorio = repositorio;
        _documentosPrevios = documentosPrevios;
        _quejas = quejas;
        _creditoFarmacia = creditoFarmacia;
        _recorrido = recorrido;
        _declaracion = declaracion;
        _visacionZendesk = visacionZendesk;
        _liquidacionPdf = liquidacionPdf;
        _generaciones = generaciones;
        _liquidaciones = liquidaciones;
        _historial    = historial;
        _calidad      = calidad;
        _prestadores  = prestadores;
        _acceso       = acceso;
        _seguridad    = seguridad;
        _bitacora     = bitacora;
        _db           = db      ?? throw new ArgumentNullException(nameof(db));
        _armonix      = armonix ?? throw new ArgumentNullException(nameof(armonix));
        _factory      = factory ?? throw new ArgumentNullException(nameof(factory));
        _ficha        = ficha   ?? throw new ArgumentNullException(nameof(ficha));
        _vinculo      = vinculo ?? throw new ArgumentNullException(nameof(vinculo));
        _citas        = citas   ?? throw new ArgumentNullException(nameof(citas));
        _logger       = logger  ?? throw new ArgumentNullException(nameof(logger));
        _toolExecutor = toolExecutor;
    }

    private readonly app_ocr_ai_models.Services.IBuscadorFacturaRepetida? _repetidas;
    private readonly app_ocr_ai_models.Services.Auditoria.RepositorioComprobantes? _repositorio;
    private readonly app_ocr_ai_models.Services.Seguridad.AccesoCasos? _acceso;
    private readonly app_ocr_ai_models.Services.Seguridad.SeguridadNexus? _seguridad;
    private readonly app_ocr_ai_models.Services.Seguridad.BitacoraSeguridadService? _bitacora;
    private readonly app_ocr_ai_models.Services.Calidad.CalidadDictamenService? _calidad;
    /// <summary>Generaciones de dictamen en segundo plano (una por caso). Null en pruebas: se genera dentro del request, como antes.</summary>
    private readonly app_ocr_ai_models.Services.Auditoria.GeneracionesDictamen? _generaciones;
    /// <summary>Las liquidaciones del reclamo del sobre en Armonix, con la factura de cada alcance. Null en pruebas.</summary>
    private readonly app_ocr_ai_models.Services.Sobres.LiquidacionesReclamoService? _liquidaciones;
    /// <summary>El historial del paciente en Armonix (12 meses), también para un sobre nuevo. Null en pruebas.</summary>
    private readonly app_ocr_ai_models.Services.Sobres.HistorialPacienteService? _historial;
    /// <summary>El PDF de la liquidación de un reclamo (api-armonix). Null en pruebas.</summary>
    private readonly app_ocr_ai_models.Services.Sobres.LiquidacionPdfService? _liquidacionPdf;
    /// <summary>El recorrido de contratos del paciente en Armonix. Null en pruebas.</summary>
    private readonly app_ocr_ai_models.Services.Afiliado.RecorridoContratosService? _recorrido;
    /// <summary>La declaración de salud del contrato y su visación (tablas de salud34). Null en pruebas.</summary>
    private readonly app_ocr_ai_models.Services.Afiliado.DeclaracionSaludService? _declaracion;
    /// <summary>El ticket de visación del contrato en Zendesk, leído (declaración en PDF, documentos, notas). Null en pruebas.</summary>
    private readonly app_ocr_ai_models.Services.Afiliado.VisacionZendeskService? _visacionZendesk;
    /// <summary>Los soportes de los sobres anteriores del paciente (broker + M-Files). Null en pruebas.</summary>
    private readonly app_ocr_ai_models.Services.Sobres.DocumentosPreviosService? _documentosPrevios;
    /// <summary>Las quejas del cliente en Zendesk (chip «Quejas»): null si «Quejas:Habilitado» está apagado.</summary>
    private readonly app_ocr_ai_models.Services.Afiliado.QuejasClienteService? _quejas;
    /// <summary>El crédito de farmacia del paciente frente al sobre (chip «Farmacia»). Null si está apagado o en pruebas.</summary>
    private readonly app_ocr_ai_models.Services.Afiliado.CreditoFarmaciaService? _creditoFarmacia;

    // ── Quién ve qué caso ───────────────────────────────────────────────────
    // Con el ingreso por usuario de Salud, cada auditor ve sus casos (los que cargó o le
    // reasignaron); quien tiene «ver todos» y el Administrador, todos. Apagado, como antes.
    private bool VeTodos => _acceso == null || _acceso.VeTodos(User);

    /// <summary>¿El usuario puede ver este caso? Si no, quién lo tiene (para decírselo).</summary>
    private async Task<(bool puede, string? dueno)> AccesoAsync(Guid caseCode)
    {
        if (VeTodos) return (true, null);
        var dueno = await app_ocr_ai_models.Services.Seguridad.AccesoCasos.DuenoAsync(_db, caseCode);
        return (_acceso!.EsSuyo(User, dueno), dueno);
    }

    // POST /Studio/AuditoriaCasos/Reasignar — pasa el caso a otro auditor. Solo quien ve todos.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Reasignar(Guid caseCode, string? usuario)
    {
        if (_acceso?.PorDueno != true || !VeTodos || _seguridad == null) return Forbid();
        var destino = app_ocr_ai_models.Services.Seguridad.AccesoCasos.UsuarioDe(usuario);
        var auditores = await _seguridad.AuditoresAsync();
        if (destino == null || auditores.All(a => a.Usuario != destino))
        {
            TempData["Error"] = "Elija un auditor registrado en Nexus.";
            return RedirectToAction(nameof(Caso), new { caseCode });
        }
        if (!await _db.ProcessCase.AnyAsync(c => c.CaseCode == caseCode && c.DefinitionCode == ProcesoAuditoria))
            return NotFound();

        var antes = await app_ocr_ai_models.Services.Seguridad.AccesoCasos.DuenoAsync(_db, caseCode);
        if (antes != destino)
        {
            _db.Note.Add(new Note
            {
                CaseCode  = caseCode,
                Title     = app_ocr_ai_models.Services.Seguridad.AccesoCasos.NotaDueno,
                Detail    = destino,
                CreatedAt = DateTime.UtcNow,
                CreatedBy = "reasignacion|" + (User.Identity?.Name ?? string.Empty)
            });
            await _db.SaveChangesAsync();
            if (_bitacora != null)
                await _bitacora.RegistrarAsync(app_ocr_ai_models.Services.Seguridad.AccionSeguridad.ReasignarCaso, "Caso",
                                               caseCode.ToString(), new { de = antes, a = destino });
        }
        return RedirectToAction(nameof(Caso), new { caseCode });
    }

    private IActionResult SinAcceso(string? dueno) =>
        StatusCode(403, dueno == null ? "Este caso no es suyo." : $"Este caso lo está auditando {dueno}.");

    // ── Quién le pide algo a la IA ──────────────────────────────────────────
    // El dictamen, el copiloto, la carta y «Buscar con IA» piden «Usar la IA». Sin ella (el rol Consulta) el caso se
    // carga y se consulta igual: M-Files, Document Intelligence, la base y Zendesk no son la IA. La pantalla no ofrece
    // esos botones; esto es por si la dirección se llama a mano.
    private bool UsaIa => _acceso == null || _acceso.UsaIa(User);

    private const string MensajeSinIa = "Su rol consulta los casos sin usar la IA: el dictamen, el copiloto y la carta los pide un auditor.";

    private IActionResult SinIa() => StatusCode(403, MensajeSinIa);

    // GET /Studio/AuditoriaCasos — SOLO buscar (el historial tiene su página).
    [HttpGet]
    public IActionResult Index() => View(new AuditoriaCasosViewModel());

    // GET /Studio/AuditoriaCasos/Historial — TODOS los casos auditados, uno por sobre. La base busca (sobre, cédula del
    // titular o del paciente, contrato, nombre), filtra (fechas, resolución, auditor, riesgo alto, sin documentos, consulta
    // que falló, revisión) y pagina en UNA consulta: llega solo la página (una fila de más para saber si hay siguiente). El
    // total, las páginas y los números de la barra no frenan la lista: la pantalla los pide después, por detrás
    // (HistorialConteos). Todo va en la dirección: «Volver» desde un caso regresa a la misma página con los mismos filtros.
    [HttpGet]
    public async Task<IActionResult> Historial(string? q = null, string? periodo = null, DateTime? desde = null, DateTime? hasta = null,
        string? res = null, string? auditor = null, string? riesgo = null, string? sindocs = null, string? falla = null,
        string? rev = null, int pagina = 1)
    {
        const int PorPagina = 25;
        var ct = HttpContext.RequestAborted;
        var (filtros, soloDe, veTodos, per) = FiltrosDelHistorial(q, periodo, desde, hasta, res, auditor, riesgo, sindocs, falla, rev);
        pagina = Math.Max(1, pagina);
        var filas = await app_ocr_ai_models.Services.Auditoria.FiltroHistorialCasos.PaginaAsync(
            _db, ProcesoAuditoria, filtros, soloDe, (pagina - 1) * PorPagina, PorPagina + 1, ct);
        // Una página que ya no existe (se filtró desde una página alta): la primera.
        if (filas.Count == 0 && pagina > 1)
        {
            pagina = 1;
            filas = await app_ocr_ai_models.Services.Auditoria.FiltroHistorialCasos.PaginaAsync(_db, ProcesoAuditoria, filtros, soloDe, 0, PorPagina + 1, ct);
        }
        var hayMas = filas.Count > PorPagina;
        if (hayMas) filas.RemoveAt(filas.Count - 1);
        var vm = new HistorialCasosVM
        {
            Q = filtros.Q, Periodo = per, FechaDesde = filtros.Desde, FechaHasta = filtros.Hasta,
            Resolucion = filtros.Resolucion, Auditor = filtros.Auditor, RiesgoAlto = filtros.RiesgoAlto,
            SinDocumentos = filtros.SinDocumentos, ConFalla = filtros.ConFalla, Rev = filtros.Rev, VeTodos = veTodos,
            PorPagina = PorPagina, Pagina = pagina, EnPagina = filas.Count, HayMas = hayMas,
            Resoluciones = app_ocr_ai_models.Services.Auditoria.FiltroHistorialCasos.Resoluciones.ToList(),
            // La barra de revisión se ve si la página trae dictámenes; los números la corrigen al llegar.
            HayRevision = filtros.Rev != null || filas.Any(f => f.TieneAuditoria),
        };
        var enCurso = _generaciones?.CasosEnCurso() ?? new HashSet<Guid>();
        vm.Casos = filas.Select(f => new CasoAuditoriaReciente
        {
            CaseCode = f.CaseCode, CargadoPor = f.Auditor, Estado = "—", StartDate = f.StartDate, Documentos = f.Documentos,
            NumeroSobre = f.Sobre, NombreTitular = f.Titular, NombrePaciente = f.PacienteNombre, PacienteRelacion = f.PacienteRelacion,
            TieneAuditoria = f.TieneAuditoria, DictamenEnCurso = enCurso.Contains(f.CaseCode), Revision = Revision(f),
            Resolucion = f.TieneAuditoria ? f.Resolucion : null, Riesgo = f.Riesgo,
        }).ToList();
        // Buscar, filtrar o paginar desde la página: solo la sección de resultados (la página no se recarga). La misma dirección
        // sirve la página entera o la sección: que el navegador no guarde la sección y la muestre suelta al volver con «Atrás».
        Response.Headers.Vary = "X-Requested-With";
        if (Request.Headers.XRequestedWith != "XMLHttpRequest") return View(vm);
        Response.Headers.CacheControl = "no-store";
        return PartialView("_HistorialResultados", vm);
    }

    // GET /Studio/AuditoriaCasos/HistorialConteos — los números de la barra (cada opción con los DEMÁS filtros puestos) y los
    // auditores. Los pide la pantalla por detrás, cuando ya mostró la lista; mismos parámetros que Historial.
    [HttpGet]
    public async Task<IActionResult> HistorialConteos(string? q = null, string? periodo = null, DateTime? desde = null, DateTime? hasta = null,
        string? res = null, string? auditor = null, string? riesgo = null, string? sindocs = null, string? falla = null, string? rev = null)
    {
        var (filtros, soloDe, veTodos, _) = FiltrosDelHistorial(q, periodo, desde, hasta, res, auditor, riesgo, sindocs, falla, rev);
        var conteos = await app_ocr_ai_models.Services.Auditoria.FiltroHistorialCasos.ContarAsync(_db, ProcesoAuditoria, filtros, soloDe, HttpContext.RequestAborted);
        var t = conteos.FirstOrDefault(c => c.EsTotal == 1) ?? new app_ocr_ai_models.Services.Auditoria.ConteoHistorial();
        Response.Headers.CacheControl = "no-store";
        return Json(new
        {
            resoluciones = app_ocr_ai_models.Services.Auditoria.FiltroHistorialCasos.Resoluciones.ToDictionary(r => r.Clave, r => t.DeResolucion(r.Clave)),
            auditores = veTodos
                ? conteos.Where(c => c.EsTotal == 0 && !string.IsNullOrWhiteSpace(c.Auditor))
                    .OrderByDescending(c => c.DelAuditor).ThenBy(c => c.Auditor).Select(c => new { usuario = c.Auditor, n = c.DelAuditor }).ToList()
                : null,
            total = t.Total, riesgoAlto = t.RiesgoAlto, sinDocumentos = t.SinDocumentos, conFalla = t.ConFalla,
            todos = t.Todos, sinRevisar = t.SinRevisar, faltaSupervisor = t.FaltaSupervisor, conDiscrepancia = t.ConDiscrepancia,
            revisados = t.Revisados, conDictamen = t.ConDictamen,
        });
    }

    /// <summary>Lo elegido en la barra, igual para la página y para sus números. Un rango de fechas a mano manda sobre los
    /// accesos rápidos. Quien no ve todos, solo sus casos (sin usuario en la sesión: ninguno).</summary>
    private (app_ocr_ai_models.Services.Auditoria.FiltrosHistorial Filtros, string? SoloDe, bool VeTodos, string? Periodo) FiltrosDelHistorial(
        string? q, string? periodo, DateTime? desde, DateTime? hasta, string? res, string? auditor, string? riesgo, string? sindocs,
        string? falla, string? rev)
    {
        var hoy = app_ocr_ai_models.Services.HoraEcuador.DeUtc(DateTime.UtcNow).Date;
        if (desde == null && hasta == null)
            (desde, hasta) = periodo switch
            {
                "hoy" => (hoy, hoy),
                "7d"  => (hoy.AddDays(-6), hoy),
                "30d" => (hoy.AddDays(-29), hoy),
                "mes" => (new DateTime(hoy.Year, hoy.Month, 1), hoy),
                _     => ((DateTime?)null, (DateTime?)null)
            };
        else periodo = null;
        var veTodos = VeTodos;
        var filtros = new app_ocr_ai_models.Services.Auditoria.FiltrosHistorial(
            string.IsNullOrWhiteSpace(q) ? null : q.Trim(), desde, hasta,
            string.IsNullOrWhiteSpace(res) ? null : res.Trim(),
            veTodos ? app_ocr_ai_models.Services.Seguridad.AccesoCasos.UsuarioDe(auditor) : null,
            riesgo == "alto", sindocs == "1", falla == "1", string.IsNullOrWhiteSpace(rev) ? null : rev.Trim());
        var soloDe = veTodos ? null : app_ocr_ai_models.Services.Seguridad.AccesoCasos.Yo(User) ?? string.Empty;
        return (filtros, soloDe, veTodos, periodo);
    }

    /// <summary>El chip de la revisión, con lo que la página ya trajo de la base (sin otra consulta).</summary>
    private static app_ocr_ai_models.Services.Calidad.ResumenRevision? Revision(app_ocr_ai_models.Services.Auditoria.FilaCasoAuditoria f) =>
        !f.TieneAuditoria ? null
        : new app_ocr_ai_models.Services.Calidad.ResumenRevision(
            f.EstadoRevision switch
            {
                "faltasup" => app_ocr_ai_models.Services.Calidad.EstadoRevision.FaltaSupervisor,
                "revisado" => app_ocr_ai_models.Services.Calidad.EstadoRevision.Cerrado,
                _          => app_ocr_ai_models.Services.Calidad.EstadoRevision.SinRevisar,
            },
            f.Revisiones, f.Discrepan, f.RequiereSupervisor, f.TieneSupervisor, f.VeredictoFinal);

    // GET /Studio/AuditoriaCasos/Buscar?criterio=... — la búsqueda es idempotente:
    // GET (no POST) para que "atrás" desde un caso funcione y la URL sea compartible.
    [HttpGet]
    public async Task<IActionResult> Buscar(string? criterio)
    {
        var vm = new AuditoriaCasosViewModel
        {
            Criterio = criterio,
            Buscado  = true
        };

        if (string.IsNullOrWhiteSpace(criterio))
        {
            vm.Error = "Escribe el número de sobre o la cédula del afiliado.";
            return View(nameof(Index), vm);
        }

        var texto = criterio.Trim();
        string? sobre = null, cedula = null, nombre = null;
        if (texto.All(char.IsDigit))                                cedula = texto;
        else if (texto.Contains('-') || texto.Any(char.IsDigit))    sobre  = texto;
        else                                                        nombre = texto;

        try
        {
            vm.Resultados = await _armonix.BuscarSobresAsync(sobre, cedula, nombre, null, HttpContext.RequestAborted);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[REQ-046] Error al buscar sobre '{Criterio}' en Armonix.", criterio);
            vm.Error = $"Error al consultar Armonix: {ex.Message}";
        }

        // El resultado NO es una fila que redirige: es la FICHA del paciente ya
        // resuelta de la base (plan, deducible, carencia, preexistencias, anexo) y,
        // si el sobre ya tiene caso, el botón es ABRIRLO — nunca crear otro.
        foreach (var s in vm.Resultados.Take(3))
        {
            var item = new ResultadoSobreVM { Sobre = s };
            try { item.Ficha = await _ficha.ResolverAsync(s.NumeroSobre, s.NumeroContrato, s.CodigoProducto, s.CodigoRegion, ct: HttpContext.RequestAborted); }
            catch (Exception ex) { _logger.LogWarning(ex, "[REQ-046k] Ficha no resuelta para {Sobre} en la búsqueda.", s.NumeroSobre); }

            var existente = await BuscarCasoExistenteAsync(s.NumeroSobre);
            var (puedeVer, dueno) = existente != null ? await AccesoAsync(existente.Value.caseCode) : (true, null);
            // El historial del paciente (Armonix, 12 meses) se pide después, en segundo plano: aquí solo el pase.
            if (_historial != null && item.Ficha is { PacientePorIdentificar: false, PacienteNumero: int personaBusq } && (existente == null || puedeVer))
                item.HistorialToken = EmitirBusquedaHistorial(personaBusq, s.NumeroSobre, existente?.caseCode, item.Ficha.PacienteNombre);
            if (existente != null && !puedeVer)
            {
                item.AuditadoPor = dueno ?? "otro auditor";
            }
            else if (existente != null)
            {
                item.CaseCode = existente.Value.caseCode;
                item.TieneDictamen = existente.Value.tieneDictamen;
                item.DictamenEnCurso = _generaciones?.EnCurso(existente.Value.caseCode) != null;
                item.SinDocumentos = existente.Value.documentos == 0;
            }

            // ¿Completa a un sobre anterior? Solo el broker (rápido): el ejecutivo lo sabe
            // ANTES de abrir o auditar. Zendesk se consulta dentro del caso.
            try
            {
                item.Vinculo = await _vinculo.LeerVinculoAsync(s.NumeroSobre, HttpContext.RequestAborted);
                if (item.Vinculo?.SobreAnterior is string ant)
                    item.Vinculo.CasoAnterior = (await BuscarCasoExistenteAsync(ant))?.caseCode;
            }
            catch (Exception ex) { _logger.LogWarning(ex, "[REQ-046n] Vínculo no resuelto para {Sobre} en la búsqueda.", s.NumeroSobre); }
            vm.ResultadosRicos.Add(item);
        }

        return View(nameof(Index), vm);
    }

    /// <summary>El caso más reciente ya creado para este sobre, si existe.</summary>
    private async Task<(Guid caseCode, bool tieneDictamen, int documentos)?> BuscarCasoExistenteAsync(string numeroSobre)
    {
        var marca = $"\"numeroSobre\":\"{numeroSobre.Trim()}\"";
        var caso = await _db.ProcessCase.AsNoTracking()
            .Where(c => c.DefinitionCode == ProcesoAuditoria &&
                        c.Notes.Any(n => n.Title == OcrPromptHelper.ContextoSobreNoteTitle
                                      && n.Detail != null && n.Detail.Contains(marca)))
            .OrderByDescending(c => c.StartDate)
            .Select(c => new { c.CaseCode, Tiene = c.Notes.Any(n => n.Title == NoteAuditoriaCasos), Docs = c.DataFile.Count() })
            .FirstOrDefaultAsync();
        return caso == null ? null : (caso.CaseCode, caso.Tiene, caso.Docs);
    }

    // POST /Studio/AuditoriaCasos/Auditar  → crea el caso propio y va a su pantalla
    // (camino clásico, sin JavaScript; la pantalla usa AuditarStream).
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Auditar(
        string numeroSobre, string? numeroContrato, string? codigoProducto,
        string? codigoRegion, string? nombreTitular)
    {
        var r = await PrepararCasoAsync(numeroSobre, numeroContrato, codigoProducto, codigoRegion, nombreTitular,
                                        progreso: null, HttpContext.RequestAborted);
        if (r.Avisos.Count > 0) TempData["Error"] = string.Join(" ", r.Avisos);
        return r.CaseCode is Guid cc ? RedirectToAction(nameof(Caso), new { caseCode = cc }) : RedirectToAction(nameof(Index));
    }

    // POST /Studio/AuditoriaCasos/AuditarStream — lo mismo que Auditar, informando por SSE
    // el avance REAL de cada paso: búsqueda en M-Files (cuántos documentos), cada documento
    // leído (n/total), la ficha del paciente (quién, plan, deducible) y el anexo vinculado.
    // La ficha corre EN PARALELO con la lectura de documentos: sale de la base, no de los PDF.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task AuditarStream(
        string numeroSobre, string? numeroContrato, string? codigoProducto,
        string? codigoRegion, string? nombreTitular)
    {
        var ct = HttpContext.RequestAborted;
        Response.ContentType = "text/event-stream";
        Response.Headers["Cache-Control"]     = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";
        var gate = new SemaphoreSlim(1, 1);
        async Task Emitir(string ev, object data)
        {
            await gate.WaitAsync(ct);
            try
            {
                await Response.Body.WriteAsync(Encoding.UTF8.GetBytes($"event: {ev}\ndata: {JsonSerializer.Serialize(data)}\n\n"), ct);
                await Response.Body.FlushAsync(ct);
            }
            finally { gate.Release(); }
        }

        try
        {
            await Emitir("paso", new { paso = 0, estado = "now", texto = "Buscando el sobre en M-Files" });
            var r = await PrepararCasoAsync(numeroSobre, numeroContrato, codigoProducto, codigoRegion, nombreTitular,
                (paso, estado, texto) => Emitir("paso", new { paso, estado, texto }), ct);
            if (r.CaseCode is Guid cc)
                await Emitir("done", new { url = Url.Action(nameof(Caso), new { caseCode = cc }), avisos = r.Avisos });
            else
                await Emitir("error", new { mensaje = string.Join(" ", r.Avisos) });
        }
        catch (OperationCanceledException) { /* el usuario cerró la pantalla */ }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[REQ-046] AuditarStream falló para {NumeroSobre}.", numeroSobre);
            try { await Emitir("error", new { mensaje = ex.Message }); } catch { /* cliente cerrado */ }
        }
    }

    /// <summary>Resultado de preparar un caso: su código (null si no se creó) y avisos para el auditor.</summary>
    private sealed record CasoPreparado(Guid? CaseCode, List<string> Avisos);

    /// <summary>
    /// Crea el caso del sobre (o devuelve el existente), trae y lee sus documentos en una
    /// pasada paralela y resuelve la ficha del paciente EN PARALELO con esa lectura.
    /// <paramref name="progreso"/>(paso 0-3, "now"|"done", texto) informa el avance real.
    /// </summary>
    private async Task<CasoPreparado> PrepararCasoAsync(
        string numeroSobre, string? numeroContrato, string? codigoProducto,
        string? codigoRegion, string? nombreTitular,
        Func<int, string, string, Task>? progreso, CancellationToken ct)
    {
        Task Paso(int n, string estado, string texto) => progreso?.Invoke(n, estado, texto) ?? Task.CompletedTask;
        var avisos = new List<string>();

        if (string.IsNullOrWhiteSpace(numeroSobre))
            return new CasoPreparado(null, new() { "Falta el número de sobre." });

        // UN sobre = UN caso. Antes cada clic en "Auditar" creaba un ProcessCase
        // nuevo y la lista de recientes enseñaba el mismo sobre tres veces. Si el
        // caso ya existe CON documentos, se ABRE; regenerar el dictamen se hace desde adentro.
        // Si existe SIN documentos (M-Files no respondió o no los tenía aún), se vuelven a
        // traer al MISMO caso: si no, el sobre quedaba atrapado en un caso vacío para siempre.
        var yaExiste = await BuscarCasoExistenteAsync(numeroSobre);
        if (yaExiste != null)
        {
            var (puede, dueno) = await AccesoAsync(yaExiste.Value.caseCode);
            if (!puede)
                return new CasoPreparado(null, new() { $"Este sobre ya lo está auditando {dueno ?? "otro auditor"}." });
        }
        if (yaExiste != null && yaExiste.Value.documentos > 0)
        {
            await Paso(3, "done", "El sobre ya tenía caso: abriéndolo");
            return new CasoPreparado(yaExiste.Value.caseCode, avisos);
        }

        ProcessCase caso;
        if (yaExiste != null)
        {
            caso = await _db.ProcessCase.Include(c => c.Notes).Include(c => c.DataFile)
                .FirstAsync(c => c.CaseCode == yaExiste.Value.caseCode, ct);
            await Paso(0, "now", "El caso existía sin documentos: volviendo a buscarlos en M-Files");
        }
        else
        {
            var proceso = await _db.Process.FindAsync(new object[] { ProcesoAuditoria }, ct);
            if (proceso == null)
                return new CasoPreparado(null, new() { $"No existe el proceso '{ProcesoAuditoria}'." });

            caso = new ProcessCase
            {
                CaseCode       = Guid.NewGuid(),
                DefinitionCode = ProcesoAuditoria,
                StartDate      = DateTime.UtcNow,
                State          = "Started"
            };
            _db.ProcessCase.Add(caso);
            await _db.SaveChangesAsync(ct);

            // Contexto del sobre (Note "ContextoSobre") para el agente y las tools
            var contexto = new Dictionary<string, string?>
            {
                ["numeroSobre"]    = numeroSobre.Trim(),
                ["numeroContrato"] = numeroContrato,
                ["producto"]       = codigoProducto,
                ["codigoRegion"]   = codigoRegion,
                ["nombreTitular"]  = nombreTitular,
                ["origen"]         = "Armonix"
            };
            _db.Note.Add(new Note
            {
                CaseCode  = caso.CaseCode,
                Title     = OcrPromptHelper.ContextoSobreNoteTitle,
                Detail    = JsonSerializer.Serialize(contexto),
                CreatedAt = DateTime.UtcNow,
                CreatedBy = $"auditoria-casos|{User?.Identity?.Name}"
            });
            await _db.SaveChangesAsync(ct);
        }

        // ── Dos trabajos EN PARALELO ──
        // (a) Documentos: UNA búsqueda en M-Files y, por documento, UNA descarga cuyos
        //     bytes van a Blob y a OCR; 4 a la vez. No toca el DbContext del request.
        // (b) Ficha del paciente: sale de la BASE (contrato → plan → anexo, deducible,
        //     preexistencias), no de los PDF; usa el DbContext del request.
        // Los documentos leídos se guardan DESPUÉS de que (b) termina: un DbContext no
        // admite dos operaciones a la vez.
        var scopes = HttpContext.RequestServices.GetRequiredService<IServiceScopeFactory>();
        var lecturaTask = Task.Run(async () =>
        {
            return await _armonix.LeerDocumentosSobreAsync(numeroSobre.Trim(), scopes,
                async total =>
                {
                    await Paso(0, "done", total == 0 ? "M-Files no devolvió documentos para este sobre"
                                                     : $"{total} documento(s) encontrados en M-Files");
                    if (total > 0) await Paso(1, "now", $"Leyendo {total} documento(s), 4 a la vez");
                },
                (listos, total, nombre) => Paso(1, "now", $"Leído {listos} de {total} · {nombre}"),
                paralelo: 4, ct);
        }, ct);

        var fichaTask = Task.Run(async () =>
        {
            await Paso(2, "now", "Consultando contrato, beneficiarios y plan en la base");
            try
            {
                await ResolverYGuardarFichaAsync(caso, ct);
                var f = LeerFicha(caso);
                if (f == null || !f.PlanResuelto)
                {
                    await Paso(2, "done", "No se pudo resolver la ficha en la base (se reintenta al abrir el caso)");
                    await Paso(3, "done", "Sin plan resuelto: el anexo se elige en el caso");
                    return;
                }
                var quien = f.PacientePorIdentificar ? $"paciente por identificar ({f.Beneficiarios.Count} beneficiarios)"
                                                     : $"{f.PacienteNombre} · {f.PacienteRelacion}";
                var ded = f.DeducibleMonto is decimal d ? $" · deducible USD {d:0.00}" : "";
                await Paso(2, "done", $"{quien} · {f.NombreComercial ?? f.NombrePlan ?? f.CodigoPlanInterno}{ded}");
                await Paso(3, "done", f.AnexoId != null ? $"Anexo vinculado: {f.AnexoCodigoPlan} (automático)"
                                                        : $"Sin anexo cargado para el plan {f.CodigoPlanInterno}: elígelo en el caso");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[REQ-046k] No se pudo resolver la ficha del sobre {NumeroSobre}.", numeroSobre);
                await Paso(2, "done", "No se pudo resolver la ficha en la base (se reintenta al abrir el caso)");
                await Paso(3, "done", "Sin plan resuelto: el anexo se elige en el caso");
            }
        }, ct);

        // (c) ¿Completa a un sobre anterior? + la atención en Zendesk de los dos tickets.
        //     Broker + Zendesk por servicio: no toca el DbContext, corre a la par.
        var vinculoTask = Task.Run(async () =>
        {
            await Paso(4, "now", "Consultando el broker y los tickets en Zendesk");
            try
            {
                var v = await _vinculo.ResolverAsync(numeroSobre.Trim(), ct);
                await Paso(4, "done", v == null ? "El sobre no aparece en el broker"
                    : (v.CompletaAnterior ? $"Completa el sobre {v.SobreAnterior}" + (v.DocumentosAnteriorRecuperados ? "" : " · llegó SIN sus documentos") + " · "
                                          : "") + (v.Ticket is long t ? $"ticket #{t}" + (v.ZendeskActual?.EstadoSignifica is string e ? $" ({e})" : "") : "sin ticket todavía"));
                return v;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[REQ-046n] Vínculo/Zendesk no resuelto para {NumeroSobre}.", numeroSobre);
                await Paso(4, "done", "No se pudo consultar Zendesk (se reintenta al abrir el caso)");
                return null;
            }
        }, ct);

        // La ficha primero: libera el DbContext para guardar los documentos.
        await fichaTask;
        try
        {
            var lectura = await lecturaTask;
            if (lectura.Leidos.Count > 0)
            {
                await Paso(1, "now", "Guardando los documentos leídos");
                var ids = await _armonix.GuardarDocumentosLeidosAsync(caso, _db, lectura, ct);
                var conTexto = lectura.Leidos.Count(d => d.Url != null && !string.IsNullOrWhiteSpace(d.Texto));
                await Paso(1, "done", $"{ids.Count} documento(s) guardados · {conTexto} con texto OCR");
            }
            else await Paso(1, "done", "Sin documentos que leer");
            avisos.AddRange(lectura.Advertencias);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[REQ-046] Error al traer/leer los documentos del sobre {NumeroSobre}.", numeroSobre);
            avisos.Add($"No se pudieron traer los documentos del sobre: {ex.Message}");
            await Paso(1, "done", "Error al traer los documentos");
        }

        // El vínculo se guarda al final (el DbContext ya está libre).
        var vinculo = await vinculoTask;
        if (vinculo != null) await GuardarVinculoAsync(caso, vinculo, ct);

        return new CasoPreparado(caso.CaseCode, avisos);
    }


    // GET /Studio/AuditoriaCasos/UbicarEnDocumento?caseCode=&fileId=&pagina=&texto=
    // Hoja ESCANEADA (sin capa de texto): el OCR ubica la frase citada y devuelve sus
    // recuadros relativos a la hoja, para marcarla en el visor. Solo documentos del caso.
    [HttpGet]
    public async Task<IActionResult> UbicarEnDocumento(Guid caseCode, int fileId, int pagina, string? texto, CancellationToken ct)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (caseCode == Guid.Empty || fileId <= 0 || pagina <= 0 || string.IsNullOrWhiteSpace(texto))
            return BadRequest(new { ok = false });
        var file = await _db.DataFile.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId && f.CaseCode == caseCode, ct);
        if (file == null) return NotFound(new { ok = false });
        var cajas = await _citas.UbicarAsync(file, pagina, texto.Length > 400 ? texto[..400] : texto, ct);
        return Json(new { ok = cajas is { Count: > 0 }, pagina, cajas = cajas ?? new List<CajaRelativa>() });
    }
    /// <summary>Las liquidaciones del reclamo para el modelo (dictamen y copiloto). Null si no hay o si la base no responde.</summary>
    private async Task<string?> TextoLiquidacionesAsync(ProcessCase caso, CancellationToken ct)
    {
        if (_liquidaciones == null) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var numeroSobre = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre");
            return app_ocr_ai_models.Services.Sobres.LiquidacionesReclamoService.TextoParaModelo(await _liquidaciones.DelSobreAsync(numeroSobre, cts.Token));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        { _logger.LogWarning(ex, "Liquidaciones del reclamo no leídas para el modelo en {CaseCode}.", caso.CaseCode); return null; }
    }

    // GET /Studio/AuditoriaCasos/HistorialPaciente?caseCode= — el historial del paciente en Armonix (12 meses): sus atenciones, las
    // del mismo diagnóstico que este sobre, lo que ya se le negó y por qué, y los avisos de reglas fijas. También para un sobre
    // nuevo, sin liquidar. Dentro van las liquidaciones del reclamo de este sobre, si ya se liquidó. La pantalla lo pide en
    // segundo plano: chip en la ficha, pestaña «Historial» a la izquierda y panel FLOTANTE (no ocupa la columna de la ficha).
    // 204 si no hay paciente ni liquidación; 503 si la base no responde.
    [HttpGet]
    public async Task<IActionResult> HistorialPaciente(Guid caseCode, bool forzar = false)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_historial == null && _liquidaciones == null) return NoContent();
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return NotFound();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            var ficha = LeerFicha(caso);
            var numeroSobre = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre");
            // Al abrir el caso se consulta SIEMPRE en vivo (también con el ↻); lo leído queda media hora para que el dictamen
            // y el chat usen esa misma lectura en vez de volver a la base.
            var h = await LeerHistorialAsync(caso, cts.Token, forzar: true);
            return await VistaHistorialAsync(h, ficha?.PacienteNumero, ficha?.PacienteNombre, numeroSobre, "audHist",
                                             Url.Action("LiquidacionPdf", new { caseCode }), cts.Token, forzar: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "No se pudo leer el historial del paciente de {CaseCode}.", caseCode);
            return StatusCode(503);
        }
    }

    // GET /Studio/AuditoriaCasos/RecorridoContratos?caseCode=[&parte=resumen] — todos los contratos en los que el paciente es o
    // fue beneficiario (titular o dependiente, cualquier estado y producto), con lo que lo cubría el día de la atención. Se
    // pide por partes, y en vivo cada vez:
    //   parte=resumen  al abrir el caso, en segundo plano: el chip, la pestaña con cuántos son y el cajón vacío (consulta liviana);
    //   (sin parte)    al abrir el cajón: el contenido (planes, deducibles, carencias, lo de antes y el historial).
    // Las preexistencias y quiénes están en cada contrato, al desplegar ese plan (ContratoFicha). 204 si el paciente no está
    // identificado; 503 si la base no responde.
    [HttpGet]
    public async Task<IActionResult> RecorridoContratos(Guid caseCode, string? parte = null)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_recorrido == null) return NoContent();
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return NotFound();
        var ficha = LeerFicha(caso);
        if (ficha?.PacienteNumero is not int persona) return NoContent();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            int.TryParse(new string((ficha.NumeroContrato ?? "").Where(char.IsDigit).ToArray()), out var numero);
            var resumen = parte == "resumen";
            var r = await _recorrido.DeLaPersonaAsync(persona, FechaAtencionDelCaso(caso), (ficha.Region ?? "", ficha.Producto ?? "", numero), cts.Token, completo: !resumen);
            if (r == null || r.Filas.Count == 0) return NoContent();
            ViewData["ficha"] = ficha;
            if (resumen)
            {
                ViewData["cuerpoUrl"] = Url.Action("RecorridoContratos", new { caseCode });
                return PartialView("_RecorridoContratosResumen", r);
            }
            ViewData["fichaUrl"] = Url.Action("ContratoFicha", new { caseCode });
            return PartialView("_RecorridoContratos", r);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "No se pudo leer el recorrido de contratos de {CaseCode}.", caseCode);
            return StatusCode(503);
        }
    }

    // GET /Studio/AuditoriaCasos/ContratoFicha?caseCode=&region=&producto=&numero= — la ficha de UNO de los contratos del
    // recorrido para el paciente del caso (plan, deducible, carencias, preexistencias, beneficiarios), con lo que cambia frente al
    // contrato del caso. Se pide al abrir esa fila. Solo contratos en los que el paciente está: otro contrato da 204.
    // persona: la ficha del paciente en ese contrato, si es otra de su misma cédula (Armonix tiene a veces dos o más); el
    // servidor comprueba que lo sea.
    [HttpGet]
    public async Task<IActionResult> ContratoFicha(Guid caseCode, string region, string producto, int numero, int? persona = null)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return NotFound();
        var fichaCaso = LeerFicha(caso);
        if (fichaCaso?.PacienteNumero is not int pacienteCaso || numero <= 0) return NoContent();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            var quien = persona ?? pacienteCaso;
            if (quien != pacienteCaso && (_recorrido == null || !(await _recorrido.FichasDeLaMismaCedulaAsync(pacienteCaso, cts.Token)).Contains(quien)))
                return NoContent();
            var otra = await _ficha.ResolverAsync(null, numero.ToString(), producto, region, quien, cts.Token);
            if (otra == null || otra.PacienteEsBeneficiario != true) return NoContent();
            var atencion = FechaAtencionDelCaso(caso);
            var esDelCasoPedido = numero.ToString() == new string((fichaCaso.NumeroContrato ?? "").Where(char.IsDigit).ToArray())
                                  && string.Equals(producto, fichaCaso.Producto, StringComparison.OrdinalIgnoreCase)
                                  && string.Equals(region, fichaCaso.Region, StringComparison.OrdinalIgnoreCase);
            // Se compara contra el contrato del caso leído EN VIVO, como el otro: la ficha guardada puede ser de antes (sin el
            // detalle de las preexistencias, o con preexistencias que ya cambiaron en Armonix).
            if (!esDelCasoPedido && fichaCaso.NumeroContrato != null)
                fichaCaso = await _ficha.ResolverAsync(null, fichaCaso.NumeroContrato, fichaCaso.Producto, fichaCaso.Region, pacienteCaso, cts.Token) ?? fichaCaso;
            var esDelCaso = esDelCasoPedido;
            return PartialView("_ContratoFicha", new app_ocr_ai_models.Services.Afiliado.ContratoFichaVm(
                otra, esDelCaso ? null : fichaCaso, (atencion ?? DateTime.Today).Date, atencion != null, esDelCaso,
                esDelCaso ? new List<string>() : app_ocr_ai_models.Services.Afiliado.RecorridoContratosService.Diferencias(otra, fichaCaso, (atencion ?? DateTime.Today).Date)));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "No se pudo leer la ficha del contrato {Producto} {Numero} de {CaseCode}.", producto, numero, caseCode);
            return StatusCode(503);
        }
    }

    /// <summary>La fecha de la atención según el dictamen (DatosCaso.FechaAtencion); null si todavía no hay dictamen o no la
    /// trae. Acepta «28/08/2026», «2026-08-28» y texto alrededor («Atención del 28/08/2026»).</summary>
    private static DateTime? FechaAtencionDelCaso(ProcessCase caso)
    {
        var nd = caso.Notes.Where(n => n.Title == NoteAuditoriaCasos).OrderByDescending(n => n.CreatedAt).FirstOrDefault();
        if (nd == null || string.IsNullOrWhiteSpace(nd.Detail) || !nd.Detail.TrimStart().StartsWith('{')) return null;
        try
        {
            var texto = JsonSerializer.Deserialize<AuditoriaCasoDto>(nd.Detail, JsonOpts)?.DatosCaso?.FechaAtencion;
            return app_ocr_ai_models.Services.Afiliado.RecorridoContratosService.FechaDe(texto);
        }
        catch (JsonException) { return null; }
    }

    // GET /Studio/AuditoriaCasos/HistorialBusqueda?t= — el mismo historial en la pantalla Buscar, antes de abrir o auditar el
    // sobre. «t» lo emitió la búsqueda de este usuario (paciente y sobre del lado del servidor, 1 h): el navegador no elige a
    // quién consultar. Sin caso todavía, el diagnóstico sale de lo que declaró el afiliado en el ticket.
    [HttpGet]
    public async Task<IActionResult> HistorialBusqueda(string t)
    {
        if (_historial == null || BusquedaHistorial(t) is not { } b) return NoContent();
        var ct = HttpContext.RequestAborted;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            List<string?>? textos = null;
            if (b.CaseCode is Guid cc0)
                textos = await _db.DataFile.AsNoTracking().Where(d => d.CaseCode == cc0).Select(d => d.Text).ToListAsync(cts.Token);
            var h = await ArmarHistorialAsync(b.Persona, b.Sobre, b.CaseCode, textos, cts.Token, forzar: true);   // en vivo, como el caso
            return await VistaHistorialAsync(h, b.Persona, b.Paciente, b.Sobre, "audHist-" + t[..8],
                                             Url.Action("LiquidacionPdf", new { h = t }), cts.Token, enBusqueda: true, forzar: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "No se pudo leer el historial del sobre {Sobre} en la búsqueda.", b.Sobre);
            return StatusCode(503);
        }
    }

    /// <summary>Lo que la búsqueda dejó para pedir el historial de un resultado: quién es el paciente y de qué sobre.</summary>
    private sealed record HistorialBuscado(int Persona, string Sobre, Guid? CaseCode, string? Paciente);

    private Microsoft.Extensions.Caching.Memory.IMemoryCache Cache =>
        HttpContext.RequestServices.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();

    /// <summary>Un pase para pedir el historial de un resultado de la búsqueda (1 h, del lado del servidor).</summary>
    private string EmitirBusquedaHistorial(int persona, string sobre, Guid? caseCode, string? paciente)
    {
        var t = Guid.NewGuid().ToString("N");
        Microsoft.Extensions.Caching.Memory.CacheExtensions.Set(Cache, "hist-busq:" + t, new HistorialBuscado(persona, sobre, caseCode, paciente), TimeSpan.FromHours(1));
        return t;
    }

    private HistorialBuscado? BusquedaHistorial(string? t) =>
        !string.IsNullOrWhiteSpace(t) && t.Length == 32 && Microsoft.Extensions.Caching.Memory.CacheExtensions.TryGetValue(Cache, "hist-busq:" + t, out HistorialBuscado? b) ? b : null;

    /// <summary>
    /// Arma la vista del historial: las liquidaciones del reclamo del sobre, el ticket de Zendesk de cada sobre y su visor en
    /// Armonix web. La misma vista sirve al caso y a la búsqueda (enBusqueda: además, el resumen visible en la tarjeta).
    /// </summary>
    private async Task<IActionResult> VistaHistorialAsync(app_ocr_ai_models.Services.Sobres.HistorialPaciente? h, int? persona, string? paciente,
        string? numeroSobre, string id, string? liqUrl, CancellationToken ct, bool enBusqueda = false, bool forzar = false)
    {
        h ??= new app_ocr_ai_models.Services.Sobres.HistorialPaciente { Meses = app_ocr_ai_models.Services.Sobres.HistorialPacienteService.Meses, Hoy = DateTime.Today };
        if (_liquidaciones != null) h.Liquidaciones = await _liquidaciones.DelSobreAsync(numeroSobre, ct, forzar);
        var hayPaciente = persona != null;
        if (!hayPaciente && h.Liquidaciones.Count == 0) return NoContent();
        // Cada referencia «rec. 2133950379-1» abre la liquidación en el visor (solo si el paciente está identificado).
        if (hayPaciente && _liquidacionPdf != null) ViewData["liqUrl"] = liqUrl;
        // Cada sobre lleva su ticket de Zendesk y su visor de documentos en Armonix web (consultas360), que pide la persona.
        var sobres = h.Atenciones.Select(a => a.Sobre).Concat(h.Liquidaciones.SelectMany(r => r.Alcances).Select(a => a.Sobre))
                      .Where(s => s != null).Select(s => s!).ToList();
        if (sobres.Count > 0) h.Tickets = await _vinculo.TicketsDeSobresAsync(sobres, ct);
        var armonixWeb = (HttpContext.RequestServices.GetRequiredService<IConfiguration>()["Saludsa:BaseUrls:ArmonixWeb"] ?? "").TrimEnd('/');
        if (hayPaciente && armonixWeb.Length > 0)
            h.ArmonixSobre = app_ocr_ai_models.Services.EnlacesSistemas.ArmonixSobre(armonixWeb, "{sobre}", persona!.Value);   // la vista pone el sobre
        ViewData["tickets"] = h.Tickets;
        ViewData["armonixSobre"] = h.ArmonixSobre;
        ViewData["histId"] = id;
        ViewData["paciente"] = paciente;
        ViewData["sobre"] = numeroSobre;
        ViewData["enBusqueda"] = enBusqueda;
        return PartialView("_HistorialPaciente", h);
    }

    // GET /Studio/AuditoriaCasos/LiquidacionPdf?caseCode=&reclamo=&alcance= (o ?h= desde la búsqueda) — la liquidación de un
    // reclamo del paciente en PDF (la carta que recibe el afiliado, generada por api-armonix), para el visor. Solo si el
    // reclamo es del paciente de ese caso o de esa búsqueda (lo comprueba la base, no el navegador).
    [HttpGet]
    public async Task<IActionResult> LiquidacionPdf(Guid caseCode, long reclamo, int alcance, string? h = null)
    {
        if (_liquidacionPdf == null || reclamo <= 0 || alcance < 0) return NotFound();
        var ct = HttpContext.RequestAborted;
        int persona;
        if (caseCode != Guid.Empty)
        {
            { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
            var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
            if (caso == null || LeerFicha(caso)?.PacienteNumero is not int p) return NotFound();
            persona = p;
        }
        else if (BusquedaHistorial(h) is { } b) persona = b.Persona;
        else return NotFound();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            var pdf = await _liquidacionPdf.DelPacienteAsync(persona, reclamo, alcance, cts.Token);
            if (pdf == null) return NotFound("Armonix no devolvió la liquidación de este reclamo.");
            var cd = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("inline");
            cd.SetHttpFileName($"Liquidacion-{reclamo}-{alcance}.pdf");
            Response.Headers["Content-Disposition"] = cd.ToString();
            Response.Headers["Cache-Control"] = "private, max-age=1800";
            return File(pdf, "application/pdf");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "No se pudo traer la liquidación {Reclamo}-{Alcance}.", reclamo, alcance);
            return StatusCode(503, "Armonix no respondió.");
        }
    }

    /// <summary>
    /// El historial del paciente del caso: quién (la ficha), qué CIE-10 traen los documentos y qué facturas (para reconocer la
    /// misma factura ya liquidada en otra atención). Null si no hay servicio o el paciente no está identificado.
    /// </summary>
    private async Task<app_ocr_ai_models.Services.Sobres.HistorialPaciente?> LeerHistorialAsync(ProcessCase caso, CancellationToken ct, bool forzar = false)
    {
        if (_historial == null || LeerFicha(caso)?.PacienteNumero is not int persona) return null;
        var textos = caso.DataFile is { Count: > 0 } cargados
            ? cargados.Select(d => d.Text).ToList()
            : await _db.DataFile.AsNoTracking().Where(d => d.CaseCode == caso.CaseCode).Select(d => d.Text).ToListAsync(ct);
        return await ArmarHistorialAsync(persona, OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre"), caso.CaseCode, textos, ct, forzar);
    }

    /// <summary>
    /// El historial de una persona visto desde un sobre. El diagnóstico del sobre: los CIE-10 de sus documentos más los que
    /// declaró el afiliado en el ticket; las facturas del caso (si existe) para reconocer la misma factura ya liquidada.
    /// </summary>
    private async Task<app_ocr_ai_models.Services.Sobres.HistorialPaciente?> ArmarHistorialAsync(int persona, string? numeroSobre, Guid? caseCode,
        IEnumerable<string?>? textos, CancellationToken ct, bool forzar = false)
    {
        if (_historial == null) return null;
        var cie = app_ocr_ai_models.Services.Sobres.HistorialPacienteService.Cie10DeTextos(textos ?? Array.Empty<string?>());
        cie = cie.Union(await _vinculo.DiagnosticosDeclaradosAsync(numeroSobre, ct)).Distinct().ToList();
        var facturas = _prestadores == null || caseCode is not Guid cc ? new List<app_ocr_ai_models.Services.Sobres.FacturaDelSobre>()
            : (await _prestadores.FacturasDelCasoAsync(cc, ct)).Select(f => new app_ocr_ai_models.Services.Sobres.FacturaDelSobre(f.Ruc, f.NumeroFactura)).ToList();
        return await _historial.DelPacienteAsync(persona, numeroSobre, cie, facturas, ct, forzar);
    }

    /// <summary>El historial del paciente para el modelo (dictamen y copiloto). Null si no hay o si la base no responde.</summary>
    private async Task<string?> TextoHistorialAsync(ProcessCase caso, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        try { return app_ocr_ai_models.Services.Sobres.HistorialPacienteService.TextoParaModelo(await LeerHistorialAsync(caso, cts.Token)); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        { _logger.LogWarning(ex, "Historial del paciente no leído para el modelo en {CaseCode}.", caso.CaseCode); return null; }
    }

    // GET /Studio/AuditoriaCasos/ZendeskCaso?caseCode= — refresca el vínculo con el sobre
    // anterior y la atención en Zendesk (con notas internas: esto lo ve el AUDITOR).
    // La pantalla del caso lo pide en segundo plano: abre con lo guardado y se actualiza.
    [HttpGet]
    public async Task<IActionResult> ZendeskCaso(Guid caseCode)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        var caso = await _db.ProcessCase.Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode);
        if (caso == null) return NotFound();
        var numeroSobre = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre");
        var v = await _vinculo.ResolverAsync(numeroSobre, HttpContext.RequestAborted);
        // Lo consultado se muestra aunque no se pueda guardar (la base no acepta la escritura, se cayó la conexión): guardar
        // es para la próxima vez, no condición para ver el ticket.
        if (v != null)
        {
            try { await GuardarVinculoAsync(caso, v, HttpContext.RequestAborted); }
            catch (DbUpdateException ex) { _logger.LogWarning(ex, "No se pudo guardar el vínculo de Zendesk de {CaseCode}; se muestra igual.", caseCode); }
        }
        return PartialView("_VinculoZendesk", new VinculoZendeskVM { CaseCode = caseCode, Vinculo = v ?? LeerVinculo(caso), Refrescado = v != null, EnVisor = true });
    }

    // GET /Studio/AuditoriaCasos/VinculoBusqueda?numeroSobre= — en la BÚSQUEDA, la pantalla
    // lo pide en paralelo por cada sobre: lo que se está completando (notas internas y
    // comentarios del ticket anterior) queda cargado ahí mismo, antes de abrir el caso.
    [HttpGet]
    public async Task<IActionResult> VinculoBusqueda(string numeroSobre)
    {
        var v = await _vinculo.ResolverAsync(numeroSobre, HttpContext.RequestAborted);
        if (v?.SobreAnterior != null) v.CasoAnterior = (await BuscarCasoExistenteAsync(v.SobreAnterior))?.caseCode;
        return PartialView("_VinculoZendesk", new VinculoZendeskVM { Vinculo = v, Refrescado = true, SinBanner = true, EnVisor = false });
    }

    // GET /Studio/AuditoriaCasos/AdjuntoZendesk?numeroSobre=&ticket=&adjunto= — abre A PEDIDO
    // un documento adjunto en Zendesk, pasando por el servidor (el token no sale al navegador)
    // y SOLO si el ticket es el del sobre o el de su anterior.
    [HttpGet]
    public async Task<IActionResult> AdjuntoZendesk(string numeroSobre, long ticket, long adjunto)
    {
        var r = await _vinculo.AbrirAdjuntoAsync(numeroSobre, ticket, adjunto, HttpContext.RequestAborted);
        if (r == null) return NotFound("El adjunto no corresponde a este sobre o ya no está en Zendesk.");
        return await ServirAdjuntoAsync(r.Value, HttpContext.RequestAborted);
    }

    /// <summary>Un archivo ya leído (de M-Files) con las mismas reglas que un adjunto de Zendesk; el tipo sale de su extensión.</summary>
    private IActionResult ServirArchivo(byte[] bytes, string nombre)
    {
        var tipo = System.IO.Path.GetExtension(nombre).TrimStart('.').ToLowerInvariant() switch
        {
            "pdf" => "application/pdf", "jpg" or "jpeg" => "image/jpeg", "png" => "image/png", "gif" => "image/gif",
            "webp" => "image/webp", "bmp" => "image/bmp", "tif" or "tiff" => "image/tiff", _ => "application/octet-stream"
        };
        var enLinea = TiposEnLinea.Contains(tipo);
        var cd = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue(enLinea ? "inline" : "attachment");
        cd.SetHttpFileName(nombre);
        Response.Headers["Content-Disposition"] = cd.ToString();
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        if (tipo != "application/pdf") Response.Headers["Content-Security-Policy"] = "sandbox";
        Response.Headers["Cache-Control"] = "private, max-age=1800";
        return File(bytes, enLinea ? tipo : "application/octet-stream");
    }

    /// <summary>Lo que se abre en el navegador dentro de Nexus: PDF e imágenes. Lo demás se descarga.</summary>
    private static readonly HashSet<string> TiposEnLinea = new(StringComparer.OrdinalIgnoreCase)
    { "application/pdf", "image/png", "image/jpeg", "image/gif", "image/webp", "image/bmp", "image/tiff" };

    /// <summary>
    /// Sirve un adjunto de Zendesk. Lo subió un tercero (el afiliado, un ejecutivo): un HTML o un SVG servido «inline» desde el
    /// dominio de Nexus correría su código con la sesión del auditor. Por eso solo PDF e imágenes van en línea, con su tipo; el
    /// resto se descarga como binario, siempre sin que el navegador adivine el tipo (nosniff) y, salvo el PDF, en una caja sin scripts.
    /// </summary>
    private async Task<IActionResult> ServirAdjuntoAsync((HttpResponseMessage Respuesta, string Tipo, string Nombre) adj, CancellationToken ct)
    {
        var (resp, tipo, nombre) = adj;
        HttpContext.Response.RegisterForDispose(resp);
        var limpio = (tipo ?? "").Split(';')[0].Trim();
        var enLinea = TiposEnLinea.Contains(limpio);
        // Nombre con tildes ("historia clínica.pdf"): un header crudo con no-ASCII tumba la
        // respuesta; así va filename (escapado) + filename* (UTF-8).
        var cd = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue(enLinea ? "inline" : "attachment");
        cd.SetHttpFileName(nombre);
        Response.Headers["Content-Disposition"] = cd.ToString();
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        // El visor de PDF de Chrome no abre bajo sandbox (el de Nexus lee los bytes con fetch y no lo nota, pero «abrir en otra
        // pestaña» sí): el PDF va sin él; con su tipo y nosniff no corre código en el dominio de Nexus.
        if (limpio != "application/pdf") Response.Headers["Content-Security-Policy"] = "sandbox";
        Response.Headers["Cache-Control"] = "private, max-age=1800";   // reabrirlo no vuelve a Zendesk
        return File(await resp.Content.ReadAsStreamAsync(ct), enLinea ? limpio : "application/octet-stream");
    }

    /// <summary>Guarda el vínculo + Zendesk en la Note 'VinculoSobre' (con el caso Nexus del anterior, si existe).</summary>
    private async Task GuardarVinculoAsync(ProcessCase caso, VinculoSobre v, CancellationToken ct)
    {
        if (v.SobreAnterior != null)
            v.CasoAnterior = (await BuscarCasoExistenteAsync(v.SobreAnterior))?.caseCode;
        var json = JsonSerializer.Serialize(v);
        var nota = caso.Notes.FirstOrDefault(n => n.Title == NoteVinculoSobre);
        if (nota != null) nota.Detail = json;
        else _db.Note.Add(new Note
        {
            CaseCode  = caso.CaseCode,
            Title     = NoteVinculoSobre,
            Detail    = json,
            CreatedAt = DateTime.UtcNow,
            CreatedBy = $"vinculo-sobre|{User?.Identity?.Name}"
        });
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Lee el vínculo guardado del caso (Note 'VinculoSobre').</summary>
    private VinculoSobre? LeerVinculo(ProcessCase caso)
    {
        var nota = caso.Notes.FirstOrDefault(n => n.Title == NoteVinculoSobre);
        if (nota == null || string.IsNullOrWhiteSpace(nota.Detail)) return null;
        try { return JsonSerializer.Deserialize<VinculoSobre>(nota.Detail, JsonOpts); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Carencias para el modelo, SEPARADAS: ambulatoria y hospitalaria con sus días y la fecha en
    /// que se cumplen, más las propias del contrato (Cl23) que prevalecen en sus coberturas.
    /// </summary>
    private static string TextoCarencias(FichaAfiliado f)
    {
        var sb = new StringBuilder();
        string Linea(string tipo, int? dias, string? hasta) =>
            dias == null ? $"- Carencia {tipo}: no determinada (sin plan)."
            : dias <= 0 ? $"- Carencia {tipo}: el plan no tiene."
            : $"- Carencia {tipo}: {dias} días del plan → se cumple el {hasta ?? "?"}.";
        sb.AppendLine(Linea("AMBULATORIA", f.DiasCarenciaAmbulatorio, f.CarenciaAmbHasta));
        sb.AppendLine(Linea("HOSPITALARIA", f.DiasCarenciaHospitalario, f.CarenciaHospHasta));
        if (f.CarenciasContrato.Count > 0)
        {
            sb.AppendLine($"- Carencias PROPIAS del contrato para este paciente ({f.CarenciasContrato.Count} cobertura(s); en esas coberturas PREVALECEN sobre las del plan):");
            foreach (var c in f.CarenciasContrato.Take(15))
                sb.AppendLine($"  · cobertura {c.Cobertura}: ambulatoria {c.DiasAmb} d, hospitalaria {c.DiasHos} d, preexistencias {c.DiasPree} d (desde {c.Desde})");
            if (f.CarenciasContrato.Count > 15) sb.AppendLine($"  · … y {f.CarenciasContrato.Count - 15} más.");
        }
        sb.AppendLine("- Compara esas fechas con la FECHA DE LA ATENCIÓN de los documentos, no con la de hoy.");
        return sb.ToString();
    }

    /// <summary>Texto para el modelo: el vínculo con el sobre anterior y lo que dice Zendesk.</summary>
    private static string? ContextoVinculoParaModelo(VinculoSobre? v)
    {
        if (v == null) return null;
        var sb = new StringBuilder();
        if (v.CompletaAnterior)
        {
            sb.AppendLine($"## Este sobre COMPLETA al sobre anterior {v.SobreAnterior} (ticket #{v.TicketAnterior})");
            sb.AppendLine("- El afiliado lo envió para completar un reembolso que le devolvieron. Evalúa si los documentos nuevos SUBSANAN el motivo de la devolución.");
            sb.AppendLine(v.DocumentosAnteriorRecuperados
                ? "- Los documentos del sobre anterior VIENEN INCLUIDOS en este sobre: facturas o documentos repetidos entre ambos son el MISMO expediente, NO un intento de cobro doble ni fraude."
                : "- ⚠ Los documentos del sobre anterior NO llegaron con este sobre: este expediente está INCOMPLETO; dilo y no concluyas sobre lo que no ves.");
            if (v.AnteriorCompletaA != null) sb.AppendLine($"- A su vez, {v.SobreAnterior} completaba a {v.AnteriorCompletaA} (cadena de complementos).");
            AgregarTicket(sb, "Atención del sobre ANTERIOR en Zendesk (aquí suele estar el MOTIVO de la devolución)", v.ZendeskAnterior);
        }
        if (v.CoordinacionDesde != null)
            sb.AppendLine($"## Sobre de COORDINACIÓN DE BENEFICIOS creado desde {v.CoordinacionDesde}");
        if (v.PidioDocumentos is { } pd)
        {
            sb.AppendLine($"## En la atención de este sobre SE PIDIERON DOCUMENTOS ({pd.Cuando}, {pd.Autor})");
            foreach (var it in pd.Items) sb.AppendLine($"- Pedido: {it}");
            sb.AppendLine(pd.RespuestaCuando != null
                ? $"- Respuesta ({pd.RespuestaCuando}, {pd.RespuestaAutor}): {Recortar(pd.RespuestaFrase?.Replace('\n', ' '), 300)}. Verifica si lo que llegó SUBSANA lo pedido; si no está en los documentos del caso, dilo."
                : "- Sin respuesta registrada todavía: el expediente puede estar incompleto; no concluyas sobre lo que no ves.");
        }
        foreach (var m in v.Mencionados.Where(m => m.Ticket != null || m.Sobre != null).Take(5))
            sb.AppendLine($"## La atención de este sobre NOMBRA {(m.Ticket != null ? $"el ticket #{m.Ticket}" : $"el sobre {m.Sobre}")} ({m.Cuando}, {m.Autor}, {(m.Publico ? "público" : "nota interna")}): \"{Recortar(m.Frase, 300)}\"");
        foreach (var t in v.ZendeskMencionados)
            AgregarTicket(sb, $"Ticket RELACIONADO #{t.Id} · {t.Tipo}{(string.IsNullOrWhiteSpace(t.Asunto) ? "" : " · " + t.Asunto)} (puede traer los documentos o el antecedente del caso)", t);
        if (v.ZendeskMencionados.Any(t => t.Tipo.StartsWith("Autorización") || t.Tipo.StartsWith("Factura del prestador")))
            sb.AppendLine("- ⚠ Hay una autorización hospitalaria o una factura del prestador relacionada: verifica que lo que se pide en este reembolso NO se haya pagado ya al prestador por crédito directo (doble pago), y qué parte de la atención cubrió la carta.");
        AgregarTicket(sb, $"Atención de ESTE sobre en Zendesk (ticket #{v.Ticket})", v.ZendeskActual);
        return sb.Length == 0 ? null : sb.ToString();

        static void AgregarTicket(StringBuilder sb, string titulo, TicketZendesk? t)
        {
            if (t == null) return;
            sb.AppendLine($"### {titulo}");
            if (t.Error != null) { sb.AppendLine($"- (no disponible: {t.Error})"); return; }
            sb.AppendLine($"- Estado: {t.Estado} ({t.EstadoSignifica}) · creado {t.Creado} · último movimiento {t.Actualizado}");
            foreach (var c in t.Comentarios.TakeLast(6))
                sb.AppendLine($"- [{c.Cuando}] {(c.Publico ? "público" : "NOTA INTERNA")} · {c.Autor}: {Recortar(c.Texto?.Replace('\n', ' '), 500)}");
        }
    }

    // GET /Studio/AuditoriaCasos/Caso/{caseCode}?anexoId=
    [HttpGet]
    public async Task<IActionResult> Caso(Guid caseCode, int? anexoId = null, int? pacienteNumero = null, bool revisar = false)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        var caso = await _db.ProcessCase
            .Include(c => c.DataFile)
            .Include(c => c.Notes)
            .FirstOrDefaultAsync(c => c.CaseCode == caseCode);
        if (caso == null)
        {
            TempData["Error"] = "Caso no encontrado.";
            return RedirectToAction(nameof(Index));
        }

        // El auditor dijo para QUIÉN es el reembolso (cuando el sobre no lo identifica):
        // se persiste en el contexto y la ficha se re-resuelve sobre esa persona.
        var eligioPaciente = pacienteNumero is int pacElegido && pacElegido > 0;
        if (eligioPaciente) await GuardarEnContextoAsync(caso, "pacienteNumero", pacienteNumero!.Value.ToString());
        // pacienteNumero=0: el auditor retira su elección y vuelve al paciente que dice el sobre.
        if (pacienteNumero == 0) { await GuardarEnContextoAsync(caso, "pacienteNumero", ""); eligioPaciente = true; }

        // FICHA DEL AFILIADO: se resuelve de la BASE si falta o si viene de un esquema
        // viejo (sin paciente identificado). Va ANTES del análisis y fija el codigoPlan.
        if (eligioPaciente || FichaNecesitaResolver(caso))
        {
            try { await ResolverYGuardarFichaAsync(caso, HttpContext.RequestAborted); }
            catch (Exception ex) { _logger.LogWarning(ex, "[REQ-046k] No se pudo resolver la ficha al abrir el caso {CaseCode}.", caseCode); }
        }

        var vm = BuildCasoVm(caso);
        vm.GenerandoAhora = _generaciones?.EnCurso(caseCode) != null;   // la pantalla se engancha a su avance al abrir
        vm.Ficha = LeerFicha(caso);
        // De antes de la v4, o v4 guardada sin el detalle porque Armonix falló a medias: se completa en segundo plano.
        vm.FichaPorActualizar = vm.Ficha is { } fa && !fa.PacientePorIdentificar && fa.PacienteEsBeneficiario != false
                                && (fa.FichaVersion < 6 || fa.Preexistencias == null);   // v6: con el lado de cada preexistencia · v5: la v4 escondía preexistencias por la fecha fin
        vm.Vinculo = LeerVinculo(caso);   // lo guardado; la pantalla lo refresca en segundo plano

        // Las hojas del sobre con su texto: para la lista de Soportes (qué trae cada hoja) y, si hay
        // dictamen, para resolver sus citas. Una sola consulta para las dos cosas.
        List<app_ocr_ai_models.Services.Documents.PaginaDoc> paginas = new();
        try { paginas = await _citas.PaginasDelCasoAsync(caso, HttpContext.RequestAborted); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { _logger.LogWarning(ex, "No se pudieron leer las hojas de {CaseCode}.", caseCode); }

        // Cada documento que el dictamen CITA (alertas de fraude, análisis clínico) se
        // resuelve a su archivo y hoja, para abrirlo con un clic en Soportes con el trozo marcado.
        if (vm.Dictamen != null)
        {
            try
            {
                for (var i = 0; i < vm.Dictamen.AlertasFraude.Count; i++)
                {
                    // La alerta cita su fuente en "documento", pero el número de factura o el monto suelen
                    // venir en el HALLAZGO ("la factura 001-124-000026866 es USD 609.69"): se leen los dos.
                    var al = vm.Dictamen.AlertasFraude[i];
                    var texto = $"{al.Documento} · {al.Hallazgo}";
                    var cs = CitasDocumentoService.Resolver(paginas, texto);
                    if (cs.Count > 0) vm.Citas["fraude:" + i] = cs;
                    // …y lo que vive en Zendesk ("Ticket #9608249", la carta 6923575): al ticket, en el panel.
                    var zs = CitasDocumentoService.ResolverZendesk(vm.Vinculo, texto);
                    if (zs.Count > 0) vm.CitasZendesk["fraude:" + i] = zs;
                }
                var clinico = CitasDocumentoService.Resolver(paginas, vm.Dictamen.AnalisisClinico?.Justificacion);
                if (clinico.Count > 0) vm.Citas["clinico"] = clinico;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { _logger.LogWarning(ex, "[REQ-046o] No se pudieron resolver las citas a documentos de {CaseCode}.", caseCode); }
        }
        vm.Soportes = ArmarSoportes(vm, paginas);

        // BLINDAJE DE PRODUCTO: el selector SOLO ofrece anexos del MISMO producto del
        // sobre. Un sobre COR nunca puede tomar un anexo IND (y viceversa).
        var prod = vm.Producto;
        var opcionesQuery = _db.Anexo.AsNoTracking().Where(a => a.IsActive);
        opcionesQuery = !string.IsNullOrWhiteSpace(prod)
            ? opcionesQuery.Where(a => a.CodigoProducto == prod)
            : opcionesQuery.Where(a => false);   // sin producto del sobre, no se ofrece ninguno
        vm.AnexosOpciones = await opcionesQuery
            .OrderBy(a => a.CodigoPlan)
            .Select(a => new AnexoOpcionVM
            {
                Id = a.Id, CodigoPlan = a.CodigoPlan, NombrePlan = a.NombrePlan, CodigoProducto = a.CodigoProducto
            })
            .ToListAsync();

        // UN solo anexo del caso, SIEMPRE dentro del producto del sobre:
        //  · el elegido (anexoId) — validado contra la lista del producto;
        //  · o el que empate por CÓDIGO DE PLAN del contexto (la llave real);
        //  · o, si hay exactamente uno del producto, ese.
        int? sel = anexoId;
        if (sel != null && !vm.AnexosOpciones.Any(o => o.Id == sel))
        {
            sel = null;
            vm.Error = $"El anexo elegido no corresponde al producto del sobre ({prod}); se ignoró.";
        }
        var planCtx = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "codigoPlan");
        if (sel == null && !string.IsNullOrWhiteSpace(planCtx))
        {
            var porPlan = vm.AnexosOpciones.FirstOrDefault(o =>
                string.Equals(o.CodigoPlan, planCtx, StringComparison.OrdinalIgnoreCase));
            if (porPlan != null) sel = porPlan.Id;
        }
        if (sel == null && vm.AnexosOpciones.Count == 1)
            sel = vm.AnexosOpciones[0].Id;

        if (sel != null)
        {
            var a = await _db.Anexo.AsNoTracking().Include(x => x.Contrato)
                .FirstOrDefaultAsync(x => x.Id == sel);
            if (a != null)
            {
                vm.AnexoDelCaso = new AnexoSeleccionadoVM
                {
                    Id              = a.Id,
                    CodigoPlan      = a.CodigoPlan,
                    NombrePlan      = a.NombrePlan,
                    Coberturas      = await _db.AnexoCobertura.CountAsync(c => c.AnexoId == a.Id),
                    ContratoId      = a.ContratoId,
                    ContratoTipo    = a.Contrato != null ? a.Contrato.Tipo : null,
                    TieneContratoPdf = a.Contrato != null && !string.IsNullOrWhiteSpace(a.Contrato.ArchivoUri)
                };

                // La exclusión citada puede estar en el anexo del plan o en el contrato base,
                // y son PDF distintos: se busca entre las exclusiones guardadas del anexo.
                var exclusion = vm.Dictamen?.AnalisisContractual?.Exclusiones;
                if (exclusion?.Aplica == true)
                {
                    var delAnexo = await _db.AnexoExclusion.AsNoTracking()
                        .Where(e => e.AnexoId == a.Id).Select(e => e.Texto).ToListAsync();
                    vm.AnexoDelCaso.ExclusionEnAnexo =
                        AnexoSeleccionadoVM.CitaEstaEn(delAnexo, exclusion.TextoOrigen, exclusion.TextoCitado);
                }

                // Cobertura, carencia y exclusión: el documento y la página que pone el modelo no son
                // de fiar (citó la carencia del CONTRATO como «anexo, pág. 17»). Se ubica cada cita en
                // la fila de la biblioteca de la que sale y se abre ESE documento en ESA página.
                try { await UbicarCitasContractualesAsync(vm, a); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                { _logger.LogWarning(ex, "No se pudieron ubicar las citas contractuales de {CaseCode}.", caseCode); }

                // El auditor CAMBIÓ el plan a mano (llegó anexoId y no coincide con lo
                // ya vinculado): se PERSISTE al instante —codigoPlan en el contexto y
                // el anexo en la ficha— para que quede aunque no regenere el dictamen.
                var esManual = anexoId != null && anexoId == a.Id;
                if (esManual && vm.Ficha != null && (vm.Ficha.AnexoId != a.Id || vm.Ficha.AnexoManual != true))
                {
                    try
                    {
                        await GuardarPlanEnContextoAsync(caso, a.CodigoPlan);
                        vm.Ficha.AnexoId = a.Id;
                        vm.Ficha.AnexoCodigoPlan = a.CodigoPlan;
                        vm.Ficha.AnexoManual = true;
                        var nota = caso.Notes.FirstOrDefault(n => n.Title == NoteFichaAfiliado);
                        if (nota != null) { nota.Detail = JsonSerializer.Serialize(vm.Ficha); await _db.SaveChangesAsync(); }
                    }
                    catch (Exception ex) { _logger.LogWarning(ex, "[REQ-046k] No se pudo fijar el plan manual en {CaseCode}.", caseCode); }
                }
            }
        }

        if (_acceso?.PorDueno == true)
        {
            vm.Dueno = await app_ocr_ai_models.Services.Seguridad.AccesoCasos.DuenoAsync(_db, caseCode);
            if (_seguridad != null)
            {
                var auditores = await _seguridad.AuditoresAsync();
                vm.DuenoNombre = auditores.FirstOrDefault(a => a.Usuario == vm.Dueno).Nombre ?? vm.Dueno;
                if (VeTodos) { vm.PuedeReasignar = true; vm.Auditores = auditores; }
            }
        }

        await CargarRevisionAsync(vm, caso, revisar, HttpContext.RequestAborted);
        vm.UsaIa = UsaIa;
        // La carta la redacta la IA: sin ella no hay tarjeta ni panel.
        vm.Carta = vm.UsaIa ? await ArmarCartaVmAsync(vm, caso) : null;
        return View(vm);
    }

    /// <summary>
    /// Ubica la cobertura, la carencia y la exclusión que cita el dictamen en la fila de la biblioteca
    /// de la que salen (del anexo del plan o de su contrato base), con su página y su segmento literal.
    /// </summary>
    private async Task UbicarCitasContractualesAsync(AuditoriaCasoViewModel vm, Anexo a)
    {
        var ac = vm.Dictamen?.AnalisisContractual;
        if (ac == null) return;
        var candidatos = await CandidatosCitaAsync(a, vm.AnexoDelCaso?.TieneContratoPdf == true);
        if (candidatos.Count == 0) return;
        // Lo que dijo el modelo (el botón abre el anexo para cobertura y carencia; la exclusión, donde se halló)
        // se confirma primero; solo si ahí no está, se busca en toda la biblioteca.
        void Ubicar(string clave, string documento, int? pagina, params string?[] textos)
        {
            var r = CitaContractual.Resolver(candidatos, documento, pagina, textos);
            if (r != null) vm.CitasContrato[clave] = r;
        }
        if (ac.Cobertura != null) Ubicar("cobertura", "anexo", ac.Cobertura.Pagina, ac.Cobertura.TextoOrigen, ac.Cobertura.Notas);
        if (ac.Carencias?.Aplica == true) Ubicar("carencia", "anexo", ac.Carencias.Pagina, ac.Carencias.TextoOrigen, ac.Carencias.Detalle);
        if (ac.Exclusiones?.Aplica == true)
            Ubicar("exclusion", vm.AnexoDelCaso?.ExclusionEnAnexo == true ? "anexo" : "contrato", ac.Exclusiones.Pagina, ac.Exclusiones.TextoOrigen, ac.Exclusiones.TextoCitado);
    }

    /// <summary>
    /// Las filas de la biblioteca a las que puede pertenecer una cita contractual del caso: coberturas,
    /// carencias y exclusiones del anexo; exclusiones y cláusulas del contrato base (solo si su PDF está
    /// cargado: si no, no hay a dónde llevar).
    /// </summary>
    private async Task<List<CandidatoCita>> CandidatosCitaAsync(Anexo a, bool conContrato)
    {
        var res = new List<CandidatoCita>();
        res.AddRange((await _db.AnexoCobertura.AsNoTracking().Where(c => c.AnexoId == a.Id)
                .Select(c => new { c.Pagina, c.Beneficio, c.Notas, c.TextoOrigen }).ToListAsync())
            .Select(c => new CandidatoCita("anexo", c.Pagina, $"{c.Beneficio} {c.Notas}", c.TextoOrigen)));
        res.AddRange((await _db.AnexoCarencia.AsNoTracking().Where(c => c.AnexoId == a.Id)
                .Select(c => new { c.Pagina, c.Beneficio, c.Notas, c.TextoOrigen }).ToListAsync())
            .Select(c => new CandidatoCita("anexo", c.Pagina, $"{c.Beneficio} {c.Notas}", c.TextoOrigen)));
        var contratoId = conContrato ? a.ContratoId : null;
        res.AddRange((await _db.AnexoExclusion.AsNoTracking()
                .Where(e => e.AnexoId == a.Id || (contratoId != null && e.ContratoId == contratoId))
                .Select(e => new { e.AnexoId, e.Pagina, e.Texto, e.ClausulaRef, e.TextoOrigen }).ToListAsync())
            .Select(e => new CandidatoCita(e.AnexoId == a.Id ? "anexo" : "contrato", e.Pagina, $"{e.ClausulaRef} {e.Texto}", e.TextoOrigen)));
        if (contratoId != null)
            res.AddRange((await _db.AnexoClausula.AsNoTracking().Where(c => c.ContratoId == contratoId)
                    .Select(c => new { c.Pagina, c.Titulo, c.Texto, c.TextoOrigen }).ToListAsync())
                .Select(c => new CandidatoCita("contrato", c.Pagina, $"{c.Titulo} {c.Texto}", c.TextoOrigen)));
        return res;
    }

    /// <summary>Las hojas de los documentos del caso con su texto (las de antes sin desglose: el documento entero es la hoja 1).</summary>
    private async Task<List<app_ocr_ai_models.Services.Auditoria.HojaDocumento>> HojasParaCopilotoAsync(ProcessCase caso, CancellationToken ct)
    {
        var ids = caso.DataFile.Select(f => f.Id).ToList();
        var filas = await _db.DataFilePage.AsNoTracking().Where(p => ids.Contains(p.DataFileId))
            .Select(p => new { p.DataFileId, p.PageNumber, p.Text }).ToListAsync(ct);
        var hojas = new List<app_ocr_ai_models.Services.Auditoria.HojaDocumento>();
        foreach (var f in caso.DataFile.OrderBy(f => f.CreatedDate).ThenBy(f => f.Id))
        {
            var suyas = filas.Where(p => p.DataFileId == f.Id).OrderBy(p => p.PageNumber).ToList();
            if (suyas.Count == 0) hojas.Add(new(f.Id, f.OriginalName, 1, f.Text ?? ""));
            else hojas.AddRange(suyas.Select(p => new app_ocr_ai_models.Services.Auditoria.HojaDocumento(f.Id, f.OriginalName, p.PageNumber, p.Text ?? "")));
        }
        return hojas;
    }

    /// <summary>
    /// Ubica cada cita de documento por su frase literal (la misma búsqueda de las citas del dictamen) y la deja con su
    /// documento, hoja y frase marcada. Devuelve cuántas no se encontraron (se quitan de las citas).
    /// </summary>
    private async Task<int> UbicarCitasDeDocumentosAsync(ProcessCase caso, List<CitaChatDto> citas, CancellationToken ct)
    {
        var deDocs = citas.Where(c => string.Equals(c.Fuente, "documento", StringComparison.OrdinalIgnoreCase)).ToList();
        if (deDocs.Count == 0) return 0;
        var paginas = await _citas.PaginasDelCasoAsync(caso, ct);
        var sinUbicar = 0;
        foreach (var c in deDocs)
        {
            var opciones = app_ocr_ai_models.Services.Documents.CitasDocumentoService.Resolver(paginas,
                app_ocr_ai_models.Services.Auditoria.DocumentosParaCopiloto.ReferenciaDeCita(c.TextoOrigen));
            var r = opciones.FirstOrDefault(o => !string.IsNullOrWhiteSpace(c.Archivo) && string.Equals(o.Nombre, c.Archivo, StringComparison.OrdinalIgnoreCase))
                    ?? opciones.FirstOrDefault();
            if (r == null) { sinUbicar++; citas.Remove(c); continue; }
            c.Fuente = "documento";
            c.DataFileId = r.DataFileId;
            c.Archivo = r.Nombre;
            c.Pagina = r.Pagina;
            c.TextoOrigen = string.IsNullOrWhiteSpace(r.Evidencia) ? c.TextoOrigen : r.Evidencia;
            if (string.IsNullOrWhiteSpace(c.Etiqueta)) c.Etiqueta = r.Etiqueta;
        }
        return sinUbicar;
    }

    /// <summary>Si la salida del modelo se cortó a mitad del JSON, el texto de «respuesta» que alcanzó a escribir.</summary>
    public static string? RescatarRespuesta(string? texto)   // estático: no es una acción
    {
        if (string.IsNullOrWhiteSpace(texto)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(texto, "\"respuesta\"\\s*:\\s*\"");
        if (!m.Success) return null;
        var sb = new StringBuilder();
        var cerrada = false;
        for (var i = m.Index + m.Length; i < texto.Length; i++)
        {
            var ch = texto[i];
            if (ch == '"') { cerrada = true; break; }
            if (ch == '\\' && i + 1 < texto.Length)
            {
                var n = texto[++i];
                if (n == 'n') sb.Append('\n');
                else if (n == 't') sb.Append(' ');
                else if (n == 'r') { }
                else if (n == 'u' && i + 4 < texto.Length && int.TryParse(texto.AsSpan(i + 1, 4), System.Globalization.NumberStyles.HexNumber, null, out var cp))
                { sb.Append((char)cp); i += 4; }
                else sb.Append(n);
                continue;
            }
            sb.Append(ch);
        }
        var r = sb.ToString().Trim();
        if (r.Length == 0) return null;
        return cerrada ? r : r + "\n\n(La respuesta quedó incompleta por su largo: pide la parte que falta.)";
    }

    /// <summary>Las citas del copiloto copian la página del dictamen o la inventan: se ubican igual que las del dictamen.</summary>
    private async Task UbicarCitasDelChatAsync(ProcessCase caso, List<CitaChatDto> citas)
    {
        if (citas.Count == 0) return;
        var anexoId = LeerFicha(caso)?.AnexoId;
        if (anexoId == null) return;
        var a = await _db.Anexo.AsNoTracking().Include(x => x.Contrato).FirstOrDefaultAsync(x => x.Id == anexoId);
        if (a == null) return;
        var candidatos = await CandidatosCitaAsync(a, a.Contrato != null && !string.IsNullOrWhiteSpace(a.Contrato.ArchivoUri));
        if (candidatos.Count == 0) return;
        foreach (var c in citas)
        {
            if (string.Equals(c.Fuente, "documento", StringComparison.OrdinalIgnoreCase)) continue;
            if (CitaContractual.Resolver(candidatos, c.Fuente, c.Pagina, c.TextoOrigen, c.Etiqueta) is not { } r) continue;
            c.Fuente = r.Documento;
            c.Pagina = r.Pagina;
            c.TextoOrigen = r.Evid ?? c.TextoOrigen;
        }
    }

    // ── Revisión humana del dictamen (REQ-046w) ─────────────────────────────

    /// <summary>La nota del dictamen vigente (la que se ve en pantalla).</summary>
    private static Note? NotaDictamen(ProcessCase caso) =>
        caso.Notes.Where(n => n.Title == NoteAuditoriaCasos).OrderByDescending(n => n.CreatedAt).FirstOrDefault();

    /// <summary>
    /// La ejecución del modelo que produjo el dictamen guardado a esa hora: la última completa del
    /// agente con veredicto, no posterior a la nota. Los dictámenes de antes de las versiones no la
    /// tienen anotada y los casos de control la necesitan (ahí está la entrada exacta del modelo).
    /// </summary>
    private async Task<long?> EjecucionDelDictamenAsync(Guid caseCode, DateTime hasta, CancellationToken ct)
    {
        var id = await _db.StepExecution.AsNoTracking()
            .Where(s => s.CaseCode == caseCode && s.ModelCode == AgenteAuditorCasos && s.Status == "Completed"
                        && s.StartDate <= hasta && s.ResponseContent != null && s.ResponseContent.Contains("\"resolucion\"")
                        // las pruebas de los casos de control no son dictámenes del caso
                        && (s.RequestContent == null || !s.RequestContent.StartsWith(app_ocr_ai_models.Services.Calidad.ColaCorridasControl.MarcaEjecucion)))
            .OrderByDescending(s => s.StartDate).Select(s => (long?)s.ExecutionId).FirstOrDefaultAsync(ct);
        return id;
    }

    private async Task CargarRevisionAsync(AuditoriaCasoViewModel vm, ProcessCase caso, bool abrir, CancellationToken ct)
    {
        vm.Yo = app_ocr_ai_models.Services.Seguridad.AccesoCasos.Yo(User);
        vm.EsSupervisor = VeTodos;
        if (_calidad == null || vm.Dictamen == null) return;
        var nota = NotaDictamen(caso);
        if (nota == null) return;
        vm.PuedeRevisar = true;
        vm.AbrirRevision = abrir;
        vm.Calidad = await _calidad.DelCasoAsync(caso.CaseCode, nota.Detail, nota.CreatedAt, ct);

        // Lo que no se pudo consultar: de la versión, o de la ejecución si el dictamen es de antes.
        try
        {
            List<string>? codigos = null;
            if (vm.Calidad.Vigente is { Id: > 0, HerramientasConFalla: { } hf })
                codigos = JsonSerializer.Deserialize<List<string>>(hf);
            else if (vm.Calidad.Vigente != null)
            {
                var exec = vm.Calidad.Vigente!.ExecutionId ?? await EjecucionDelDictamenAsync(caso.CaseCode, nota.CreatedAt, ct);
                if (exec != null) codigos = await app_ocr_ai_models.Services.Calidad.FallasHerramientas.DeEjecucionAsync(_db, exec.Value, ct);
            }
            vm.FallasHerramientas = (codigos ?? new()).Select(app_ocr_ai_models.Services.Calidad.FallasHerramientas.Nombre).Distinct().ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { _logger.LogWarning(ex, "[REQ-046w] No se pudieron leer las fallas de herramientas de {CaseCode}.", caso.CaseCode); }
    }

    /// <summary>El nombre de quien está en la sesión, para firmar su revisión.</summary>
    private string? MiNombre() =>
        User.FindFirst(app_ocr_ai_models.Services.Seguridad.SeguridadNexus.ClaimNombre)?.Value ?? User.Identity?.Name;

    /// <summary>La versión registrada del dictamen que el auditor tiene en pantalla; null si cambió mientras lo miraba.</summary>
    private async Task<(app_ocr_ai_models.Services.Calidad.DictamenVersion? version, string? error)> VersionEnPantallaAsync(
        Guid caseCode, long generadoEnTicks, CancellationToken ct)
    {
        var caso = await _db.ProcessCase.Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        var nota = caso == null ? null : NotaDictamen(caso);
        if (nota == null || string.IsNullOrWhiteSpace(nota.Detail)) return (null, "El caso no tiene dictamen que revisar.");
        if (generadoEnTicks != 0 && nota.CreatedAt.Ticks != generadoEnTicks)
            return (null, "El dictamen se volvió a generar mientras lo revisabas. Revisa la versión nueva.");
        var exec = await EjecucionDelDictamenAsync(caseCode, nota.CreatedAt, ct);
        var v = await _calidad!.AsegurarVigenteAsync(caseCode, nota.Detail!, nota.CreatedAt, nota.CreatedBy, exec);
        return (v, null);
    }

    // POST /Studio/AuditoriaCasos/Revisar — la revisión del auditor, sección por sección, y su veredicto.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Revisar(Guid caseCode, long generadoEn, string? veredicto, string? comentario, string? secciones)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_calidad == null) { TempData["Error"] = "La revisión no está disponible."; return RedirectToAction(nameof(Caso), new { caseCode }); }

        IActionResult Volver(string error)
        {
            TempData["Error"] = error;
            return RedirectToAction(nameof(Caso), new { caseCode, revisar = true });
        }

        var canonico = app_ocr_ai_models.Services.Calidad.CatalogoRevision.Canonico(veredicto);
        if (canonico == null || !app_ocr_ai_models.Services.Calidad.CatalogoRevision.Veredictos.Contains(canonico))
            return Volver("Elige tu veredicto.");

        // Las secciones que la pantalla mostró (no todos los dictámenes traen las 6): cada una
        // necesita «de acuerdo» o «corregir», y una corrección necesita su motivo.
        var mostradas = (secciones ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var revisadas = new List<app_ocr_ai_models.Services.Calidad.SeccionRevisada>();
        foreach (var s in mostradas.Where(s => app_ocr_ai_models.Services.Calidad.CatalogoRevision.Secciones.Any(c => c.Codigo == s)))
        {
            var marca = Request.Form["acuerdo_" + s].ToString();
            if (marca is not ("si" or "no"))
                return Volver($"Marca «{app_ocr_ai_models.Services.Calidad.CatalogoRevision.NombreSeccion(s)}»: de acuerdo o corregir.");
            // Puede estar mal en varias cosas a la vez: los motivos son una selección múltiple.
            var motivos = Request.Form["motivo_" + s].Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m!).ToList();
            if (marca == "no" && motivos.Count == 0)
                return Volver($"Di por qué corriges «{app_ocr_ai_models.Services.Calidad.CatalogoRevision.NombreSeccion(s)}».");
            revisadas.Add(new(s, marca == "si", motivos, Request.Form["correccion_" + s].ToString()));
        }

        var (version, error) = await VersionEnPantallaAsync(caseCode, generadoEn, HttpContext.RequestAborted);
        if (version == null) return Volver(error!);

        await _calidad.GuardarRevisionAsync(version, app_ocr_ai_models.Services.Seguridad.AccesoCasos.Yo(User) ?? User.Identity?.Name ?? "anónimo",
                                            MiNombre(), VeTodos, canonico, comentario, revisadas);
        TempData["RevisionGuardada"] = app_ocr_ai_models.Services.Calidad.CatalogoRevision.MismoVeredicto(canonico, version.Resolucion)
            ? "Revisión guardada."
            : $"Revisión guardada. Tu veredicto ({canonico}) difiere del de la IA ({version.Resolucion}): queda como discrepancia.";
        return Redirect(Url.Action(nameof(Caso), new { caseCode }) + "#audRevision");
    }

    public sealed class MarcaCitaRequest
    {
        public Guid CaseCode { get; set; }
        public long GeneradoEn { get; set; }
        public int? Pagina { get; set; }
        public string? Texto { get; set; }
        public string? Etiqueta { get; set; }
        public bool Mal { get; set; }
        public string? Nota { get; set; }
    }

    // POST /Studio/AuditoriaCasos/MarcarCita — «esta cita no dice eso» (o quitar la marca).
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> MarcarCita([FromBody] MarcaCitaRequest req)
    {
        if (req == null || req.CaseCode == Guid.Empty) return Json(new { ok = false, mensaje = "Falta el caso." });
        { var a = await AccesoAsync(req.CaseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_calidad == null) return Json(new { ok = false, mensaje = "La revisión no está disponible." });
        var (version, error) = await VersionEnPantallaAsync(req.CaseCode, req.GeneradoEn, HttpContext.RequestAborted);
        if (version == null) return Json(new { ok = false, mensaje = error });
        var marcada = await _calidad.MarcarCitaAsync(version, app_ocr_ai_models.Services.Seguridad.AccesoCasos.Yo(User) ?? "anónimo",
                                                     req.Pagina, req.Texto, req.Etiqueta, req.Mal, req.Nota);
        return Json(new { ok = true, marcada });
    }

    public sealed class RevisionRespuestaRequest
    {
        public Guid CaseCode { get; set; }
        public int Turno { get; set; }
        public bool Correcta { get; set; }
        /// <summary>Qué está mal (puede ser más de una cosa).</summary>
        public List<string>? Motivos { get; set; }
        public string? Comentario { get; set; }
    }

    // POST /Studio/AuditoriaCasos/RevisarRespuesta — ¿la respuesta del copiloto es correcta?
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RevisarRespuesta([FromBody] RevisionRespuestaRequest req)
    {
        if (req == null || req.CaseCode == Guid.Empty) return Json(new { ok = false, mensaje = "Falta el caso." });
        { var a = await AccesoAsync(req.CaseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_calidad == null) return Json(new { ok = false, mensaje = "La revisión no está disponible." });
        if (!req.Correcta && (req.Motivos == null || !req.Motivos.Any(m => !string.IsNullOrWhiteSpace(m))))
            return Json(new { ok = false, mensaje = "Di por qué no es correcta." });

        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == req.CaseCode);
        var turnos = caso == null ? new List<TurnoChatGuardado>() : LeerTurnosChat(caso);
        if (req.Turno < 0 || req.Turno >= turnos.Count) return Json(new { ok = false, mensaje = "No encuentro esa respuesta." });
        var t = turnos[req.Turno];
        await _calidad.GuardarRespuestaAsync(req.CaseCode, req.Turno, app_ocr_ai_models.Services.Seguridad.AccesoCasos.Yo(User) ?? "anónimo",
                                             MiNombre(), t.Pregunta, t.Respuesta, req.Correcta, req.Motivos, req.Comentario);
        return Json(new { ok = true });
    }

    // ── «Pregúntale al caso»: lo ya conversado, a pedido y en partes livianas ──
    // El chat es un componente aparte: la página del caso no lee nada de él. Al abrirlo se traen SOLO las preguntas (la base
    // las saca del JSON con OPENJSON: las respuestas no viajan); al retomar una conversación, solo los turnos de esa.

    // GET /Studio/AuditoriaCasos/TotalPreguntasCaso?caseCode= — solo el número del botón: es lo único que se pide al cargar
    // la página. La lista y las respuestas se piden cuando el auditor abre el chat o retoma una conversación.
    [HttpGet]
    public async Task<IActionResult> TotalPreguntasCaso(Guid caseCode)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        var total = await _db.Database.SqlQuery<int>($"""
            SELECT COUNT(*) AS Value
            FROM (SELECT TOP 1 n.Detail FROM dbo.Notes n WHERE n.CaseCode = {caseCode} AND n.Title = {NoteChatCaso} ORDER BY n.CreatedAt) n
            CROSS APPLY OPENJSON(n.Detail) j
            WHERE ISJSON(n.Detail) = 1
            """).SingleAsync(HttpContext.RequestAborted);
        return Json(new { total });
    }

    // GET /Studio/AuditoriaCasos/PreguntasCaso?caseCode= — «Lo que ya se preguntó», agrupado por conversación.
    [HttpGet]
    public async Task<IActionResult> PreguntasCaso(Guid caseCode)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        var filas = await _db.Database.SqlQuery<PreguntaChatFila>($"""
            SELECT CAST(j.[key] AS int) AS Turno, t.Pregunta, t.Fecha, t.Usuario, t.Nombre, t.Conversacion
            FROM (SELECT TOP 1 n.Detail FROM dbo.Notes n WHERE n.CaseCode = {caseCode} AND n.Title = {NoteChatCaso} ORDER BY n.CreatedAt) n
            CROSS APPLY OPENJSON(n.Detail) j
            CROSS APPLY OPENJSON(j.value) WITH (Pregunta nvarchar(1000) '$.Pregunta', Fecha nvarchar(40) '$.Fecha',
                Usuario nvarchar(256) '$.Usuario', Nombre nvarchar(256) '$.Nombre', Conversacion nvarchar(80) '$.Conversacion') t
            WHERE ISJSON(n.Detail) = 1
            """).ToListAsync(HttpContext.RequestAborted);
        var yo = app_ocr_ai_models.Services.Seguridad.AccesoCasos.Yo(User);
        var grupos = AgruparConversaciones(filas.OrderBy(f => f.Turno).ToList());
        return Json(new
        {
            total = filas.Count,
            conversaciones = grupos.Select(g => new
            {
                id = g.Id,
                fecha = g.Filas[0].Fecha is { } f0 ? FechaChat(f0) : null,
                preguntas = g.Filas.Select(f => new
                {
                    turno = f.Turno, pregunta = f.Pregunta, fecha = f.Fecha is { } fx ? FechaChat(fx) : null,
                    quien = f.Usuario == null ? null : f.Usuario == yo ? "Tú" : f.Nombre ?? f.Usuario,
                }),
            }).Reverse(),   // la más reciente primero
        });
    }

    // GET /Studio/AuditoriaCasos/ConversacionCaso?caseCode=&turnos=3,4,5 — los turnos completos de la conversación que se
    // retoma (pregunta, respuesta, citas) y cómo calificó cada persona sus respuestas.
    [HttpGet]
    public async Task<IActionResult> ConversacionCaso(Guid caseCode, string? turnos)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        var pedidos = (turnos ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => int.TryParse(x, out var n) ? n : -1).Where(n => n >= 0).Distinct().Take(60).ToList();
        if (pedidos.Count == 0) return Json(new { turnos = Array.Empty<object>() });
        var lista = string.Join(",", pedidos);
        var ct = HttpContext.RequestAborted;
        var filas = await _db.Database.SqlQuery<TurnoChatFila>($"""
            SELECT CAST(j.[key] AS int) AS Turno, t.Pregunta, t.Respuesta, t.Citas, t.Fecha, t.Usuario, t.Nombre
            FROM (SELECT TOP 1 n.Detail FROM dbo.Notes n WHERE n.CaseCode = {caseCode} AND n.Title = {NoteChatCaso} ORDER BY n.CreatedAt) n
            CROSS APPLY OPENJSON(n.Detail) j
            CROSS APPLY OPENJSON(j.value) WITH (Pregunta nvarchar(max) '$.Pregunta', Respuesta nvarchar(max) '$.Respuesta',
                Citas nvarchar(max) '$.Citas' AS JSON, Fecha nvarchar(40) '$.Fecha', Usuario nvarchar(256) '$.Usuario',
                Nombre nvarchar(256) '$.Nombre') t
            WHERE ISJSON(n.Detail) = 1 AND j.[key] IN (SELECT value FROM STRING_SPLIT({lista}, ','))
            """).ToListAsync(ct);
        var revs = _calidad == null ? new List<app_ocr_ai_models.Services.Calidad.RevisionRespuesta>()
            : (await _calidad.RevisionesDeRespuestasAsync(caseCode, ct)).Where(r => pedidos.Contains(r.Turno)).ToList();
        var yo = app_ocr_ai_models.Services.Seguridad.AccesoCasos.Yo(User);
        return Json(new
        {
            turnos = filas.OrderBy(f => f.Turno).Select(f => new
            {
                turno = f.Turno, pregunta = f.Pregunta, respuesta = f.Respuesta,
                citas = LeerCitas(f.Citas),
                fecha = f.Fecha is { } fx ? FechaChat(fx) : null,
                quien = f.Usuario == null ? null : f.Usuario == yo ? "Tú" : f.Nombre ?? f.Usuario,
                revisiones = revs.Where(r => r.Turno == f.Turno).Select(r => new
                {
                    quien = r.Usuario == yo ? "Tú" : r.Nombre ?? r.Usuario, mia = r.Usuario == yo, correcta = r.Correcta,
                    motivos = r.Correcta ? null : app_ocr_ai_models.Services.Calidad.CatalogoRevision.NombresMotivos(r.Motivos),
                    comentario = r.Comentario,
                }),
            }),
        });
    }

    /// <summary>
    /// Las preguntas en conversaciones. Las nuevas traen su conversación; las de antes (sin ella) se agrupan por sesión:
    /// seguidas, con menos de 30 minutos entre una y otra. El id de una sesión es «s» + su primer turno, y una pregunta
    /// que la retoma lo guarda: queda en la misma conversación.
    /// </summary>
    private static List<(string Id, List<PreguntaChatFila> Filas)> AgruparConversaciones(List<PreguntaChatFila> filas)
    {
        var grupos = new List<(string Id, List<PreguntaChatFila> Filas)>();
        var porId = new Dictionary<string, List<PreguntaChatFila>>();
        string? sesion = null; DateTime? anterior = null;
        foreach (var f in filas)
        {
            var cuando = DateTime.TryParse(f.Fecha, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : (DateTime?)null;
            string id;
            if (!string.IsNullOrWhiteSpace(f.Conversacion)) { id = f.Conversacion!; sesion = null; }
            else
            {
                if (sesion == null || anterior == null || cuando == null || (cuando.Value - anterior.Value).TotalMinutes > 30) sesion = "s" + f.Turno;
                id = sesion;
            }
            anterior = cuando;
            if (!porId.TryGetValue(id, out var lista)) { lista = new(); porId[id] = lista; grupos.Add((id, lista)); }
            lista.Add(f);
        }
        return grupos;
    }

    /// <summary>La fecha ISO (UTC) de un turno, en hora de Ecuador: «2026-10-08T12:34».</summary>
    private static string? FechaChat(string iso) =>
        DateTime.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var d)
            ? app_ocr_ai_models.Services.HoraEcuador.DeUtc(d).ToString("yyyy-MM-ddTHH:mm") : null;

    private static List<CitaChatDto> LeerCitas(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<List<CitaChatDto>>(json, JsonOpts) ?? new(); }
        catch (JsonException) { return new(); }
    }

    private static List<TurnoChatGuardado> LeerTurnosChat(ProcessCase caso)
    {
        var nc = caso.Notes.FirstOrDefault(n => n.Title == NoteChatCaso);
        if (nc == null || string.IsNullOrWhiteSpace(nc.Detail)) return new();
        try { return JsonSerializer.Deserialize<List<TurnoChatGuardado>>(nc.Detail, JsonOpts) ?? new(); }
        catch (JsonException) { return new(); }
    }

    // GET /Studio/AuditoriaCasos/Revisiones?caseCode= — todas las revisiones del caso: de cada
    // versión del dictamen y de cada respuesta del copiloto, por persona. Desde aquí se revisa
    // después lo que no se revisó en el momento.
    [HttpGet]
    public async Task<IActionResult> Revisiones(Guid caseCode)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode);
        if (caso == null) { TempData["Error"] = "Caso no encontrado."; return RedirectToAction(nameof(Historial)); }
        var nota = NotaDictamen(caso);
        var vm = new RevisionesCasoVM
        {
            CaseCode    = caseCode,
            NumeroSobre = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre"),
            Paciente    = LeerFicha(caso)?.PacienteNombre,
            Yo          = app_ocr_ai_models.Services.Seguridad.AccesoCasos.Yo(User),
            EsSupervisor = VeTodos,
            Turnos      = LeerTurnosChat(caso),
            Calidad     = _calidad != null
                ? await _calidad.DelCasoAsync(caseCode, nota?.Detail, nota?.CreatedAt, HttpContext.RequestAborted)
                : new app_ocr_ai_models.Services.Calidad.CalidadCaso(),
            PuedeControl = !(_acceso?.PorDueno ?? false)
                           || app_ocr_ai_models.Services.Seguridad.PermisosNexus.Tiene(User, app_ocr_ai_models.Services.Seguridad.Funcionalidades.Calidad)
        };
        if (_calidad != null && vm.PuedeControl) vm.EnControl = await _calidad.RevisionesEnControlAsync(caseCode);
        return View(vm);
    }

    // POST /Studio/AuditoriaCasos/Generar  → corre el agente propio y persiste el dictamen
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Generar(Guid caseCode, string? codigoPlan = null)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (!UsaIa) { TempData["Error"] = MensajeSinIa; return RedirectToAction(nameof(Caso), new { caseCode }); }
        string? error;
        if (_generaciones != null)
        {
            // Corre en el servidor: si el auditor se va, el dictamen igual queda guardado.
            var (g, _) = _generaciones.Iniciar(caseCode, codigoPlan, User, GenerarEnFondoAsync);
            try { error = await g.Terminado.WaitAsync(HttpContext.RequestAborted); }
            catch (OperationCanceledException) { return new EmptyResult(); }
        }
        else error = await GenerarDictamenAsync(caseCode, codigoPlan, emitir: null, HttpContext.RequestAborted);
        if (error != null) TempData["Error"] = error;
        return RedirectToAction(nameof(Caso), new { caseCode });
    }

    // POST /Studio/AuditoriaCasos/GenerarStream — lo mismo que Generar, pero informa por
    // SSE el avance REAL: OCR, cada consulta del modelo a las tools del anexo/contrato y
    // la redacción. La pantalla enciende cada paso cuando ocurre; sin temporizadores que
    // finjan progreso. Un latido cada 8 s mantiene viva la conexión y el contador.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task GenerarStream(Guid caseCode, string? codigoPlan = null, bool seguir = false)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) { Response.StatusCode = 403; return; } }
        // Sin IA solo se sigue el avance de un dictamen que pidió otro («seguir»); nunca se arranca uno.
        if (!UsaIa && !(seguir && _generaciones != null)) { Response.StatusCode = 403; await Response.WriteAsync(MensajeSinIa); return; }
        var ct = HttpContext.RequestAborted;
        Response.ContentType = "text/event-stream";
        Response.Headers["Cache-Control"]     = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";
        var enc  = Encoding.UTF8;
        var body = Response.Body;
        var gate = new SemaphoreSlim(1, 1);

        async Task Emitir(string ev, object data)
        {
            await gate.WaitAsync(ct);
            try
            {
                await body.WriteAsync(enc.GetBytes($"event: {ev}\ndata: {JsonSerializer.Serialize(data)}\n\n"), ct);
                await body.FlushAsync(ct);
            }
            finally { gate.Release(); }
        }

        // En segundo plano: la generación corre en el servidor y aquí solo se sigue su avance. Si el auditor cierra
        // la pantalla, deja de seguirla, pero no la corta. «seguir» = solo engancharse (al volver a la pantalla o
        // al reconectar): nunca arranca una generación nueva.
        if (_generaciones != null)
        {
            var url = Url.Action(nameof(Caso), new { caseCode });
            app_ocr_ai_models.Services.Auditoria.GeneracionDictamen? g;
            if (seguir) g = _generaciones.Ultima(caseCode);
            else
            {
                var (gen, nueva) = _generaciones.Iniciar(caseCode, codigoPlan, User, GenerarEnFondoAsync);
                g = gen;
                if (!nueva)
                    await Emitir("paso", new { paso = -1, texto = "Este caso ya se estaba generando: sigues ese mismo avance" });
            }
            if (g == null) { await Emitir("done", new { url }); return; }   // nada en curso: la pantalla muestra lo guardado

            using var latidoFondo = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var latidoF = Task.Run(async () =>
            {
                try { while (!latidoFondo.IsCancellationRequested) { await Task.Delay(8000, latidoFondo.Token); await Emitir("latido", new { t = DateTime.UtcNow }); } }
                catch (OperationCanceledException) { }
                catch (Exception) { /* cliente cerrado */ }
            });
            // Cuánto lleva la generación: quien se engancha tarde (reabrió el caso, se reconectó) ve el reloj real.
            await Emitir("reloj", new { seg = Math.Round((DateTime.UtcNow - g.Inicio).TotalSeconds, 1) });
            var lector = g.Seguir();
            try
            {
                await foreach (var (ev, datos) in lector.ReadAllAsync(ct))
                    await Emitir(ev, ev == "done" ? new { url } : datos);
            }
            catch (OperationCanceledException) { /* el auditor cerró la pantalla: la generación sigue */ }
            catch (Exception ex) { _logger.LogDebug(ex, "Se cortó el seguimiento del dictamen de {CaseCode}.", caseCode); }
            finally { g.DejarDeSeguir(lector); latidoFondo.Cancel(); }
            try { await latidoF; } catch { /* cancelado */ }
            return;
        }

        await Emitir("paso", new { paso = 0, texto = "Conectado. Preparando el caso" });
        using var latidoCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var latido = Task.Run(async () =>
        {
            try
            {
                while (!latidoCts.IsCancellationRequested)
                {
                    await Task.Delay(8000, latidoCts.Token);
                    await Emitir("latido", new { t = DateTime.UtcNow });
                }
            }
            catch (OperationCanceledException) { }
        });

        try
        {
            var error = await GenerarDictamenAsync(caseCode, codigoPlan, Emitir, ct);
            latidoCts.Cancel();
            if (error != null) await Emitir("error", new { mensaje = error });
            else await Emitir("done", new { url = Url.Action(nameof(Caso), new { caseCode }) });
        }
        catch (OperationCanceledException) { latidoCts.Cancel(); }
        catch (Exception ex)
        {
            latidoCts.Cancel();
            _logger.LogWarning(ex, "[REQ-046] GenerarStream falló para {CaseCode}.", caseCode);
            try { await Emitir("error", new { mensaje = ex.Message }); } catch { /* cliente cerrado */ }
        }
        try { await latido; } catch { /* cancelado */ }
    }

    /// <summary>
    /// Corre <see cref="GenerarDictamenAsync"/> fuera del request: un controlador nuevo con los servicios de un scope
    /// propio y el usuario que la pidió (queda como autor del dictamen). Es EXACTAMENTE la misma generación.
    /// </summary>
    private static Task<string?> GenerarEnFondoAsync(IServiceProvider servicios, System.Security.Claims.ClaimsPrincipal usuario,
        Guid caseCode, string? codigoPlan, Func<string, object, Task> emitir, CancellationToken ct)
    {
        var ctl = ActivatorUtilities.CreateInstance<AuditoriaCasosController>(servicios);
        ctl.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = servicios, User = usuario } };
        return ctl.GenerarDictamenAsync(caseCode, codigoPlan, emitir, ct);
    }

    /// <summary>
    /// Genera el dictamen del caso. Devuelve null si salió bien o el mensaje de error.
    /// <paramref name="emitir"/>(evento, datos) recibe el avance real cuando se corre por SSE: «paso» (paso 0-4,
    /// texto; -1 = solo texto, sin mover los pasos) y, por cada tool, «respuesta». <c>t</c> = segundos desde el inicio.
    /// </summary>
    private async Task<string?> GenerarDictamenAsync(Guid caseCode, string? codigoPlan, Func<string, object, Task>? emitir, CancellationToken ct)
    {
        var reloj = System.Diagnostics.Stopwatch.StartNew();
        double T() => Math.Round(reloj.Elapsed.TotalSeconds, 1);
        Task Emitir(string evento, object datos) => emitir?.Invoke(evento, datos) ?? Task.CompletedTask;
        Task Paso(int n, string txt) => Emitir("paso", new { paso = n, texto = txt, t = T() });

        var caso = await _db.ProcessCase
            .Include(c => c.DataFile)
            .Include(c => c.Notes)
            .FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return "Caso no encontrado.";

        // La ficha se resuelve de la BASE ANTES de analizar (si aún no está): así el
        // plan queda resuelto y atado al caso, y el agente recibe deducible y
        // preexistencias sin tener que "resolverlos" (antes escalaba por eso).
        if (FichaNecesitaResolver(caso))
        {
            await Paso(0, "Resolviendo la ficha del afiliado en la base");
            try { await ResolverYGuardarFichaAsync(caso, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "[REQ-046k] No se pudo resolver la ficha antes de generar {CaseCode}.", caseCode); }
        }
        // Ficha de antes de la v6 (sin el lado de cada preexistencia; la v4 escondía las de «fecha fin» pasada). Se completan ANTES de analizar,
        // para que el dictamen no vuelva a salir sin ellas aunque nadie haya abierto el caso desde el arreglo.
        if (LeerFicha(caso) is { FichaVersion: < 6, PacienteNumero: not null, PacientePorIdentificar: false } fv && fv.PacienteEsBeneficiario != false)
        {
            await Paso(0, "Actualizando las preexistencias del paciente en Armonix");
            try { await RefrescarPreexistenciasAsync(caso, fv, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogWarning(ex, "No se pudieron actualizar las preexistencias antes de generar {CaseCode}.", caseCode); }
        }

        // El auditor eligió el plan del caso → se guarda en el contexto para que las
        // tools del anexo consulten ESE plan. BLINDAJE: solo si el plan pertenece al
        // MISMO producto del sobre; si no, NO se escribe (las tools no consultan un
        // anexo de otro producto → jamás se audita un COR contra un anexo IND).
        if (!string.IsNullOrWhiteSpace(codigoPlan))
        {
            var prodSobre = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "producto");
            var plan = codigoPlan.Trim();
            var planEsDelProducto = await _db.Anexo.AnyAsync(a => a.IsActive && a.CodigoPlan == plan
                && (string.IsNullOrEmpty(prodSobre) || a.CodigoProducto == prodSobre));
            if (planEsDelProducto)
                await GuardarPlanEnContextoAsync(caso, plan);
            else
            {
                TempData["Error"] = $"El plan '{plan}' no corresponde al producto del sobre ({prodSobre}); " +
                                    "el análisis contractual se omite para no mezclar productos.";
                await Paso(-1, $"El plan '{plan}' no es del producto del sobre ({prodSobre}): no se usa su anexo");
            }
        }

        var agent = await _db.Agent
            .Include(a => a.AgentConfig)
            .Include(a => a.OPAIModelTool).ThenInclude(mt => mt.ToolCodeNavigation)
            .FirstOrDefaultAsync(a => a.Code == AgenteAuditorCasos && a.IsActive);
        if (agent?.AgentConfig == null)
            return $"El agente '{AgenteAuditorCasos}' no está configurado o está inactivo.";

        var config     = agent.AgentConfig;
        var caseCtx    = OcrPromptHelper.BuildCaseContext(caso.Notes);
        var caseCedula = OcrPromptHelper.ExtractCedulaFromCaseContext(caso.Notes);

        // OCR DIFERIDO: los documentos se trajeron rápido (sin OCR). Aquí, al analizar,
        // se extrae el texto de los que falten. Es el momento donde el auditor ya espera
        // que "piense", así que el costo del OCR no retrasa el traer los documentos.
        var numSobreCtx = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre");
        if (!string.IsNullOrWhiteSpace(numSobreCtx))
        {
            var pendientes = caso.DataFile.Count(f => string.IsNullOrWhiteSpace(f.Text));
            await Paso(0, pendientes > 0 ? $"Leyendo (OCR) {pendientes} documento(s) pendiente(s)" : $"Documentos leídos: {caso.DataFile.Count}");
            try { await _armonix.OcrDocumentosPendientesAsync(numSobreCtx, caso, _db, ct); }
            catch (Exception ex) { _logger.LogWarning(ex, "[REQ-046] OCR diferido falló para caso {CaseCode}.", caseCode); }
        }

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(caseCtx))
            sb.AppendLine("## Datos estructurados del sobre").AppendLine(caseCtx).AppendLine();

        // FICHA DEL AFILIADO ya resuelta de la BASE: el plan, el anexo, el deducible y
        // las preexistencias vienen dados. El análisis contractual PARTE de esto; no
        // hay que "resolver el plan" ni escalar por no tenerlo.
        var fichaCaso = LeerFicha(caso);
        if (fichaCaso != null && fichaCaso.PlanResuelto)
        {
            sb.AppendLine("## Datos RESUELTOS de la base (son la verdad — NO los pidas ni escales por no tenerlos)");
            sb.AppendLine($"- Contrato {fichaCaso.NumeroContrato} · producto {fichaCaso.Producto} · región {fichaCaso.Region} · titular {fichaCaso.TitularNombre} (quien contrata; NO necesariamente tiene cobertura)");
            sb.AppendLine($"- ESTADO DEL CONTRATO: {(fichaCaso.ContratoVigente == true ? "VIGENTE" : "NO VIGENTE")} — {fichaCaso.EstadoContratoNombre ?? fichaCaso.EstadoContrato} · inicio {fichaCaso.FechaInicio} · fin {fichaCaso.FechaFin ?? "sin fecha"}. Si la atención es posterior al fin o el contrato no está activo, NO hay cobertura: dilo primero.");
            if (fichaCaso.Beneficiarios.Count > 0)
                sb.AppendLine("- BENEFICIARIOS del contrato (los únicos con cobertura): " + string.Join("; ", fichaCaso.Beneficiarios.Select(b =>
                    $"{b.Nombre} (CI {b.Cedula}, {(b.EsTitular ? "Titular" : b.Relacion)}, incluido {b.FechaInclusion}{(b.FechaExclusion != null ? ", excluido " + b.FechaExclusion : "")}, {(b.VigenteHoy ? "vigente" : "NO vigente")})")));
            if (fichaCaso.PacientePorIdentificar)
                sb.AppendLine("- PACIENTE: NO identificado por el sobre. Identifícalo en los documentos (nombre en factura/orden/informe) y confírmalo contra la lista de beneficiarios; si no coincide con ninguno, es un hallazgo (persona sin cobertura), no una omisión. NUNCA asumas que es el titular.");
            else
            {
                sb.AppendLine($"- PACIENTE de este reembolso: {fichaCaso.PacienteNombre} (CI {fichaCaso.PacienteCedula}, {fichaCaso.PacienteRelacion}; origen: {fichaCaso.PacienteOrigen}). El análisis es SOBRE ESTA persona, no sobre el titular.");
                if (fichaCaso.PacienteEsBeneficiario == false)
                    sb.AppendLine("- ALERTA: el paciente NO consta como beneficiario de este contrato en la base. Sin cobertura salvo prueba en contrario: repórtalo como hallazgo principal.");
                else if (fichaCaso.PacienteVigente == false)
                    sb.AppendLine($"- ALERTA: el paciente está EXCLUIDO del contrato desde {fichaCaso.PacienteHasta}. Atenciones posteriores a esa fecha NO tienen cobertura.");
            }
            sb.AppendLine($"- Plan: {fichaCaso.NombrePlan} (código interno {fichaCaso.CodigoPlanInterno}, versión {fichaCaso.VersionPlan}{(fichaCaso.NivelContrato is int nivelC ? ", nivel del contrato " + nivelC : "")}) → usa el anexo cargado '{fichaCaso.AnexoCodigoPlan ?? "no encontrado"}' para cobertura/exclusiones.");
            if (fichaCaso.DeducibleMonto is decimal ded)
                sb.AppendLine($"- Deducible del plan: USD {ded:0.00} {(string.IsNullOrWhiteSpace(fichaCaso.DeducibleNombre) ? "" : "(" + fichaCaso.DeducibleNombre + ")")}");
            else if (fichaCaso.Deducibles.Any())
                sb.AppendLine($"- Deducibles del plan (por tipo de cobertura): {fichaCaso.DeducibleNombre}");
            if (!string.IsNullOrWhiteSpace(fichaCaso.PacienteDesde))
                sb.AppendLine($"- Cobertura del paciente DESDE {fichaCaso.PacienteDesde} ({fichaCaso.PacienteDiasEnPlan} días en el plan). NO pidas la fecha de inicio: la tienes aquí.");
            sb.Append(TextoCarencias(fichaCaso));
            // Con el tipo de cada una (declarada, hallazgo…) y desde cuándo se cubre: solo con los códigos el
            // modelo no podía saber que un hallazgo no se liquida.
            if (fichaCaso.Preexistencias is { Count: > 0 } preex)
                sb.AppendLine(ReglasPreexistencias.TextoParaModelo(preex)).AppendLine(
                    "  Si el diagnóstico facturado coincide con un HALLAZGO o una NO DECLARADA, no se cubre: dilo en el dictamen. "
                    + "Si coincide con una declarada, compara la fecha de la atención con la fecha desde la que se cubre: si es anterior, "
                    + "está en carencia y la resolución es «Negado» (preexistencia declarada en carencia), no un pago parcial.");
            else
                sb.AppendLine(fichaCaso.PacientePreexistencias.Count > 0
                    ? $"- Preexistencias del PACIENTE: {string.Join(", ", fichaCaso.PacientePreexistencias)} (CIE-10). Verifica si el diagnóstico facturado coincide con alguna."
                    : ReglasPreexistencias.SinRegistrosParaDictamen);
            sb.AppendLine();
        }

        // ¿Completa a un sobre anterior? + Zendesk (con notas internas). Se refresca si
        // falta o tiene más de 15 min: el dictamen tiene que ver la atención ACTUAL.
        var vinculoCaso = LeerVinculo(caso);
        if (vinculoCaso?.ConsultadoEn == null || vinculoCaso.ConsultadoEn < DateTime.UtcNow.AddMinutes(-15))
        {
            await Paso(0, "Consultando el sobre anterior y la atención en Zendesk");
            try
            {
                var fresco = await _vinculo.ResolverAsync(OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre"), ct);
                if (fresco != null) { await GuardarVinculoAsync(caso, fresco, ct); vinculoCaso = fresco; }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { _logger.LogWarning(ex, "[REQ-046n] Zendesk no disponible al generar {CaseCode}; se usa lo guardado.", caseCode); }
        }
        var ctxVinculo = ContextoVinculoParaModelo(vinculoCaso);
        if (ctxVinculo != null) sb.AppendLine(ctxVinculo).AppendLine();

        // Los prestadores que facturaron, verificados (SRI, nuestra base, ARCSA, ACESS): lo guardado sirve;
        // solo lo que falta o venció sale a consultarse. Si nada responde, el dictamen sigue sin esto.
        await Paso(0, "Verificando a los prestadores (SRI, nuestra base, ARCSA, ACESS)");
        var ctxPrestadores = await TextoPrestadoresAsync(caso.CaseCode, ct);
        if (ctxPrestadores != null) sb.AppendLine(ctxPrestadores).AppendLine();

        // Si el sobre ya se liquidó: su reclamo con la factura de cada alcance (mismo reclamo ≠ duplicado; duplicado = misma factura).
        var ctxLiquidaciones = await TextoLiquidacionesAsync(caso, ct);
        if (ctxLiquidaciones != null) sb.AppendLine(ctxLiquidaciones).AppendLine();

        // ¿Alguna factura de este sobre ya se pagó en OTRO reclamo? Por su clave, en toda la base: el dictamen afirmaba pagos
        // solo porque el documento estaba en un sobre anterior (reingresos de devoluciones, misma factura en dos sobres sin pago).
        // Y si EXISTE: cada factura con clave en el repositorio de comprobantes. Las dos se ven en la pantalla de avance,
        // dentro de «Verificando las facturas», con lo que salió.
        var (ctxRepetidas, ctxRepositorio, facturasEnRepositorio) = await VerificarFacturasParaDictamenAsync(caso, Emitir, T, ct);
        if (ctxRepetidas != null) sb.AppendLine(ctxRepetidas).AppendLine();
        if (ctxRepositorio != null) sb.AppendLine(ctxRepositorio).AppendLine();

        // Lo que el cliente declaró al contratar y su visación: para preexistencias, es lo que se compara.
        var ctxDeclaracion = await TextoDeclaracionAsync(caso, ct);
        if (ctxDeclaracion != null) sb.AppendLine(ctxDeclaracion).AppendLine();

        // Los soportes que el paciente ya envió en sus sobres de los últimos 90 días: no se pide devolver lo que ya llegó.
        var ctxPrevios = await TextoDocumentosPreviosAsync(caso, ct);
        if (ctxPrevios != null) sb.AppendLine(ctxPrevios).AppendLine();

        // El historial del paciente (12 meses): mismo diagnóstico, lo que ya se le negó y los avisos de reglas fijas. También si el sobre es nuevo.
        await Paso(0, "Revisando las liquidaciones del paciente en Armonix");
        var ctxHistorial = await TextoHistorialAsync(caso, ct);
        if (ctxHistorial != null) sb.AppendLine(ctxHistorial).AppendLine();

        // El crédito de farmacia: lo que ya pagó o negó la farmacia por crédito, y lo que coincide con las facturas de este sobre.
        // Se ve fija en «Verificando si las medicinas entraron por Milena (crédito de farmacia)», con lo que salió.
        // Cada revisión (el crédito del paciente, el del resto del contrato y medicina por medicina) sale fija en «Verificando si las
        // medicinas entraron por Milena», con lo que salió.
        CreditoFarmaciaCaso? credito = null;
        if (_creditoFarmacia != null)
        {
            if (LeerFicha(caso)?.PacienteNumero is not int)
            {
                await Emitir("paso", new { paso = app_ocr_ai_models.Areas.Studio.Models.PasosDelDictamen.Medicinas, fija = true, t = T(), texto = "Crédito de farmacia (Milena)" });
                await Emitir("respuesta", new { ok = true, nota = "sin paciente identificado", seg = 0, t = T() });
            }
            else credito = await CreditoFarmaciaDelCasoAsync(caso, ct, facturasEnRepositorio, Emitir, T);
        }
        var ctxCredito = CreditoFarmaciaService.TextoParaModelo(credito);
        if (ctxCredito != null) sb.AppendLine(ctxCredito).AppendLine();

        sb.AppendLine("## Documentos del caso (OCR)");
        if (caso.DataFile.Count == 0)
            sb.AppendLine("(el caso no tiene documentos adjuntos)");
        foreach (var f in caso.DataFile.OrderBy(f => f.CreatedDate))
        {
            sb.AppendLine($"--- {f.OriginalName} ---");
            sb.AppendLine(string.IsNullOrWhiteSpace(f.Text) ? "(sin texto OCR)" : f.Text);
            sb.AppendLine();
        }
        sb.AppendLine("## Solicitud")
          .AppendLine("Audita este caso de reembolso y devuelve ÚNICAMENTE el JSON de 6 secciones del formato de salida. Usa las herramientas de la biblioteca de anexos para el análisis contractual y las demás para verificar historial y preexistencias.");

        var aiRequest = new AiCompletionRequest
        {
            Model = agent.ModelId,
            SystemPrompt = OcrPromptHelper.ResolveSystemPrompt(agent),
            UserMessage  = sb.ToString(),
            // El dictamen son 6 secciones + los segmentos verbatim de procedencia
            // (textoOrigen) de cada cobertura/carencia/exclusión: 8000 lo truncaba y
            // devolvía JSON inválido. 16000 da margen sin encarecer de más.
            MaxTokens    = agent.MaxTokens ?? 16000,
            Temperature  = agent.Temperature,
            ThinkingMode = agent.ThinkingMode
        };

        var enabledTools = agent.OPAIModelTool
            .Where(mt => mt.IsEnabled && mt.ToolCodeNavigation?.IsActive == true)
            .Select(mt => mt.ToolCodeNavigation!)
            .ToList();
        var hasTools = enabledTools.Count > 0 && _toolExecutor != null
                       && string.Equals(config.Provider, "Anthropic", StringComparison.OrdinalIgnoreCase);

        string texto;
        StepExecution? exec = null;
        var consumo = new ConsumoParcial();
        try
        {
            var svc = _factory.Create(config);
            if (hasTools)
            {
                exec = new StepExecution
                {
                    CaseCode       = caseCode,
                    StepOrder      = 0,
                    DataFileId     = caso.DataFile.FirstOrDefault()?.Id,
                    ModelCode      = agent.Code,
                    RequestContent = aiRequest.UserMessage,
                    Status         = "Running",
                    StartDate      = DateTime.UtcNow,
                    EndpointUrl    = config.EndpointUrl
                };
                _db.StepExecution.Add(exec);
                await _db.SaveChangesAsync();

                // Cada tool_use del modelo es avance REAL: va al tema que consulta (PasosDelDictamen), con su frase y
                // sus datos; su tool_result dice cuánto tardó y si respondió.
                var consultas = 0;
                var inicioConsulta = TimeSpan.Zero;
                async Task AlUsarTool(ToolStreamEvent evt)
                {
                    if (evt.EventType == "tool_result")
                    {
                        var nota = evt.ResultStatus == "error" ? PasosDelDictamen.NotaDelError(evt.Respuesta) : null;
                        await Emitir("respuesta", new
                        {
                            consulta = consultas, ok = evt.ResultStatus != "error" || nota != null, nota,
                            seg = Math.Round((reloj.Elapsed - inicioConsulta).TotalSeconds, 1), t = T()
                        });
                        return;
                    }
                    if (evt.EventType != "tool_use") return;
                    var (paso, texto) = PasosDelDictamen.DeLaTool(evt.ToolName);
                    // La frase y, aparte, con qué datos se consulta («factura 002-006-…», «clave de acceso RUC … del 26/09/2026»).
                    consultas++;
                    inicioConsulta = reloj.Elapsed;
                    await Emitir("paso", new
                    {
                        paso, texto, consulta = consultas, t = T(),
                        datos = DatosDeConsulta.ParaPantalla(evt.Parametros).Select(d => new { e = d.Etiqueta, v = d.Valor, c = d.Completo }),
                    });
                }

                var toolsCtx = new ToolsContext
                {
                    AvailableTools      = enabledTools,
                    AgentCode           = agent.Code,
                    ExecutionId         = exec.ExecutionId,
                    CaseIdentity        = caseCedula,
                    ToolChoice          = agent.ToolChoice,
                    StreamEventCallback = emitir == null ? null : AlUsarTool,
                    Consumo             = consumo
                };
                await Paso(0, $"Enviando {caso.DataFile.Count} documento(s) y la ficha al modelo");
                var res = await svc.CompleteWithToolsAsync(aiRequest, toolsCtx, _toolExecutor!, ct);
                texto = res.Text;
                await Paso(PasosDelDictamen.Redactando, "Dictamen recibido; guardando");

                exec.ResponseContent = texto;
                exec.Status  = "Completed";
                exec.EndDate = DateTime.UtcNow;
                await _db.SaveChangesAsync(ct);
                await UsoDelModelo.ApuntarAsync(_db, exec.ExecutionId, res);
            }
            else
            {
                await Paso(0, $"Enviando {caso.DataFile.Count} documento(s) y la ficha al modelo");
                var res = await svc.CompleteAsync(aiRequest, ct);
                texto = res.Text;
                await Paso(PasosDelDictamen.Redactando, "Dictamen recibido; guardando");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await MarcarEjecucionFallidaAsync(exec, "Cancelado: se detuvo el servidor mientras se generaba.", consumo);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[REQ-046] Error generando el dictamen del caso {CaseCode}.", caseCode);
            await MarcarEjecucionFallidaAsync(exec, ex.Message, consumo);
            return EsFallaDelServicioIa(ex)
                ? "El servicio de IA de Azure no está respondiendo en este momento. No es un problema del caso: " +
                  "reintenta en unos minutos. Si persiste, avisa a TI (detalle: " + Recortar(ex.Message, 160) + ")."
                : $"Error al generar la auditoría: {ex.Message}";
        }

        var json = ExtractJson(texto);
        // El modelo a veces cierra con su razonamiento en texto («Tengo suficiente para dictaminar…») y no con el dictamen.
        // Eso NO se guarda: reemplazaba al dictamen vigente y su texto rompía el historial, que lee la nota como JSON
        // (NA-3037204, 12-nov-2026). Se queda el anterior y el auditor vuelve a generar.
        if (!EsJsonValido(json))
        {
            _logger.LogWarning("[REQ-046] El modelo no devolvió el dictamen en JSON para {CaseCode}: {Inicio}", caseCode, Recortar(texto ?? "", 120));
            if (exec != null) await MarcarEjecucionFallidaAsync(exec, "El modelo respondió con texto y no con el dictamen.", consumo);
            return "El modelo respondió con su análisis en texto y no entregó el dictamen. No se guardó nada (queda el dictamen anterior, si había): vuelve a generarlo.";
        }
        var previas = await _db.Note.Where(n => n.CaseCode == caseCode && n.Title == NoteAuditoriaCasos).ToListAsync();
        var anterior = previas.OrderByDescending(n => n.CreatedAt).FirstOrDefault();
        if (previas.Count > 0) _db.Note.RemoveRange(previas);
        var detalle = json!;
        _db.Note.Add(new Note
        {
            CaseCode  = caseCode,
            Title     = NoteAuditoriaCasos,
            Detail    = detalle,
            CreatedAt = DateTime.UtcNow,
            CreatedBy = $"auditoria-casos-ia|{User?.Identity?.Name}"
        });
        await _db.SaveChangesAsync(ct);

        // La nota queda como el dictamen VIGENTE (lo que lee todo lo demás); cada generación
        // además queda como versión, con lo que falló al consultarse, para revisarla y medirla.
        // Si esto falla, el dictamen ya está guardado: solo se pierde su historial.
        if (_calidad != null && !string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var fallas = exec != null
                    ? await app_ocr_ai_models.Services.Calidad.FallasHerramientas.DeEjecucionAsync(_db, exec.ExecutionId, ct)
                    : new List<string>();
                var huella = app_ocr_ai_models.Services.Calidad.CalidadDictamenService.Huella(
                    aiRequest.SystemPrompt, HuellaModelo(agent));
                (string, DateTime, string?, long?)? previo = anterior != null && !string.IsNullOrWhiteSpace(anterior.Detail)
                    ? (anterior.Detail!, anterior.CreatedAt, anterior.CreatedBy, null) : null;
                await _calidad.RegistrarAsync(caseCode, json!, exec?.ExecutionId, agent.Code, huella, fallas,
                                              User?.Identity?.Name, previo);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { _logger.LogWarning(ex, "[REQ-046w] No se pudo registrar la versión del dictamen de {CaseCode}.", caseCode); }
        }

        return null;
    }

    /// <summary>Lo que identifica al modelo en la huella de un dictamen: la configuración y cómo se le llama.</summary>
    public static string HuellaModelo(Agent agent, string? modelo = null)
    {
        // El modelo entra en la huella solo si no es Opus: las versiones de siempre conservan la suya.
        var m = ModelosClaude.Resolver(modelo ?? agent.ModelId);
        return $"{agent.AgentConfig?.Code}|{agent.AgentConfig?.EndpointUrl}|{agent.MaxTokens}|{agent.Temperature}|{agent.ThinkingMode}"
               + (m == ModelosClaude.PorDefecto ? "" : "|" + m);
    }

    // POST /Studio/AuditoriaCasos/Preguntar — "Pregúntale al caso": el copiloto
    // del auditor. Responde SOLO anclado a la ficha, el dictamen, los documentos
    // del sobre y las tools (anexo/contrato/historial), y cada afirmación
    // contractual vuelve con su CITA (fuente + página + segmento) para abrir el
    // PDF en el punto exacto — el mismo mecanismo del dictamen.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Preguntar([FromBody] PreguntaCasoRequest req)
    {
        if (req == null || req.CaseCode == Guid.Empty || string.IsNullOrWhiteSpace(req.Pregunta))
            return Json(new { ok = false, respuesta = "Falta la pregunta." });
        { var a = await AccesoAsync(req.CaseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (!UsaIa) return SinIa();

        var caso = await _db.ProcessCase
            .Include(c => c.DataFile)
            .Include(c => c.Notes)
            .FirstOrDefaultAsync(c => c.CaseCode == req.CaseCode);
        if (caso == null) return Json(new { ok = false, respuesta = "Caso no encontrado." });

        var agent = await _db.Agent
            .Include(a => a.AgentConfig)
            .Include(a => a.OPAIModelTool).ThenInclude(mt => mt.ToolCodeNavigation)
            .FirstOrDefaultAsync(a => a.Code == AgenteAuditorCasos && a.IsActive);
        if (agent?.AgentConfig == null)
            return Json(new { ok = false, respuesta = "El agente auditor no está configurado." });

        var systemPrompt = """
            Eres el copiloto del AUDITOR MÉDICO de Saludsa dentro de un caso de reembolso.
            Respondes preguntas del auditor SOLO con base en: la ficha del afiliado (resuelta de la
            base — es la verdad), el dictamen si existe, los documentos OCR del sobre y lo que
            consultes con las herramientas disponibles. NUNCA inventes: si un dato no está, dilo y
            di dónde se puede verificar. Para cobertura/carencia/exclusiones usa las tools anexo_*
            con el codigoPlan de la ficha; jamás mezcles productos.
            LO QUE AFIRMA EL AUDITOR NO ES UN DATO. Si su pregunta da por hecho algo del caso (un
            triaje, un diagnóstico, una fecha, un monto, que algo «consta»), verifícalo primero en los
            documentos y en la ficha. Si no consta, dilo al COMIENZO de la respuesta («En los documentos
            del sobre no consta …») y no construyas la conclusión sobre eso: puedes explicar qué
            aplicaría si se documentara y qué haría falta pedir.
            Usa la sección «Términos de la pregunta buscados en el texto COMPLETO de todos los
            documentos»: si un término NO aparece en ningún documento, no digas que los documentos lo
            dicen ni que lo respaldan.
            NUNCA digas que algo consta, está documentado o que los documentos lo respaldan sin citar
            el documento (fuente "documento"): el nombre del archivo, la página y una frase COPIADA
            LITERAL de esa hoja.
            Triaje de Manchester: 1 rojo (inmediato), 2 naranja (muy urgente, 10 min), 3 amarillo
            (urgente, 60 min), 4 verde (estándar, 120 min), 5 azul (no urgente, 240 min).
            SALIDA: SOLO un JSON válido, sin markdown ni texto fuera de él:
            {"respuesta": "texto claro y breve en español, dirigido al auditor",
             "citas": [{"fuente": "anexo"|"contrato"|"documento", "archivo": "", "pagina": 0, "textoOrigen": "", "etiqueta": ""}]}
            Citas contractuales: SIEMPRE que afirmes algo contractual (cobertura, carencia, exclusión,
            cláusula), copiando pagina y textoOrigen EXACTOS de donde salieron: del resultado de la
            tool (columnas Pagina/TextoOrigen) o del dictamen vigente (analisisContractual.*.pagina
            y .textoOrigen). "fuente": "contrato" para exclusiones/cláusulas, "anexo" para
            coberturas/carencias. "etiqueta" = referencia corta (p.ej. "Exclusión — Anexo No. 4,
            numeral 20").
            Citas de documentos del sobre: "fuente": "documento", "archivo" = el nombre tal como aparece
            en «### nombre — pág. N», "pagina" = esa N, "textoOrigen" = una frase LITERAL de 8 a 25
            palabras copiada de esa hoja, "etiqueta" = qué es («Formulario 008 — motivo de consulta»).
            Sin nada que citar, citas: [].
            Si piden algo largo (un resumen completo), ve a lo esencial: la salida tiene un límite.
            """;

        var sb = new StringBuilder();
        var caseCtx = OcrPromptHelper.BuildCaseContext(caso.Notes);
        if (!string.IsNullOrWhiteSpace(caseCtx))
            sb.AppendLine("## Datos estructurados del sobre").AppendLine(caseCtx).AppendLine();

        var ficha = LeerFicha(caso);
        if (ficha != null && ficha.PlanResuelto)
        {
            sb.AppendLine("## Ficha del afiliado (RESUELTA de la base)");
            sb.AppendLine($"- Contrato {(ficha.ContratoVigente == true ? "VIGENTE" : "NO VIGENTE")} ({ficha.EstadoContratoNombre ?? ficha.EstadoContrato}; inicio {ficha.FechaInicio}, fin {ficha.FechaFin ?? "sin fecha"}) · titular {ficha.TitularNombre} (quien contrata, no necesariamente beneficiario)");
            if (ficha.Beneficiarios.Count > 0)
                sb.AppendLine("- Beneficiarios: " + string.Join("; ", ficha.Beneficiarios.Select(b =>
                    $"{b.Nombre} ({(b.EsTitular ? "Titular" : b.Relacion)}, {b.FechaInclusion}→{b.FechaExclusion ?? "…"}, {(b.VigenteHoy ? "vigente" : "NO vigente")})")));
            if (ficha.PacientePorIdentificar)
                sb.AppendLine("- Paciente: NO identificado por el sobre (el auditor aún no eligió). No asumas que es el titular.");
            else
            {
                sb.AppendLine($"- Paciente: {ficha.PacienteNombre} (CI {ficha.PacienteCedula}, {ficha.PacienteRelacion}; origen {ficha.PacienteOrigen})");
                if (ficha.PacienteEsBeneficiario == false) sb.AppendLine("- ALERTA: el paciente NO es beneficiario de este contrato en la base.");
                else if (ficha.PacienteVigente == false) sb.AppendLine($"- ALERTA: paciente EXCLUIDO del contrato desde {ficha.PacienteHasta}.");
            }
            // Nombre COMERCIAL del plan: el interno ("Practico 3D Costa") lleva una etiqueta que no
            // es la región del contrato y el modelo la repetía como si lo fuera.
            sb.AppendLine($"- Contrato {ficha.NumeroContrato} · {ficha.Producto} · {ficha.Region} · Plan {(string.IsNullOrWhiteSpace(ficha.NombreComercial) ? ficha.NombrePlan : ficha.NombreComercial)} ({ficha.CodigoPlanInterno} v{ficha.VersionPlan}{(ficha.NivelContrato is int nivelC ? ", nivel " + nivelC : "")}) → anexo cargado '{ficha.AnexoCodigoPlan}'");
            if (ficha.DeducibleMonto is decimal ded) sb.AppendLine($"- Deducible: USD {ded:0.00}");
            else if (ficha.Deducibles.Any()) sb.AppendLine($"- Deducibles por tipo de cobertura: {ficha.DeducibleNombre}");
            if (!string.IsNullOrWhiteSpace(ficha.PacienteDesde))
                sb.AppendLine($"- Cobertura del paciente desde {ficha.PacienteDesde}");
            sb.Append(TextoCarencias(ficha));
            sb.AppendLine(ReglasPreexistencias.TextoParaModelo(ficha.Preexistencias)
                ?? (ficha.PacientePreexistencias.Count > 0
                    ? $"- Preexistencias del paciente: {string.Join(", ", ficha.PacientePreexistencias)}"
                    : "- El paciente no tiene preexistencias registradas"));
            sb.AppendLine();
        }
        {
            // Sobre anterior + Zendesk (lo guardado del caso; el chat no espera a Zendesk).
            var ctxV = ContextoVinculoParaModelo(LeerVinculo(caso));
            if (ctxV != null) sb.AppendLine(ctxV).AppendLine();
            // Los prestadores verificados (lo guardado; en línea solo lo que falta).
            var ctxP = await TextoPrestadoresAsync(caso.CaseCode, HttpContext.RequestAborted);
            if (ctxP != null) sb.AppendLine(ctxP).AppendLine();
            var ctxL = await TextoLiquidacionesAsync(caso, HttpContext.RequestAborted);
            if (ctxL != null) sb.AppendLine(ctxL).AppendLine();
            var ctxH = await TextoHistorialAsync(caso, HttpContext.RequestAborted);
            if (ctxH != null) sb.AppendLine(ctxH).AppendLine();
            var ctxCf = await TextoCreditoFarmaciaAsync(caso, HttpContext.RequestAborted);
            if (ctxCf != null) sb.AppendLine(ctxCf).AppendLine();
            var ctxD = await TextoDeclaracionAsync(caso, HttpContext.RequestAborted);
            if (ctxD != null) sb.AppendLine(ctxD).AppendLine();
            var ctxDocPrev = await TextoDocumentosPreviosAsync(caso, HttpContext.RequestAborted);
            if (ctxDocPrev != null) sb.AppendLine(ctxDocPrev).AppendLine();
            // El sobre que el auditor nombra (en esta pregunta o la anterior): el chat no lee sus documentos, le dice cómo agregarlos al caso.
            var nombra = req.Pregunta + " " + req.Historial?.LastOrDefault(h => !string.Equals(h.Rol, "asistente", StringComparison.OrdinalIgnoreCase))?.Texto;
            var ctxSobres = InstruccionSobresNombrados(caso, nombra);
            if (ctxSobres != null) sb.AppendLine(ctxSobres).AppendLine();
        }

        var dictamen = caso.Notes.Where(n => n.Title == NoteAuditoriaCasos)
            .OrderByDescending(n => n.CreatedAt).Select(n => n.Detail).FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(dictamen))
            sb.AppendLine("## Dictamen vigente (JSON)").AppendLine(Recortar(dictamen, 6000)).AppendLine();

        // Los documentos por hoja, con su página, y los términos de la pregunta buscados en el texto COMPLETO (antes cada
        // documento se cortaba a 4.000 caracteres y el 75 % del texto no le llegaba). La pregunta anterior del auditor
        // cuenta para la búsqueda: «¿y por qué califica así?» se refiere a ella.
        var hojas = await HojasParaCopilotoAsync(caso, HttpContext.RequestAborted);
        var anterior = req.Historial?.LastOrDefault(h => !string.Equals(h.Rol, "asistente", StringComparison.OrdinalIgnoreCase))?.Texto;
        sb.Append(app_ocr_ai_models.Services.Auditoria.DocumentosParaCopiloto.Armar(hojas, req.Pregunta + " " + anterior)).AppendLine();

        if (req.Historial is { Count: > 0 })
        {
            sb.AppendLine("## Conversación previa");
            foreach (var t in req.Historial.TakeLast(8))
                sb.AppendLine($"{(string.Equals(t.Rol, "asistente", StringComparison.OrdinalIgnoreCase) ? "Copiloto" : "Auditor")}: {Recortar(t.Texto, 700)}");
            sb.AppendLine();
        }
        sb.AppendLine("## Pregunta del auditor").AppendLine(req.Pregunta.Trim());

        var aiRequest = new AiCompletionRequest
        {
            Model = agent.ModelId,
            SystemPrompt = systemPrompt,
            UserMessage  = sb.ToString(),
            MaxTokens    = 5000,   // con 3000, los resúmenes largos se cortaban a mitad del JSON y se guardaban crudos
            Temperature  = agent.Temperature,
            ThinkingMode = agent.ThinkingMode
        };

        var enabledTools = agent.OPAIModelTool
            .Where(mt => mt.IsEnabled && mt.ToolCodeNavigation?.IsActive == true)
            .Select(mt => mt.ToolCodeNavigation!)
            .ToList();
        var hasTools = enabledTools.Count > 0 && _toolExecutor != null
                       && string.Equals(agent.AgentConfig.Provider, "Anthropic", StringComparison.OrdinalIgnoreCase);

        string texto;
        StepExecution? exec = null;
        var consumoChat = new ConsumoParcial();
        try
        {
            var svc = _factory.Create(agent.AgentConfig);
            if (hasTools)
            {
                exec = new StepExecution
                {
                    CaseCode       = req.CaseCode,
                    StepOrder      = 0,
                    DataFileId     = caso.DataFile.FirstOrDefault()?.Id,
                    ModelCode      = agent.Code,
                    RequestContent = "[pregúntale-al-caso] " + Recortar(req.Pregunta, 500),
                    Status         = "Running",
                    StartDate      = DateTime.UtcNow,
                    EndpointUrl    = agent.AgentConfig.EndpointUrl
                };
                _db.StepExecution.Add(exec);
                await _db.SaveChangesAsync();

                var toolsCtx = new ToolsContext
                {
                    AvailableTools = enabledTools,
                    AgentCode      = agent.Code,
                    ExecutionId    = exec.ExecutionId,
                    CaseIdentity   = OcrPromptHelper.ExtractCedulaFromCaseContext(caso.Notes),
                    ToolChoice     = agent.ToolChoice,
                    Consumo        = consumoChat
                };
                var res = await svc.CompleteWithToolsAsync(aiRequest, toolsCtx, _toolExecutor!, HttpContext.RequestAborted);
                texto = res.Text;
                exec.ResponseContent = Recortar(texto, 8000);
                exec.Status = "Completed";
                exec.EndDate = DateTime.UtcNow;
                await _db.SaveChangesAsync();
                await UsoDelModelo.ApuntarAsync(_db, exec.ExecutionId, res);
            }
            else
            {
                var res = await svc.CompleteAsync(aiRequest, HttpContext.RequestAborted);
                texto = res.Text;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[REQ-046m] Error en Pregúntale al caso {CaseCode}.", req.CaseCode);
            await MarcarEjecucionFallidaAsync(exec, ex is OperationCanceledException && HttpContext.RequestAborted.IsCancellationRequested
                ? "Cancelado: el auditor cerró la pantalla." : ex.Message, consumoChat);
            return Json(new
            {
                ok = false,
                respuesta = EsFallaDelServicioIa(ex)
                    ? "El servicio de IA de Azure no está respondiendo en este momento; no es un problema del caso. Reintenta en unos minutos."
                    : "No se pudo consultar al copiloto en este momento. Intenta de nuevo."
            });
        }

        string respuestaFinal = texto;
        List<CitaChatDto> citasFinal = new();
        var estructurada = false;
        var json = ExtractJson(texto);
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                var r = JsonSerializer.Deserialize<RespuestaChatDto>(json!, JsonOpts);
                if (r != null && !string.IsNullOrWhiteSpace(r.Respuesta))
                {
                    respuestaFinal = r.Respuesta;
                    citasFinal = r.Citas ?? new();
                    estructurada = true;
                }
            }
            catch (JsonException) { /* respuesta no estructurada: cae al texto plano */ }
        }
        // Salida cortada a mitad del JSON: se rescata lo que alcanzó a decir (antes se guardaba el JSON crudo).
        if (!estructurada) respuestaFinal = RescatarRespuesta(texto) ?? texto;
        try { await UbicarCitasDelChatAsync(caso, citasFinal); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { _logger.LogWarning(ex, "No se pudieron ubicar las citas del copiloto de {CaseCode}.", req.CaseCode); }
        // Las citas de documentos se ubican en su hoja por la frase citada. La que no aparece en ningún documento no se
        // muestra como fuente: se avisa, para que el auditor no la tome por respaldo.
        try
        {
            var sinUbicar = await UbicarCitasDeDocumentosAsync(caso, citasFinal, HttpContext.RequestAborted);
            if (sinUbicar > 0)
                respuestaFinal += $"\n\n⚠ {sinUbicar} cita(s) a documentos no se encontraron en el texto de los documentos: verifícalo antes de usarlo.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { _logger.LogWarning(ex, "No se pudieron ubicar las citas de documentos del copiloto de {CaseCode}.", req.CaseCode); }

        // Se GUARDA el turno (pregunta + respuesta + citas) en la nota 'ChatCaso'
        // para poder exportarlo después desde el caso y desde el historial.
        int? turno = null;
        try { turno = await GuardarTurnoChatAsync(caso, req.Pregunta!.Trim(), respuestaFinal, citasFinal, req.Conversacion); }
        catch (Exception ex) { _logger.LogWarning(ex, "[REQ-046m] No se pudo guardar el turno de chat de {CaseCode}.", req.CaseCode); }

        // El turno identifica la respuesta para revisarla («¿es correcta?»).
        return Json(new { ok = true, respuesta = respuestaFinal, citas = citasFinal, turno });
    }

    /// <summary>Guarda un turno del chat en la nota 'ChatCaso' (array JSON acumulado). Devuelve su posición.</summary>
    private async Task<int> GuardarTurnoChatAsync(ProcessCase caso, string pregunta, string respuesta, List<CitaChatDto> citas, string? conversacion)
    {
        var nota = caso.Notes.FirstOrDefault(n => n.Title == NoteChatCaso);
        List<TurnoChatGuardado> turnos = new();
        if (nota != null && !string.IsNullOrWhiteSpace(nota.Detail))
        {
            try { turnos = JsonSerializer.Deserialize<List<TurnoChatGuardado>>(nota.Detail, JsonOpts) ?? new(); }
            catch (JsonException) { turnos = new(); }
        }
        turnos.Add(new TurnoChatGuardado
        {
            Pregunta = pregunta, Respuesta = respuesta, Citas = citas, Fecha = DateTime.UtcNow,
            Usuario = app_ocr_ai_models.Services.Seguridad.AccesoCasos.Yo(User), Nombre = MiNombre(),
            Conversacion = string.IsNullOrWhiteSpace(conversacion) ? null : conversacion.Trim()[..Math.Min(conversacion.Trim().Length, 40)],
        });
        var payload = JsonSerializer.Serialize(turnos);
        if (nota != null) nota.Detail = payload;
        else _db.Note.Add(new Note
        {
            CaseCode  = caso.CaseCode,
            Title     = NoteChatCaso,
            Detail    = payload,
            CreatedAt = DateTime.UtcNow,
            CreatedBy = $"pregunta-al-caso|{User?.Identity?.Name}"
        });
        await _db.SaveChangesAsync();
        return turnos.Count - 1;
    }

    private static string? Recortar(string? s, int max) =>
        string.IsNullOrEmpty(s) ? s : (s!.Length <= max ? s : s.Substring(0, max) + "…");

    /// <summary>
    /// Deja la ejecución como "Failed" (con el motivo y la hora de fin). Antes, cuando la
    /// llamada al modelo fallaba, la fila quedaba "Running" para siempre.
    /// </summary>
    /// <summary>¿Es un objeto JSON? El dictamen siempre lo es; un texto suelto del modelo no.</summary>
    internal static bool EsJsonValido(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        try { using var d = System.Text.Json.JsonDocument.Parse(json); return d.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object; }
        catch (System.Text.Json.JsonException) { return false; }
    }

    private async Task MarcarEjecucionFallidaAsync(StepExecution? exec, string motivo, ConsumoParcial? consumo = null)
    {
        if (exec == null || exec.ExecutionId == 0) return;
        try
        {
            exec.Status          = "Failed";
            exec.EndDate         = DateTime.UtcNow;
            exec.ResponseContent = "ERROR: " + Recortar(motivo, 2000);
            await _db.SaveChangesAsync(CancellationToken.None);   // aunque el request se haya cortado
            // Las vueltas que alcanzó a dar ya se cobraron: sin esto, el gasto de lo cortado no se veía en ninguna parte.
            if (consumo?.HayAlgo == true) await UsoDelModelo.ApuntarAsync(_db, exec.ExecutionId, consumo.ComoResultado());
        }
        catch (Exception ex) { _logger.LogWarning(ex, "[REQ-046] No se pudo marcar la ejecución {Id} como fallida.", exec.ExecutionId); }
    }

    /// <summary>
    /// ¿La falla es del SERVICIO de IA (caído, saturado, credencial del proveedor, tiempo
    /// agotado) y no del caso? Medido el 29-sep-2026: Azure Foundry devolvía
    /// "Status Code: ServiceUnavailable credential validation failed" para todos los Claude
    /// del recurso, con la clave válida. Al auditor se le dice que reintente, sin el error crudo.
    /// </summary>
    private static bool EsFallaDelServicioIa(Exception ex)
    {
        if (ex is TimeoutException or HttpRequestException or TaskCanceledException) return true;
        var m = (ex.Message + " " + ex.InnerException?.Message).ToLowerInvariant();
        return new[]
        {
            "serviceunavailable", "service unavailable", "503", "credential validation",
            "toomanyrequests", "too many requests", "429", "overloaded", "529",
            "badgateway", "bad gateway", "502", "gatewaytimeout", "gateway timeout", "504",
            "internalservererror", "internal server error"
        }.Any(m.Contains);
    }

    // GET /Studio/AuditoriaCasos/Exportar?caseCode=..&que=completo|resolucion|chat
    // Documento imprimible (→ PDF con el diálogo del navegador) con la resolución
    // y/o el chat del caso. Es el mismo patrón de las demás pantallas Informe.
    [HttpGet]
    public async Task<IActionResult> Exportar(Guid caseCode, string que = "completo")
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        var caso = await _db.ProcessCase.Include(c => c.Notes)
            .FirstOrDefaultAsync(c => c.CaseCode == caseCode);
        if (caso == null) { TempData["Error"] = "Caso no encontrado."; return RedirectToAction(nameof(Historial)); }

        que = que?.ToLowerInvariant() switch { "resolucion" => "resolucion", "chat" => "chat", _ => "completo" };
        var vm = new ExportarCasoVM
        {
            Que            = que,
            NumeroSobre    = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre"),
            Producto       = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "producto"),
            NumeroContrato = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroContrato"),
            Ficha          = LeerFicha(caso)
        };

        var nd = caso.Notes.Where(n => n.Title == NoteAuditoriaCasos).OrderByDescending(n => n.CreatedAt).FirstOrDefault();
        if (nd != null)
        {
            vm.GeneradoEn = nd.CreatedAt; vm.GeneradoPor = nd.CreatedBy;
            if (!string.IsNullOrWhiteSpace(nd.Detail) && nd.Detail.TrimStart().StartsWith('{'))
            {
                try { vm.Dictamen = JsonSerializer.Deserialize<AuditoriaCasoDto>(nd.Detail, JsonOpts); }
                catch (JsonException) { vm.RawText = nd.Detail; }
            }
            else vm.RawText = nd.Detail;
        }

        var nc = caso.Notes.FirstOrDefault(n => n.Title == NoteChatCaso);
        if (nc != null && !string.IsNullOrWhiteSpace(nc.Detail))
        {
            try { vm.Chat = JsonSerializer.Deserialize<List<TurnoChatGuardado>>(nc.Detail, JsonOpts) ?? new(); }
            catch (JsonException) { }
        }

        // Quién revisó lo que se exporta: un dictamen sin revisión sale como borrador de la IA.
        if (_calidad != null && nd != null)
        {
            var cal = await _calidad.DelCasoAsync(caseCode, nd.Detail, nd.CreatedAt, HttpContext.RequestAborted);
            vm.Revisiones = cal.DeLaVigente.OrderBy(r => r.FechaHora).ToList();
            vm.Resumen = cal.Resumen;
            vm.Version = cal.Vigente?.Numero;
        }

        return View(vm);
    }

    // ── Helpers ────────────────────────────────────────────────────────────
    // "NA-2977684-Costa-IND-4330699-23.jpg": región y contrato son los mismos en todo el sobre.
    private static readonly System.Text.RegularExpressions.Regex RxNombreSobre = new(
        @"^(NA-\d+)-[^-]+-([A-Z]{2,4})-\d+-(\d+)\.(\w+)$", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex RxNumeroDoc = new(
        @"-(\d+)\.\w+$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Principio y final del nombre: «NA-2977684-IND-…-23.jpg».</summary>
    internal static string NombreCortoDeSoporte(string nombre)
    {
        var m = RxNombreSobre.Match(nombre ?? string.Empty);
        if (m.Success) return $"{m.Groups[1].Value}-{m.Groups[2].Value}-…-{m.Groups[3].Value}.{m.Groups[4].Value}";
        return nombre.Length > 32 ? nombre[..16] + "…" + nombre[^13..] : nombre;
    }

    /// <summary>
    /// La lista de Soportes: cada documento con su nombre original, lo que trae cada hoja (leído del
    /// OCR que el caso ya tiene) y dónde lo cita el dictamen. En el orden del sobre (1, 2, 3…).
    /// </summary>
    private static List<SoporteVm> ArmarSoportes(AuditoriaCasoViewModel vm, IReadOnlyList<app_ocr_ai_models.Services.Documents.PaginaDoc> paginas)
    {
        var porDoc = paginas.GroupBy(p => p.DataFileId).ToDictionary(g => g.Key, g => g.OrderBy(p => p.Pagina).ToList());
        var citado = new Dictionary<int, List<string>>();
        foreach (var (lugar, citas) in vm.Citas)
        {
            string donde;
            if (lugar == "clinico") donde = "Análisis clínico";
            else if (lugar.StartsWith("fraude:") && int.TryParse(lugar[7..], out var i))
            {
                var h = vm.Dictamen?.AlertasFraude.ElementAtOrDefault(i)?.Hallazgo ?? string.Empty;
                donde = $"Alerta de fraude {i + 1}" + (h.Length > 0 ? ": " + (h.Length > 70 ? h[..70] + "…" : h) : "");
            }
            else continue;
            foreach (var c in citas)
            {
                if (!citado.TryGetValue(c.DataFileId, out var l)) citado[c.DataFileId] = l = new();
                if (!l.Contains(donde)) l.Add(donde);
            }
        }

        int? Numero(string n) { var m = RxNumeroDoc.Match(n ?? ""); return m.Success && int.TryParse(m.Groups[1].Value, out var x) ? x : null; }

        return vm.Documentos
            .OrderBy(f => Numero(f.OriginalName) ?? int.MaxValue).ThenBy(f => f.CreatedDate)
            .Select(f =>
            {
                var s = new SoporteVm
                {
                    Id = f.Id,
                    Nombre = f.OriginalName ?? string.Empty,
                    NombreCorto = NombreCortoDeSoporte(f.OriginalName ?? string.Empty),
                    Extension = System.IO.Path.GetExtension(f.OriginalName ?? string.Empty).TrimStart('.').ToLowerInvariant(),
                    CitadoEn = citado.TryGetValue(f.Id, out var d) ? d : new()
                };
                if (s.Extension == "xml")
                {
                    // El comprobante electrónico del SRI: una sola "hoja", la factura o la nota de crédito.
                    var norm = app_ocr_ai_models.Services.Documents.CitasDocumentoService.Norm(f.Text);
                    s.Hojas.Add(new HojaSoporteVm
                    {
                        Numero = 1, Tipo = app_ocr_ai_models.Services.Documents.CitasDocumentoService.TipoDeXml(norm),
                        NumeroFactura = app_ocr_ai_models.Services.Documents.CitasDocumentoService.NumeroFacturaDe(" " + norm + " ")
                    });
                }
                else if (porDoc.TryGetValue(f.Id, out var hojas))
                {
                    foreach (var p in hojas)
                    {
                        var tipo = app_ocr_ai_models.Services.Documents.CitasDocumentoService.TipoDeHoja(p.Norm);
                        s.Hojas.Add(new HojaSoporteVm
                        {
                            Numero = p.Pagina, Tipo = tipo,
                            NumeroFactura = tipo.Familia == "factura"
                                ? app_ocr_ai_models.Services.Documents.CitasDocumentoService.NumeroFacturaDe(p.Norm) : null
                        });
                    }
                }
                if (s.Hojas.Count == 0)
                    s.Hojas.Add(new HojaSoporteVm { Numero = 1, Tipo = app_ocr_ai_models.Services.Documents.CitasDocumentoService.SinTexto });
                return s;
            })
            .ToList();
    }

    private AuditoriaCasoViewModel BuildCasoVm(ProcessCase caso)
    {
        var vm = new AuditoriaCasoViewModel
        {
            CaseCode   = caso.CaseCode,
            Documentos = caso.DataFile.OrderBy(f => f.CreatedDate).ToList()
        };

        // Datos del sobre desde el contexto
        vm.NumeroSobre    = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre");
        vm.NombreTitular  = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "nombreTitular");
        vm.Producto       = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "producto");
        vm.NumeroContrato = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroContrato");

        var nota = caso.Notes
            .Where(n => n.Title == NoteAuditoriaCasos)
            .OrderByDescending(n => n.CreatedAt)
            .FirstOrDefault();

        if (nota != null && !string.IsNullOrWhiteSpace(nota.Detail))
        {
            vm.Generada    = true;
            vm.GeneradoEn  = nota.CreatedAt;
            vm.GeneradoPor = nota.CreatedBy;
            if (nota.Detail.TrimStart().StartsWith('{'))
            {
                try { vm.Dictamen = JsonSerializer.Deserialize<AuditoriaCasoDto>(nota.Detail, JsonOpts); }
                catch (JsonException ex) { _logger.LogWarning(ex, "Dictamen JSON inválido {CaseCode}.", caso.CaseCode); }
            }
            if (vm.Dictamen == null)
            {
                vm.RawText = nota.Detail;
                vm.Error   = "El motor no devolvió un dictamen estructurado; se muestra el texto para revisión humana.";
            }
        }
        return vm;
    }

    /// <summary>
    /// Resuelve la ficha del afiliado desde la BASE (contrato→plan→anexo, deducible,
    /// preexistencias) y la deja atada al caso como Note 'FichaAfiliado'. Si el plan
    /// resuelto tiene anexo cargado, fija su codigoPlan en el contexto para que el
    /// anexo case automáticamente y el auditor no tenga que resolver el plan.
    /// </summary>
    // POST /Studio/AuditoriaCasos/VerificarPrestadores?caseCode=&forzar= — los prestadores que facturaron en el caso,
    // verificados contra el SRI, nuestra base, ARCSA y ACESS. Lo guardado se usa si no venció; con forzar=true se
    // vuelve a consultar en línea. La pantalla lo pide en segundo plano: el caso ya abrió. 503 = ninguna fuente
    // respondió y no hay nada guardado (la pantalla ofrece «Reintentar»).
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> VerificarPrestadores(Guid caseCode, bool forzar = false)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return StatusCode(403); }
        if (_prestadores == null) return StatusCode(503);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(80));
        List<app_ocr_ai_models.Services.Prestadores.PrestadorVerificado> lista;
        try { lista = await _prestadores.VerificarCasoAsync(caseCode, forzar, cts.Token); }
        catch (Exception ex) when (ex is not OperationCanceledException || !HttpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "No se pudo verificar a los prestadores de {CaseCode}.", caseCode);
            return StatusCode(503);
        }
        if (lista.Count > 0 && lista.All(p => p.Tono == "sin")) return StatusCode(503);
        // El RUC y cada factura llevan a su hoja del sobre, con el dato marcado. Si las hojas no se leen, va sin enlaces.
        if (lista.Count > 0)
        {
            try { app_ocr_ai_models.Services.Prestadores.UbicarEnSoportes.Ubicar(lista, await _citas.PaginasDelCasoAsync(caseCode, cts.Token)); }
            catch (Exception ex) when (ex is not OperationCanceledException || !HttpContext.RequestAborted.IsCancellationRequested)
            { _logger.LogWarning(ex, "No se pudo ubicar en los documentos a los prestadores de {CaseCode}.", caseCode); }
        }
        ViewData["docBase"] = Url.Action("DownloadCaseDocument", "Nexus", new { area = "", caseCode });
        return PartialView("_PrestadoresActualizado", lista);
    }

    /// <summary>Los prestadores verificados para el modelo (dictamen y copiloto): lo guardado, y en línea solo lo que falta. Null si no se pudo.</summary>
    private async Task<string?> TextoPrestadoresAsync(Guid caseCode, CancellationToken ct)
    {
        if (_prestadores == null) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(45));
        try { return app_ocr_ai_models.Services.Prestadores.ReglasPrestador.TextoParaModelo(await _prestadores.VerificarCasoAsync(caseCode, false, cts.Token)); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        { _logger.LogWarning(ex, "Prestadores no verificados para el modelo en {CaseCode}.", caseCode); return null; }
    }

    // POST /Studio/AuditoriaCasos/ActualizarFicha — rearma EN SEGUNDO PLANO una ficha de antes de la v4 (sin el
    // detalle de las preexistencias) y devuelve el chip y el detalle nuevos. El caso ya abrió con la ficha que tenía;
    // si Armonix no contesta (la VPN), el chip se queda como estaba y no se traba nada.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ActualizarFicha(Guid caseCode, bool forzar = false)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return StatusCode(403); }
        var caso = await _db.ProcessCase.Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode);
        if (caso == null) return NotFound();
        var f = LeerFicha(caso);
        if (f == null || f.PacienteNumero == null) return NoContent();
        // Respuestas: 200 = chip y detalle nuevos · 503 = Armonix no respondió (la pantalla ofrece «Reintentar») ·
        // 409 = la ficha ya no es del mismo paciente o contrato (recargar el caso) · 204 = nada que mostrar.
        // forzar: el auditor pidió volver a consultar (botón junto al chip), aunque la ficha ya tenga su detalle.
        if (forzar || f.FichaVersion < 6 || f.Preexistencias == null)
        {
            var estado = await RefrescarPreexistenciasAsync(caso, f, HttpContext.RequestAborted);
            if (estado != 200) return StatusCode(estado);
        }
        // Lo mismo que pide la pantalla para pintar el chip: paciente identificado y beneficiario.
        if (f is not { FichaVersion: >= 4 } || f.PacientePorIdentificar || f.PacienteEsBeneficiario == false) return NoContent();
        return PartialView("_PreexistenciasActualizada", f);
    }

    /// <summary>
    /// Vuelve a leer las preexistencias del paciente en Armonix y las guarda en la ficha. SOLO eso: paciente, plan y anexo
    /// (que el auditor pudo elegir a mano) no se tocan. Rearmarla entera perdía el paciente si el sobre no aparecía (un caso
    /// archivado «NA-…-archivado», o la VPN que no contesta) y pisaba el anexo elegido.
    /// 200 = listo · 503 = Armonix no respondió (se ofrece reintentar) · 409 = ya no es el mismo paciente o contrato.
    /// </summary>
    private async Task<int> RefrescarPreexistenciasAsync(ProcessCase caso, FichaAfiliado f, CancellationToken ct)
    {
        FichaAfiliado? nueva;
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cts.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                nueva = await _ficha.ResolverAsync(OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre"),
                    f.NumeroContrato, f.Producto, f.Region, f.PacienteNumero, cts.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "No se pudo armar el detalle de preexistencias de {CaseCode}.", caso.CaseCode);
                return 503;
            }
        }
        // Sin detalle = Armonix falló a medias (la ficha se arma tolerando errores): se ofrece reintentar.
        if (nueva?.Preexistencias == null) return 503;
        // Tiene que ser el MISMO paciente del mismo contrato; si no, se deja la ficha como está.
        if (nueva.PacienteNumero != f.PacienteNumero
            || !string.Equals(nueva.NumeroContrato, f.NumeroContrato, StringComparison.OrdinalIgnoreCase))
            return 409;
        f.Preexistencias = nueva.Preexistencias;
        f.PacientePreexistencias = nueva.PacientePreexistencias;   // sin las anuladas
        f.FichaVersion = 6;
        var nota = caso.Notes.First(n => n.Title == NoteFichaAfiliado);
        nota.Detail = JsonSerializer.Serialize(f);
        // Lo leído de Armonix se muestra aunque no se pueda guardar; la próxima apertura lo vuelve a intentar.
        try { await _db.SaveChangesAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { _logger.LogWarning(ex, "Se leyeron las preexistencias de {CaseCode} pero no se pudo guardar la ficha.", caso.CaseCode); }
        return 200;
    }

    private async Task ResolverYGuardarFichaAsync(ProcessCase caso, CancellationToken ct)
    {
        var numeroSobre    = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroSobre");
        var numeroContrato = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "numeroContrato");
        // ContratoNumero se reusa entre productos/regiones: producto + región son parte de la llave.
        var producto       = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "producto");
        var codigoRegion   = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "codigoRegion");
        // Paciente elegido por el auditor (si el sobre no lo identifica): persiste en el contexto.
        int? pacienteElegido = int.TryParse(OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "pacienteNumero"), out var pn) ? pn : null;
        var ficha = await _ficha.ResolverAsync(numeroSobre, numeroContrato, producto, codigoRegion, pacienteElegido, ct);
        if (ficha == null) return;

        // Recargar las notas del caso (pudo crearse en un contexto anterior)
        await _db.Entry(caso).Collection(c => c.Notes).LoadAsync(ct);

        var previa = caso.Notes.FirstOrDefault(n => n.Title == NoteFichaAfiliado);
        var json = JsonSerializer.Serialize(ficha);
        if (previa != null) previa.Detail = json;
        else _db.Note.Add(new Note
        {
            CaseCode  = caso.CaseCode,
            Title     = NoteFichaAfiliado,
            Detail    = json,
            CreatedAt = DateTime.UtcNow,
            CreatedBy = $"ficha-afiliado|{User?.Identity?.Name}"
        });
        await _db.SaveChangesAsync(ct);

        // El anexo casa por el plan resuelto (nombre comercial), no por elección manual
        if (!string.IsNullOrWhiteSpace(ficha.AnexoCodigoPlan))
            await GuardarPlanEnContextoAsync(caso, ficha.AnexoCodigoPlan!);
    }

    /// <summary>
    /// La ficha se (re)resuelve si falta, si es de un esquema viejo (sin paciente) o si
    /// se resolvió sobre el CONTRATO EQUIVOCADO: ContratoNumero se reusa entre
    /// productos/regiones, y una ficha guardada cuyo producto/región no coincide con
    /// el del sobre vino de otra fila de Cl04Contratos (otro plan, otro titular).
    /// </summary>
    private bool FichaNecesitaResolver(ProcessCase caso)
    {
        var f = LeerFicha(caso);
        // Esquema viejo (v1 asumía el titular como paciente): se re-resuelve siempre.
        // v3: carencia amb/hosp separada + Cl23. La v4 (preexistencias con tipo y carencia) NO se espera aquí:
        // se rearma en segundo plano (ActualizarFicha). Esperarla al abrir costaba ~9 consultas a Armonix por la
        // VPN (≈1 s cada una desde Azure, medido 6-oct-2026) antes de pintar el caso.
        if (f == null || f.FichaVersion < 3) return true;
        // Paciente por identificar: se reintenta (el sobre puede aparecer en Consultas).
        if (f.PacienteNumero == null) return true;
        // El auditor eligió un paciente distinto del que tiene la ficha guardada.
        var hayEleccion = int.TryParse(OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "pacienteNumero"), out var pacCtx);
        if (hayEleccion && f.PacienteNumero != pacCtx) return true;
        // La ficha guardada nació de una elección del auditor que ya se retiró: volver al sobre.
        if (!hayEleccion && f.PacienteOrigen == "auditor") return true;
        // Plan resuelto pero sin anexo vinculado (y sin elección manual): se reintenta,
        // la biblioteca pudo crecer o el emparejamiento pudo corregirse.
        if (f.AnexoId == null && f.AnexoManual != true) return true;

        static bool Distinto(string? guardado, string? contexto) =>
            !string.IsNullOrWhiteSpace(guardado) && !string.IsNullOrWhiteSpace(contexto) &&
            !string.Equals(guardado.Trim(), contexto.Trim(), StringComparison.OrdinalIgnoreCase);

        var producto = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "producto");
        var region   = OcrPromptHelper.ExtractStringFromCaseContext(caso.Notes, "codigoRegion");
        return Distinto(f.Producto, producto) || Distinto(f.Region, region);
    }

    /// <summary>Lee la ficha del afiliado atada al caso (Note 'FichaAfiliado').</summary>
    private FichaAfiliado? LeerFicha(ProcessCase caso)
    {
        var nota = caso.Notes.FirstOrDefault(n => n.Title == NoteFichaAfiliado);
        if (nota == null || string.IsNullOrWhiteSpace(nota.Detail)) return null;
        try { return JsonSerializer.Deserialize<FichaAfiliado>(nota.Detail, JsonOpts); }
        catch (JsonException) { return null; }
    }

    /// <summary>Escribe el codigoPlan elegido por el auditor en la Note ContextoSobre.</summary>
    private Task GuardarPlanEnContextoAsync(ProcessCase caso, string codigoPlan) =>
        GuardarEnContextoAsync(caso, "codigoPlan", codigoPlan);

    /// <summary>Escribe una clave (codigoPlan, pacienteNumero…) en la Note ContextoSobre del caso.</summary>
    private async Task GuardarEnContextoAsync(ProcessCase caso, string clave, string valor)
    {
        var nota = caso.Notes.FirstOrDefault(n => n.Title == OcrPromptHelper.ContextoSobreNoteTitle);
        if (nota == null) return;
        try
        {
            var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(
                string.IsNullOrWhiteSpace(nota.Detail) ? "{}" : nota.Detail!, JsonOpts) ?? new();
            dict[clave] = valor;
            nota.Detail = JsonSerializer.Serialize(dict);
            await _db.SaveChangesAsync();
        }
        catch (JsonException) { /* contexto malformado: no bloquear el análisis */ }
    }

    private static string? ExtractJson(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return null;
        var start = texto.IndexOf('{');
        if (start < 0) return null;
        int depth = 0; bool inStr = false; char prev = '\0';
        for (var i = start; i < texto.Length; i++)
        {
            var c = texto[i];
            if (inStr) { if (c == '"' && prev != '\\') inStr = false; }
            else
            {
                if (c == '"') inStr = true;
                else if (c == '{') depth++;
                else if (c == '}') { depth--; if (depth == 0) return texto.Substring(start, i - start + 1); }
            }
            prev = c;
        }
        return null;
    }
}
