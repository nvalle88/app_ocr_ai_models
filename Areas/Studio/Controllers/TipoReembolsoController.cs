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
//   · Index (quien revisa): los sobres evaluados con su tipo, cuándo empezó, cuándo terminó y por qué; filtros por
//     estado, tipo, cómo se decidió, fechas y agente; paginado en la base; descarga. Sin entrar a corridas.
//   · Corridas (administrador): las corridas con lo que hizo cada una, los topes y la revisión automática.
//   · Lote (administrador): los tickets de una corrida; filtros y paginado en la base; descarga.
//   · Todo sobre pasa por sus documentos (todos los adjuntos de su ticket). Preguntar a la IA lo decide cada tipo.
//   · Sobre: la evaluación vigente, su evidencia, el historial, «Recalificar» y la revisión de una persona.
//   · Errores (administrador): los sobres que no se pudieron clasificar y en qué paso se quedaron; Relanzar
//     (TipoReembolsoController.Errores.cs).
// Ver: cualquiera con Auditoría de Casos o Calidad. Lanzar, detener, recalificar y la revisión automática: TIPO_REEMBOLSO_ADMIN.
// =============================================================================

[Area("Studio")]
[Authorize]
public sealed partial class TipoReembolsoController : Controller
{
    private const int PorPagina = 50;
    /// <summary>La bandeja trae 10 sobres por página: solo la página y los conteos viajan de la base.</summary>
    private const int PorPaginaBandeja = 10;
    private readonly ApplicationDbContext _db;
    private readonly TipoReembolsoService _svc;
    private readonly BandejaZendesk _bandeja;
    private readonly ColaTipoReembolso _cola;
    private readonly app_tramites.Services.Zendesk.ParametrosZendesk _zendesk;
    private readonly EnviosZendeskTipo _envios;
    private readonly ILogger<TipoReembolsoController> _log;

    public TipoReembolsoController(ApplicationDbContext db, TipoReembolsoService svc, BandejaZendesk bandeja, ColaTipoReembolso cola,
                                   app_tramites.Services.Zendesk.ParametrosZendesk zendesk, EnviosZendeskTipo envios, ILogger<TipoReembolsoController> log)
    {
        _db = db; _svc = svc; _bandeja = bandeja; _cola = cola; _zendesk = zendesk; _envios = envios; _log = log;
    }

    private string Usuario => User.Identity?.Name ?? "anónimo";
    // Un permiso por tarea (Funcionalidades.TipoReembolso*); el Administrador los tiene todos.
    private bool PuedeRevisar  => PermisosNexus.Tiene(User, Funcionalidades.TipoReembolsoRevisar);
    private bool PuedeCorridas => PermisosNexus.Tiene(User, Funcionalidades.TipoReembolsoCorridas);
    private bool PuedeReglas   => PermisosNexus.Tiene(User, Funcionalidades.TipoReembolsoReglas);
    private bool PuedeZendesk  => PermisosNexus.Tiene(User, Funcionalidades.TipoReembolsoZendesk);

    // GET /Studio/TipoReembolso?q=&estado=&tipo=A&tipo=B&como=&agente=&desde=&hasta=&pagina=
    // Tipo, cómo y agente son de selección múltiple. Buscar, Limpiar, los chips y el paginado piden solo la lista
    // (cabecera X-Tr-Zonas: trLista): dos consultas —los conteos juntos y la página— y la barra de filtros no se rearma.
    public async Task<IActionResult> Index([FromQuery] FiltroBandeja f, int pagina = 1, CancellationToken ct = default)
    {
        // Al abrir (sin fechas en la dirección): los evaluados en los últimos 15 días. Si se borran las fechas y se busca,
        // llegan vacías y no se filtra por fecha.
        if (!Request.Query.ContainsKey("desde") && !Request.Query.ContainsKey("hasta")) f.PonerFechasPorDefecto();
        var cfg = await _svc.ConfiguracionAsync(ct);
        var conteo = await ContarBandeja(FiltrarBandeja(Bandeja(), f, conEstado: false), ct);
        var total = conteo.TryGetValue(f.Estado ?? "", out var n) ? n : conteo[""];
        pagina = Math.Clamp(pagina, 1, Math.Max(1, (total + PorPaginaBandeja - 1) / PorPaginaBandeja));
        var vm = new BandejaVM
        {
            F = f, Pagina = pagina, Total = total, PorPagina = PorPaginaBandeja, EsAdmin = PuedeCorridas, Categorias = cfg.NombreCategoria,
            PuedeRevisar = PuedeRevisar, Conteo = conteo, PuedeEnviar = PuedeZendesk,
            Filas = await FiltrarBandeja(Bandeja(), f, conEstado: true).OrderByDescending(x => x.Evaluado).ThenBy(x => x.NumeroSobre)
                          .Skip((pagina - 1) * PorPaginaBandeja).Take(PorPaginaBandeja).ToListAsync(ct),
        };
        vm.Envios = await _envios.UltimosAsync(vm.Filas.Select(x => x.NumeroSobre).ToList(), ct);
        if (Request.Headers["X-Tr-Zonas"] == "trLista") return PartialView("_BandejaLista", vm);

        // Solo al abrir la pantalla: las opciones de los filtros.
        vm.Agentes = await _db.Set<TipoReembolsoLoteItem>().AsNoTracking().Where(i => i.Agente != null).Select(i => i.Agente!)
                              .Distinct().OrderBy(a => a).Take(300).ToListAsync(ct);
        foreach (var a in f.Agentes) if (!vm.Agentes.Contains(a)) vm.Agentes.Add(a);
        return View(vm);
    }

    /// <summary>Los cinco conteos de los chips de estado, con los demás filtros puestos, en UNA consulta (COUNT con CASE).</summary>
    private static async Task<Dictionary<string, int>> ContarBandeja(IQueryable<FilaBandeja> q, CancellationToken ct)
    {
        var c = await q.GroupBy(x => 1).Select(g => new
        {
            Todos = g.Count(),
            Revision = g.Count(x => x.RevisionId == null && x.Categoria == null),
            Nexus = g.Count(x => x.RevisionId == null && x.Categoria != null),
            Confirmados = g.Count(x => x.RevisionId != null && x.RevMotor != null && x.RevMotor == x.RevCategoria),
            Corregidos = g.Count(x => x.RevisionId != null && (x.RevMotor == null || x.RevMotor != x.RevCategoria)),
        }).FirstOrDefaultAsync(ct);
        // Sin filas no hay grupo: todo en cero.
        return new()
        {
            [""] = c?.Todos ?? 0, ["revision"] = c?.Revision ?? 0, ["nexus"] = c?.Nexus ?? 0,
            ["confirmados"] = c?.Confirmados ?? 0, ["corregidos"] = c?.Corregidos ?? 0,
        };
    }

