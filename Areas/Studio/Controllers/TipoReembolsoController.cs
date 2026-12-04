using System.Globalization;
using System.Text;
using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services;
using app_ocr_ai_models.Services.Seguridad;
using app_ocr_ai_models.Services.TipoReembolso;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// Tipo de reembolso: la bandeja de Zendesk clasificada por Nexus.
//   · Index: las corridas (automáticas y manuales) con lo que hizo cada una, y la revisión automática.
//   · Lote: los tickets de una corrida con su tipo en Zendesk y el de Nexus; filtros y paginado en la base; descarga.
//   · Sobre: la evaluación vigente, su evidencia, el historial, «Recalificar» y la revisión de una persona.
// Ver: cualquiera con Auditoría de Casos o Calidad. Lanzar, detener, recalificar y la revisión automática: TIPO_REEMBOLSO_ADMIN.
// =============================================================================

[Area("Studio")]
[Authorize]
public sealed class TipoReembolsoController : Controller
{
    private const int PorPagina = 50;
    private readonly ApplicationDbContext _db;
    private readonly TipoReembolsoService _svc;
    private readonly BandejaZendesk _bandeja;
    private readonly ColaTipoReembolso _cola;

    public TipoReembolsoController(ApplicationDbContext db, TipoReembolsoService svc, BandejaZendesk bandeja, ColaTipoReembolso cola)
    {
        _db = db; _svc = svc; _bandeja = bandeja; _cola = cola;
    }

    private string Usuario => User.Identity?.Name ?? "anónimo";
    private bool EsAdmin => PermisosNexus.Tiene(User, Funcionalidades.TipoReembolsoAdmin);

