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
// Envíos a Zendesk (quien responde por los tickets): qué tipos se escribieron en el campo «Tipo de Reembolso», cuáles
// están pendientes o fallaron y por qué, cada intento con lo que contestó Zendesk, y la configuración. Se busca por
// fecha, tipo, producto, estado, quién, cómo y tanda.
//
// Mandar a mano (Preparar → Confirmar), desde una corrida (los marcados o todos los del filtro), desde un sobre o desde
// aquí (volver a enviar o volver atrás, los marcados o todos los del filtro):
//   · Preparar muestra qué pasa con cada uno (PlanEnvioZendesk) sin escribir nada. Si son pocos, lee los tickets de
//     Zendesk en ese momento; si no, usa lo último que se sabe.
//   · Confirmar vuelve a calcular lo mismo y anota una TANDA. Los que sobrescriben un tipo solo van si quedaron marcados
//     y si el ticket sigue teniendo lo que la persona vio.
// =============================================================================

[Area("Studio")]
[Authorize]
public sealed class TipoReembolsoEnviosController : Controller
{
    private const int PorPagina = 50;
    private readonly ApplicationDbContext _db;
    private readonly EnviosZendeskTipo _envios;
    private readonly app_tramites.Services.Zendesk.ParametrosZendesk _zendesk;

    public TipoReembolsoEnviosController(ApplicationDbContext db, EnviosZendeskTipo envios, app_tramites.Services.Zendesk.ParametrosZendesk zendesk)
    {
        _db = db; _envios = envios; _zendesk = zendesk;
    }

    private string Usuario => User.Identity?.Name ?? "anónimo";
    /// <summary>Escribir el tipo en Zendesk es su propio permiso: lo decide quien responde por los tickets, no el administrador técnico.</summary>
    private bool PuedeZendesk => PermisosNexus.Tiene(User, Funcionalidades.TipoReembolsoZendesk);

    public static readonly IReadOnlyDictionary<string, string> Nombres = new Dictionary<string, string>
    {
        ["ZD_ESCRIBIR"] = "Escribir el tipo en Zendesk",
        ["ZD_ESCRIBIR_REVISADOS"] = "Zendesk: escribir lo que confirma o corrige una persona",
        ["ZD_ESCRIBIR_NEXUS"] = "Zendesk: escribir lo que Nexus decide solo",
        ["ZD_MAX_INTENTOS"] = "Zendesk: intentos antes de dar un envío por fallido",
        ["ZD_POR_MINUTO"] = "Zendesk: envíos por minuto",
        ["ZD_RESPETAR_PERSONAS"] = "Zendesk: no cambiar el tipo que puso una persona",
    };

    /// <summary>Cómo se pidió cada envío, para el filtro y la lista.</summary>
    public static readonly IReadOnlyDictionary<string, string> Origenes = new Dictionary<string, string>
    {
        [EnviosZendeskTipo.OrigenManual] = "Enviado a mano",
        [EnviosZendeskTipo.OrigenDeshacer] = "Volver atrás",
        [EnviosZendeskTipo.OrigenRevision] = "Revisión en la bandeja",
        [EnviosZendeskTipo.OrigenNexus] = "Decisión de Nexus",
    };

