using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using app_ocr_ai_models.Areas.Studio.Models;
using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.Ai;
using app_ocr_ai_models.Services.Portal;
using app_tramites.Services.NexusProcess;
using app_tramites.Models.ModelAi;
using System.Text;
using app_tramites.Services.Ai;
using app_tramites.Services.Ai.Tools;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using ModeloVista = app_tramites.Models.ViewModel;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// REQ-020 — El portal del afiliado: el otro rol del Studio.
//
// La misma maquinaria del auditor, vista desde el lado de quien paga. El
// afiliado entra con su cédula, elige uno de sus contratos, adjunta lo que
// tiene, y el sistema le dice qué se cubre, en qué porcentaje, qué no y por
// qué — con el término del contrato explicado, no escondido.
//
// Tres decisiones de fondo:
//
//  1. Los contratos NO se le preguntan al modelo. Se consultan por API
//     (PortalClienteService) y se guarda la foto de lo que devolvió, para que
//     mañana se sepa con qué datos se decidió.
//
//  2. El caso que abre el afiliado es un caso normal del Studio. Así el auditor
//     lo ve en su bandeja sin ninguna integración extra, y la tipificación, el
//     expediente y la auditoría funcionan igual.
//
//  3. La explicación al cliente se genera aparte y se guarda. No se rehace en
//     cada recarga: cuesta dinero y, sobre todo, debe ser estable — que el
//     mismo expediente diga hoy una cosa y mañana otra destruye la confianza.
// =============================================================================

[Area("Studio")]
[Authorize]
public sealed class ClienteController : Controller
{
    /// <summary>El proceso bajo el que se abren los casos del portal.</summary>
    private const string ProcesoPortal = "PORTAL_CLIENTE";
    /// <summary>El agente que traduce el expediente al idioma del afiliado.</summary>
    private const string AgentePortal  = "AGENTE_PORTAL_CLIENTE";

    private readonly OCRDbContext _db;
    private readonly PortalClienteService _portal;
    private readonly INexusService _nexus;
    private readonly AiCompletionServiceFactory _factory;
    private readonly IToolExecutor? _toolExecutor;
    private readonly ILogger<ClienteController> _log;
    private readonly Services.IBuscadorFacturaRepetida _repetidas;
    private readonly Services.IEvaluadorDeCobertura? _cobertura;
    private readonly PreparadorPortal _preparador;
    private readonly ProgresoPortal _progresoPortal;
    private readonly ResolucionPortalService _resolucion;
    private readonly IServiceScopeFactory _scopes;
    private readonly ConsultasDirectasPortal _directas;
    private readonly Microsoft.Extensions.Caching.Memory.IMemoryCache _cache;

    public ClienteController(
        OCRDbContext db,
        PortalClienteService portal,
        INexusService nexus,
        AiCompletionServiceFactory factory,
        ILogger<ClienteController> log,
        Services.IBuscadorFacturaRepetida repetidas,
        PreparadorPortal preparador,
        ProgresoPortal progresoPortal,
        ResolucionPortalService resolucion,
        IServiceScopeFactory scopes,
        ConsultasDirectasPortal directas,
        Microsoft.Extensions.Caching.Memory.IMemoryCache cache,
        Services.IEvaluadorDeCobertura? cobertura = null,
        IToolExecutor? toolExecutor = null)
    {
        _preparador     = preparador;
        _progresoPortal = progresoPortal;
        _resolucion     = resolucion;
        _scopes         = scopes;
        _directas       = directas;
        _cache          = cache;
        _repetidas    = repetidas;
        _cobertura    = cobertura;
        _db           = db;
        _portal       = portal;
        _nexus        = nexus;
        _factory      = factory;
        _toolExecutor = toolExecutor;
        _log          = log;
    }

    // ─────────────────────────────────────────────────────────────────────
    // GET /Studio/Cliente — la puerta: la cédula
    // ─────────────────────────────────────────────────────────────────────
    [HttpGet]
    public IActionResult Index() => View(new ClienteIdentificacionVm());

    // ─────────────────────────────────────────────────────────────────────
    // POST /Studio/Cliente/Contratos — cédula → sus contratos
    // ─────────────────────────────────────────────────────────────────────
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Contratos(ClienteIdentificacionVm vm)
    {
        if (string.IsNullOrWhiteSpace(vm.Cedula))
        {
            vm.Error = "Escriba su número de cédula.";
            return View(nameof(Index), vm);
        }

        // La cédula se valida aquí, antes de abrir nada. La API la rechaza por el
        // dígito verificador, y ese rechazo le llegaba al afiliado como «vuelva a
        // intentarlo en unos minutos»: reintentaba sin fin un número mal escrito.
        var ced = PortalClienteService.NormalizarCedula(vm.Cedula);
        if (!CedulaValida(ced))
        {
            vm.Error = "Revise el número: la cédula no es válida.";
            return View(nameof(Index), vm);
        }

        // El caso se abre ANTES de consultar para que la llamada quede colgada
        // de él y el afiliado pueda ver qué se consultó, igual que el auditor.
        var caso = await AbrirCasoAsync();

        var res = await _portal.BuscarContratosAsync(ced, caso.CaseCode);
        if (!res.EsOk)
        {
            // El caso queda huérfano; se cierra para no ensuciar la bandeja del
            // auditor con intentos que nunca llegaron a nada.
            await DescartarCasoAsync(caso.CaseCode);
            vm.Error = await MensajeDeLaBusquedaAsync(caso.CaseCode, res.Mensaje);
            return View(nameof(Index), vm);
        }

        // Post/Redirect/Get: recargar la pantalla de planes ya no abre otro caso.
        return RedirectToAction(nameof(Planes), new { caseCode = caso.CaseCode });
    }

    // ─────────────────────────────────────────────────────────────────────
    // GET /Studio/Cliente/Planes — sus contratos, tal como los devolvió la API
    // ─────────────────────────────────────────────────────────────────────
    [HttpGet]
    public async Task<IActionResult> Planes(Guid caseCode)
    {
        if (!await EsDelPortalAsync(caseCode, exigirContexto: false)) return RedirectToAction(nameof(Index));

        // Con documentos subidos el plan ya está elegido: se vuelve a la solicitud.
        if (await _db.DataFile.AnyAsync(d => d.CaseCode == caseCode))
            return RedirectToAction(nameof(Solicitud), new { caseCode });

        var (cedula, contratos) = await ContratosDelCasoAsync(caseCode);
        if (cedula == null || contratos.Count == 0) return RedirectToAction(nameof(Index));

        return View(nameof(Contratos), new ClienteContratosVm
        {
            Cedula    = cedula,
            CaseCode  = caseCode,
            Contratos = contratos
        });
    }