    // GET /Studio/TipoReembolso
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var p = await _db.Set<TipoReembolsoParametro>().AsNoTracking().ToDictionaryAsync(x => x.Clave, x => x.Valor, ct);
        var vm = new TipoReembolsoIndexVM
        {
            Lotes = await _db.Set<TipoReembolsoLote>().AsNoTracking().OrderByDescending(l => l.Id).Take(40).ToListAsync(ct),
            EsAdmin = EsAdmin,
            Vista = p.GetValueOrDefault("VISTA_BANDEJA") ?? BandejaZendesk.VistaPorDefecto,
            AutoActivo = p.GetValueOrDefault("AUTO_ACTIVO") == "1",
            AutoMinutos = int.TryParse(p.GetValueOrDefault("AUTO_INTERVALO_MINUTOS"), out var m) ? m : 60,
            AutoLeerOcr = p.GetValueOrDefault("AUTO_LEER_OCR") == "1",
            AutoUsarIa = p.GetValueOrDefault("AUTO_USAR_IA") == "1",
            Categorias = (await _svc.ConfiguracionAsync(ct)).NombreCategoria,
        };
        return View(vm);
    }

    // POST /Studio/TipoReembolso/Lanzar — una corrida sobre la vista o sobre un CSV exportado de ella.
    [HttpPost, ValidateAntiForgeryToken, RequestSizeLimit(20_000_000)]
    public async Task<IActionResult> Lanzar(string fuente, IFormFile? csv, bool leerOcr, bool usarIa, int? cuantos, CancellationToken ct)
    {
        if (!EsAdmin) return Forbid();
        // Vacío = toda la bandeja; si no, solo los primeros N (para probar sin recorrer miles de sobres).
        if (cuantos is int c0) cuantos = Math.Clamp(c0, 1, 10000);
        List<TicketBandeja> tickets; string referencia;
        try
        {
            if (fuente == "CSV")
            {
                if (csv is null || csv.Length == 0) { TempData["Error"] = "Elige el CSV exportado de la vista."; return RedirectToAction(nameof(Index)); }
                await using var s = csv.OpenReadStream();
                tickets = await _bandeja.LeerCsvAsync(s, ct);
                if (cuantos is int n) tickets = tickets.Take(n).ToList();
                referencia = Path.GetFileName(csv.FileName);
            }
            else
            {
                referencia = await _bandeja.VistaAsync(ct);
                tickets = await _bandeja.LeerVistaAsync(referencia, ct, cuantos);
                fuente = "VISTA";
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or HttpRequestException)
        {
            TempData["Error"] = ex.Message;
            return RedirectToAction(nameof(Index));
        }
        if (tickets.Count == 0) { TempData["Error"] = "La bandeja no trae tickets."; return RedirectToAction(nameof(Index)); }
        if (cuantos != null) referencia += $" (primeros {tickets.Count})";
        var id = await _cola.CrearAsync(_db, fuente, referencia, tickets, Usuario, leerOcr, usarIa, ct);
        return RedirectToAction(nameof(Lote), new { id });
    }

    // POST /Studio/TipoReembolso/Detener/5
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Detener(int id, CancellationToken ct)
    {
        if (!EsAdmin) return Forbid();
        await _db.Set<TipoReembolsoLote>().Where(l => l.Id == id && (l.Estado == EstadosLote.EnCola || l.Estado == EstadosLote.Corriendo))
                 .ExecuteUpdateAsync(u => u.SetProperty(l => l.Estado, EstadosLote.Detenido).SetProperty(l => l.Terminado, DateTime.UtcNow)
                                           .SetProperty(l => l.Nota, "Detenida por " + Usuario), ct);
        return RedirectToAction(nameof(Lote), new { id });
    }

    // POST /Studio/TipoReembolso/Automatico — encender/apagar la revisión automática y cada cuánto.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Automatico(bool activo, int minutos, bool leerOcr, bool usarIa, CancellationToken ct)
    {
        if (!EsAdmin) return Forbid();
        minutos = Math.Clamp(minutos, 5, 24 * 60);
        await GuardarParametroAsync("AUTO_ACTIVO", activo ? "1" : "0", ct);
        await GuardarParametroAsync("AUTO_INTERVALO_MINUTOS", minutos.ToString(CultureInfo.InvariantCulture), ct);
        await GuardarParametroAsync("AUTO_LEER_OCR", leerOcr ? "1" : "0", ct);
        await GuardarParametroAsync("AUTO_USAR_IA", usarIa ? "1" : "0", ct);
        await _db.SaveChangesAsync(ct);
        TempData["Aviso"] = activo ? $"La bandeja se revisa sola cada {minutos} minutos." : "Revisión automática apagada.";
        return RedirectToAction(nameof(Index));
    }

    private async Task GuardarParametroAsync(string clave, string valor, CancellationToken ct)
    {
        var p = await _db.Set<TipoReembolsoParametro>().FirstOrDefaultAsync(x => x.Clave == clave, ct);
        if (p is null) { p = new TipoReembolsoParametro { Clave = clave, Valor = valor }; _db.Add(p); }
        else if (p.Valor == valor) return;
        _db.Add(new TipoReembolsoCambio { Tabla = "TipoReembolsoParametro", Clave = clave, Antes = p.Valor == valor ? null : p.Valor, Despues = valor, Usuario = Usuario, FechaHora = DateTime.UtcNow });
        p.Valor = valor; p.ModificadoPor = Usuario; p.Modificado = DateTime.UtcNow;
    }

    // GET /Studio/TipoReembolso/Lote/5?cat=&coincide=&paso=&q=&pagina=
    public async Task<IActionResult> Lote(int id, string? cat, string? coincide, string? paso, string? q, int pagina = 1, CancellationToken ct = default)
    {
        var lote = await _db.Set<TipoReembolsoLote>().AsNoTracking().FirstOrDefaultAsync(l => l.Id == id, ct);
        if (lote is null) return NotFound();
        var consulta = Filtrar(Filas(id), cat, coincide, paso, q);
        var total = await consulta.CountAsync(ct);
        pagina = Math.Clamp(pagina, 1, Math.Max(1, (total + PorPagina - 1) / PorPagina));
        // Chips por tipo: cuentan con los demás filtros puestos, sin el del tipo.
        var conteo = await Filtrar(Filas(id), null, coincide, paso, q)
            .GroupBy(f => f.Error != null ? "ERROR" : f.EvaluacionId == null ? "PENDIENTE" : f.Categoria ?? "REVISION")
            .Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var vm = new TipoReembolsoLoteVM
        {
            ConteoTipo = conteo,
            Lote = lote, Cat = cat, Coincide = coincide, Paso = paso, Q = q, Pagina = pagina, Total = total, PorPagina = PorPagina,
            Filas = await consulta.OrderBy(f => f.Ticket).Skip((pagina - 1) * PorPagina).Take(PorPagina).ToListAsync(ct),
            Categorias = (await _svc.ConfiguracionAsync(ct)).NombreCategoria, EsAdmin = EsAdmin,
        };
        return View(vm);
    }

    // GET /Studio/TipoReembolso/Estado/5 — para la barra de avance mientras corre.
    public async Task<IActionResult> Estado(int id, CancellationToken ct)
    {
        var l = await _db.Set<TipoReembolsoLote>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return l is null ? NotFound() : Json(new { l.Estado, l.Total, l.Procesados, l.PorReglas, l.PorOcr, l.PorIa, l.ParaRevision, l.Errores });
    }

    // GET /Studio/TipoReembolso/Descargar/5 — los mismos filtros de la pantalla; CSV con «;» para el Excel en español.
    public async Task<IActionResult> Descargar(int id, string? cat, string? coincide, string? paso, string? q, CancellationToken ct)
    {
        var lote = await _db.Set<TipoReembolsoLote>().AsNoTracking().FirstOrDefaultAsync(l => l.Id == id, ct);
        if (lote is null) return NotFound();
        var nombres = (await _svc.ConfiguracionAsync(ct)).NombreCategoria;
        string N(string? c) => c is null ? "" : nombres.GetValueOrDefault(c, c);
        var filas = await Filtrar(Filas(id), cat, coincide, paso, q).OrderBy(f => f.Ticket).ToListAsync(ct);
        var sb = new StringBuilder();
        static string C(string? v) => v is null ? "" : v.Contains(';') || v.Contains('"') || v.Contains('\n') ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        sb.AppendLine("Ticket;Sobre;Estado del ticket;Agente;Beneficiario;Valor;Tipo en Zendesk;Tipo según Nexus;Coinciden;Paso;Etapas;Confianza IA;Explicación;Evaluado (hora Ecuador);Error");
        var es = CultureInfo.GetCultureInfo("es-EC");
        foreach (var f in filas)
            sb.AppendLine(string.Join(';', new[]
            {
                f.Ticket.ToString(CultureInfo.InvariantCulture), C(f.NumeroSobre), C(f.EstadoTicket), C(f.Agente), C(f.Beneficiario),
                f.Valor?.ToString("0.00", es) ?? "", N(f.CategoriaZendesk), f.EvaluacionId == null ? "" : f.Categoria == null ? "Para revisión" : N(f.Categoria),
                f.CategoriaZendesk == null || f.EvaluacionId == null ? "" : f.CategoriaZendesk == f.Categoria ? "Sí" : "No",
                C(f.PasoEval), C(f.Etapas), f.IaConfianza?.ToString("P0", es) ?? "", C(f.Explicacion),
                f.FechaHora == null ? "" : HoraEcuador.DeUtc(f.FechaHora.Value).ToString("yyyy-MM-dd HH:mm"), C(f.Error),
            }));
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
        return File(bytes, "text/csv; charset=utf-8", $"tipo-reembolso-corrida-{id}-{HoraEcuador.DeUtc(lote.Creado):yyyy-MM-dd-HHmm}.csv");
    }

    private IQueryable<FilaLote> Filas(int id) =>
        from i in _db.Set<TipoReembolsoLoteItem>().AsNoTracking()
        where i.LoteId == id
        join e0 in _db.Set<TipoReembolsoEvaluacion>().AsNoTracking() on i.EvaluacionId equals (long?)e0.Id into ej
        from e in ej.DefaultIfEmpty()
        select new FilaLote
        {
            Ticket = i.Ticket, NumeroSobre = i.NumeroSobre, EstadoTicket = i.EstadoTicket, Agente = i.Agente, Beneficiario = i.Beneficiario,
            Valor = i.ValorZendesk, CategoriaZendesk = i.CategoriaZendesk, EvaluacionId = i.EvaluacionId, Error = i.Error,
            Categoria = e.Categoria, PasoEval = e.Paso, Explicacion = e.Explicacion, Etapas = e.Etapas, IaConfianza = e.IaConfianza, FechaHora = e.FechaHora,
        };

    private static IQueryable<FilaLote> Filtrar(IQueryable<FilaLote> f, string? cat, string? coincide, string? paso, string? q)
    {
        if (cat == "REVISION") f = f.Where(x => x.EvaluacionId != null && x.Categoria == null);
        else if (!string.IsNullOrEmpty(cat)) f = f.Where(x => x.Categoria == cat);
        if (coincide == "si") f = f.Where(x => x.CategoriaZendesk != null && x.CategoriaZendesk == x.Categoria);
        else if (coincide == "no") f = f.Where(x => x.CategoriaZendesk != null && x.EvaluacionId != null && x.CategoriaZendesk != x.Categoria);
        else if (coincide == "vacio") f = f.Where(x => x.CategoriaZendesk == null);
        if (paso == "error") f = f.Where(x => x.Error != null);
        else if (paso == "pendiente") f = f.Where(x => x.EvaluacionId == null && x.Error == null);
        else if (paso == "R") f = f.Where(x => x.PasoEval != null && (x.PasoEval.StartsWith("0") || x.PasoEval.StartsWith("1") || x.PasoEval.StartsWith("2")));
        else if (!string.IsNullOrEmpty(paso)) f = f.Where(x => x.PasoEval != null && x.PasoEval.StartsWith(paso));
        if (!string.IsNullOrWhiteSpace(q))
        {
            q = q.Trim();
            f = long.TryParse(q, out var t) ? f.Where(x => x.Ticket == t)
              : f.Where(x => x.NumeroSobre == q.ToUpper() || (x.Agente != null && x.Agente.Contains(q)) || (x.Beneficiario != null && x.Beneficiario.Contains(q)));
        }
        return f;
    }

    // GET /Studio/TipoReembolso/Sobre?numero=NA-3083596 — si no tiene evaluación, se evalúa con lo que hay (sin OCR ni IA).
    // Con parcial=true devuelve solo el detalle, para el cajón lateral de la corrida.
    public async Task<IActionResult> Sobre(string numero, bool parcial = false, string? volver = null, CancellationToken ct = default)
    {
        numero = (numero ?? "").Trim().ToUpperInvariant();
        if (numero.Length == 0) return RedirectToAction(nameof(Index));
        if (await _svc.VigenteAsync(numero, ct) is null)
            await _svc.EvaluarAsync(numero, null, "AL_ABRIR", Usuario, false, ct);
        var (ev, rev) = await _svc.HistorialAsync(numero, ct);
        var vm = new TipoReembolsoSobreVM
        {
            NumeroSobre = numero, Evaluaciones = ev, Revisiones = rev, EsAdmin = EsAdmin,
            PuedeRevisar = PermisosNexus.Tiene(User, Funcionalidades.AuditoriaCasos),
            Volver = volver != null && Url.IsLocalUrl(volver) ? volver : null,
            Categorias = (await _svc.ConfiguracionAsync(ct)).NombreCategoria,
            Documentos = await _db.Set<TipoReembolsoDocumento>().AsNoTracking().Where(d => d.NumeroSobre == numero)
                                  .Select(d => new DocumentoLeidoVM(d.Nombre, d.Texto == null ? 0 : d.Texto.Length, d.Error, d.FechaHora)).ToListAsync(ct),
        };
        return parcial ? PartialView("_SobreDetalle", vm) : View(vm);
    }

    /// <summary>Tras recalificar o revisar: a la corrida de donde vino (con el cajón del sobre abierto) o a la página del sobre.</summary>
    private IActionResult VolverA(string numero, string? volver) =>
        volver != null && Url.IsLocalUrl(volver) ? Redirect(volver.Split('#')[0] + "#sobre=" + Uri.EscapeDataString(numero))
                                                 : RedirectToAction(nameof(Sobre), new { numero });

    // POST /Studio/TipoReembolso/Recalificar — corre el embudo de nuevo aunque los datos no hayan cambiado.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Recalificar(string numero, bool leerOcr, bool usarIa, string? volver, CancellationToken ct)
    {
        if (!EsAdmin) return Forbid();
        var r = await _svc.EvaluarConDetalleAsync(numero, null, "RECALIFICAR", Usuario,
                                                  new OpcionesEvaluacion { Forzar = true, LeerOcr = leerOcr, UsarIa = usarIa }, ct);
        TempData[r.Evaluacion is null ? "Error" : "Aviso"] = r.Evaluacion is null ? "El sobre no está en el broker."
            : "Recalificado" + (r.OcrLeidos > 0 ? $", con {r.OcrLeidos} documento(s) leídos" : "") + (r.IaLlamada ? ", con la IA" : "") + ".";
        return VolverA(numero, volver);
    }

    // POST /Studio/TipoReembolso/Revisar — una persona confirma o corrige.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Revisar(long evaluacionId, string numero, string categoria, string? motivo, string? volver, CancellationToken ct)
    {
        if (!PermisosNexus.Tiene(User, Funcionalidades.AuditoriaCasos) && !EsAdmin) return Forbid();
        try
        {
            await _svc.RevisarAsync(evaluacionId, categoria, motivo, Usuario, User.FindFirst("name")?.Value, ct);
            TempData["Aviso"] = "Revisión guardada.";
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { TempData["Error"] = ex.Message; }
        return VolverA(numero, volver);
    }
}

public sealed class FilaLote
{
    public long Ticket { get; set; }
    public string? NumeroSobre { get; set; }
    public string? EstadoTicket { get; set; }
    public string? Agente { get; set; }
    public string? Beneficiario { get; set; }
    public decimal? Valor { get; set; }
    public string? CategoriaZendesk { get; set; }
    public long? EvaluacionId { get; set; }
    public string? Error { get; set; }
    public string? Categoria { get; set; }
    public string? PasoEval { get; set; }
    public string? Explicacion { get; set; }
    public string? Etapas { get; set; }
    public decimal? IaConfianza { get; set; }
    public DateTime? FechaHora { get; set; }
}

public sealed class TipoReembolsoIndexVM
{
    public List<TipoReembolsoLote> Lotes { get; set; } = new();
    public bool EsAdmin { get; set; }
    public string Vista { get; set; } = "";
    public bool AutoActivo { get; set; }
    public int AutoMinutos { get; set; }
    public bool AutoLeerOcr { get; set; }
    public bool AutoUsarIa { get; set; }
    public Dictionary<string, string> Categorias { get; set; } = new();
}

public sealed class TipoReembolsoLoteVM
{
    public TipoReembolsoLote Lote { get; set; } = null!;
    public List<FilaLote> Filas { get; set; } = new();
    public string? Cat { get; set; }
    public string? Coincide { get; set; }
    public string? Paso { get; set; }
    public string? Q { get; set; }
    public int Pagina { get; set; }
    public int Total { get; set; }
    public int PorPagina { get; set; }
    public bool EsAdmin { get; set; }
    public Dictionary<string, string> Categorias { get; set; } = new();
    /// <summary>Tickets por tipo (ERROR, PENDIENTE, REVISION o el código), con los demás filtros.</summary>
    public Dictionary<string, int> ConteoTipo { get; set; } = new();
}

/// <summary>El embudo de una corrida: grande en la corrida (los pasos filtran) o mini en la lista de corridas.</summary>
public sealed class EmbudoVM
{
    public TipoReembolsoLote Lote { get; set; } = null!;
    public bool Mini { get; set; }
    public string? PasoActual { get; set; }
    public Dictionary<string, string?> Ruta { get; set; } = new();
}

public sealed record DocumentoLeidoVM(string Nombre, int Caracteres, string? Error, DateTime FechaHora);

public sealed class TipoReembolsoSobreVM
{
    public string NumeroSobre { get; set; } = "";
    public List<TipoReembolsoEvaluacion> Evaluaciones { get; set; } = new();
    public List<TipoReembolsoRevision> Revisiones { get; set; } = new();
    public List<DocumentoLeidoVM> Documentos { get; set; } = new();
    public bool EsAdmin { get; set; }
    public bool PuedeRevisar { get; set; }
    /// <summary>A dónde volver tras recalificar o revisar (la corrida, cuando se abrió en el cajón).</summary>
    public string? Volver { get; set; }
    public Dictionary<string, string> Categorias { get; set; } = new();
}