    // GET /Studio/TipoReembolsoEnvios?estado=Fallido&q=NA-123&tipo=HOSPITALARIO&desde=2026-12-01&tanda=3&pagina=2
    public async Task<IActionResult> Index([FromQuery] FiltroEnvios f, int pagina = 1, CancellationToken ct = default)
    {
        if (!PuedeZendesk) return Forbid();
        if (f.Estado != null && !EstadoEnvio.Todos.Contains(f.Estado)) f.Estado = null;
        var sinEstado = Filtrar(_db.Set<TipoReembolsoEnvio>().AsNoTracking(), f, conEstado: false);
        var conteo = await sinEstado.GroupBy(e => e.Estado).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var filtrado = f.Estado == null ? sinEstado : sinEstado.Where(e => e.Estado == f.Estado);
        var total = f.Estado == null ? conteo.Values.Sum() : conteo.GetValueOrDefault(f.Estado);
        pagina = Math.Clamp(pagina, 1, Math.Max(1, (total + PorPagina - 1) / PorPagina));
        var filas = await filtrado.OrderByDescending(e => e.Actualizado).ThenByDescending(e => e.Id)
                                  .Skip((pagina - 1) * PorPagina).Take(PorPagina).ToListAsync(ct);
        var ids = filas.Select(x => x.Id).ToList();
        var intentos = await _db.Set<TipoReembolsoEnvioIntento>().AsNoTracking().Where(i => ids.Contains(i.EnvioId))
                                .OrderByDescending(i => i.Id).ToListAsync(ct);
        var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().OrderBy(c => c.Orden).ToListAsync(ct);
        var vm = new EnviosVM
        {
            F = f, Pagina = pagina, Total = total, PorPagina = PorPagina, Conteo = conteo, Filas = filas,
            Intentos = intentos.GroupBy(i => i.EnvioId).ToDictionary(g => g.Key, g => g.ToList()),
            Config = await _envios.ConfigAsync(ct),
            Categorias = cats.ToDictionary(c => c.Codigo, c => c.Nombre), CategoriasLista = cats,
            Productos = await _db.Set<TipoReembolsoEnvio>().AsNoTracking().Where(e => e.Producto != null).Select(e => e.Producto!).Distinct().OrderBy(p => p).ToListAsync(ct),
            Usuarios = await _db.Set<TipoReembolsoEnvio>().AsNoTracking().Select(e => e.Usuario).Distinct().OrderBy(u => u).ToListAsync(ct),
            Tandas = await _db.Set<TipoReembolsoTanda>().AsNoTracking().OrderByDescending(t => t.Id).Take(30).ToListAsync(ct),
        };
        // Sin nada que mostrar: ¿lo esconden los filtros o nunca se ha anotado un envío? El mensaje dice cuál de los dos.
        vm.NingunoNunca = total == 0 && (!f.Hay || !await _db.Set<TipoReembolsoEnvio>().AsNoTracking().AnyAsync(ct));
        if (f.Tanda is int tid)
        {
            vm.Tanda = vm.Tandas.FirstOrDefault(t => t.Id == tid) ?? await _db.Set<TipoReembolsoTanda>().AsNoTracking().FirstOrDefaultAsync(t => t.Id == tid, ct);
            if (vm.Tanda != null)
                vm.AvanceTanda = await _db.Set<TipoReembolsoEnvio>().AsNoTracking().Where(e => e.Tanda == tid).GroupBy(e => e.Estado)
                                          .Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        }
        vm.RaizZendesk = await _zendesk.RaizAsync(app_tramites.Services.Zendesk.ParametrosZendesk.Reembolso, ct);
        return View(vm);
    }

    /// <summary>Los envíos con los filtros puestos. Sin el estado si se pide así: los chips cuentan con los demás filtros.</summary>
    private static IQueryable<TipoReembolsoEnvio> Filtrar(IQueryable<TipoReembolsoEnvio> q, FiltroEnvios f, bool conEstado = true)
    {
        if (conEstado && f.Estado != null) q = q.Where(e => e.Estado == f.Estado);
        var buscar = (f.Q ?? "").Trim().ToUpperInvariant();
        if (buscar.Length > 0)
            q = long.TryParse(buscar, out var tk) ? q.Where(e => e.Ticket == tk) : q.Where(e => e.NumeroSobre.Contains(buscar));
        if (f.Desde is DateTime d) { var u = HoraEcuador.AUtc(d.Date); q = q.Where(e => e.Actualizado >= u); }
        if (f.Hasta is DateTime h) { var u = HoraEcuador.AUtc(h.Date.AddDays(1)); q = q.Where(e => e.Actualizado < u); }
        if (f.Tipos.Count > 0) { var t = f.Tipos; q = q.Where(e => e.Categoria != null && t.Contains(e.Categoria)); }
        if (f.Productos.Count > 0) { var p = f.Productos; q = q.Where(e => e.Producto != null && p.Contains(e.Producto)); }
        if (f.Quienes.Count > 0) { var w = f.Quienes; q = q.Where(e => w.Contains(e.Usuario)); }
        if (f.Origenes.Count > 0) { var o = f.Origenes; q = q.Where(e => o.Contains(e.Origen)); }
        if (f.Tanda is int tid) q = q.Where(e => e.Tanda == tid);
        return q;
    }

    // GET /Studio/TipoReembolsoEnvios/Preparar?accion=ENVIAR&lote=1&cat=HOSPITALARIO&todos=true
    //     …?accion=ENVIAR&lote=1&t=10231095&t=10231096 · …?accion=ENVIAR&sobre=NA-3082590 · …?accion=DESHACER&id=12&id=13
    // Lo que va a pasar con cada uno, sin escribir nada. Con formato=csv, la misma lista para Excel.
    public async Task<IActionResult> Preparar([FromQuery] SeleccionEnvio s, string? formato, CancellationToken ct)
    {
        if (!PuedeZendesk) return Forbid();
        var (vm, error) = await PlanAsync(s, ct);
        if (error != null) { TempData["Error"] = error; return Volver(s); }
        if (formato == "csv") return Csv(vm!);
        vm!.RaizZendesk = await _zendesk.RaizAsync(app_tramites.Services.Zendesk.ParametrosZendesk.Reembolso, ct);
        return View(vm);
    }