    // ─────────────────────────────────────────────────────────────────────
    // POST /Studio/Cliente/Elegir — se queda con un contrato y abre la solicitud
    // ─────────────────────────────────────────────────────────────────────
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Elegir(Guid caseCode, string numeroContrato, string? region, string? producto)
    {
        if (caseCode == Guid.Empty || string.IsNullOrWhiteSpace(numeroContrato))
            return RedirectToAction(nameof(Index));
        if (!await EsDelPortalAsync(caseCode, exigirContexto: false)) return RedirectToAction(nameof(Index));
        if (await _db.DataFile.AnyAsync(d => d.CaseCode == caseCode))
            return RedirectToAction(nameof(Solicitud), new { caseCode });

        // Un caso con solicitud que NO es del portal (el chat abre los suyos bajo el
        // mismo proceso) no se reconvierte desde aquí.
        if (await _db.SolicitudCliente.AnyAsync(x => x.CaseCode == caseCode) && !await EsDelPortalAsync(caseCode))
            return BadRequest();

        // El contrato y la cédula salen de lo que la API respondió para ESTE caso, no
        // del formulario. Antes viajaban en campos ocultos: con un POST armado a mano
        // se podía hacer pasar cualquier contrato por el de la persona, y las tools
        // consultaban después con esa identidad.
        var (cedula, contratos) = await ContratosDelCasoAsync(caseCode);
        var c = contratos.FirstOrDefault(x =>
            string.Equals(x.Numero, numeroContrato, StringComparison.Ordinal)
            && (string.IsNullOrWhiteSpace(region)   || string.Equals(x.Region, region, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(producto) || string.Equals(x.Producto, producto, StringComparison.OrdinalIgnoreCase)));
        if (cedula == null || c == null) return BadRequest();
        var contratoJson = c.Crudo;

        // Quien entra con la cédula de un DEPENDIENTE se ve solo a sí mismo, que es la
        // misma regla que aplica el guardián de las tools. Antes se le sumaba el
        // titular, se le elegía al titular por defecto y se le rotulaba «Es para mí».
        var beneficiarios = c.Beneficiarios;
        var esTitular = string.Equals(PortalClienteService.NormalizarCedula(c.TitularDocumento), cedula, StringComparison.Ordinal);
        var yo = beneficiarios.FirstOrDefault(b =>
            string.Equals(PortalClienteService.NormalizarCedula(b.Documento), cedula, StringComparison.Ordinal));
        if (!esTitular && yo != null) beneficiarios = new List<BeneficiarioAfiliado> { yo };

        var sol = await _db.SolicitudCliente.FirstOrDefaultAsync(x => x.CaseCode == caseCode);
        if (sol == null)
        {
            sol = new SolicitudCliente { CaseCode = caseCode, CreatedDate = DateTime.UtcNow };
            _db.SolicitudCliente.Add(sol);
        }

        sol.Cedula         = cedula;
        sol.NumeroContrato = c.Numero;
        sol.CodigoProducto = c.Producto;
        sol.CodigoRegion   = c.Region;
        sol.CodigoPlan     = c.CodigoPlan;
        sol.NombrePlan     = c.NombreComercial ?? c.NombrePlan;
        sol.NombreTitular  = c.TitularNombre;
        sol.NumeroPersona  = esTitular || yo == null ? c.TitularNumero : yo.NumeroPersona;
        sol.ContratoJson   = contratoJson;
        // La lista completa se guarda para poder repintar el selector sin
        // volver a llamar a la API.
        sol.BeneficiariosJson = beneficiarios.Count > 0
            ? JsonSerializer.Serialize(beneficiarios)
            : null;
        sol.Estado         = "ADJUNTANDO";
        sol.ModifiedDate   = DateTime.UtcNow;

        // El contexto del sobre es lo que consumen la tipificación y la
        // resolución; sin él, el caso del portal no sabría de quién es.
        var ctx = await _db.Note.FirstOrDefaultAsync(
            n => n.CaseCode == caseCode && n.Title == OcrPromptHelper.ContextoSobreNoteTitle);
        var detalle = JsonSerializer.Serialize(new
        {
            origen                = "Portal del afiliado",
            numeroSobre           = (string?)null,
            numeroContrato        = c.Numero,
            codigoProducto        = c.Producto,
            codigoRegion          = c.Region,
            numeroPersonaPaciente = sol.NumeroPersona,
            nombreTitular         = c.TitularNombre,
            cedula                = sol.Cedula
        });

        if (ctx == null)
        {
            _db.Note.Add(new Note
            {
                CaseCode  = caseCode,
                Title     = OcrPromptHelper.ContextoSobreNoteTitle,
                Detail    = detalle,
                CreatedAt = DateTime.UtcNow,
                CreatedBy = User?.Identity?.Name ?? "portal"
            });
        }
        else
        {
            ctx.Detail = detalle;
        }

        await _db.SaveChangesAsync();

        // El contrato de Armonix se baja y se lee YA, mientras el afiliado elige a
        // quién va dirigido y busca sus papeles: es lo más lento de la resolución.
        _preparador.PrecalentarContrato(caseCode);

        // Con un solo beneficiario no se le hace elegir: se asigna y sigue.
        var soloUno = beneficiarios.Count == 1 ? beneficiarios[0] : null;
        if (soloUno != null)
        {
            await FijarBeneficiarioAsync(caseCode, soloUno);
            return RedirectToAction(nameof(Solicitud), new { caseCode });
        }

        return RedirectToAction(nameof(Beneficiario), new { caseCode });
    }

    // ─────────────────────────────────────────────────────────────────────
    // GET /Studio/Cliente/Beneficiario — ¿para quién es este reembolso?
    //
    // Este paso no es un formalismo. El deducible consumido, la carencia y las
    // preexistencias son de la PERSONA, no del contrato: elegir mal liquida el
    // gasto de un hijo contra el deducible del padre y se salta la carencia de
    // quien de verdad se atendió.
    // ─────────────────────────────────────────────────────────────────────
    [HttpGet]
    public async Task<IActionResult> Beneficiario(Guid caseCode)
    {
        if (!await EsDelPortalAsync(caseCode)) return RedirectToAction(nameof(Index));
        var sol = await _db.SolicitudCliente.AsNoTracking()
            .FirstOrDefaultAsync(x => x.CaseCode == caseCode);
        if (sol == null) return RedirectToAction(nameof(Index));

        var contrato = LeerContrato(sol.ContratoJson);
        var lista    = LeerBeneficiariosGuardados(sol.BeneficiariosJson)
                       ?? contrato?.Beneficiarios
                       ?? new List<BeneficiarioAfiliado>();

        if (lista.Count == 0)
        {
            // Sin lista no se puede elegir; se sigue con el titular y se avisa.
            TempData["Aviso"] = "No pudimos traer la lista de beneficiarios de su contrato. "
                              + "Seguimos con el titular; si el gasto es de otra persona, indíquelo al confirmar.";
            return RedirectToAction(nameof(Solicitud), new { caseCode });
        }

        return View(new ClienteBeneficiarioVm
        {
            CaseCode       = caseCode,
            NumeroContrato = sol.NumeroContrato,
            NombrePlan     = sol.NombrePlan,
            Elegido        = sol.NumeroPersona,
            Beneficiarios  = lista
        });
    }

    // ─────────────────────────────────────────────────────────────────────
    // POST /Studio/Cliente/ElegirBeneficiario
    // ─────────────────────────────────────────────────────────────────────
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ElegirBeneficiario(Guid caseCode, int numeroPersona)
    {
        if (!await EsDelPortalAsync(caseCode)) return RedirectToAction(nameof(Index));
        var sol = await _db.SolicitudCliente.AsNoTracking()
            .FirstOrDefaultAsync(x => x.CaseCode == caseCode);
        if (sol == null) return RedirectToAction(nameof(Index));

        var lista = LeerBeneficiariosGuardados(sol.BeneficiariosJson)
                    ?? LeerContrato(sol.ContratoJson)?.Beneficiarios
                    ?? new List<BeneficiarioAfiliado>();

        var elegido = lista.FirstOrDefault(b => b.NumeroPersona == numeroPersona);
        if (elegido == null)
        {
            TempData["Error"] = "Elija a quién va dirigido el reembolso.";
            return RedirectToAction(nameof(Beneficiario), new { caseCode });
        }

        await FijarBeneficiarioAsync(caseCode, elegido);
        return RedirectToAction(nameof(Solicitud), new { caseCode });
    }

    /// <summary>
    /// Fija el beneficiario en la solicitud Y en el contexto del sobre. Lo
    /// segundo es lo que hace que valga "para todo": la tipificación, la
    /// auditoría y la resolución leen ese contexto, así que a partir de aquí
    /// todo el pipeline trabaja contra la persona correcta.
    /// </summary>
    private async Task FijarBeneficiarioAsync(Guid caseCode, BeneficiarioAfiliado b)
    {
        var sol = await _db.SolicitudCliente.FirstOrDefaultAsync(x => x.CaseCode == caseCode);
        if (sol == null) return;

        // Si de verdad cambia la persona, lo calculado deja de valer: el deducible, la
        // carencia y las preexistencias eran de la otra. Se quita igual que al borrar
        // un documento, y la solicitud vuelve a pedir que se calcule.
        if (sol.NumeroPersona != null && sol.NumeroPersona != b.NumeroPersona)
        {
            var calculadas = await _db.Note
                .Where(n => n.CaseCode == caseCode
                            && (n.Title == "ResolucionReembolso"
                                || n.Title == "AuditoriaMedicina"
                                || n.Title == "ExpedienteDocumental"))
                .ToListAsync();
            if (calculadas.Count > 0) _db.Note.RemoveRange(calculadas);
            sol.ExplicacionJson  = null;
            sol.DatosConfirmados = false;
            sol.Estado           = "ADJUNTANDO";
        }

        // La lista completa viaja al contexto para que el clasificador pueda
        // decir a QUIÉN corresponde cada factura, no sólo si es del elegido.
        var todas = LeerBeneficiariosGuardados(sol.BeneficiariosJson)
                    ?? LeerContrato(sol.ContratoJson)?.Beneficiarios
                    ?? new List<BeneficiarioAfiliado> { b };

        sol.NumeroPersona        = b.NumeroPersona;
        sol.NombreBeneficiario   = b.NombreCompleto;
        sol.CedulaBeneficiario   = b.Documento;
        sol.RelacionBeneficiario = b.Relacion;
        sol.EdadBeneficiario     = b.Edad;
        sol.GeneroBeneficiario   = b.Genero;
        sol.DeducibleCubierto    = b.DeducibleCubierto;
        sol.EnCarencia           = b.EnCarencia;
        sol.DiasFinCarencia      = b.DiasFinCarencia;
        sol.TienePreexistencias  = b.Preexistencias > 0;
        sol.ModifiedDate         = DateTime.UtcNow;

        // El contexto del sobre: la cédula de acceso NO se toca (es la identidad
        // que autoriza y con la que trabaja el guardián anti-IDOR); lo que cambia
        // es de quién es el gasto.
        var ctx = await _db.Note.FirstOrDefaultAsync(
            n => n.CaseCode == caseCode && n.Title == OcrPromptHelper.ContextoSobreNoteTitle);

        var detalle = JsonSerializer.Serialize(new
        {
            origen                = "Portal del afiliado",
            numeroSobre           = (string?)null,
            numeroContrato        = sol.NumeroContrato,
            codigoProducto        = sol.CodigoProducto,
            codigoRegion          = sol.CodigoRegion,
            numeroPersonaPaciente = b.NumeroPersona,
            nombreTitular         = sol.NombreTitular,
            cedula                = sol.Cedula,

            // De quién es el gasto y en qué condiciones está esa persona.
            beneficiario = new
            {
                numeroPersona     = b.NumeroPersona,
                nombre            = b.NombreCompleto,
                cedula            = b.Documento,
                relacion          = b.Relacion,
                edad              = b.Edad,
                genero            = b.Genero,
                deducibleCubierto = b.DeducibleCubierto,
                // Son DOS carencias, no una: se puede estar fuera de la
                // ambulatoria y dentro de la hospitalaria a la vez. La
                // hospitalaria se leia del contrato y NO se le mandaba al
                // agente, asi que no podia aplicarla aunque quisiera.
                enCarenciaAmbulatoria  = b.EnCarencia,
                enCarenciaHospitalaria = b.EnCarenciaHosp,
                diasFinCarencia        = b.DiasFinCarencia,
                preexistencias    = b.Preexistencias
            },

            // TODAS las personas del contrato. Es el otro lado de la
            // comparación: sin esta lista, una factura de un hijo legítimo y
            // una de un tercero ajeno son indistinguibles para el clasificador.
            personasDelContrato = todas.Select(x => new
            {
                numeroPersona = x.NumeroPersona,
                nombre        = x.NombreCompleto,
                cedula        = x.Documento,
                relacion      = x.Relacion,
                edad          = x.Edad,
                genero        = x.Genero
            }).ToList()
        });

        if (ctx == null)
        {
            _db.Note.Add(new Note
            {
                CaseCode  = caseCode,
                Title     = OcrPromptHelper.ContextoSobreNoteTitle,
                Detail    = detalle,
                CreatedAt = DateTime.UtcNow,
                CreatedBy = User?.Identity?.Name ?? "portal"
            });
        }
        else
        {
            ctx.Detail = detalle;
        }

        await _db.SaveChangesAsync();
    }

    /// <summary>Los beneficiarios que se guardaron al elegir el contrato.</summary>
    private static List<BeneficiarioAfiliado>? LeerBeneficiariosGuardados(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<List<BeneficiarioAfiliado>>(json);
        }
        catch (JsonException) { return null; }
    }

    // ─────────────────────────────────────────────────────────────────────
    // GET /Studio/Cliente/Solicitud/{caseCode} — adjuntar y ver el estado
    // ─────────────────────────────────────────────────────────────────────
    [HttpGet]
    public async Task<IActionResult> Solicitud(Guid caseCode)
    {
        if (!await EsDelPortalAsync(caseCode)) return RedirectToAction(nameof(Index));
        var vm = await ArmarSolicitudAsync(caseCode);
        if (vm == null) return RedirectToAction(nameof(Index));
        return View(vm);
    }

    // ─────────────────────────────────────────────────────────────────────
    // POST /Studio/Cliente/Adjuntar — el afiliado sube sus documentos
    // ─────────────────────────────────────────────────────────────────────
    [HttpPost]
    [ValidateAntiForgeryToken]
    // El tope REAL es el de IIS (30.000.000 bytes por petición): el atributo decía
    // 80 MB y una tanda grande moría en una página de error de IIS, no aquí. La
    // pantalla avisa antes de enviar.
    [RequestSizeLimit(30_000_000)]
    public async Task<IActionResult> Adjuntar(Guid caseCode, List<IFormFile> archivos, decimal? valorPresentado)
    {
        if (!await EsDelPortalAsync(caseCode)) return RedirectToAction(nameof(Index));
        var sol = await _db.SolicitudCliente.FirstOrDefaultAsync(x => x.CaseCode == caseCode);
        if (sol == null) return RedirectToAction(nameof(Index));

        if (valorPresentado is > 0)
        {
            sol.ValorPresentado = valorPresentado;
            sol.ModifiedDate    = DateTime.UtcNow;
        }

        if (archivos == null || archivos.Count == 0)
        {
            TempData["Error"] = "Elija al menos un archivo para adjuntar.";
            await _db.SaveChangesAsync();
            return RedirectToAction(nameof(Solicitud), new { caseCode });
        }

        // Lo que de verdad sube la gente, no lo que nos gustaría que subiera:
        //   .heic  el formato POR DEFECTO de la cámara del iPhone. Sin él, todo
        //          afiliado con iPhone queda fuera en la puerta.
        //   .xml   la factura electrónica. Medido: 50 ficheros, 49 legibles.
        //          Trae RUC, número, clave de acceso y el desglose fiscal ya
        //          estructurado — es mejor fuente que cualquier foto.
        // .webp NO: no está entre los formatos que lee Document Intelligence y no
        // se ha probado nunca; aceptarlo era recibir un archivo que no se iba a leer.
        var permitidas = new[]
        {
            ".pdf", ".jpg", ".jpeg", ".png", ".tif", ".tiff",
            ".heic", ".heif",
            ".xml"
        };
        var paraSubir  = new List<ModeloVista.OcrFile>();
        var rechazados = new List<string>();

        foreach (var f in archivos)
        {
            if (f.Length == 0) continue;

            var ext = System.IO.Path.GetExtension(f.FileName)?.ToLowerInvariant() ?? "";
            if (!permitidas.Contains(ext))
            {
                // Se dice QUÉ archivo y POR QUÉ: "formato no soportado" a secas
                // deja al afiliado sin saber cuál de los ocho falló.
                rechazados.Add($"{f.FileName}: no admitimos el formato {ext}. "
                              + "Puede subir PDF, fotos (JPG, PNG, HEIC) o el XML de la factura electrónica.");
                continue;
            }

            using var ms = new System.IO.MemoryStream();
            await f.CopyToAsync(ms);
            paraSubir.Add(new ModeloVista.OcrFile
            {
                FileName  = f.FileName,
                Extension = ext.TrimStart('.'),
                Content   = Convert.ToBase64String(ms.ToArray()),
                Url       = string.Empty
            });
        }

        // Cada archivo por su cuenta, tres a la vez. Antes iba todo junto: si fallaba
        // uno no se guardaba ninguno, y los documentos se guardaban SIN sus hojas, así
        // que el clasificador veía cada PDF como una sola página y el «¿dónde dice
        // esto?» señalaba páginas que no existían. Es el mismo camino que usa Sobres:
        // el OCR por página y el XML del SRI convertido en hoja.
        using var turno = new SemaphoreSlim(3, 3);
        var leidos = await Task.WhenAll(paraSubir.Select(async f =>
        {
            await turno.WaitAsync();
            try
            {
                using var scope = _scopes.CreateScope();
                var ingest = scope.ServiceProvider.GetRequiredService<Services.IOcrIngestService>();
                var ocr = await ingest.ProcessFileDetailedAsync(f);
                return (Archivo: f, Ocr: ocr, Error: (string?)null);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "[Portal] No se pudo leer {Archivo} del caso {Caso}", f.FileName, caseCode);
                var motivo = ex is TimeoutException
                    ? "tardó demasiado en leerse; si es muy grande, súbalo en partes"
                    : "no pudimos leerlo";
                return (Archivo: f, Ocr: (ModeloVista.OcrResultado?)null, Error: (string?)$"{f.FileName}: {motivo}.");
            }
            finally { turno.Release(); }
        }));