    // GET /Studio/TipoReembolso/BandejaCsv — la bandeja con los mismos filtros, CSV con «;» para el Excel en español.
    public async Task<IActionResult> BandejaCsv([FromQuery] FiltroBandeja f, CancellationToken ct)
    {
        var nombres = (await _svc.ConfiguracionAsync(ct)).NombreCategoria;
        string N(string? c) => c is null ? "" : nombres.GetValueOrDefault(c, c);
        var filas = await FiltrarBandeja(Bandeja(), f, conEstado: true).OrderByDescending(x => x.Evaluado).Take(20000).ToListAsync(ct);
        var es = CultureInfo.GetCultureInfo("es-EC");
        static string C(string? v) => v is null ? "" : v.Contains(';') || v.Contains('"') || v.Contains('\n') ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        static string H(DateTime? d) => d == null ? "" : HoraEcuador.DeUtc(d.Value).ToString("yyyy-MM-dd HH:mm");
        var sb = new StringBuilder();
        sb.AppendLine("Sobre;Ticket;Beneficiario;Agente;Estado del ticket;Valor;Tipo;Estado;Cómo se decidió;Confianza;Sugerencia de Nexus;Nexus dijo;Regla de Nexus;Inició;Terminó;Por qué;Revisó");
        foreach (var x in filas)
            sb.AppendLine(string.Join(';', new[]
            {
                C(x.NumeroSobre), x.Ticket?.ToString(CultureInfo.InvariantCulture) ?? "", C(x.Beneficiario), C(x.Agente), C(x.EstadoTicket),
                x.Valor?.ToString("0.00", es) ?? "", N(x.TipoFinal), x.EstadoTexto, x.Como,
                x.RevisionId == null && x.Confianza != null ? x.Confianza.Value.ToString("P0", es) : "",
                x.RevisionId == null && x.Categoria == null ? N(x.Sugerencia) : "",
                N(x.Categoria ?? x.Sugerencia), C(x.Regla == null ? null : ReglaFija.Nombre(x.Regla, nombres)),
                H(x.Inicio), H(x.Termino), C(x.Porque), C(x.RevisoNombre ?? x.RevisoUsuario),
            }));
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
        return File(bytes, "text/csv; charset=utf-8", $"tipo-reembolso-bandeja-{HoraEcuador.DeUtc(DateTime.UtcNow):yyyy-MM-dd-HHmm}.csv");
    }

    /// <summary>Un sobre por fila: su evaluación vigente, su último ticket y su última revisión.</summary>
    /// <remarks>El último ticket y la última revisión van con un OUTER APPLY cada uno (Take(1) + DefaultIfEmpty), no con un
    /// FirstOrDefault por columna: así son columnas de verdad, la consulta es una sola por tabla y los conteos pueden ir en
    /// un solo COUNT(CASE …) (SQL Server no agrega sobre subconsultas).</remarks>
    private IQueryable<FilaBandeja> Bandeja() => Bandeja(_db);

    internal static IQueryable<FilaBandeja> Bandeja(ApplicationDbContext _db) =>
        from e in _db.Set<TipoReembolsoEvaluacion>().AsNoTracking()
        where e.Vigente
        from it in _db.Set<TipoReembolsoLoteItem>().AsNoTracking().Where(i => i.NumeroSobre == e.NumeroSobre)
                      .OrderByDescending(i => i.Id).Take(1).DefaultIfEmpty()
        from rv in _db.Set<TipoReembolsoRevision>().AsNoTracking().Where(r => r.NumeroSobre == e.NumeroSobre)
                      .OrderByDescending(r => r.Id).Take(1).DefaultIfEmpty()
        from en in _db.Set<TipoReembolsoEnvio>().AsNoTracking().Where(x => x.NumeroSobre == e.NumeroSobre)
                      .OrderByDescending(x => x.Id).Take(1).DefaultIfEmpty()
        select new FilaBandeja
        {
            NumeroSobre = e.NumeroSobre, Categoria = e.Categoria, Paso = e.Paso, Explicacion = e.Explicacion, Evaluado = e.FechaHora,
            CategoriaZendesk = e.CategoriaZendesk, IaConfianza = e.IaConfianza, Confianza = e.Confianza, Sugerencia = e.Sugerencia, Regla = e.Regla,
            // Cuándo empezó Nexus con el sobre: su primer «Datos del sobre» de la bitácora; los de antes de la bitácora, su primera evaluación.
            Inicio = _db.Set<TipoReembolsoPaso>().Where(p => p.NumeroSobre == e.NumeroSobre && p.Paso == PasosBitacora.Sobre).Min(p => (DateTime?)p.Inicio)
                     ?? _db.Set<TipoReembolsoEvaluacion>().Where(x => x.NumeroSobre == e.NumeroSobre).Min(x => x.FechaHora),
            Ticket = it != null ? it.Ticket : e.TicketZendesk, Beneficiario = it!.Beneficiario, Agente = it.Agente, EstadoTicket = it.EstadoTicket, Valor = it.ValorZendesk,
            RevisionId = rv != null ? rv.Id : null, RevCategoria = rv!.Categoria, RevMotor = rv.CategoriaMotor, RevMotivo = rv.Motivo,
            RevisoUsuario = rv.Usuario, RevisoNombre = rv.Nombre, Revisado = rv != null ? rv.FechaHora : null,
            EnvioEstado = en != null ? en.Estado : null,
        };

    private static IQueryable<FilaBandeja> FiltrarEstado(IQueryable<FilaBandeja> q, string? estado) => estado switch
    {
        "revision" => q.Where(x => x.RevisionId == null && x.Categoria == null),
        "nexus" => q.Where(x => x.RevisionId == null && x.Categoria != null),
        "confirmados" => q.Where(x => x.RevisionId != null && x.RevMotor != null && x.RevMotor == x.RevCategoria),
        "corregidos" => q.Where(x => x.RevisionId != null && (x.RevMotor == null || x.RevMotor != x.RevCategoria)),
        _ => q,
    };