    // POST /Studio/TipoReembolsoEnvios/Confirmar — la misma selección y, de los que sobrescriben, los que quedaron
    // marcados con lo que se vio en cada uno (sob=ticket|valor).
    [HttpPost, ValidateAntiForgeryToken, RequestFormLimits(ValueCountLimit = 20000)]
    public async Task<IActionResult> Confirmar([FromForm] SeleccionEnvio s, [FromForm(Name = "sob")] List<string>? sob, [FromForm] string? huella,
                                               CancellationToken ct)
    {
        if (!PuedeZendesk) return Forbid();
        var (vm, error) = await PlanAsync(s, ct);
        if (error != null) { TempData["Error"] = error; return Volver(s); }
        // Lo que se confirma es lo que se vio: si entre la vista previa y el clic cambió qué se manda, se vuelve a mostrar.
        if (huella != PlanEnvioZendesk.Huella(vm!.Lineas))
        {
            TempData["Error"] = "La lista cambió desde que la viste: revísala de nuevo antes de confirmar.";
            return Redirect(Url.Action(nameof(Preparar)) + new Microsoft.AspNetCore.Http.Extensions.QueryBuilder(s.Seleccion()).ToString());
        }
        var confirmados = new Dictionary<long, string>();
        foreach (var x in sob ?? new())
        {
            var i = x.IndexOf('|');
            if (i > 0 && long.TryParse(x[..i], NumberStyles.None, CultureInfo.InvariantCulture, out var tk)) confirmados[tk] = x[(i + 1)..];
        }
        try
        {
            var (tanda, fuera) = await _envios.AnotarAsync(vm.Accion, vm.Origen, vm.LoteId, vm.Lineas, confirmados, Usuario, ct);
            var es = CultureInfo.GetCultureInfo("es-EC");
            var cambiaron = fuera.Count(l => l.Que.StartsWith("Cambió desde que lo viste", StringComparison.Ordinal));
            if (tanda is null)
            {
                TempData["Error"] = "No se anotó nada: ninguno cumple para mandarse." + (cambiaron > 0 ? $" {cambiaron.ToString("N0", es)} cambiaron en Zendesk desde que los viste." : "");
                return Volver(s);
            }
            var cfg = await _envios.ConfigAsync(ct);
            TempData["Aviso"] = $"{AccionTanda.Nombre(tanda.Accion)}: tanda {tanda.Id} con {tanda.Total.ToString("N0", es)} envío{(tanda.Total == 1 ? "" : "s")}"
                + (tanda.Sobrescriben > 0 ? $" ({tanda.Sobrescriben.ToString("N0", es)} sobrescriben)" : "")
                + $". Se mandan {cfg.PorMinuto} por minuto: {PlanEnvioZendesk.Duracion(tanda.Total, cfg.PorMinuto)}."
                + (cambiaron > 0 ? $" {cambiaron.ToString("N0", es)} no se anotaron porque cambiaron en Zendesk desde que los viste." : "");
            if (s.Volver != null && Url.IsLocalUrl(s.Volver)) return LocalRedirect(s.Volver);
            return RedirectToAction(nameof(Index), new { tanda = tanda.Id });
        }
        catch (InvalidOperationException ex)
        {
            TempData["Error"] = ex.Message;
            return Volver(s);
        }
    }

    private IActionResult Volver(SeleccionEnvio s) =>
        s.Volver != null && Url.IsLocalUrl(s.Volver) ? LocalRedirect(s.Volver)
        : s.Lote is int l ? RedirectToAction("Lote", "TipoReembolso", new { id = l, cat = s.Cat, paso = s.Paso, q = s.Q })
        : s.Sobre != null ? RedirectToAction("Sobre", "TipoReembolso", new { numero = s.Sobre })
        : RedirectToAction(nameof(Index));