        var guardados = 0;
        foreach (var r in leidos.Where(x => x.Ocr != null))
        {
            var dataFile = new DataFile
            {
                CaseCode     = caseCode,
                IsFileUri    = !string.IsNullOrEmpty(r.Ocr!.Url),
                FileUri      = r.Ocr.Url,
                Text         = r.Ocr.Text,
                CreatedDate  = DateTime.UtcNow,
                OriginalName = r.Archivo.FileName
            };
            _db.DataFile.Add(dataFile);
            await _db.SaveChangesAsync();

            var paginas = Services.OcrPaginaPersistencia.Materializar(dataFile.Id, r.Ocr.Paginas);
            if (paginas.Count > 0)
            {
                _db.DataFilePage.AddRange(paginas);
                await _db.SaveChangesAsync();
            }
            guardados++;
        }
        rechazados.AddRange(leidos.Where(x => x.Error != null).Select(x => x.Error!));

        if (guardados > 0)
        {
            TempData["Ok"] = guardados == 1 ? "Recibimos su documento." : $"Recibimos sus {guardados} documentos.";

            // Un documento nuevo cambia el cálculo: lo anterior ya no se da por bueno
            // ni se puede confirmar sin recalcular.
            sol.Estado           = "ADJUNTANDO";
            sol.DatosConfirmados = false;
            sol.ExplicacionJson  = null;

            // Identificar QUÉ es cada documento no puede depender de que el
            // afiliado adivine que hay un botón: al volver, la pantalla lanza
            // la tipificación sola.
            TempData["Clasificar"] = true;
        }
        else if (paraSubir.Count > 0)
        {
            TempData["Error"] = "No pudimos leer ninguno de los archivos. Inténtelo de nuevo.";
        }

        if (rechazados.Count > 0)
            TempData["Aviso"] = "No se pudieron adjuntar: " + string.Join("; ", rechazados);