    internal static IQueryable<FilaBandeja> FiltrarBandeja(IQueryable<FilaBandeja> q, FiltroBandeja f, bool conEstado)
    {
        if (conEstado) q = FiltrarEstado(q, f.Estado);
        // Selección múltiple: el sobre pasa si cumple cualquiera de lo marcado en cada filtro.
        var tipos = f.Tipos;
        if (tipos.Count > 0) q = q.Where(x => tipos.Contains(x.RevisionId != null ? x.RevCategoria! : x.Categoria!));
        var como = f.Comos;
        if (como.Count > 0)
        {
            bool datos = como.Contains("datos"), docs = como.Contains("documentos"), ia = como.Contains("ia"), persona = como.Contains("persona");
            q = q.Where(x => (persona && x.RevisionId != null)
                          || (x.RevisionId == null && x.Categoria != null
                              && ((datos && (x.Paso.StartsWith("0") || x.Paso.StartsWith("1") || x.Paso.StartsWith("2")))
                                  || (docs && x.Paso.StartsWith("3")) || (ia && x.Paso.StartsWith("4")))));
        }
        switch (f.Zendesk)
        {
            case "coincide": q = q.Where(x => x.CategoriaZendesk != null && x.CategoriaZendesk == (x.RevisionId != null ? x.RevCategoria : x.Categoria)); break;
            case "distinto": q = q.Where(x => x.CategoriaZendesk != null && (x.RevisionId != null ? x.RevCategoria : x.Categoria) != null
                                             && x.CategoriaZendesk != (x.RevisionId != null ? x.RevCategoria : x.Categoria)); break;
            case "vacio": q = q.Where(x => x.CategoriaZendesk == null); break;
        }
        // El envío a Zendesk: lo último que se mandó del sobre. «Sin enviar» = nunca, o se canceló.
        switch (f.Envio)
        {
            case "sin": q = q.Where(x => x.EnvioEstado == null || x.EnvioEstado == EstadoEnvio.Cancelado); break;
            case "cola": q = q.Where(x => x.EnvioEstado == EstadoEnvio.Pendiente || x.EnvioEstado == EstadoEnvio.Fallido); break;
            case "escrito": q = q.Where(x => x.EnvioEstado == EstadoEnvio.Escrito); break;
            case "omitido": q = q.Where(x => x.EnvioEstado == EstadoEnvio.Omitido); break;
        }
        // Fechas en hora de Ecuador, sobre la última evaluación. Al buscar un sobre o un ticket no se miran: se busca ese.
        var buscaUno = f.BuscaUno;
        if (!buscaUno && f.Desde is DateTime d) { var u = HoraEcuador.AUtc(d.Date); q = q.Where(x => x.Evaluado >= u); }
        if (!buscaUno && f.Hasta is DateTime h) { var u = HoraEcuador.AUtc(h.Date.AddDays(1)); q = q.Where(x => x.Evaluado < u); }
        var agentes = f.Agentes;
        if (agentes.Count > 0) q = q.Where(x => x.Agente != null && agentes.Contains(x.Agente));
        if (!string.IsNullOrWhiteSpace(f.Q))
        {
            var t = f.Q.Trim();
            q = long.TryParse(t, out var n) ? q.Where(x => x.Ticket == n)
              : q.Where(x => x.NumeroSobre == t.ToUpper() || (x.Beneficiario != null && x.Beneficiario.Contains(t)));
        }
        return q;
    }

    // GET /Studio/TipoReembolso/Corridas — solo el administrador: cómo van las corridas.
    public async Task<IActionResult> Corridas(CancellationToken ct)
    {
        if (!PuedeCorridas) return Forbid();
        var p = await _db.Set<TipoReembolsoParametro>().AsNoTracking().ToDictionaryAsync(x => x.Clave, x => x.Valor, ct);
        var vm = new TipoReembolsoIndexVM
        {
            Lotes = await _db.Set<TipoReembolsoLote>().AsNoTracking().OrderByDescending(l => l.Id).Take(40).ToListAsync(ct),
            EsAdmin = PuedeCorridas,
            Vista = p.GetValueOrDefault("VISTA_BANDEJA") ?? BandejaZendesk.VistaPorDefecto,
            AutoActivo = p.GetValueOrDefault("AUTO_ACTIVO") == "1",
            AutoMinutos = int.TryParse(p.GetValueOrDefault("AUTO_INTERVALO_MINUTOS"), out var m) ? m : 60,
            IaPrendida = p.GetValueOrDefault(TipoReembolsoReglasController.IaClave) == "1",
            Categorias = (await _svc.ConfiguracionAsync(ct)).NombreCategoria,
            Topes = TipoReembolsoReglasController.Topes.Select(k => (k, p.GetValueOrDefault(k))).ToList(),
            Tipos = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().Where(c => c.Activa).OrderBy(c => c.Orden).ToListAsync(ct),
        };
        return View(vm);
    }