    /// <summary>La selección, el plan y cómo se presenta. Lo usan Preparar y Confirmar: así se confirma lo que se vio.</summary>
    private async Task<(PrepararVM? Vm, string? Error)> PlanAsync(SeleccionEnvio s, CancellationToken ct)
    {
        var accion = s.Accion is AccionTanda.Reenviar or AccionTanda.Deshacer ? s.Accion : AccionTanda.Enviar;
        var cfg = await _envios.ConfigAsync(ct);
        var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().OrderBy(c => c.Orden).ToListAsync(ct);
        var nombres = cats.ToDictionary(c => c.Codigo, c => c.Nombre);
        string Nombre(string? c) => c == null ? "" : nombres.GetValueOrDefault(c, c);
        string? Codigo(string? v) => BandejaZendesk.CodigoDeTexto(v, cats);
        var es = CultureInfo.GetCultureInfo("es-EC");
        var vm = new PrepararVM { Accion = accion, Sel = s, Config = cfg, Categorias = nombres };

        List<CandidatoEnvio> cs;
        var enLote = false;
        if (s.Bandeja)
        {
            // Desde la bandeja: los sobres marcados o todos los del filtro (el mismo filtro que se veía). Como en una
            // corrida, en lote van solo los que no se han enviado.
            if (accion == AccionTanda.Deshacer) return (null, "Volver atrás se hace desde Envíos a Zendesk.");
            List<string> sobres;
            var fb = FiltroBandeja.DeQs(s.Fb);
            if (s.Todos)
                sobres = await TipoReembolsoController.FiltrarBandeja(TipoReembolsoController.Bandeja(_db), fb, conEstado: true)
                                                      .OrderByDescending(x => x.Evaluado).Select(x => x.NumeroSobre).Take(20000).ToListAsync(ct);
            else
            {
                sobres = s.Sb.Select(x => x.Trim().ToUpperInvariant()).Where(x => x.Length > 0).Distinct().Take(20000).ToList();
                if (sobres.Count == 0) return (null, "No se marcó ningún sobre.");
            }
            if (sobres.Count == 0) return (null, "Ningún sobre con esos filtros.");
            enLote = true;
            vm.Origen = "Bandeja · " + (s.Todos ? $"{DescribirBandeja(fb, nombres)} ({sobres.Count.ToString("N0", es)} sobre{(sobres.Count == 1 ? "" : "s")})"
                                                : $"{sobres.Count.ToString("N0", es)} marcado{(sobres.Count == 1 ? "" : "s")}");
            cs = await _envios.CandidatosAsync(sobres, null, ct);
        }
        else if (s.Lote is null && s.Sobre is null)
        {
            // Desde «Envíos a Zendesk»: los envíos marcados o todos los del filtro.
            var q = _db.Set<TipoReembolsoEnvio>().AsNoTracking();
            var ids = s.Todos ? await Filtrar(q, s.Filtro()).Select(e => e.Id).Take(20000).ToListAsync(ct) : s.Id.Distinct().Take(20000).ToList();
            if (ids.Count == 0) return (null, "No se marcó ningún envío.");
            vm.Origen = "Envíos a Zendesk · " + (s.Todos ? DescribirFiltro(s.Filtro(), nombres) : $"{ids.Count.ToString("N0", es)} marcado{(ids.Count == 1 ? "" : "s")}");
            if (accion == AccionTanda.Deshacer) cs = await _envios.CandidatosDeshacerAsync(ids, ct);
            else
            {
                var sobres = await q.Where(e => ids.Contains(e.Id)).Select(e => e.NumeroSobre).Distinct().ToListAsync(ct);
                cs = await _envios.CandidatosAsync(sobres, null, ct);
            }
        }
        else if (accion == AccionTanda.Deshacer) return (null, "Volver atrás se hace desde Envíos a Zendesk.");
        else if (s.Lote is int lid)
        {
            // Desde una corrida: los marcados o todos los del filtro. En lote van solo los que no se han enviado.
            var lote = await _db.Set<TipoReembolsoLote>().AsNoTracking().FirstOrDefaultAsync(l => l.Id == lid, ct);
            if (lote is null) return (null, "La corrida no existe.");
            var filas = TipoReembolsoController.Filtrar(TipoReembolsoController.Filas(_db, lid), s.Cat, s.Paso, s.Q);
            var marcados = s.T.Distinct().ToList();
            if (!s.Todos)
            {
                if (marcados.Count == 0) return (null, "No se marcó ningún ticket.");
                filas = filas.Where(x => marcados.Contains(x.Ticket));
            }
            var leidos = await filas.Where(x => x.NumeroSobre != null)
                                    .Select(x => new { x.NumeroSobre, x.Ticket, x.EstadoTicket, x.CategoriaZendesk }).ToListAsync(ct);
            var corrida = leidos.GroupBy(x => x.NumeroSobre!).ToDictionary(g => g.Key,
                g => new EnviosZendeskTipo.LeidoCorrida(g.First().Ticket, g.First().EstadoTicket, g.First().CategoriaZendesk, lote.Creado));
            enLote = true;
            vm.LoteId = lid;
            vm.Origen = $"Corrida {lid} · " + (s.Todos ? $"{DescribirLote(s, nombres)} ({leidos.Count.ToString("N0", es)} tickets)"
                                                       : $"{marcados.Count.ToString("N0", es)} marcado{(marcados.Count == 1 ? "" : "s")}");
            cs = await _envios.CandidatosAsync(corrida.Keys.ToList(), corrida, ct);
        }
        else
        {
            var numero = s.Sobre!.Trim().ToUpperInvariant();
            vm.Origen = "Sobre " + numero;
            cs = await _envios.CandidatosAsync(new[] { numero }, null, ct);
        }

        vm.NoLeido = await _envios.LeerAhoraAsync(cs, ct);
        vm.Lineas = cs.Select(c => accion == AccionTanda.Deshacer ? PlanEnvioZendesk.DecidirDeshacer(c, Nombre, Codigo) : PlanEnvioZendesk.Decidir(c, enLote, Nombre))
                      .OrderBy(l => l.Caso).ThenBy(l => l.C.NumeroSobre, StringComparer.Ordinal).ToList();
        vm.EnLote = enLote;
        return (vm, null);
    }