        sol.ModifiedDate = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return RedirectToAction(nameof(Solicitud), new { caseCode });
    }


    // ─────────────────────────────────────────────────────────────────────
    // POST /Studio/Cliente/Eliminar — quitar un documento subido por error
    //
    // Sin esto, una foto equivocada se queda en el expediente para siempre y
    // ensucia la resolución: el sistema la tipifica, le asigna un valor y la
    // suma. Poder deshacer no es una comodidad, es parte de que el resultado
    // sea correcto.
    // ─────────────────────────────────────────────────────────────────────
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Eliminar(Guid caseCode, int docId)
    {
        if (!await EsDelPortalAsync(caseCode)) return RedirectToAction(nameof(Index));
        var sol = await _db.SolicitudCliente.FirstOrDefaultAsync(x => x.CaseCode == caseCode);
        if (sol == null) return RedirectToAction(nameof(Index));

        // Que el documento sea DE ESTE CASO: el docId viaja por el formulario y
        // sin esta comprobación se podría borrar el documento de otro afiliado.
        var doc = await _db.DataFile
            .FirstOrDefaultAsync(d => d.Id == docId && d.CaseCode == caseCode);

        if (doc == null)
        {
            TempData["Error"] = "Ese documento ya no está en su solicitud.";
            return RedirectToAction(nameof(Solicitud), new { caseCode });
        }

        var nombre = doc.OriginalName;
        var archivo = doc.IsFileUri ? doc.FileUri : null;

        // Todo o nada: si algo falla a medias, el documento no puede quedar sin su
        // lectura ni la lectura sin su documento.
        await using var tx = await _db.Database.BeginTransactionAsync();

        // Todo lo que el pipeline dedujo de él se va con él. Si quedara la
        // clasificación huérfana, el valor de un documento borrado seguiría
        // sumando en los totales.
        await _db.DocumentoClasificacion.Where(c => c.DataFileId == docId).ExecuteDeleteAsync();
        await _db.DocumentoItem.Where(i => i.DataFileId == docId).ExecuteDeleteAsync();
        await _db.DocumentoTag.Where(t => t.DataFileId == docId).ExecuteDeleteAsync();
        await _db.DocumentoDiagnostico.Where(d => d.DataFileId == docId).ExecuteDeleteAsync();
        await _db.DocumentoProcedimiento.Where(x => x.DataFileId == docId).ExecuteDeleteAsync();
        await _db.DataFilePage.Where(pg => pg.DataFileId == docId).ExecuteDeleteAsync();

        // Las ejecuciones apuntan al documento por FK. NO se borran: son la
        // prueba de qué se consultó y con qué, y perderlas dejaría el caso sin
        // rastro. Se les suelta el documento — la columna admite null desde
        // REQ-020b justamente porque una ejecución puede no operar sobre
        // ninguno. Sin esto, el DELETE choca con FK_StepExecution_DataFile y el
        // afiliado recibe un error 500 al pulsar «Quitar».
        await _db.StepExecution
            .Where(se => se.DataFileId == docId)
            .ExecuteUpdateAsync(x => x.SetProperty(se => se.DataFileId, (int?)null));

        _db.DataFile.Remove(doc);

        // Lo ya resuelto deja de valer: se calculó contando este documento.
        var previas = await _db.Note
            .Where(n => n.CaseCode == caseCode
                        && (n.Title == "ResolucionReembolso"
                            || n.Title == "AuditoriaMedicina"
                            || n.Title == "ExpedienteDocumental"))
            .ToListAsync();
        if (previas.Count > 0) _db.Note.RemoveRange(previas);

        sol.ExplicacionJson  = null;
        sol.Estado           = "ADJUNTANDO";
        sol.DatosConfirmados = false;
        sol.ModifiedDate     = DateTime.UtcNow;

        await _db.SaveChangesAsync();
        await tx.CommitAsync();

        // El archivo se borra DESPUÉS de confirmar: si se borrara antes y la base
        // fallara, el documento seguiría en la solicitud sin nada que abrir.
        await BorrarArchivoAsync(archivo);

        TempData["Ok"] = $"Quitamos «{nombre}» de su solicitud. "
                       + "Tendrá que volver a revisar su reembolso para recalcularlo.";
        return RedirectToAction(nameof(Solicitud), new { caseCode });
    }

    // ─────────────────────────────────────────────────────────────────────
    // POST /Studio/Cliente/Confirmar — el afiliado da por buenos los datos leídos
    // ─────────────────────────────────────────────────────────────────────
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Confirmar(Guid caseCode)
    {
        if (!await EsDelPortalAsync(caseCode)) return RedirectToAction(nameof(Index));
        var sol = await _db.SolicitudCliente.FirstOrDefaultAsync(x => x.CaseCode == caseCode);
        if (sol == null) return RedirectToAction(nameof(Index));

        // Se confirma lo que se ve, y solo si lo que se ve está al día. Antes no se
        // comprobaba nada: se podía confirmar una resolución calculada sin el último
        // documento, o una factura que ya estaba registrada.
        var vm = await ArmarSolicitudAsync(caseCode);
        if (vm == null) return RedirectToAction(nameof(Index));
        if (vm.FacturaRepetida is { Bloquea: true })
        {
            TempData["Error"] = "Esta factura ya está registrada en otro reembolso: no se puede presentar de nuevo.";
            return RedirectToAction(nameof(Solicitud), new { caseCode });
        }
        if (!vm.Documentos.Any(d => d.EsFactura) || vm.Momento != "RESULTADO")
        {
            TempData["Error"] = "Antes de confirmar hay que calcular su reembolso con todos sus documentos.";
            return RedirectToAction(nameof(Solicitud), new { caseCode });
        }

        sol.DatosConfirmados  = true;
        sol.FechaConfirmacion = DateTime.UtcNow;
        sol.Estado            = "CONFIRMADA";
        sol.ModifiedDate      = DateTime.UtcNow;

        // Queda constancia en el expediente: si después se discute qué se
        // presentó, la confirmación del afiliado está fechada.
        _db.Note.Add(new Note
        {
            CaseCode  = caseCode,
            Title     = "ConfirmacionAfiliado",
            Detail    = JsonSerializer.Serialize(new
            {
                confirmadoEn    = sol.FechaConfirmacion,
                cedula          = sol.Cedula,
                numeroContrato  = sol.NumeroContrato,
                valorPresentado = sol.ValorPresentado
            }),
            CreatedAt = DateTime.UtcNow,
            CreatedBy = User?.Identity?.Name ?? "portal"
        });

        await _db.SaveChangesAsync();
        TempData["Ok"] = "Gracias. Quedó registrado que sus datos son correctos.";
        return RedirectToAction(nameof(Solicitud), new { caseCode });
    }

    // ─────────────────────────────────────────────────────────────────────
    // POST /Studio/Cliente/Explicar — "¿qué me cubren y por qué?"
    //
    // Se ejecuta el agente del portal CON sus herramientas: las coberturas y el
    // deducible se consultan, no se suponen. Al afiliado se le puede decir "no
    // lo sé todavía", pero nunca un porcentaje inventado.
    // ─────────────────────────────────────────────────────────────────────
    // ── Lo que el agente está haciendo AHORA MISMO ───────────────────────────
    //
    // Los pasos del portal tardan entre veinte y noventa segundos, y por dentro
    // el agente consulta el SRI, los reclamos de producción, el convenio del
    // prestador y las coberturas del plan. Nada de eso se veía: el afiliado
    // miraba un rótulo fijo y recibía un veredicto sin haber visto el trabajo.
    //
    // Mientras el paso corre, el navegador pregunta aquí cada segundo y medio y
    // va pintando lo que ya se hizo. No es una animación: cada línea existe
    // porque hay una llamada registrada en ToolInvocation. Si el agente no
    // consulta nada, aquí no aparece nada — que también es la verdad.
    //
    // `desde` es el último id ya pintado, para no repetir ni traer de más.
    [HttpGet]
    public async Task<IActionResult> Progreso(Guid caseCode, long desde = 0)
    {
        // Solo casos del portal. Ojo: esto no comprueba que el caso sea DE QUIEN
        // pregunta, solo que es un caso del portal.
        if (!await EsDelPortalAsync(caseCode)) return Json(new { pasos = Array.Empty<object>(), ultimo = desde });

        // Las invocaciones del caso, por sus ejecuciones. Se piden en crudo y se
        // narran fuera del SQL: la traducción es una regla, no una consulta.
        var crudas = await (
            from ti in _db.ToolInvocation
            join se in _db.StepExecution on ti.ExecutionId equals se.ExecutionId
            where se.CaseCode == caseCode && ti.InvocationId > desde
            orderby ti.InvocationId
            select new
            {
                ti.InvocationId, ti.ToolCode, ti.ResponseJson,
                ti.IsError, ti.StartDate, ti.EndDate
            }).Take(40).ToListAsync();

        var pasos = crudas
            .Select(c => (object)NarradorDeTools.Narrar(
                c.InvocationId, c.ToolCode, SinElPropioCaso(c.ToolCode, c.ResponseJson, caseCode),
                c.IsError, c.StartDate, c.EndDate))
            .ToList();

        // Lo que comprueba el paso propio del portal (ficha, SRI, convenio…): no
        // pasa por tools, así que se anuncia por su lado. Ids de texto, que el
        // componente deduplica igual.
        pasos.AddRange(_progresoPortal.Leer(caseCode).Select(a => (object)new
        {
            id = a.Id, que = a.Que, resultado = a.Resultado, tono = a.Tono, segundos = a.Segundos
        }));

        return Json(new
        {
            pasos,
            ultimo = crudas.Count > 0 ? crudas[^1].InvocationId : desde
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Explicar(Guid caseCode)
    {
        if (!await EsDelPortalAsync(caseCode)) return RedirectToAction(nameof(Index));
        var sol = await _db.SolicitudCliente.FirstOrDefaultAsync(x => x.CaseCode == caseCode);
        if (sol == null) return RedirectToAction(nameof(Index));

        var caso = await _db.ProcessCase
            .Include(c => c.DataFile)
            .Include(c => c.Notes)
            .FirstOrDefaultAsync(c => c.CaseCode == caseCode);
        if (caso == null) return RedirectToAction(nameof(Index));

        if (caso.DataFile.Count == 0)
        {
            TempData["Aviso"] = "Adjunte primero sus documentos y le decimos qué le cubre su plan.";
            return RedirectToAction(nameof(Solicitud), new { caseCode });
        }

        var agent = await _db.Agent
            .Include(a => a.AgentConfig)
            .Include(a => a.OPAIModelTool).ThenInclude(mt => mt.ToolCodeNavigation)
            .FirstOrDefaultAsync(a => a.Code == AgentePortal && a.IsActive);

        if (agent?.AgentConfig == null)
        {
            TempData["Error"] = "El asistente no está disponible en este momento.";
            return RedirectToAction(nameof(Solicitud), new { caseCode });
        }

        var config = agent.AgentConfig;

        // Lo que ya sabemos del expediente, resumido para el agente. Se le da
        // masticado a propósito: cuanto menos tenga que deducir del OCR crudo,
        // menos margen hay de que se invente algo.
        var clas = await _db.DocumentoClasificacion.AsNoTracking()
            .Where(c => c.DataFileNavigation.CaseCode == caseCode && c.IsCurrent)
            .Select(c => new
            {
                c.DataFileId, c.TipoArchivo, c.TipoSoporte, c.EsFacturaValida,
                c.ValorTotal, c.EmisorNombre, c.EmisorRuc, c.NumeroFactura,
                c.FechaEmision, c.SubtotalSinImpuestos, c.Descuentos, c.ServicioValor,
                Nombre = c.DataFileNavigation.OriginalName
            })
            .ToListAsync();

        var dxs = await _db.DocumentoDiagnostico.AsNoTracking()
            .Where(d => clas.Select(c => c.DataFileId).Contains(d.DataFileId))
            .Select(d => new { d.Codigo, d.Descripcion })
            .Distinct()
            .ToListAsync();

        var sb = new StringBuilder();
        sb.AppendLine("## El plan del afiliado");
        sb.AppendLine($"Contrato {sol.NumeroContrato} · producto {sol.CodigoProducto} · región {sol.CodigoRegion}");
        sb.AppendLine($"Plan: {sol.NombrePlan} (código {sol.CodigoPlan})");
        sb.AppendLine($"Titular: {sol.NombreTitular} · cédula {sol.Cedula} · persona {sol.NumeroPersona}");
        var contrato = LeerContrato(sol.ContratoJson);
        if (contrato != null)
        {
            sb.AppendLine($"Cobertura máxima anual: {contrato.CoberturaMaxima:N2}");
            sb.AppendLine($"Deducible del contrato: {contrato.DeducibleTotal:N2}");
            sb.AppendLine($"Estado del contrato: {contrato.Estado}");
            if (contrato.EsMoroso == true) sb.AppendLine("ATENCIÓN: el contrato figura con cuotas pendientes.");
            if (contrato.TieneImpedimento == true)
                sb.AppendLine($"ATENCIÓN: impedimento registrado — {contrato.MotivoImpedimento}");
        }
        sb.AppendLine();

        sb.AppendLine("## Lo que presentó");
        if (sol.ValorPresentado.HasValue)
            sb.AppendLine($"El afiliado declaró haber gastado {sol.ValorPresentado:N2}.");
        foreach (var c in clas)
        {
            sb.AppendLine($"- docId {c.DataFileId} | {c.Nombre}");
            sb.AppendLine($"  tipo {c.TipoArchivo}{(string.IsNullOrWhiteSpace(c.TipoSoporte) ? "" : " / " + c.TipoSoporte)}"
                        + $" | factura válida: {(c.EsFacturaValida ? "sí" : "no")} | valor {c.ValorTotal:N2}");
            if (!string.IsNullOrWhiteSpace(c.EmisorNombre))
                sb.AppendLine($"  emitida por {c.EmisorNombre} (RUC {c.EmisorRuc}) el {c.FechaEmision:yyyy-MM-dd}, factura {c.NumeroFactura}");
            if (c.Descuentos.HasValue || c.ServicioValor.HasValue)
                sb.AppendLine($"  descuentos {c.Descuentos:N2} · servicio {c.ServicioValor:N2} (no son gasto médico)");
        }
        if (dxs.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Diagnósticos leídos");
            foreach (var d in dxs) sb.AppendLine($"- {d.Codigo} {d.Descripcion}");
        }

        sb.AppendLine();
        sb.AppendLine("## Solicitud");
        sb.AppendLine("Explícale a esta persona qué le cubre su plan de lo que presentó, en qué");
        sb.AppendLine("porcentaje, qué no le cubre y por qué, y qué documentos le faltan. Consulta");
        sb.AppendLine("las coberturas y el deducible con las herramientas antes de dar cualquier");
        sb.AppendLine("porcentaje. Devuelve únicamente el JSON del formato de salida.");

        var aiRequest = new AiCompletionRequest
        {
            Model = agent.ModelId,
            SystemPrompt = OcrPromptHelper.ResolveSystemPrompt(agent),
            UserMessage  = sb.ToString(),
            MaxTokens    = agent.MaxTokens ?? 6000,
            Temperature  = agent.Temperature,
            ThinkingMode = agent.ThinkingMode
        };

        var enabledTools = agent.OPAIModelTool
            .Where(mt => mt.IsEnabled && mt.ToolCodeNavigation?.IsActive == true)
            .Select(mt => mt.ToolCodeNavigation!)
            .ToList();
        var conTools = enabledTools.Count > 0 && _toolExecutor != null
                       && string.Equals(config.Provider, "Anthropic", StringComparison.OrdinalIgnoreCase);

        string texto;
        try
        {
            var svc = _factory.Create(config);
            if (conTools)
            {
                var exec = new StepExecution
                {
                    CaseCode       = caseCode,
                    StepOrder      = 1,
                    DataFileId     = caso.DataFile.FirstOrDefault()?.Id,
                    ModelCode      = agent.Code,
                    RequestContent = aiRequest.UserMessage,
                    Status         = "Running",
                    StartDate      = DateTime.UtcNow,
                    EndpointUrl    = config.EndpointUrl
                };
                _db.StepExecution.Add(exec);
                await _db.SaveChangesAsync();

                var ctx = new ToolsContext
                {
                    AvailableTools = enabledTools,
                    AgentCode      = agent.Code,
                    ExecutionId    = exec.ExecutionId,
                    CaseIdentity   = sol.Cedula,
                    ToolChoice     = agent.ToolChoice
                };
                var res = await svc.CompleteWithToolsAsync(aiRequest, ctx, _toolExecutor!, HttpContext.RequestAborted);
                texto = res.Text;

                exec.ResponseContent = texto;
                exec.Status  = "Completed";
                exec.EndDate = DateTime.UtcNow;
                await _db.SaveChangesAsync();
            }
            else
            {
                var res = await svc.CompleteAsync(aiRequest, HttpContext.RequestAborted);
                texto = res.Text;
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[Portal] No se pudo explicar la cobertura del caso {Caso}", caseCode);
            TempData["Error"] = "No pudimos preparar su explicación ahora mismo. Inténtelo en unos minutos.";
            return RedirectToAction(nameof(Solicitud), new { caseCode });
        }

        sol.ExplicacionJson = ExtraerJson(texto) ?? texto;
        sol.Estado          = "ANALIZADA";
        sol.ModifiedDate    = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        return RedirectToAction(nameof(Solicitud), new { caseCode });
    }

    /// <summary>
    /// Saca el JSON de la respuesta. El modelo a veces lo envuelve en una valla
    /// de código o le pone un preámbulo; si no hay nada parseable se devuelve
    /// null y se guarda el texto tal cual, que al menos es revisable.
    /// </summary>
    private static string? ExtraerJson(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return null;
        var t = texto.Trim();

        var valla = t.IndexOf("```", StringComparison.Ordinal);
        if (valla >= 0)
        {
            var ini = t.IndexOf('\n', valla);
            var fin = t.IndexOf("```", valla + 3, StringComparison.Ordinal);
            if (ini > 0 && fin > ini) t = t[(ini + 1)..fin].Trim();
        }

        var a = t.IndexOf('{');
        var b = t.LastIndexOf('}');
        if (a < 0 || b <= a) return null;

        var candidato = t[a..(b + 1)];
        try { using var _ = JsonDocument.Parse(candidato); return candidato; }
        catch (JsonException) { return null; }
    }

    // ─────────────────────────────────────────────────────────────────────
    // El paso propio: «Revisamos su plan y calculamos»
    // ─────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Corre la resolución del portal. Devuelve JSON con ok y un mensaje: la pantalla
    /// ya no puede creer que un paso salió bien solo porque la respuesta fue 200.
    /// </summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Resolver(Guid caseCode)
    {
        if (!await EsDelPortalAsync(caseCode)) return Json(new { ok = false, mensaje = "No encontramos su solicitud." });
        try
        {
            var r = await _resolucion.ResolverAsync(caseCode, User?.Identity?.Name, HttpContext.RequestAborted);
            return Json(new { ok = r.Ok, mensaje = r.Mensaje });
        }
        catch (OperationCanceledException)
        {
            return Json(new { ok = false, mensaje = "Se cortó la conexión mientras calculábamos. Sus documentos están guardados." });
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "[Portal] Falló la resolución del caso {Caso}", caseCode);
            return Json(new { ok = false, mensaje = "No pudimos terminar de calcular su reembolso. Vuelva a intentarlo." });
        }
    }

    /// <summary>Adelanta las consultas del caso mientras el afiliado hace otra cosa.</summary>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Preparar(Guid caseCode)
    {
        if (!await EsDelPortalAsync(caseCode)) return Json(new { ok = false });
        _preparador.Precalentar(caseCode);
        return Json(new { ok = true });
    }

    /// <summary>
    /// En qué punto está de verdad la solicitud. La pantalla lo pregunta después de
    /// cada paso, porque los pasos compartidos devuelven 200 aunque fallen.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Estado(Guid caseCode)
    {
        if (!await EsDelPortalAsync(caseCode)) return Json(new { ok = false });
        var vm = await ArmarSolicitudAsync(caseCode);
        if (vm == null) return Json(new { ok = false });
        return Json(new
        {
            ok = true,
            momento = vm.Momento,
            sinLeer = vm.Documentos.Count(d => !d.Leido),
            pasos = vm.Pasos.Select(p => new { numero = p.Numero, titulo = p.Titulo, hecho = p.Hecho })
        });
    }

    /// <summary>
    /// Si esta factura ya se presentó en una solicitud del MISMO contrato, y cómo va.
    ///  1. Ya está en un reclamo (la misma clave en Lr04) → su liquidación real.
    ///  2. Ya está en un sobre del App (la misma clave, ClasificacionFacturaIA) → la
    ///     liquidación de ese sobre si ya existe; si no, en trámite.
    ///  3. Solo coincide el valor con otra solicitud del contrato → aviso (no es seguro).
    /// Nunca se enseña nada de otro contrato, y la liquidación solo de las personas que
    /// el afiliado ve. Se recuerda 2 minutos: la pantalla pregunta su estado a menudo.
    /// </summary>
    private async Task<PresentacionPreviaVm?> PresentacionPreviaAsync(SolicitudCliente sol, List<string> claves,
        decimal sumaFacturas, VeredictoFacturaRepetida? repetida)
    {
        var llave = $"portal:previa:{sol.CaseCode}:{sol.NumeroPersona}:{string.Join(",", claves)}:{sumaFacturas}";
        if (_cache.TryGetValue(llave, out PresentacionPreviaVm? enCache)) return enCache;

        var personas = (LeerBeneficiariosGuardados(sol.BeneficiariosJson) ?? new List<BeneficiarioAfiliado>())
            .Select(b => b.NumeroPersona).Where(n => n != null).Select(n => n!.Value).ToList();
        if (sol.NumeroPersona is int yo) personas.Add(yo);
        static string Digitos(string? s) => new string((s ?? "").Where(char.IsDigit).ToArray()).TrimStart('0');
        var contrato = Digitos(sol.NumeroContrato);

        PresentacionPreviaVm? res = null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            foreach (var h in (repetida?.Hallazgos ?? new List<HallazgoFacturaVm>()).Where(h => h.MismoContrato && !h.Anulada))
            {
                if (!long.TryParse(h.NumeroReclamo, out var reclamo)) continue;
                var liq = LiquidacionClienteVm.DesdeLiquidacion(
                    await _directas.LiquidacionAsync(null, reclamo, sol.NumeroContrato, personas, cts.Token));
                if (liq == null) continue;
                res = new PresentacionPreviaVm
                {
                    NumeroSobre = liq.NumeroSobre ?? $"reclamo {reclamo}", Estado = liq.Estado, Fecha = liq.FechaPago,
                    Valor = liq.Presentado, Exacta = true, Liquidacion = liq
                };
                break;
            }

            foreach (var clave in res == null ? claves : new List<string>())
            {
                var sobre = (await _directas.SobresDeLaFacturaAsync(clave, cts.Token))
                    .FirstOrDefault(s => Digitos(s.NumeroContrato) == contrato && contrato.Length > 0);
                if (sobre == null) continue;
                var liq = LiquidacionClienteVm.DesdeLiquidacion(
                    await _directas.LiquidacionAsync(sobre.NumeroSobre, null, sol.NumeroContrato, personas, cts.Token));
                res = new PresentacionPreviaVm
                {
                    NumeroSobre = sobre.NumeroSobre, Estado = liq?.Estado ?? sobre.Estado, Fecha = sobre.Fecha,
                    Valor = sobre.ValorPresentado, Exacta = true, Liquidacion = liq
                };
                break;
            }

            if (res == null && sumaFacturas > 0)
            {
                var parecido = (await _directas.SobresConElMismoValorAsync(sol.NumeroContrato, sumaFacturas, cts.Token)).FirstOrDefault();
                if (parecido != null)
                    res = new PresentacionPreviaVm
                    {
                        NumeroSobre = parecido.NumeroSobre, Estado = parecido.Estado, Fecha = parecido.Fecha,
                        Valor = parecido.ValorPresentado, Exacta = false
                    };
            }
        }
        catch (Exception ex)
        {
            // No poder comprobarlo no rompe la pantalla: simplemente no se avisa.
            _log.LogWarning(ex, "[Portal] No se pudo ver si la factura ya se presentó (caso {Caso}).", sol.CaseCode);
            return null;
        }

        _cache.Set(llave, res, TimeSpan.FromMinutes(2));
        return res;
    }

    // ── Interno ──────────────────────────────────────────────────────────

    /// <summary>
    /// El caso tiene que ser del portal: abierto por esta pantalla y con su contexto.
    /// Sin esto, cualquier caseCode valía —uno de Auditoría o del chat—: se le podía
    /// sobrescribir el contexto, y desde ahí borrarle documentos y notas.
    /// </summary>
    private async Task<bool> EsDelPortalAsync(Guid caseCode, bool exigirContexto = true)
    {
        if (caseCode == Guid.Empty) return false;
        var caso = await _db.ProcessCase.AsNoTracking()
            .Where(c => c.CaseCode == caseCode)
            .Select(c => new { c.DefinitionCode, c.State })
            .FirstOrDefaultAsync();
        if (caso == null || caso.DefinitionCode != ProcesoPortal || caso.State == "Descartado") return false;
        if (!exigirContexto) return true;

        var ctx = await _db.Note.AsNoTracking()
            .Where(n => n.CaseCode == caseCode && n.Title == OcrPromptHelper.ContextoSobreNoteTitle)
            .Select(n => n.Detail)
            .FirstOrDefaultAsync();
        return ctx != null && ctx.Contains("\"origen\":\"Portal del afiliado\"", StringComparison.Ordinal);
    }

    /// <summary>Los contratos que la API devolvió para ESTE caso, y con qué cédula se pidieron.</summary>
    private async Task<(string? Cedula, List<ContratoAfiliado> Contratos)> ContratosDelCasoAsync(Guid caseCode)
    {
        var inv = await (
            from ti in _db.ToolInvocation
            join se in _db.StepExecution on ti.ExecutionId equals se.ExecutionId
            where se.CaseCode == caseCode && ti.ToolCode == "resolver_contrato_por_cedula" && !ti.IsError
            orderby ti.InvocationId descending
            select new { ti.RequestJson, ti.ResponseJson }).FirstOrDefaultAsync();
        if (inv == null || string.IsNullOrWhiteSpace(inv.ResponseJson)) return (null, new List<ContratoAfiliado>());

        string? cedula = null;
        try
        {
            using var d = JsonDocument.Parse(inv.RequestJson ?? "{}");
            if (d.RootElement.TryGetProperty("numeroDocumento", out var n)) cedula = n.ToString();
        }
        catch (JsonException) { }

        return (string.IsNullOrWhiteSpace(cedula) ? null : PortalClienteService.NormalizarCedula(cedula),
                PortalClienteService.ParsearContratos(inv.ResponseJson));
    }

    /// <summary>
    /// Lo que se le dice cuando la búsqueda no trae contratos. «No existen datos» no
    /// es una caída: medido, 4 de los 5 errores eran eso y le pedían reintentar.
    /// </summary>
    private async Task<string?> MensajeDeLaBusquedaAsync(Guid caseCode, string? mensaje)
    {
        var resp = await (
            from ti in _db.ToolInvocation
            join se in _db.StepExecution on ti.ExecutionId equals se.ExecutionId
            where se.CaseCode == caseCode && ti.ToolCode == "resolver_contrato_por_cedula"
            orderby ti.InvocationId descending
            select ti.ResponseJson).FirstOrDefaultAsync() ?? string.Empty;

        if (resp.Contains("No existen datos", StringComparison.OrdinalIgnoreCase))
            return "No encontramos un contrato a su nombre. Si usted es dependiente, ingrese con la cédula del titular del contrato.";
        if (resp.Contains("dulo 10", StringComparison.OrdinalIgnoreCase))
            return "Revise el número: la cédula no es válida.";
        return mensaje;
    }

    /// <summary>Cédula ecuatoriana: 10 dígitos, provincia válida y dígito verificador (módulo 10).</summary>
    public static bool CedulaValida(string? cedula)
    {
        if (cedula is not { Length: 10 } || !cedula.All(char.IsDigit)) return false;
        var provincia = int.Parse(cedula[..2]);
        if (provincia is < 1 or > 24 && provincia != 30) return false;
        if (cedula[2] - '0' >= 6) return false;
        var suma = 0;
        for (var i = 0; i < 9; i++)
        {
            var v = (cedula[i] - '0') * (i % 2 == 0 ? 2 : 1);
            suma += v > 9 ? v - 9 : v;
        }
        var verificador = (10 - suma % 10) % 10;
        return verificador == cedula[9] - '0';
    }

    /// <summary>
    /// Quita del relato las filas que son el PROPIO caso. La búsqueda de factura
    /// repetida se encontraba a sí misma (9 de 14 veces con filas) y al afiliado se
    /// le decía «Esa factura ya consta presentada» por su propio documento.
    /// </summary>
    private static string? SinElPropioCaso(string? toolCode, string? respuesta, Guid caseCode)
    {
        if (string.IsNullOrWhiteSpace(respuesta)
            || !string.Equals(toolCode, "buscar_factura_repetida_bd", StringComparison.OrdinalIgnoreCase))
            return respuesta;
        try
        {
            var raiz = System.Text.Json.Nodes.JsonNode.Parse(respuesta) as System.Text.Json.Nodes.JsonObject;
            if (raiz?["rows"] is not System.Text.Json.Nodes.JsonArray filas) return respuesta;
            var propio = caseCode.ToString();
            var ajenas = filas.Where(f => !string.Equals(f?["CaseCode"]?.ToString(), propio, StringComparison.OrdinalIgnoreCase))
                              .Select(f => f?.DeepClone()).ToArray();
            raiz["rows"] = new System.Text.Json.Nodes.JsonArray(ajenas);
            raiz["rowCount"] = ajenas.Length;
            return raiz.ToJsonString();
        }
        catch (JsonException) { return respuesta; }
    }

    /// <summary>Borra el archivo de un documento quitado (y su lectura estructurada, si la hay).</summary>
    private async Task BorrarArchivoAsync(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            var cfg = await _db.AzureBlobConf.AsNoTracking().FirstOrDefaultAsync();
            if (cfg == null || string.IsNullOrWhiteSpace(cfg.ConnectionString)) return;
            var ruta = new Uri(url).AbsolutePath.Trim('/');
            var corte = ruta.IndexOf('/');
            if (corte <= 0) return;
            var contenedor = ruta[..corte];
            var nombre = Uri.UnescapeDataString(ruta[(corte + 1)..]);
            // Solo del contenedor de la aplicación: una URL rara no borra nada ajeno.
            if (!contenedor.Equals(cfg.ContainerName, StringComparison.OrdinalIgnoreCase)) return;

            var cont = new Azure.Storage.Blobs.BlobServiceClient(cfg.ConnectionString).GetBlobContainerClient(contenedor);
            await cont.GetBlobClient(nombre).DeleteIfExistsAsync(Azure.Storage.Blobs.Models.DeleteSnapshotsOption.IncludeSnapshots);
            await cont.GetBlobClient(nombre + ".ocr.json").DeleteIfExistsAsync();
        }
        catch (Exception ex)
        {
            // El documento ya salió de la solicitud; que el archivo quede no rompe nada.
            _log.LogWarning(ex, "[Portal] No se pudo borrar el archivo {Url}", url);
        }
    }


    private async Task<ProcessCase> AbrirCasoAsync()
    {
        var caso = new ProcessCase
        {
            CaseCode       = Guid.NewGuid(),
            DefinitionCode = ProcesoPortal,
            StartDate      = DateTime.UtcNow,
            State          = "Started"
        };
        _db.ProcessCase.Add(caso);
        await _db.SaveChangesAsync();
        return caso;
    }

    /// <summary>
    /// Cierra un caso que no llegó a usarse. Se marca en vez de borrarse: las
    /// ejecuciones y las invocaciones ya colgadas de él son la prueba de qué se
    /// consultó, y borrarlas dejaría el intento sin rastro.
    /// </summary>
    private async Task DescartarCasoAsync(Guid caseCode)
    {
        var caso = await _db.ProcessCase.FirstOrDefaultAsync(x => x.CaseCode == caseCode);
        if (caso == null) return;
        caso.State   = "Descartado";
        caso.EndDate = DateTime.UtcNow;
        await _db.SaveChangesAsync();
    }

    private static ContratoAfiliado? LeerContrato(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var e = doc.RootElement;
            string? T(string p) => e.TryGetProperty(p, out var v)
                ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString())
                : null;
            int? N(string p) => int.TryParse(T(p), out var n) ? n : null;

            var tit = e.TryGetProperty("Titular", out var t) && t.ValueKind == JsonValueKind.Object ? t : default;
            string? TT(string p) => tit.ValueKind == JsonValueKind.Object && tit.TryGetProperty(p, out var v)
                ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString())
                : null;

            return new ContratoAfiliado
            {
                Numero          = T("Numero"),
                Region          = T("Region"),
                Producto        = T("Producto"),
                CodigoPlan      = T("CodigoPlan"),
                NombrePlan      = T("NombrePlan"),
                NombreComercial = T("NombreComercialPlanApp") ?? T("NombreComercialPlan"),
                Estado          = T("Estado"),
                Nivel           = N("Nivel"),
                CoberturaMaxima = decimal.TryParse(T("CoberturaMaxima"), out var cm) ? cm : null,
                DeducibleTotal  = decimal.TryParse(T("DeducibleTotal"), out var dt) ? dt : null,
                TitularNombre   = $"{TT("Nombres")} {TT("Apellidos")}".Trim(),
                TitularNumero   = int.TryParse(TT("Numero"), out var tn) ? tn : null,
                Beneficiarios   = LeerBeneficiariosDelContrato(e),
                Crudo           = json
            };
        }
        catch (JsonException) { return null; }
    }


    /// <summary>
    /// Convierte el JSON del agente en el modelo que pinta la vista. Es
    /// deliberadamente tolerante: si el modelo se deja un campo, se pierde ese
    /// campo y no la pantalla entera.
    /// </summary>
    private static ExplicacionClienteVm? LeerExplicacion(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;

            string? T(JsonElement e, string p) =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v)
                    ? (v.ValueKind == JsonValueKind.String ? v.GetString()
                       : v.ValueKind == JsonValueKind.Number ? v.ToString() : null)
                    : null;

            decimal? D(JsonElement e, string p) =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v)
                && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : null;

            int? I(JsonElement e, string p) =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v)
                && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;

            var vm = new ExplicacionClienteVm
            {
                Saludo                = T(r, "saludo"),
                ResumenUnaLinea       = T(r, "resumenUnaLinea"),
                TotalPresentado       = D(r, "totalPresentado"),
                TotalEstimadoCubierto = D(r, "totalEstimadoCubierto"),
                SiguientePaso         = T(r, "siguientePaso")
            };

            if (r.TryGetProperty("confirmar", out var cf) && cf.ValueKind == JsonValueKind.Array)
                foreach (var x in cf.EnumerateArray())
                    vm.Confirmar.Add(new ConfirmarDatoVm
                    {
                        Campo = T(x, "campo"), Valor = T(x, "valor"),
                        DocId = I(x, "docId"), TextoEvidencia = T(x, "textoEvidencia")
                    });

            void Lineas(string prop, List<LineaCoberturaVm> destino)
            {
                if (!r.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array) return;
                foreach (var x in arr.EnumerateArray())
                    destino.Add(new LineaCoberturaVm
                    {
                        Concepto = T(x, "concepto"), Valor = D(x, "valor"),
                        Porcentaje = D(x, "porcentaje"), PorQue = T(x, "porQue"),
                        Termino = T(x, "termino"), QueHacer = T(x, "queHacer"),
                        DocId = I(x, "docId"), TextoEvidencia = T(x, "textoEvidencia")
                    });
            }
            Lineas("cubierto", vm.Cubierto);
            Lineas("noCubierto", vm.NoCubierto);

            if (r.TryGetProperty("faltantes", out var fl) && fl.ValueKind == JsonValueKind.Array)
                foreach (var x in fl.EnumerateArray())
                    vm.Faltantes.Add(new FaltanteVm
                    {
                        Documento = T(x, "documento"), PorQue = T(x, "porQue"),
                        ComoConseguirlo = T(x, "comoConseguirlo"),
                        Bloquea = x.ValueKind == JsonValueKind.Object
                                  && x.TryGetProperty("bloquea", out var b)
                                  && b.ValueKind == JsonValueKind.True
                    });

            if (r.TryGetProperty("avisos", out var av) && av.ValueKind == JsonValueKind.Array)
                foreach (var x in av.EnumerateArray())
                    if (x.ValueKind == JsonValueKind.String)
                        vm.Avisos.Add(x.GetString() ?? string.Empty);

            return vm;
        }
        catch (JsonException)
        {
            // Si el agente no devolvió JSON válido, la pantalla sigue funcionando
            // con la parte determinista: documentos leídos, totales y faltantes.
            return null;
        }
    }


    /// <summary>
    /// Traduce la nota ResolucionReembolso al modelo del afiliado. NO recalcula
    /// nada: cada cifra sale tal cual de la nota que produjo el pipeline, que es
    /// la misma que ve el auditor. Los faltantes y las alertas se toman de la
    /// auditoría médica, que es quien los detecta.
    /// </summary>
    /// <summary>
    /// Los emparejamientos factura → respaldo que dejó el expediente.
    ///
    /// Devuelve un diccionario respaldo → (factura, por qué). Se lee con
    /// tolerancia: un expediente ilegible no puede tumbar la pantalla del
    /// afiliado, simplemente se queda sin árbol y las tarjetas salen sueltas
    /// como antes.
    /// </summary>
    private static Dictionary<int, (int Factura, string? PorQue)> LeerVinculos(string? expedienteJson)
    {
        var mapa = new Dictionary<int, (int, string?)>();
        if (string.IsNullOrWhiteSpace(expedienteJson)) return mapa;

        try
        {
            using var doc = JsonDocument.Parse(expedienteJson);
            if (!doc.RootElement.TryGetProperty("vinculos", out var vs)
                || vs.ValueKind != JsonValueKind.Array) return mapa;

            foreach (var v in vs.EnumerateArray())
            {
                if (v.ValueKind != JsonValueKind.Object) continue;
                if (!v.TryGetProperty("dePrincipal", out var pr) || !pr.TryGetInt32(out var factura)) continue;
                if (!v.TryGetProperty("aJustificante", out var ju) || !ju.TryGetInt32(out var respaldo)) continue;

                var detalle = v.TryGetProperty("detalle", out var dt) && dt.ValueKind == JsonValueKind.String
                    ? dt.GetString() : null;

                // Un respaldo cuelga de UNA factura: si el modelo lo repitiera,
                // manda el primero y no se duplica la tarjeta en el árbol.
                if (!mapa.ContainsKey(respaldo)) mapa[respaldo] = (factura, detalle);
            }
        }
        catch (JsonException) { /* sin árbol, pero la pantalla vive */ }

        return mapa;
    }

    private static ResolucionClienteVm? LeerResolucion(string? resolucionJson, string? auditoriaJson)
    {
        if (string.IsNullOrWhiteSpace(resolucionJson)) return null;

        ResolucionClienteVm vm;
        try
        {
            using var doc = JsonDocument.Parse(resolucionJson);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;

            decimal D(JsonElement e, string p) =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v)
                && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : 0m;

            // Igual que D pero distinguiendo "no vino" de "vino en cero". Para
            // el valor a pagar la diferencia importa: cero es un resultado
            // legítimo —el deducible se lo comió entero— y no puede tratarse
            // como campo ausente.
            decimal? DN(JsonElement e, string p) =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v)
                && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : (decimal?)null;

            string? T(JsonElement e, string p) =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty(p, out var v)
                    ? (v.ValueKind == JsonValueKind.String ? v.GetString()
                       : v.ValueKind == JsonValueKind.Number ? v.ToString() : null)
                    : null;

            vm = new ResolucionClienteVm
            {
                EstadoPropuesto = T(r, "estadoPropuesto"),
                Confianza = r.TryGetProperty("confianza", out var cf)
                            && cf.ValueKind == JsonValueKind.Number
                            && cf.TryGetDecimal(out var cd) ? cd : null
            };

            if (r.TryGetProperty("totales", out var tot) && tot.ValueKind == JsonValueKind.Object)
            {
                vm.TotalPresentado    = D(tot, "presentado");
                vm.TotalCubierto      = D(tot, "cubierto");
                vm.TotalCopago        = D(tot, "copago");
                vm.TotalDeducible     = D(tot, "deducible");
                vm.TotalNoCubierto    = D(tot, "noCubierto");
                vm.TotalEstimadoPagar = DN(tot, "estimadoPagar");
                vm.TotalPendiente     = D(tot, "pendiente");
                // «No vino» no es «cero». Sin cifra de cubierto, la pantalla dice
                // «por calcular» en vez de «le devolvemos $0,00».
                vm.TotalesConocidos   = DN(tot, "cubierto") != null;
            }
            else vm.TotalesConocidos = false;

            if (r.TryGetProperty("items", out var its) && its.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in its.EnumerateArray())
                {
                    var item = new ItemResolucionVm
                    {
                        Descripcion     = T(it, "descripcion"),
                        Procedimiento   = T(it, "procedimiento"),
                        ValorPresentado = D(it, "valorPresentado"),
                        ValorCubierto   = D(it, "valorCubierto"),
                        ValorCopago     = D(it, "valorCopago"),
                        ValorDeducible  = D(it, "valorDeducible"),
                        ValorNoCubierto = D(it, "valorNoCubierto"),
                        // "cubierto" es una cadena de tres estados
                        // (TOTAL / PARCIAL / NO_CUBIERTO), no un booleano.
                        Estado          = T(it, "cubierto") ?? "NO_CUBIERTO",
                        Motivo          = T(it, "motivo"),
                        ReglaAplicada   = T(it, "reglaAplicada"),
                        ConCifra        = DN(it, "valorCubierto") != null,
                        // El porcentaje del plan lo pone el CÓDIGO al resolver
                        // (Pr05Beneficios), no el modelo: si viene, manda.
                        PorcentajeDelPlan  = DN(it, "porcentajeDelPlan"),
                        ExplicacionDelPlan = T(it, "explicacionDelPlan"),
                        PorcentajeDesde    = DN(it, "porcentajeDesde"),
                        PorcentajeHasta    = DN(it, "porcentajeHasta"),
                        AplicaDeducible    = it.ValueKind == JsonValueKind.Object && it.TryGetProperty("aplicaDeducible", out var ad)
                                             ? ad.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => (bool?)null }
                                             : null
                    };
                    if (it.TryGetProperty("evidencia", out var ev) && ev.ValueKind == JsonValueKind.Array)
                        foreach (var x in ev.EnumerateArray())
                            if (x.ValueKind == JsonValueKind.String)
                                item.Evidencia.Add(x.GetString() ?? string.Empty);
                    vm.Items.Add(item);
                }
            }

            if (r.TryGetProperty("reglasEvaluadas", out var rgs) && rgs.ValueKind == JsonValueKind.Array)
                foreach (var g in rgs.EnumerateArray())
                    vm.Reglas.Add(new ReglaClienteVm
                    {
                        Familia   = T(g, "familia"),
                        Regla     = T(g, "regla"),
                        Resultado = T(g, "resultado") ?? string.Empty,
                        Detalle   = T(g, "detalle")
                    });

            if (r.TryGetProperty("observaciones", out var obs) && obs.ValueKind == JsonValueKind.Array)
                foreach (var x in obs.EnumerateArray())
                    if (x.ValueKind == JsonValueKind.String)
                        vm.Observaciones.Add(x.GetString() ?? string.Empty);
        }
        catch (JsonException)
        {
            // Una resolución ilegible no debe tumbar la pantalla: el afiliado
            // sigue viendo sus documentos y el estado del proceso.
            return null;
        }

        // Si TODO quedó fuera, la cifra se sabe aunque no venga: no se devuelve nada.
        // Sin esto el pie de la tabla decía «por calcular» debajo de líneas en cero.
        if (!vm.TotalesConocidos && vm.Items.Count > 0 && vm.Items.All(i => !i.EsCubierto))
            vm.TotalesConocidos = true;

        // Faltantes y alertas. La resolución propia del portal ya los trae; las
        // anteriores los dejaban en la auditoría médica.
        LeerFaltantesYAlertas(resolucionJson, vm);
        if (vm.Faltantes.Count == 0 && vm.Alertas.Count == 0 && !string.IsNullOrWhiteSpace(auditoriaJson))
        {
            try
            {
                using var da = JsonDocument.Parse(auditoriaJson);
                var a = da.RootElement;
                if (a.ValueKind == JsonValueKind.Object)
                {
                    if (a.TryGetProperty("faltantes", out var fa) && fa.ValueKind == JsonValueKind.Array)
                        foreach (var x in fa.EnumerateArray())
                            if (x.ValueKind == JsonValueKind.String)
                                vm.Faltantes.Add(ResolucionPortalService.SinIds(x.GetString() ?? string.Empty));

                    if (a.TryGetProperty("alertas", out var al) && al.ValueKind == JsonValueKind.Array)
                        foreach (var x in al.EnumerateArray())
                        {
                            if (x.ValueKind != JsonValueKind.Object) continue;
                            // Solo las que el afiliado puede accionar o debe conocer;
                            // el detalle clínico fino es cosa del auditor.
                            var titulo = x.TryGetProperty("titulo", out var tt) ? tt.GetString() : null;
                            var det    = x.TryGetProperty("detalle", out var dd) ? dd.GetString() : null;
                            var acc    = x.TryGetProperty("accionSugerida", out var aa) ? aa.GetString() : null;
                            var texto  = string.Join(" ", new[] { titulo, det, acc }
                                            .Where(y => !string.IsNullOrWhiteSpace(y)));
                            if (texto.Length > 0) vm.Alertas.Add(ResolucionPortalService.SinIds(texto));
                        }
                }
            }
            catch (JsonException) { /* la auditoría es complemento, no bloquea */ }
        }

        return vm;
    }

    /// <summary>Los faltantes y alertas que trae la propia resolución, si los trae.</summary>
    private static void LeerFaltantesYAlertas(string? json, ResolucionClienteVm vm)
    {
        if (string.IsNullOrWhiteSpace(json)) return;
        try
        {
            using var d = JsonDocument.Parse(json);
            var a = d.RootElement;
            if (a.ValueKind != JsonValueKind.Object) return;
            if (a.TryGetProperty("faltantes", out var fa) && fa.ValueKind == JsonValueKind.Array)
                foreach (var x in fa.EnumerateArray())
                    if (x.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(x.GetString()))
                        vm.Faltantes.Add(ResolucionPortalService.SinIds(x.GetString()!));
            if (a.TryGetProperty("alertas", out var al) && al.ValueKind == JsonValueKind.Array)
                foreach (var x in al.EnumerateArray())
                {
                    if (x.ValueKind != JsonValueKind.Object) continue;
                    string? S(string p) => x.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    var texto = string.Join(" ", new[] { S("titulo"), S("detalle"), S("accionSugerida") }
                                    .Where(y => !string.IsNullOrWhiteSpace(y)));
                    if (texto.Length > 0) vm.Alertas.Add(ResolucionPortalService.SinIds(texto));
                }
        }
        catch (JsonException) { }
    }


    /// <summary>
    /// Relee los beneficiarios del JSON guardado del contrato. Es el mismo
    /// contenido que parseó el servicio al consultarlo; aquí solo se recupera.
    /// </summary>
    private static List<BeneficiarioAfiliado> LeerBeneficiariosDelContrato(JsonElement contrato)
    {
        var lista = new List<BeneficiarioAfiliado>();
        if (contrato.ValueKind != JsonValueKind.Object) return lista;
        if (!contrato.TryGetProperty("Beneficiarios", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return lista;

        foreach (var b in arr.EnumerateArray())
        {
            if (b.ValueKind != JsonValueKind.Object) continue;
            string? S(string prop) => b.TryGetProperty(prop, out var v)
                ? (v.ValueKind == JsonValueKind.String ? v.GetString()
                   : v.ValueKind == JsonValueKind.Number ? v.ToString() : null)
                : null;
            int? I(string prop) => int.TryParse(S(prop), out var n) ? n : null;
            bool? B(string prop) => b.TryGetProperty(prop, out var v)
                ? v.ValueKind switch
                  {
                      JsonValueKind.True => true,
                      JsonValueKind.False => false,
                      _ => (bool?)null
                  }
                : null;

            var preex = b.TryGetProperty("Preexistencias", out var px)
                        && px.ValueKind == JsonValueKind.Array ? px.GetArrayLength() : 0;

            lista.Add(new BeneficiarioAfiliado
            {
                NumeroPersona     = I("NumeroPersona"),
                Nombres           = S("Nombres"),
                Apellidos         = S("Apellidos"),
                Documento         = S("NumeroDocumento"),
                Genero            = S("Genero"),
                Edad              = I("Edad"),
                Relacion          = S("RelacionDependiente"),
                DeducibleCubierto = decimal.TryParse(S("DeducibleCubierto"), out var dc) ? dc : null,
                EnCarencia        = B("EnCarencia"),
                DiasFinCarencia   = I("DiasFinCarencia"),
                EnCarenciaHosp    = B("EnCarenciaHospitalaria"),
                Preexistencias    = preex,
                Maternidad        = B("Maternidad")
            });
        }

        // Misma garantía que el servicio, en un solo sitio: la API no siempre
        // devuelve al titular dentro de Beneficiarios.
        return PortalClienteService.AsegurarTitular(lista, contrato);
    }

    private async Task<ClienteSolicitudVm?> ArmarSolicitudAsync(Guid caseCode)
    {
        var sol = await _db.SolicitudCliente.AsNoTracking()
            .FirstOrDefaultAsync(x => x.CaseCode == caseCode);
        if (sol == null) return null;

        var docs = await _db.DataFile.AsNoTracking()
            .Where(d => d.CaseCode == caseCode)
            .OrderBy(d => d.Id)
            .Select(d => new
            {
                d.Id, d.OriginalName, d.CreatedDate,
                // Sin texto no hay nada que juzgar: es una foto ilegible, y eso
                // hay que decirlo en vez de dejar la tarjeta en blanco.
                TieneTexto = d.Text != null && d.Text.Length > 30,
                Paginas = _db.DataFilePage.Count(pg => pg.DataFileId == d.Id)
            })
            .ToListAsync();

        // Lo que la tipificación ya dedujo de esos documentos. Puede no existir
        // todavía: el afiliado acaba de subirlos.
        var clas = await _db.DocumentoClasificacion.AsNoTracking()
            .Where(c => c.DataFileNavigation.CaseCode == caseCode && c.IsCurrent)
            .Select(c => new
            {
                c.DataFileId, c.CreatedDate, c.TipoArchivo, c.TipoSoporte, c.EsFacturaValida,
                c.ValorTotal, c.EmisorNombre, c.NumeroFactura, c.FechaEmision,
                c.JustificacionTipo,
                // El tipo de prestador es lo que permite decirle al afiliado
                // "es una factura de farmacia" en vez de "es una factura".
                c.EmisorTipo, c.EmisorRuc,
                // La frase del clasificador: es lo único que le dice al afiliado
                // qué subió cuando el tipo no se reconoció.
                c.ResumenSoporte, c.MedicoNombre,
                // De quién es el documento (REQ-020j)
                c.PacienteNumeroPersona, c.PacienteCoincide, c.PacienteJustificacion,
                // Los datos fiscales que hacen verificable la factura
                c.ClaveAcceso, c.NumeroAutorizacion
            })
            .ToListAsync();

        var vm = new ClienteSolicitudVm
        {
            CaseCode         = caseCode,
            Cedula           = sol.Cedula,
            NumeroContrato   = sol.NumeroContrato,
            NombrePlan       = sol.NombrePlan,
            NombreTitular    = sol.NombreTitular,
            Estado           = sol.Estado,
            ValorPresentado  = sol.ValorPresentado,
            DatosConfirmados = sol.DatosConfirmados,
            Contrato         = LeerContrato(sol.ContratoJson),

            // A quién va dirigido: gobierna el deducible y la carencia que se
            // aplican, así que se enseña siempre y se puede cambiar.
            NombreBeneficiario   = sol.NombreBeneficiario,
            RelacionBeneficiario = sol.RelacionBeneficiario,
            CedulaBeneficiario   = sol.CedulaBeneficiario,
            EdadBeneficiario     = sol.EdadBeneficiario,
            DeducibleCubierto    = sol.DeducibleCubierto,
            EnCarencia           = sol.EnCarencia,
            DiasFinCarencia      = sol.DiasFinCarencia,
            TienePreexistencias  = sol.TienePreexistencias,
            TotalBeneficiarios   = (LeerBeneficiariosGuardados(sol.BeneficiariosJson)
                                    ?? new List<BeneficiarioAfiliado>()).Count,

            ExplicacionJson  = sol.ExplicacionJson,
            Explicacion      = LeerExplicacion(sol.ExplicacionJson)
        };

        // ── El proceso completo, no solo la subida ────────────────────────
        // El afiliado corre los mismos cuatro pasos que el auditor. Se leen
        // las notas que deja cada uno para saber cuáles están hechos: es el
        // mismo criterio que usa la bandeja, así que las dos pantallas no
        // pueden discrepar sobre en qué punto va el caso.
        var notas = await _db.Note.AsNoTracking()
            .Where(n => n.CaseCode == caseCode)
            .Select(n => new { n.Title, n.Detail, n.CreatedAt })
            .ToListAsync();
        // Un paso está hecho cuando PRODUJO algo, no cuando dejó una nota.
        // El defecto medido: la resolución guardaba {"_raw":true} —13 caracteres,
        // el marcador de «no salió nada, va a control humano»— y como la nota
        // existía, el paso contaba como hecho. Resultado: nada pendiente, el
        // botón recorría una lista vacía y recargaba.
        // Y además de haber producido algo, tiene que haberlo producido DESPUÉS
        // del último documento. Si el afiliado adjunta la factura que le
        // faltaba, el expediente, la revisión médica y la resolución anteriores
        // hablan de un conjunto de papeles que ya no es el suyo: darlos por
        // buenos le devolvería el mismo resultado de antes, con la factura
        // nueva ignorada y ninguna señal de que no se tuvo en cuenta.
        //
        // Ambas fechas son UTC (comprobado: el servidor SQL corre en UTC y las
        // dos columnas se escriben con DateTime.UtcNow), así que se comparan
        // directamente.
        // La frontera de frescura no son sólo los documentos: son también las
        // clasificaciones. La entrada del expediente no es el PDF, es lo que se
        // dedujo de él. Medido en 7b99e00e: el expediente se construyó con dos
        // documentos aún sin tipificar y su nota era posterior al último
        // documento, así que por fecha pasaba por buena — y al terminar la
        // tipificación seguía en verde, describiendo un caso que ya no era.
        DateTime? ultimoDocumento = docs.Count > 0 ? docs.Max(d => d.CreatedDate) : null;
        DateTime? ultimaLectura   = clas.Count > 0 ? clas.Max(c => c.CreatedDate) : null;

        DateTime? ultimaEntrada =
            ultimoDocumento is null ? ultimaLectura
            : ultimaLectura is null ? ultimoDocumento
            : (ultimoDocumento > ultimaLectura ? ultimoDocumento : ultimaLectura);

        bool Produjo(string titulo) => notas.Any(n =>
            string.Equals(n.Title, titulo, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(n.Detail)
            && n.Detail!.Length > 40
            && EstadoDelProceso.NotaVigente(n.CreatedAt, ultimaEntrada));

        vm.Pasos = new List<PasoClienteVm>
        {
            new() { Numero = 1, Titulo = "Sus documentos", Icono = "fa-file-text-o",
                    Descripcion = "Leemos cada documento que adjuntó",
                    Hecho = docs.Count > 0 },
            // Hecho cuando lo está para TODOS los documentos, no para alguno.
            //
            // Éste es EL defecto por el que la pantalla se quedaba «Identificando
            // el documento…» para siempre, y sale sólo si se sube en dos tandas
            // —que es justo lo que invita a hacer el enlace «Adjuntar otro
            // documento»—. Medido en el caso 7b99e00e: se sube un PDF, se
            // clasifica; se suben dos más, y como ya había UNA clasificación el
            // paso contaba como hecho, así que el arranque automático se saltaba
            // la tipificación y corría el paso siguiente. Los dos documentos
            // nuevos se quedaban SIN CLASIFICAR, sin error y sin reintento: sus
            // tarjetas decían «Identificando el documento…» eternamente.
            //
            // Es el mismo error que la resolución que contaba como hecha porque
            // la nota existía: presencia no es completitud. Con un conjunto que
            // crece, la pregunta nunca es «¿hay alguno?» sino «¿faltan?».
            new() { Numero = 2, Titulo = "Qué nos trajo", Icono = "fa-tags",
                    Descripcion = "Identificamos si es factura, receta, informe…",
                    Hecho = EstadoDelProceso.TodosTipificados(
                                docs.Select(d => d.Id),
                                clas.Select(c => c.DataFileId)),
                    Url = Url.Action("Generar", "Clasificacion", new { area = "Studio" }) },
            new() { Numero = 3, Titulo = "Su expediente", Icono = "fa-sitemap",
                    Descripcion = "Ordenamos qué documento respalda cada gasto",
                    Hecho = Produjo("ExpedienteDocumental"),
                    Url = Url.Action("Generar", "Expediente", new { area = "Studio" }) },
            // El paso PROPIO del portal. Sustituye a los dos que le pedía prestados al
            // auditor (revisión médica y resolución con dieciséis tools): aquí todo lo
            // que hay que consultar lo consulta el código, en paralelo y por
            // adelantado, y el modelo resuelve en una sola llamada.
            new() { Numero = 4, Titulo = "Su plan, regla por regla", Icono = "fa-gavel",
                    Descripcion = "Comprobamos su factura y su contrato y le decimos qué le cubre",
                    Hecho = Produjo("ResolucionReembolso"),
                    Url = Url.Action("Resolver", "Cliente", new { area = "Studio" }) },
        };

        // Un paso no puede estar hecho si el anterior no lo está.
        //
        // Es el invariante de una cadena, y sin él se cuela el caso peor: el
        // expediente de 7b99e00e se construyó cuando dos de los tres documentos
        // estaban SIN CLASIFICAR, y su nota es posterior al último documento, de
        // modo que por fecha pasaba por buena. Un resultado calculado sobre
        // papeles que aún no se habían leído no es un resultado: es una foto de
        // medio expediente, y encima con aspecto de estar completa.
        //
        // Se propaga hacia adelante: en cuanto un paso queda pendiente, todo lo
        // que viene detrás vuelve a pendiente y se recalcula en orden.
        EstadoDelProceso.PropagarPendientes(vm.Pasos);

        // Qué respalda a qué. El expediente ya lo empareja y lo guarda en
        // `vinculos`; hasta ahora se quedaba en la base sin que el afiliado lo
        // llegara a ver, y su pantalla era una pila de tarjetas sueltas.
        var expediente = notas
            .Where(n => string.Equals(n.Title, "ExpedienteDocumental", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(n => n.CreatedAt)
            .Select(n => n.Detail)
            .FirstOrDefault();

        var vinculos = LeerVinculos(expediente);

        // La resolución: la MISMA nota que lee el auditor, traducida.
        var reso = notas.Where(n => string.Equals(n.Title, "ResolucionReembolso", StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(n => n.CreatedAt)
                        .Select(n => n.Detail)
                        .FirstOrDefault();
        var audi = notas.Where(n => string.Equals(n.Title, "AuditoriaMedicina", StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(n => n.CreatedAt)
                        .Select(n => n.Detail)
                        .FirstOrDefault();
        // Solo si el paso quedó hecho DESPUÉS de propagar: una resolución calculada
        // sin el último documento, o con otra persona, no se enseña como vigente.
        // Sin ella la pantalla vuelve a «Calcular» con su botón.
        vm.Resolucion = vm.Pasos.Any(p => p.Numero == 4 && p.Hecho)
            ? LeerResolucion(reso, audi)
            : null;

        // Lo último que registraron las tools: el progreso de la próxima corrida
        // empieza desde ahí, sin repetir lo de corridas anteriores.
        vm.UltimaInvocacion = await (
            from ti in _db.ToolInvocation
            join se in _db.StepExecution on ti.ExecutionId equals se.ExecutionId
            where se.CaseCode == caseCode
            select (long?)ti.InvocationId).MaxAsync() ?? 0;

        // ── El porcentaje sale del PLAN, no del JSON del modelo ──────────────
        //
        // Hasta hoy se derivaba de valorCubierto/valorPresentado, cifras que
        // escribia el modelo y que nadie contrastaba. Desde REQ-027b al modelo se
        // le pide que las deje en null cuando no le constan, asi que sin esto la
        // pantalla enseñaria «0%» y el afiliado leeria «no me cubren nada».
        //
        // Los hechos ya estan estructurados de la clasificacion: procedimiento
        // homologado, beneficio, y si la homologacion quedo ambigua. Con eso y el
        // plan del contrato, la cobertura se CONSULTA en Pr05Beneficios.
        if (_cobertura != null && vm.Resolucion is { Items.Count: > 0 } rvm)
        {
            var procs = await _db.DocumentoProcedimiento.AsNoTracking()
                .Where(x => _db.DataFile.Any(f => f.Id == x.DataFileId && f.CaseCode == caseCode))
                .Select(x => new { x.Descripcion, x.CodigoBeneficio, x.NumeroProcedimiento,
                                   x.NombreLr05, x.HomologacionAmbigua })
                .ToListAsync();

            if (procs.Count > 0)
            {
                var evaluados = await _cobertura.EvaluarAsync(
                    procs.Select(x => (x.Descripcion ?? string.Empty, 0m, x.CodigoBeneficio,
                                       (int?)x.NumeroProcedimiento, x.NombreLr05,
                                       x.HomologacionAmbigua == true)),
                    sol.CodigoPlan, ContratoLeido.Version(sol.ContratoJson), sol.CodigoProducto,
                    HttpContext.RequestAborted);

                // Se emparejan por la descripcion normalizada: las dos vienen del
                // mismo OCR, asi que coinciden salvo mayusculas, tildes y espacios.
                // Lo que no empareja se queda sin porcentaje, que es mejor que
                // ponerle el de otra linea.
                var porTexto = evaluados
                    .GroupBy(e => Normaliza(e.Descripcion))
                    .ToDictionary(g => g.Key, g => g.First());

                // También las que ya traen porcentaje pero no si van al deducible
                // (resoluciones guardadas antes de que se guardara ese dato).
                foreach (var it in rvm.Items.Where(i => i.PorcentajeDelPlan == null || i.AplicaDeducible == null))
                {
                    if (!porTexto.TryGetValue(Normaliza(it.Descripcion), out var ev)) continue;
                    if (it.PorcentajeDelPlan == null)
                    {
                        it.PorcentajeDelPlan  = ev.PorcentajeDelPlan;
                        it.ExplicacionDelPlan = ev.ParaElCliente;
                    }
                    if (ev.BeneficioEnElPlan)
                    {
                        it.AplicaDeducible ??= ev.AplicaDeducible;
                        it.PorcentajeDesde ??= ev.PorcentajeDesde;
                        it.PorcentajeHasta ??= ev.PorcentajeHasta;
                    }
                }
            }
        }

        // ── El deducible de esta persona frente a esta factura ────────────────
        // Lo que lleva cubierto es de la persona (lo trae api-contrato por
        // beneficiario); el monto del deducible es del contrato. Si no sabemos lo
        // cubierto (el titular a veces viene sin ese dato), se explica igual pero
        // no se afirma cuánto se abona.
        vm.Resolucion?.AplicarDeducible(vm.Contrato?.DeducibleTotal, sol.DeducibleCubierto,
            string.IsNullOrWhiteSpace(sol.NombreBeneficiario) ? null : sol.NombreBeneficiario!.Split(' ')[0]);

        // ── Una factura no se paga dos veces, y eso no lo decide el modelo ────
        //
        // El hallazgo del duplicado llegaba al agente como un dato más y era él
        // quien decidía si cambiaba el resultado. Un dato así no se opina.
        //
        // Se lee la respuesta REAL de factura_ya_pagada_bd que quedó guardada en
        // el caso y se juzga en código. Si esa factura ya está en un reclamo sin
        // anular —en este contrato o en cualquier otro, de esta persona o de
        // otra— no vuelve a entrar. Medido sobre 001-100-000000916: 8 líneas en
        // el contrato que se presentaba y 1 en otro.
        //
        // Los anulados NO cuentan: si se anuló, esa presentación dejó de existir.
        // Se pregunta DIRECTAMENTE, no se espera a que el agente haya llamado a
        // su herramienta: en cuanto el documento se identifica ya hay clave de
        // acceso, y el agente todavia no ha corrido. Hacerle recorrer el camino
        // entero para darle un no que se sabia desde el primer papel es hacerle
        // perder el tiempo.
        var facturas = clas
            .Where(c => !string.IsNullOrWhiteSpace(c.NumeroFactura)
                     && !string.IsNullOrWhiteSpace(c.ClaveAcceso))
            .Select(c => ((string?)c.NumeroFactura, (string?)c.ClaveAcceso))
            .Distinct()
            .ToList();

        var repetida = facturas.Count > 0
            ? await _repetidas.BuscarAsync(facturas)
            : null;

        vm.FacturaRepetida = FacturaRepetida.Juzgar(repetida, vm.NumeroContrato);

        // ¿Esa factura ya la presentó por el App? Si ya se liquidó, se enseña la
        // liquidación REAL (la misma que le explica el chat); si está en trámite, se dice.
        vm.Presentada = await PresentacionPreviaAsync(sol,
            clas.Where(c => (c.ClaveAcceso ?? "").Length == 49).Select(c => c.ClaveAcceso!).Distinct().ToList(),
            clas.Where(c => c.EsFacturaValida).Sum(c => c.ValorTotal), vm.FacturaRepetida);

        // El cálculo estimado, contado como la liquidación: solo con lo que es seguro.
        vm.Estimacion = vm.Resolucion == null ? null : LiquidacionClienteVm.DesdeResolucion(vm.Resolucion);

        if (vm.FacturaRepetida.Bloquea)
        {
            // El log importa: si esto se dispara de más, alguien deja de cobrar
            // lo que le toca, y hay que poder medirlo.
            _log.LogWarning(
                "[Portal] Caso {Caso}: factura ya registrada en {N} reclamo(s) sin anular "
                + "(mismo contrato: {Mismo}). No se permite presentarla de nuevo.",
                caseCode, vm.FacturaRepetida.Hallazgos.Count, vm.FacturaRepetida.HayEnElMismoContrato);
        }

        // Un descuadre entre lo que el modelo dice que va a pagar y sus propias
        // partes no puede pasar en silencio: es dinero, y la pantalla enseña la
        // cifra derivada. Queda en el log para poder medir cada cuánto ocurre.
        if (vm.Resolucion is { CuadraElPagoDelModelo: false } rr)
        {
            _log.LogWarning(
                "[Portal] Caso {Caso}: la resolución no cuadra. estimadoPagar {Modelo} frente a "
                + "cubierto {Cubierto} - deducible {Deducible} - copago {Copago} = {Derivado} "
                + "(desvío {Desvio})",
                sol.CaseCode, rr.TotalEstimadoPagar, rr.TotalCubierto, rr.TotalDeducible,
                rr.TotalCopago, rr.Devolvemos, rr.DesviacionDelModelo);
        }

        // Las hojas: el clasificador ya las tipificó una por una y lo dejó en
        // DocumentoTag con su PageNumber. Se recuperan igual que en la pantalla
        // del auditor, para no tener dos criterios distintos sobre lo mismo.
        // Las personas del contrato: hacen falta para poner NOMBRE al número que
        // devolvió el clasificador. Él nunca transcribe nombres — se limita a
        // decir a qué persona de la lista corresponde.
        var personas = LeerBeneficiariosGuardados(sol.BeneficiariosJson)
                       ?? LeerContrato(sol.ContratoJson)?.Beneficiarios
                       ?? new List<BeneficiarioAfiliado>();

        var idsDocs = docs.Select(d => d.Id).ToList();
        var tags = await _db.DocumentoTag.AsNoTracking()
            .Where(t => idsDocs.Contains(t.DataFileId) && t.PageNumber != null)
            .Select(t => new { t.DataFileId, t.PageNumber, t.Tag, t.Categoria, t.Valor })
            .ToListAsync();

        // Las marcas de todo el documento (con y sin página): son la prueba
        // visible de que se leyó. Se excluyen las de control —el tipo, el
        // soporte y el total ya se muestran arriba con su propio formato.
        // Los rubros de la factura: es lo que el afiliado quiere ver desglosado,
        // y estaban guardados sin que nadie los enseñara.
        var items = await _db.DocumentoItem.AsNoTracking()
            .Where(i => idsDocs.Contains(i.DataFileId))
            .OrderBy(i => i.DataFileId).ThenBy(i => i.Orden)
            .Select(i => new { i.DataFileId, i.Descripcion, i.TipoRubro,
                               i.Cantidad, i.ValorTotal, i.PageNumber })
            .ToListAsync();

        var dxDoc = await _db.DocumentoDiagnostico.AsNoTracking()
            .Where(d => idsDocs.Contains(d.DataFileId))
            .Select(d => new { d.DataFileId, d.Codigo, d.Descripcion })
            .ToListAsync();

        var tagsDoc = await _db.DocumentoTag.AsNoTracking()
            // Se traen TODAS: las marcas técnicas alimentan las verificaciones
            // legibles (VerificacionVm), no se pintan en crudo.
            .Where(t => idsDocs.Contains(t.DataFileId))
            .Select(t => new { t.DataFileId, t.Tag })
            .ToListAsync();

        // Un respaldo no se juzga solo: si la factura ya está en el expediente,
        // pedírsela otra vez manda al afiliado a buscar un papel que ya subió.
        var hayFactura = clas.Any(x => x.EsFacturaValida == true);

        foreach (var d in docs)
        {
            var c = clas.FirstOrDefault(x => x.DataFileId == d.Id);
            vm.Documentos.Add(new ClienteDocumentoVm
            {
                HayFacturaEnElCaso = hayFactura,
                DocId       = d.Id,
                Nombre      = d.OriginalName,
                Subido      = d.CreatedDate,
                Leido       = c != null,
                Tipo        = c?.TipoArchivo,
                TipoSoporte = c?.TipoSoporte,
                EsFactura   = c?.EsFacturaValida ?? false,
                Valor       = c?.ValorTotal,
                Emisor      = c?.EmisorNombre,
                NumeroDoc   = c?.NumeroFactura,
                Fecha       = c?.FechaEmision,
                PorQue      = c?.JustificacionTipo,
                EmisorTipo  = c?.EmisorTipo,
                EmisorRuc   = c?.EmisorRuc,
                ClaveAcceso = c?.ClaveAcceso,
                NumeroAutorizacion = c?.NumeroAutorizacion,
                Resumen     = c?.ResumenSoporte,
                Medico      = c?.MedicoNombre,
                Items       = items.Where(i => i.DataFileId == d.Id)
                                   .Select(i => new ItemClienteVm
                                   {
                                       Descripcion = i.Descripcion,
                                       TipoRubro   = i.TipoRubro,
                                       Cantidad    = i.Cantidad,
                                       Valor       = i.ValorTotal,
                                       Pagina      = i.PageNumber
                                   }).ToList(),
                Diagnosticos = dxDoc.Where(x => x.DataFileId == d.Id)
                                    .Select(x => new DxClienteVm
                                    {
                                        Codigo = x.Codigo, Descripcion = x.Descripcion
                                    }).ToList(),
                Tags        = tagsDoc.Where(t => t.DataFileId == d.Id)
                                     .Select(t => t.Tag)
                                     .Distinct(StringComparer.OrdinalIgnoreCase)
                                     .ToList(),
                PacienteCoincide      = c?.PacienteCoincide,
                PacienteNumeroPersona = c?.PacienteNumeroPersona,
                PacienteJustificacion = c?.PacienteJustificacion,
                // Contra QUIÉN se compara: el beneficiario elegido ahora, no el
                // que estaba elegido cuando se clasificó. Sin esto el aviso
                // sobrevive al cambio y ofrece cambiar a la persona ya elegida.
                BeneficiarioElegido   = sol.NumeroPersona,
                // A qué factura respalda, según el expediente.
                RespaldaADocId = vinculos.TryGetValue(d.Id, out var vnc) ? vnc.Factura : null,
                PorQueRespalda = vinculos.TryGetValue(d.Id, out var vnc2) ? vnc2.PorQue : null,
                // El nombre sale de la lista de personas del contrato, no del
                // documento: el clasificador nunca lo transcribe.
                PacienteNombre = c?.PacienteNumeroPersona is int np
                    ? personas.FirstOrDefault(x => x.NumeroPersona == np)?.NombreCompleto
                    : null,
                TieneTexto  = d.TieneTexto,
                Paginas     = d.Paginas,
                Hojas       = tags
                    .Where(t => t.DataFileId == d.Id)
                    .GroupBy(t => t.PageNumber!.Value)
                    .OrderBy(g => g.Key)
                    .Select(g => new HojaClienteVm
                    {
                        Pagina      = g.Key,
                        Tipo        = g.FirstOrDefault(t => t.Categoria == "TIPO")?.Tag,
                        TipoSoporte = g.FirstOrDefault(t => t.Categoria == "SOPORTE")?.Tag,
                        EsFactura   = g.Any(t => t.Tag == "FACTURA_VALIDA"),
                        Valor       = decimal.TryParse(
                            g.FirstOrDefault(t => t.Tag == "TOTAL_DETECTADO")?.Valor, out var vh) ? vh : null
                    })
                    .ToList()
            });
        }

        // Todos los documentos leídos y hay factura: lo que el paso propio tiene que
        // consultar se lanza YA, en segundo plano. Cuando el afiliado pulse
        // «Calcular» lo normal es que esté hecho. Si ya se hizo para este mismo
        // estado del caso, no hace nada.
        if (vm.Momento == "REVISAR" && vm.FacturaRepetida is not { Bloquea: true })
            _preparador.Precalentar(caseCode);

        return vm;
    }


    /// <summary>
    /// Para emparejar descripciones que salieron del mismo OCR por caminos
    /// distintos: fuera mayusculas, tildes, signos y espacios de mas.
    /// </summary>
    private static string Normaliza(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return string.Empty;
        var sb = new StringBuilder();
        foreach (var c in texto.Normalize(System.Text.NormalizationForm.FormD))
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c)
                == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToUpperInvariant(c));
            else if (char.IsWhiteSpace(c) && sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
        }
        return sb.ToString().Trim();
    }
}