    // POST /Studio/TipoReembolso/Lanzar — una corrida sobre la vista o sobre un CSV exportado de ella.
    [HttpPost, ValidateAntiForgeryToken, RequestSizeLimit(20_000_000)]
    public async Task<IActionResult> Lanzar(string fuente, IFormFile? csv, int? cuantos, CancellationToken ct)
    {
        if (!PuedeCorridas) return Forbid();
        // Vacío = toda la bandeja; si no, solo los primeros N (para probar sin recorrer miles de sobres).
        if (cuantos is int c0) cuantos = Math.Clamp(c0, 1, 10000);
        if (fuente != "CSV")
        {
            // La bandeja se lee por detrás, en la cola: son miles de tickets y no caben en el tiempo de una página.
            var vista = await _bandeja.VistaAsync(ct);
            var nuevo = await ColaTipoReembolso.AnotarAsync(_db, "VISTA", vista, cuantos, Usuario, true, await IaPrendidaAsync(ct), ct);
            _cola.Encolar(nuevo);
            return RedirectToAction(nameof(Lote), new { id = nuevo });
        }
        List<TicketBandeja> tickets; string referencia;
        try
        {
            if (csv is null || csv.Length == 0) { TempData["Error"] = "Elige el CSV exportado de la vista."; return RedirectToAction(nameof(Corridas)); }
            await using var s = csv.OpenReadStream();
            tickets = await _bandeja.LeerCsvAsync(s, ct);
            if (cuantos is int n) tickets = tickets.Take(n).ToList();
            referencia = Path.GetFileName(csv.FileName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or HttpRequestException)
        {
            TempData["Error"] = ex.Message;
            return RedirectToAction(nameof(Corridas));
        }
        if (tickets.Count == 0) { TempData["Error"] = "La bandeja no trae tickets."; return RedirectToAction(nameof(Corridas)); }
        if (cuantos != null) referencia += $" (primeros {tickets.Count})";
        // Documentos e IA: cada tipo dice si los usa; la corrida los permite y respeta los topes.
        var id = await _cola.CrearAsync(_db, fuente, referencia, tickets, Usuario, true, await IaPrendidaAsync(ct), ct);
        return RedirectToAction(nameof(Lote), new { id });
    }

    // POST /Studio/TipoReembolso/Detener/5
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Detener(int id, CancellationToken ct)
    {
        if (!PuedeCorridas) return Forbid();
        await _db.Set<TipoReembolsoLote>().Where(l => l.Id == id && (l.Estado == EstadosLote.EnCola || l.Estado == EstadosLote.Corriendo))
                 .ExecuteUpdateAsync(u => u.SetProperty(l => l.Estado, EstadosLote.Detenido).SetProperty(l => l.Terminado, DateTime.UtcNow)
                                           .SetProperty(l => l.Nota, "Detenida por " + Usuario), ct);
        return RedirectToAction(nameof(Lote), new { id });
    }

    // POST /Studio/TipoReembolso/Automatico — encender/apagar la revisión automática y cada cuánto.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Automatico(bool activo, int minutos, bool usarIa, CancellationToken ct)
    {
        if (!PuedeCorridas) return Forbid();
        minutos = Math.Clamp(minutos, 5, 24 * 60);
        await GuardarParametroAsync("AUTO_ACTIVO", activo ? "1" : "0", ct);
        await GuardarParametroAsync("AUTO_INTERVALO_MINUTOS", minutos.ToString(CultureInfo.InvariantCulture), ct);
        await GuardarParametroAsync("AUTO_LEER_OCR", "1", ct);   // los documentos se leen siempre
        // La IA solo cambia si la persona la marcó o desmarcó aquí: guardar el intervalo ya no la prende sola.
        await GuardarParametroAsync(TipoReembolsoReglasController.IaClave, usarIa ? "1" : "0", ct);
        await _db.SaveChangesAsync(ct);
        var ia = usarIa ? "preguntando a la IA lo que no deciden los documentos" : "sin IA: lo que no deciden los documentos va para revisión";
        TempData["Aviso"] = activo ? $"La bandeja se revisa sola cada {minutos} minutos, {ia}." : $"Revisión automática apagada. Las corridas a mano van {ia}.";
        return RedirectToAction(nameof(Corridas));
    }

    private async Task<bool> IaPrendidaAsync(CancellationToken ct) =>
        await _db.Set<TipoReembolsoParametro>().AsNoTracking().AnyAsync(x => x.Clave == TipoReembolsoReglasController.IaClave && x.Valor == "1", ct);

    private async Task GuardarParametroAsync(string clave, string valor, CancellationToken ct)
    {
        var p = await _db.Set<TipoReembolsoParametro>().FirstOrDefaultAsync(x => x.Clave == clave, ct);
        if (p is null) { p = new TipoReembolsoParametro { Clave = clave, Valor = valor }; _db.Add(p); }
        else if (p.Valor == valor) return;
        _db.Add(new TipoReembolsoCambio { Tabla = "TipoReembolsoParametro", Clave = clave, Antes = p.Valor == valor ? null : p.Valor, Despues = valor, Usuario = Usuario, FechaHora = DateTime.UtcNow });
        p.Valor = valor; p.ModificadoPor = Usuario; p.Modificado = DateTime.UtcNow;
    }

    // GET /Studio/TipoReembolso/Lote/5?cat=&paso=&q=&pagina=
    public async Task<IActionResult> Lote(int id, string? cat, string? paso, string? q, int pagina = 1, CancellationToken ct = default)
    {
        if (!PuedeCorridas) return Forbid();
        var lote = await _db.Set<TipoReembolsoLote>().AsNoTracking().FirstOrDefaultAsync(l => l.Id == id, ct);
        if (lote is null) return NotFound();
        var consulta = Filtrar(Filas(_db, id), cat, paso, q);
        var total = await consulta.CountAsync(ct);
        pagina = Math.Clamp(pagina, 1, Math.Max(1, (total + PorPagina - 1) / PorPagina));
        // Chips por tipo: cuentan con los demás filtros puestos, sin el del tipo.
        var conteo = await Filtrar(Filas(_db, id), null, paso, q)
            .GroupBy(f => f.Error != null ? "ERROR" : f.EvaluacionId == null ? "PENDIENTE" : f.Categoria ?? "REVISION")
            .Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var vm = new TipoReembolsoLoteVM
        {
            ConteoTipo = conteo,
            Lote = lote, Cat = cat, Paso = paso, Q = q, Pagina = pagina, Total = total, PorPagina = PorPagina,
            Filas = await consulta.OrderBy(f => f.Ticket).Skip((pagina - 1) * PorPagina).Take(PorPagina).ToListAsync(ct),
            Categorias = (await _svc.ConfiguracionAsync(ct)).NombreCategoria, EsAdmin = PuedeCorridas, PuedeEnviar = PuedeZendesk,
        };
        // Lo último que se mandó a Zendesk de cada sobre de la página.
        vm.Envios = await _envios.UltimosAsync(vm.Filas.Where(f => f.NumeroSobre != null).Select(f => f.NumeroSobre!).ToList(), ct);
        return View(vm);
    }

    // GET /Studio/TipoReembolso/Estado/5 — para la barra de avance mientras corre.
    public async Task<IActionResult> Estado(int id, CancellationToken ct)
    {
        if (!PuedeCorridas) return Forbid();
        var l = await _db.Set<TipoReembolsoLote>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return l is null ? NotFound() : Json(new { l.Estado, l.Total, l.Procesados, l.PorReglas, l.PorOcr, l.PorIa, l.ParaRevision, l.Errores });
    }

    // GET /Studio/TipoReembolso/Descargar/5 — los mismos filtros de la pantalla; CSV con «;» para el Excel en español.
    public async Task<IActionResult> Descargar(int id, string? cat, string? paso, string? q, CancellationToken ct)
    {
        if (!PuedeCorridas) return Forbid();
        var lote = await _db.Set<TipoReembolsoLote>().AsNoTracking().FirstOrDefaultAsync(l => l.Id == id, ct);
        if (lote is null) return NotFound();
        var nombres = (await _svc.ConfiguracionAsync(ct)).NombreCategoria;
        string N(string? c) => c is null ? "" : nombres.GetValueOrDefault(c, c);
        var filas = await Filtrar(Filas(_db, id), cat, paso, q).OrderBy(f => f.Ticket).ToListAsync(ct);
        var sb = new StringBuilder();
        static string C(string? v) => v is null ? "" : v.Contains(';') || v.Contains('"') || v.Contains('\n') ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        sb.AppendLine("Ticket;Sobre;Estado del ticket;Agente;Beneficiario;Valor;Tipo según Nexus;Paso;Etapas;Confianza IA;Explicación;Evaluado (hora Ecuador);Error");
        var es = CultureInfo.GetCultureInfo("es-EC");
        foreach (var f in filas)
            sb.AppendLine(string.Join(';', new[]
            {
                f.Ticket.ToString(CultureInfo.InvariantCulture), C(f.NumeroSobre), C(f.EstadoTicket), C(f.Agente), C(f.Beneficiario),
                f.Valor?.ToString("0.00", es) ?? "", f.EvaluacionId == null ? "" : f.Categoria == null ? "Para revisión" : N(f.Categoria),
                C(f.PasoEval), C(f.Etapas), f.IaConfianza?.ToString("P0", es) ?? "", C(f.Explicacion),
                f.FechaHora == null ? "" : HoraEcuador.DeUtc(f.FechaHora.Value).ToString("yyyy-MM-dd HH:mm"), C(f.Error),
            }));
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
        return File(bytes, "text/csv; charset=utf-8", $"tipo-reembolso-corrida-{id}-{HoraEcuador.DeUtc(lote.Creado):yyyy-MM-dd-HHmm}.csv");
    }

    /// <summary>Los tickets de una corrida con su evaluación. También la usa «Enviar a Zendesk» para los de un filtro.</summary>
    internal static IQueryable<FilaLote> Filas(ApplicationDbContext db, int id) =>
        from i in db.Set<TipoReembolsoLoteItem>().AsNoTracking()
        where i.LoteId == id
        join e0 in db.Set<TipoReembolsoEvaluacion>().AsNoTracking() on i.EvaluacionId equals (long?)e0.Id into ej
        from e in ej.DefaultIfEmpty()
        select new FilaLote
        {
            Ticket = i.Ticket, NumeroSobre = i.NumeroSobre, EstadoTicket = i.EstadoTicket, Agente = i.Agente, Beneficiario = i.Beneficiario,
            Valor = i.ValorZendesk, CategoriaZendesk = i.CategoriaZendesk, EvaluacionId = i.EvaluacionId, Error = i.Error,
            Categoria = e.Categoria, PasoEval = e.Paso, Explicacion = e.Explicacion, Etapas = e.Etapas, IaConfianza = e.IaConfianza, FechaHora = e.FechaHora,
        };

    internal static IQueryable<FilaLote> Filtrar(IQueryable<FilaLote> f, string? cat, string? paso, string? q)
    {
        if (cat == "REVISION") f = f.Where(x => x.EvaluacionId != null && x.Categoria == null);
        else if (!string.IsNullOrEmpty(cat)) f = f.Where(x => x.Categoria == cat);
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
        var cfg = await _svc.ConfiguracionAsync(ct);
        var vm = new TipoReembolsoSobreVM
        {
            NumeroSobre = numero, Evaluaciones = ev, Revisiones = rev, PuedeRecalificar = PuedeReglas, PuedeVerEnvios = PuedeZendesk,
            PuedeRevisar = PuedeRevisar,
            Volver = volver != null && Url.IsLocalUrl(volver) ? volver : null,
            Categorias = cfg.NombreCategoria,
            Activos = cfg.NombreCategoria.Keys.Where(cfg.Activo).ToHashSet(StringComparer.Ordinal),
            Documentos = await DocumentosLeidosAsync(numero, ct),
            Error = await _db.Set<TipoReembolsoError>().AsNoTracking().FirstOrDefaultAsync(e => e.NumeroSobre == numero, ct),
            PuedeRelanzar = PuedeCorridas,
            Envio = await _db.Set<TipoReembolsoEnvio>().AsNoTracking().Where(e => e.NumeroSobre == numero).OrderByDescending(e => e.Id).FirstOrDefaultAsync(ct),
            Pasos = await PasosAsync(numero, ct),
            RaizZendesk = await _zendesk.RaizAsync(app_tramites.Services.Zendesk.ParametrosZendesk.Reembolso, ct),
        };
        // En qué estado estaba el ticket la última vez que una corrida lo trajo: si está cerrado, ya no se le puede mandar el tipo.
        var ult = await (from i in _db.Set<TipoReembolsoLoteItem>().AsNoTracking()
                         join l in _db.Set<TipoReembolsoLote>().AsNoTracking() on i.LoteId equals l.Id
                         where i.NumeroSobre == numero && i.EstadoTicket != null
                         orderby i.Id descending
                         select new { i.EstadoTicket, l.Creado }).FirstOrDefaultAsync(ct);
        if (ult != null) { vm.EstadoTicket = ult.EstadoTicket; vm.EstadoVisto = ult.Creado; }
        // Quien puede mandar el tipo a Zendesk ve el estado de ahora: una corrida vieja puede decir «Abierto» de un ticket
        // que ya se cerró, y entonces el botón llevaría a «no se puede». Un solo ticket, con tope de 4 segundos.
        if (vm.PuedeVerEnvios && ev.FirstOrDefault(e => e.Vigente)?.TicketZendesk is long tk
            && await _envios.LeerTicketAsync(tk, ct) is { Estado: not null } ahora)
        {
            vm.EstadoTicket = ahora.Estado; vm.EstadoVisto = DateTime.UtcNow; vm.EstadoAhora = true;
        }
        return parcial ? PartialView("_SobreDetalle", vm) : View(vm);
    }

    /// <summary>
    /// La bitácora del sobre. Los datos de cada paso se ven ahí mismo, al desplegarlos: la foto del ticket como tabla y lo
    /// que se le mandó a la IA como texto.
    /// </summary>
    private async Task<List<PasoVM>> PasosAsync(string numero, CancellationToken ct)
    {
        try
        {
            var filas = await _db.Set<TipoReembolsoPaso>().AsNoTracking().Where(p => p.NumeroSobre == numero)
                                 .OrderBy(p => p.Inicio).ThenBy(p => p.Id).Take(500)
                                 .Select(p => new
                                 {
                                     p.Id, p.Paso, p.Detalle, p.Resultado, p.Inicio, p.Fin, p.LoteId, p.Usuario, p.Respuesta,
                                     Datos = p.Paso == PasosBitacora.Sobre || p.Paso == PasosBitacora.Ia ? p.Datos : null,
                                 })
                                 .ToListAsync(ct);
            var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().ToListAsync(ct);
            string? NombreTipo(string t) => BandejaZendesk.CodigoDeTexto(t, cats) is string cod ? cats.First(c => c.Codigo == cod).Nombre : null;
            return filas.Select(p => new PasoVM(p.Id, p.Paso, p.Detalle, p.Resultado, p.Inicio, p.Fin, p.LoteId, p.Usuario, p.Respuesta,
                                                p.Paso == PasosBitacora.Sobre ? SobreZendesk.FotoLegible(p.Datos, NombreTipo) : null,
                                                p.Paso == PasosBitacora.Ia ? p.Datos : null))
                        .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Sin la tabla (script TipoReembolso08 todavía no corrido) el sobre se ve igual, sin su bitácora.
            _log.LogWarning(ex, "No se pudo leer la bitácora del sobre {Sobre}.", numero);
            return new();
        }
    }

    /// <summary>
    /// Los documentos del sobre con lo que salió de cada uno. Las filas viejas, sin número de adjunto (leídas antes de que se
    /// leyeran todos los adjuntos del ticket), salen solo mientras el sobre no tenga ninguna nueva.
    /// </summary>
    private async Task<List<DocumentoLeidoVM>> DocumentosLeidosAsync(string numero, CancellationToken ct)
    {
        var filas = await _db.Set<TipoReembolsoDocumento>().AsNoTracking().Where(d => d.NumeroSobre == numero).OrderBy(d => d.Id)
                             .Select(d => new { d.AdjuntoId, Vm = new DocumentoLeidoVM(d.Nombre, d.Texto == null ? 0 : d.Texto.Length, d.Error, d.FechaHora, d.Intentos) })
                             .ToListAsync(ct);
        if (filas.Any(f => f.AdjuntoId != null)) filas = filas.Where(f => f.AdjuntoId != null).ToList();
        return filas.Select(f => f.Vm).ToList();
    }

    /// <summary>Tras recalificar o revisar: a la corrida de donde vino (con el cajón del sobre abierto) o a la página del sobre.</summary>
    private IActionResult VolverA(string numero, string? volver) =>
        volver != null && Url.IsLocalUrl(volver) ? Redirect(volver.Split('#')[0] + "#sobre=" + Uri.EscapeDataString(numero))
                                                 : RedirectToAction(nameof(Sobre), new { numero });

    // POST /Studio/TipoReembolso/Recalificar — corre el embudo de nuevo aunque los datos no hayan cambiado.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Recalificar(string numero, string? volver, CancellationToken ct)
    {
        if (!PuedeReglas) return Forbid();
        var r = await _svc.EvaluarConDetalleAsync(numero, null, "RECALIFICAR", Usuario,
                                                  new OpcionesEvaluacion { Forzar = true, ReleerDocumentos = true, LeerOcr = true, UsarIa = true }, ct);
        TempData[r.Evaluacion is null ? "Error" : "Aviso"] = r.Evaluacion is null ? r.ErrorMensaje ?? "No se pudo evaluar el sobre."
            : "Recalificado" + (r.OcrLeidos > 0 ? $", con {r.OcrLeidos} documento(s) leídos" : "") + (r.IaLlamada ? ", con la IA" : "") + ".";
        return VolverA(numero, volver);
    }

    // POST /Studio/TipoReembolso/Revisar — una persona confirma o corrige.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Revisar(long evaluacionId, string numero, string categoria, string? motivo, string? volver, CancellationToken ct)
    {
        if (!PuedeRevisar) return Forbid();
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
    /// <summary>El interruptor de la IA: apagado, ninguna corrida le pregunta.</summary>
    public bool IaPrendida { get; set; }
    public int AutoMinutos { get; set; }
    public Dictionary<string, string> Categorias { get; set; } = new();
    public List<(string Clave, string? Valor)> Topes { get; set; } = new();
    public List<TipoReembolsoCategoria> Tipos { get; set; } = new();
}

public sealed class FiltroBandeja
{
    public string? Q { get; set; }
    public string? Estado { get; set; }
    /// <summary>Selección múltiple: ?tipo=A&amp;tipo=B. Lo mismo cómo y agente.</summary>
    public List<string> Tipo { get; set; } = new();
    public List<string> Como { get; set; } = new();
    public List<string> Agente { get; set; } = new();
    public string? Zendesk { get; set; }
    /// <summary>El último envío a Zendesk: sin (nunca o cancelado) | cola | escrito | omitido.</summary>
    public string? Envio { get; set; }
    public DateTime? Desde { get; set; }
    public DateTime? Hasta { get; set; }

    /// <summary>Al abrir la bandeja: los evaluados en los últimos días.</summary>
    public const int DiasPorDefecto = 15;
    public void PonerFechasPorDefecto()
    {
        var hoy = HoraEcuador.DeUtc(DateTime.UtcNow).Date;
        Desde = hoy.AddDays(-DiasPorDefecto); Hasta = hoy;
    }

    /// <summary>Busca un sobre (NA-…) o un ticket: las fechas no cuentan, para que siempre aparezca.</summary>
    public bool BuscaUno => Q?.Trim() is { Length: > 0 } t && (long.TryParse(t, out _) || t.StartsWith("NA-", StringComparison.OrdinalIgnoreCase));

    /// <summary>El filtro que viene en una consulta como la de <see cref="Qs(int)"/> (la vista previa del envío lo recibe así).</summary>
    public static FiltroBandeja DeQs(string? qs)
    {
        var p = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(qs ?? "");
        string? U(string k) => p.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v.ToString()) ? v.ToString().Trim() : null;
        List<string> V(string k) => p.TryGetValue(k, out var v) ? v.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim()).ToList() : new();
        DateTime? D(string k) => DateTime.TryParseExact(U(k), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
        return new()
        {
            Q = U("q"), Estado = U("estado"), Tipo = V("tipo"), Como = V("como"), Agente = V("agente"), Zendesk = U("zendesk"), Envio = U("envio"),
            Desde = D("desde"), Hasta = D("hasta"),
        };
    }

    private static List<string> Puestos(List<string>? v) =>
        (v ?? new()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.Ordinal).ToList();
    public List<string> Tipos => Puestos(Tipo);
    public List<string> Comos => Puestos(Como);
    public List<string> Agentes => Puestos(Agente);

    public bool Hay => !string.IsNullOrWhiteSpace(Q) || Estado != null || Tipos.Count > 0 || Comos.Count > 0 || Zendesk != null || Envio != null
                       || Desde != null || Hasta != null || Agentes.Count > 0;

    /// <summary>La consulta de estos filtros (solo los puestos), con otra página u otro estado: «?q=…&amp;tipo=A&amp;tipo=B».</summary>
    public string Qs(int pagina = 1) => Qs(Estado, pagina);
    public string Qs(string? estado, int pagina = 1)
    {
        var p = new List<KeyValuePair<string, string>>();
        void Pon(string k, string? v) { if (!string.IsNullOrWhiteSpace(v)) p.Add(new(k, v.Trim())); }
        Pon("q", Q); Pon("estado", estado);
        foreach (var v in Tipos) Pon("tipo", v);
        foreach (var v in Comos) Pon("como", v);
        foreach (var v in Agentes) Pon("agente", v);
        Pon("zendesk", Zendesk); Pon("envio", Envio); Pon("desde", Desde?.ToString("yyyy-MM-dd")); Pon("hasta", Hasta?.ToString("yyyy-MM-dd"));
        if (pagina > 1) Pon("pagina", pagina.ToString(CultureInfo.InvariantCulture));
        return new Microsoft.AspNetCore.Http.Extensions.QueryBuilder(p).ToString();
    }
}

public sealed class FilaBandeja
{
    public string NumeroSobre { get; set; } = "";
    /// <summary>Estado del último envío a Zendesk del sobre (null = nunca se envió).</summary>
    public string? EnvioEstado { get; set; }
    public string? Categoria { get; set; }
    public string Paso { get; set; } = "";
    public string? Explicacion { get; set; }
    public DateTime Evaluado { get; set; }
    public DateTime Inicio { get; set; }
    public string? CategoriaZendesk { get; set; }
    public decimal? IaConfianza { get; set; }
    /// <summary>% de la regla que decidió o, si va a revisión, de la sugerencia (null = sin medir).</summary>
    public decimal? Confianza { get; set; }
    public string? Sugerencia { get; set; }
    public string? Regla { get; set; }
    public long? Ticket { get; set; }
    public string? Beneficiario { get; set; }
    public string? Agente { get; set; }
    public string? EstadoTicket { get; set; }
    public decimal? Valor { get; set; }
    public long? RevisionId { get; set; }
    public string? RevCategoria { get; set; }
    public string? RevMotor { get; set; }
    public string? RevMotivo { get; set; }
    public string? RevisoUsuario { get; set; }
    public string? RevisoNombre { get; set; }
    public DateTime? Revisado { get; set; }