    private static string DescribirLote(SeleccionEnvio s, IReadOnlyDictionary<string, string> nombres)
    {
        var p = new List<string>();
        if (s.Cat == "REVISION") p.Add("para revisión");
        else if (s.Cat != null) p.Add(nombres.GetValueOrDefault(s.Cat, s.Cat));
        if (s.Paso != null) p.Add("paso " + s.Paso);
        if (!string.IsNullOrWhiteSpace(s.Q)) p.Add($"«{s.Q.Trim()}»");
        return p.Count == 0 ? "todos" : string.Join(", ", p);
    }

    /// <summary>Los filtros de la bandeja en pocas palabras, para decir de dónde salió la lista.</summary>
    private static string DescribirBandeja(FiltroBandeja f, IReadOnlyDictionary<string, string> nombres)
    {
        var p = new List<string>();
        if (!string.IsNullOrWhiteSpace(f.Q)) p.Add($"«{f.Q.Trim()}»");
        if (f.Estado != null) p.Add(f.Estado switch
            { "revision" => "para revisión", "nexus" => "decididos por Nexus", "confirmados" => "confirmados", "corregidos" => "corregidos", _ => f.Estado });
        if (f.Tipos.Count > 0) p.Add(string.Join(", ", f.Tipos.Select(t => nombres.GetValueOrDefault(t, t))));
        if (f.Envio != null) p.Add(f.Envio switch
            { "sin" => "sin enviar", "cola" => "en la cola", "escrito" => "ya enviados", "omitido" => "que no se enviaron", _ => f.Envio });
        if (f.Agentes.Count > 0) p.Add("de " + string.Join(", ", f.Agentes));
        if (!f.BuscaUno && (f.Desde != null || f.Hasta != null)) p.Add($"evaluados {f.Desde:dd/MM/yyyy}–{f.Hasta:dd/MM/yyyy}");
        return p.Count == 0 ? "todos" : string.Join(" · ", p);
    }

    private static readonly Dictionary<string, string> EstadoTexto = new()
    {
        [EstadoEnvio.Pendiente] = "pendientes", [EstadoEnvio.Fallido] = "fallidos", [EstadoEnvio.Escrito] = "escritos",
        [EstadoEnvio.Omitido] = "que no se escribieron", [EstadoEnvio.Cancelado] = "cancelados",
    };

    private static string DescribirFiltro(FiltroEnvios f, IReadOnlyDictionary<string, string> nombres)
    {
        var p = new List<string>();
        if (f.Estado != null) p.Add(EstadoTexto.GetValueOrDefault(f.Estado, f.Estado));
        if (f.Tipos.Count > 0) p.Add(string.Join(", ", f.Tipos.Select(t => nombres.GetValueOrDefault(t, t))));
        if (f.Productos.Count > 0) p.Add("producto " + string.Join(", ", f.Productos));
        if (f.Quienes.Count > 0) p.Add("de " + string.Join(", ", f.Quienes));
        if (f.Origenes.Count > 0) p.Add(string.Join(", ", f.Origenes.Select(o => Origenes.GetValueOrDefault(o, o))));
        if (f.Tanda != null) p.Add("tanda " + f.Tanda);
        if (f.Desde != null || f.Hasta != null) p.Add($"{f.Desde:dd/MM/yyyy}–{f.Hasta:dd/MM/yyyy}");
        if (!string.IsNullOrWhiteSpace(f.Q)) p.Add($"«{f.Q.Trim()}»");
        return p.Count == 0 ? "todos" : string.Join(" · ", p);
    }

    private FileContentResult Csv(PrepararVM vm)
    {
        static string C(string? v) => v is null ? "" : v.Contains(';') || v.Contains('"') || v.Contains('\n') ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        string N(string? cod) => cod == null ? "" : vm.Categorias.GetValueOrDefault(cod, cod);
        var sb = new StringBuilder();
        sb.AppendLine("Sobre;Ticket;Estado del ticket;Beneficiario;Qué pasa;Detalle;Tipo que se pone;En Zendesk;Producto");
        foreach (var l in vm.Lineas)
            sb.AppendLine(string.Join(';', new[]
            {
                C(l.C.NumeroSobre), l.C.Ticket?.ToString(CultureInfo.InvariantCulture) ?? "", C(EnviosZendeskTipo.EstadoTexto(l.C.EstadoTicket)), C(l.C.Beneficiario),
                C(EnviosZendeskTipo.NombreCaso(l.Caso)), C(l.Que),
                C(l.C.Categoria == null ? (l.C.Valor == null ? "sin tipo" : l.C.Valor) : N(l.C.Categoria)),
                C(l.C.ZendeskValor == null ? "sin tipo" : l.C.ZendeskCategoria != null ? N(l.C.ZendeskCategoria) : l.C.ZendeskValor),
                C(l.C.Producto),
            }));
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
        return File(bytes, "text/csv; charset=utf-8", $"zendesk-{vm.Accion.ToLowerInvariant()}-{HoraEcuador.DeUtc(DateTime.UtcNow):yyyy-MM-dd-HHmm}.csv");
    }

    // POST /Studio/TipoReembolsoEnvios/CancelarTanda — lo que de la tanda aún no se mandó. Lo escrito queda.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> CancelarTanda(int tanda, CancellationToken ct)
    {
        if (!PuedeZendesk) return Forbid();
        var n = await _envios.CancelarTandaAsync(tanda, Usuario, ct);
        TempData["Aviso"] = n == 0 ? "La tanda no tenía nada pendiente."
            : $"{n.ToString("N0", CultureInfo.GetCultureInfo("es-EC"))} envío{(n == 1 ? "" : "s")} de la tanda {tanda} cancelado{(n == 1 ? "" : "s")}: no se escriben.";
        return RedirectToAction(nameof(Index), new { tanda });
    }