    public string? TipoFinal => RevisionId != null ? RevCategoria : Categoria;
    public DateTime? Termino => Revisado ?? (Categoria != null ? Evaluado : null);
    public string? Porque => RevisionId != null ? (string.IsNullOrWhiteSpace(RevMotivo) ? "Lo decidió una persona." : RevMotivo) : Explicacion;
    public string Estado => RevisionId == null ? (Categoria == null ? "revision" : "nexus") : RevMotor != null && RevMotor == RevCategoria ? "confirmados" : "corregidos";
    public string EstadoTexto => Estado switch { "revision" => "Para revisión", "nexus" => "Decidido por Nexus", "confirmados" => "Confirmado", _ => "Corregido" };
    public string Como => RevisionId != null ? "Una persona" : Categoria == null ? "" : Paso.StartsWith('3') ? "Documentos" : Paso.StartsWith('4') ? "IA" : "Datos del sobre";
}

public sealed class BandejaVM
{
    public FiltroBandeja F { get; set; } = new();
    public List<FilaBandeja> Filas { get; set; } = new();
    public Dictionary<string, int> Conteo { get; set; } = new();
    public List<string> Agentes { get; set; } = new();
    public int Pagina { get; set; }
    public int Total { get; set; }
    public int PorPagina { get; set; }
    public bool EsAdmin { get; set; }
    public bool PuedeRevisar { get; set; }
    /// <summary>Puede mandar el tipo a Zendesk: la bandeja muestra las casillas y «Enviar…».</summary>
    public bool PuedeEnviar { get; set; }
    /// <summary>Lo último que se mandó a Zendesk de cada sobre de la página.</summary>
    public Dictionary<string, TipoReembolsoEnvio> Envios { get; set; } = new();
    public Dictionary<string, string> Categorias { get; set; } = new();
}

/// <summary>Un filtro de selección múltiple (Views/Shared/_FiltroMultiple): nombre del campo en la URL, título, texto sin
/// selección, opciones (valor, texto) y lo marcado.</summary>
public sealed record FiltroMultipleVM(string Nombre, string Titulo, string Vacio,
                                      IEnumerable<(string Valor, string Texto)> Opciones, IReadOnlyCollection<string> Puestos);

public sealed class TipoReembolsoLoteVM
{
    public TipoReembolsoLote Lote { get; set; } = null!;
    public List<FilaLote> Filas { get; set; } = new();
    public string? Cat { get; set; }
    public string? Paso { get; set; }
    public string? Q { get; set; }
    public int Pagina { get; set; }
    public int Total { get; set; }
    public int PorPagina { get; set; }
    public bool EsAdmin { get; set; }
    public Dictionary<string, string> Categorias { get; set; } = new();
    /// <summary>Tickets por tipo (ERROR, PENDIENTE, REVISION o el código), con los demás filtros.</summary>
    public Dictionary<string, int> ConteoTipo { get; set; } = new();
    /// <summary>Puede mandar el tipo a Zendesk (marcar y enviar).</summary>
    public bool PuedeEnviar { get; set; }
    /// <summary>El último envío a Zendesk de cada sobre de la página.</summary>
    public Dictionary<string, TipoReembolsoEnvio> Envios { get; set; } = new();
}

/// <summary>El embudo de una corrida: grande en la corrida (los pasos filtran) o mini en la lista de corridas.</summary>
public sealed class EmbudoVM
{
    public TipoReembolsoLote Lote { get; set; } = null!;
    public bool Mini { get; set; }
    public string? PasoActual { get; set; }
    public Dictionary<string, string?> Ruta { get; set; } = new();
}

public sealed record DocumentoLeidoVM(string Nombre, int Caracteres, string? Error, DateTime FechaHora, int Intentos = 1);

public sealed class TipoReembolsoSobreVM
{
    public string NumeroSobre { get; set; } = "";
    public List<TipoReembolsoEvaluacion> Evaluaciones { get; set; } = new();
    public List<TipoReembolsoRevision> Revisiones { get; set; } = new();
    public List<DocumentoLeidoVM> Documentos { get; set; } = new();
    public bool PuedeRecalificar { get; set; }
    public bool PuedeVerEnvios { get; set; }
    public bool PuedeRevisar { get; set; }
    /// <summary>A dónde volver tras recalificar o revisar (la corrida, cuando se abrió en el cajón).</summary>
    public string? Volver { get; set; }
    public Dictionary<string, string> Categorias { get; set; } = new();
    /// <summary>Los tipos prendidos: solo esos deciden.</summary>
    public HashSet<string> Activos { get; set; } = new();
    /// <summary>El último envío del tipo a Zendesk de este sobre (si hubo).</summary>
    public TipoReembolsoEnvio? Envio { get; set; }
    /// <summary>Si la última evaluación falló: en qué paso, por qué y cuántas veces.</summary>
    public TipoReembolsoError? Error { get; set; }
    public bool PuedeRelanzar { get; set; }
    /// <summary>La bitácora: cada paso con su hora de inicio y de fin.</summary>
    public List<PasoVM> Pasos { get; set; } = new();
    /// <summary>Para el enlace al ticket (null = sin enlace).</summary>
    public string? RaizZendesk { get; set; }
    /// <summary>Estado del ticket según la última corrida que lo trajo, y cuándo fue (UTC).</summary>
    public string? EstadoTicket { get; set; }
    public DateTime? EstadoVisto { get; set; }
    /// <summary>El estado se leyó de Zendesk al abrir el sobre (si no, es el de la última corrida).</summary>
    public bool EstadoAhora { get; set; }
    public bool TicketCerrado => EnviosZendeskTipo.EsCerrado(EstadoTicket);
}

/// <param name="Leidos">En «Datos del sobre»: los datos leídos del ticket, listos para mostrar.</param>
/// <param name="Enviado">En «Pregunta a la IA»: lo que se le mandó.</param>
public sealed record PasoVM(long Id, string Paso, string? Detalle, string? Resultado, DateTime Inicio, DateTime? Fin, int? LoteId, string? Usuario,
                            string? Respuesta, IReadOnlyList<(string Dato, string Valor)>? Leidos = null, string? Enviado = null)
{
    public string Nombre => PasosBitacora.Nombre(Paso);
}

/// <summary>Una vuelta de evaluación del sobre: de «Datos del sobre» a su decisión.</summary>
public sealed class VueltaVM
{
    public int? LoteId { get; set; }
    public string? Usuario { get; set; }
    public DateTime Inicio { get; set; }
    public DateTime? Fin { get; set; }
    public List<PasoVM> Pasos { get; } = new();
}

public static class BitacoraVista
{
    /// <summary>
    /// Cuándo llegó el ticket a Zendesk (la primera vez que se anotó) y las vueltas de evaluación, en orden: cada una
    /// empieza en «Datos del sobre».
    /// </summary>
    public static (PasoVM? Ticket, List<VueltaVM> Vueltas) Agrupar(IEnumerable<PasoVM> pasos)
    {
        PasoVM? ticket = null;
        var vueltas = new List<VueltaVM>();
        VueltaVM? v = null;
        foreach (var p in pasos.OrderBy(p => p.Inicio).ThenBy(p => p.Id))
        {
            if (p.Paso == PasosBitacora.Ticket) { ticket ??= p; continue; }
            if (v == null || p.Paso == PasosBitacora.Sobre)
            {
                v = new VueltaVM { LoteId = p.LoteId, Usuario = p.Usuario, Inicio = p.Inicio };
                vueltas.Add(v);
            }
            v.Pasos.Add(p);
            if (p.Fin is DateTime f && (v.Fin == null || f > v.Fin)) v.Fin = f;
        }
        return (ticket, vueltas);
    }

    /// <summary>«3 ms», «8,4 s», «2 min 5 s», «1,5 h»; null = el paso no terminó.</summary>
    public static string Duracion(DateTime inicio, DateTime? fin)
    {
        if (fin is not DateTime f) return "no terminó";
        var es = System.Globalization.CultureInfo.GetCultureInfo("es-EC");
        var t = f - inicio;
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalSeconds < 1 ? $"{t.TotalMilliseconds.ToString("0", es)} ms"
             : t.TotalMinutes < 1 ? $"{t.TotalSeconds.ToString("0.#", es)} s"
             : t.TotalHours < 1 ? $"{(int)t.TotalMinutes} min {t.Seconds} s"
             : $"{t.TotalHours.ToString("0.#", es)} h";
    }
}