    // POST /Studio/TipoReembolsoEnvios/Config — prendido/apagado, orígenes, intentos y ritmo. Queda en la bitácora.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Config(bool escribir, bool revisados, bool nexus, int maxIntentos, int porMinuto, bool respetarPersonas,
                                            string? volver, CancellationToken ct)
    {
        if (!PuedeZendesk) return Forbid();
        IActionResult Ir() => volver != null && Url.IsLocalUrl(volver) ? LocalRedirect(volver) : RedirectToAction(nameof(Index));
        if (maxIntentos is < 1 or > 20 || porMinuto is < 1 or > 300)
        {
            TempData["Error"] = "Los intentos van de 1 a 20 y los envíos por minuto de 1 a 300.";
            return Ir();
        }
        var nuevos = new Dictionary<string, string>
        {
            ["ZD_ESCRIBIR"] = escribir ? "1" : "0", ["ZD_ESCRIBIR_REVISADOS"] = revisados ? "1" : "0", ["ZD_ESCRIBIR_NEXUS"] = nexus ? "1" : "0",
            ["ZD_MAX_INTENTOS"] = maxIntentos.ToString(), ["ZD_POR_MINUTO"] = porMinuto.ToString(), ["ZD_RESPETAR_PERSONAS"] = respetarPersonas ? "1" : "0",
        };
        var actuales = await _db.Set<TipoReembolsoParametro>().Where(p => nuevos.Keys.Contains(p.Clave)).ToDictionaryAsync(p => p.Clave, ct);
        var cambios = 0;
        foreach (var (k, v) in nuevos)
        {
            actuales.TryGetValue(k, out var p);
            var antes = p?.Valor;
            if (antes == v) continue;
            if (p is null) _db.Add(new TipoReembolsoParametro { Clave = k, Valor = v, ModificadoPor = Usuario, Modificado = DateTime.UtcNow });
            else { p.Valor = v; p.ModificadoPor = Usuario; p.Modificado = DateTime.UtcNow; }
            _db.Add(new TipoReembolsoCambio { Tabla = "TipoReembolsoParametro", Clave = k, Antes = antes, Despues = v, Usuario = Usuario, FechaHora = DateTime.UtcNow });
            cambios++;
        }
        await _db.SaveChangesAsync(ct);
        TempData["Aviso"] = cambios == 0 ? "No había cambios." : escribir ? "Guardado. La escritura en Zendesk está prendida." : "Guardado. La escritura en Zendesk está apagada.";
        return Ir();
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Reintentar(long id, string? volver, CancellationToken ct = default)
    {
        if (!PuedeZendesk) return Forbid();
        if (await _envios.ReintentarAsync(id, Usuario, ct)) TempData["Aviso"] = "Vuelve a la cola: se manda en la próxima vuelta (menos de un minuto si la escritura está prendida).";
        else TempData["Error"] = "Ese envío no se puede reintentar (ya se escribió, se canceló, no tiene ticket o el sobre ya tiene otro envío abierto).";
        return volver != null && Url.IsLocalUrl(volver) ? LocalRedirect(volver) : RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ReintentarFallidos(string? volver, CancellationToken ct)
    {
        if (!PuedeZendesk) return Forbid();
        var n = await _envios.ReintentarFallidosAsync(Usuario, ct);
        TempData["Aviso"] = n == 0 ? "No había envíos fallidos para reintentar." : $"{n.ToString("N0", CultureInfo.GetCultureInfo("es-EC"))} envío{(n == 1 ? "" : "s")} de vuelta en la cola.";
        return volver != null && Url.IsLocalUrl(volver) ? LocalRedirect(volver) : RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Cancelar(long id, string? volver, CancellationToken ct = default)
    {
        if (!PuedeZendesk) return Forbid();
        if (await _envios.CancelarAsync(id, Usuario, ct)) TempData["Aviso"] = "Cancelado: ese tipo no se escribe en Zendesk.";
        else TempData["Error"] = "Solo se cancela un envío pendiente o fallido.";
        return volver != null && Url.IsLocalUrl(volver) ? LocalRedirect(volver) : RedirectToAction(nameof(Index));
    }
}

/// <summary>Los filtros de «Envíos a Zendesk». Selección múltiple: ?tipo=A&amp;tipo=B (lo mismo producto, quién y cómo).</summary>
public class FiltroEnvios
{
    public string? Estado { get; set; }
    public string? Q { get; set; }
    public DateTime? Desde { get; set; }
    public DateTime? Hasta { get; set; }
    public List<string> Tipo { get; set; } = new();
    public List<string> Producto { get; set; } = new();
    public List<string> Quien { get; set; } = new();
    public List<string> Como { get; set; } = new();
    public int? Tanda { get; set; }

    private static List<string> Puestos(List<string>? v) =>
        (v ?? new()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.Ordinal).ToList();
    public List<string> Tipos => Puestos(Tipo);
    public List<string> Productos => Puestos(Producto);
    public List<string> Quienes => Puestos(Quien);
    public List<string> Origenes => Puestos(Como);

    public bool Hay => !string.IsNullOrWhiteSpace(Q) || Estado != null || Desde != null || Hasta != null || Tipos.Count > 0
                       || Productos.Count > 0 || Quienes.Count > 0 || Origenes.Count > 0 || Tanda != null;

    /// <summary>Los filtros puestos como pares, para armar enlaces y campos ocultos.</summary>
    public List<KeyValuePair<string, string>> Pares(string? estado, bool conEstado = true)
    {
        var p = new List<KeyValuePair<string, string>>();
        void Pon(string k, string? v) { if (!string.IsNullOrWhiteSpace(v)) p.Add(new(k, v.Trim())); }
        Pon("q", Q);
        if (conEstado) Pon("estado", estado);
        foreach (var v in Tipos) Pon("tipo", v);
        foreach (var v in Productos) Pon("producto", v);
        foreach (var v in Quienes) Pon("quien", v);
        foreach (var v in Origenes) Pon("como", v);
        Pon("tanda", Tanda?.ToString(CultureInfo.InvariantCulture));
        Pon("desde", Desde?.ToString("yyyy-MM-dd")); Pon("hasta", Hasta?.ToString("yyyy-MM-dd"));
        return p;
    }

    /// <summary>«?q=…&amp;tipo=A&amp;tipo=B», con otro estado u otra página.</summary>
    public string Qs(string? estado, int pagina = 1)
    {
        var p = Pares(estado);
        if (pagina > 1) p.Add(new("pagina", pagina.ToString(CultureInfo.InvariantCulture)));
        return new Microsoft.AspNetCore.Http.Extensions.QueryBuilder(p).ToString();
    }
}

/// <summary>Qué se quiere mandar: de una corrida (marcados o todos los del filtro), un sobre, o envíos (marcados o todos los del filtro).</summary>
public sealed class SeleccionEnvio : FiltroEnvios
{
    /// <summary>ENVIAR | REENVIAR | DESHACER.</summary>
    public string? Accion { get; set; }
    public int? Lote { get; set; }
    public string? Cat { get; set; }
    public string? Paso { get; set; }
    /// <summary>Tickets marcados en la corrida.</summary>
    public List<long> T { get; set; } = new();
    /// <summary>Envíos marcados en «Envíos a Zendesk».</summary>
    public List<long> Id { get; set; } = new();
    /// <summary>Todos los del filtro (no solo los marcados).</summary>
    public bool Todos { get; set; }
    public string? Sobre { get; set; }
    /// <summary>A dónde volver al terminar (la página del sobre).</summary>
    public string? Volver { get; set; }
    /// <summary>Desde la bandeja: los sobres marcados (sb) o, con Todos, los del filtro de la bandeja (fb, su consulta).</summary>
    public bool Bandeja { get; set; }
    public List<string> Sb { get; set; } = new();
    public string? Fb { get; set; }

    /// <summary>La selección completa como pares: los campos ocultos al confirmar, la descarga y volver a la vista previa.</summary>
    public List<KeyValuePair<string, string>> Seleccion()
    {
        var p = Pares(Estado);
        void Pon(string k, string? v) { if (!string.IsNullOrWhiteSpace(v)) p.Add(new(k, v)); }
        Pon("accion", Accion);
        Pon("lote", Lote?.ToString(CultureInfo.InvariantCulture));
        Pon("cat", Cat); Pon("paso", Paso);
        foreach (var x in T.Distinct()) Pon("t", x.ToString(CultureInfo.InvariantCulture));
        foreach (var x in Id.Distinct()) Pon("id", x.ToString(CultureInfo.InvariantCulture));
        if (Todos) Pon("todos", "true");
        Pon("sobre", Sobre); Pon("volver", Volver);
        if (Bandeja) Pon("bandeja", "true");
        foreach (var x in Sb.Distinct()) Pon("sb", x);
        Pon("fb", Fb);
        return p;
    }

    /// <summary>El filtro de envíos (en una corrida, Q es la búsqueda de la corrida: no se mezcla).</summary>
    public FiltroEnvios Filtro() => new()
    {
        Estado = Estado, Q = Q, Desde = Desde, Hasta = Hasta, Tipo = Tipo, Producto = Producto, Quien = Quien, Como = Como, Tanda = Tanda,
    };
}

public sealed class EnviosVM
{
    public FiltroEnvios F { get; set; } = new();
    public int Pagina { get; set; }
    public int Total { get; set; }
    public int PorPagina { get; set; }
    public Dictionary<string, int> Conteo { get; set; } = new();
    /// <summary>No hay ni un envío anotado, con o sin filtros.</summary>
    public bool NingunoNunca { get; set; }
    public List<TipoReembolsoEnvio> Filas { get; set; } = new();
    public Dictionary<long, List<TipoReembolsoEnvioIntento>> Intentos { get; set; } = new();
    public EnviosZendeskTipo.Config Config { get; set; } = null!;
    public Dictionary<string, string> Categorias { get; set; } = new();
    public List<TipoReembolsoCategoria> CategoriasLista { get; set; } = new();
    public List<string> Productos { get; set; } = new();
    public List<string> Usuarios { get; set; } = new();
    public List<TipoReembolsoTanda> Tandas { get; set; } = new();
    /// <summary>La tanda filtrada y cuántos de sus envíos hay en cada estado.</summary>
    public TipoReembolsoTanda? Tanda { get; set; }
    public Dictionary<string, int> AvanceTanda { get; set; } = new();
    public string? RaizZendesk { get; set; }
}

public sealed class PrepararVM
{
    public string Accion { get; set; } = AccionTanda.Enviar;
    public SeleccionEnvio Sel { get; set; } = new();
    public string? Origen { get; set; }
    public int? LoteId { get; set; }
    public bool EnLote { get; set; }
    /// <summary>Lo que tiene cada ticket se leyó de Zendesk ahora (si no, es lo último que se sabía).</summary>
    public bool LeidoAhora => NoLeido is null;
    /// <summary>Por qué no se leyó de Zendesk ahora (null = se leyó).</summary>
    public string? NoLeido { get; set; }
    public List<LineaPlan> Lineas { get; set; } = new();
    public EnviosZendeskTipo.Config Config { get; set; } = null!;
    public Dictionary<string, string> Categorias { get; set; } = new();
    /// <summary>Para el enlace a cada ticket (null = sin enlaces).</summary>
    public string? RaizZendesk { get; set; }
}
