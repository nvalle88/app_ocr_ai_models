using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.Seguridad;
using app_ocr_ai_models.Services.TipoReembolso;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// Envíos a Zendesk (solo el administrador): qué tipos se escribieron en el campo «Tipo de Reembolso» de los tickets,
// cuáles están pendientes o fallaron y por qué, cada intento, y la configuración (prendido/apagado, de qué origen,
// intentos y ritmo). Reintentar y cancelar desde aquí. Ver EnviosZendeskTipo.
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

    // GET /Studio/TipoReembolsoEnvios?estado=Fallido&q=NA-123&pagina=2
    public async Task<IActionResult> Index(string? estado, string? q, int pagina = 1, CancellationToken ct = default)
    {
        if (!PuedeZendesk) return Forbid();
        if (estado != null && !EstadoEnvio.Todos.Contains(estado)) estado = null;
        var baseQ = _db.Set<TipoReembolsoEnvio>().AsNoTracking();
        var buscar = (q ?? "").Trim().ToUpperInvariant();
        if (buscar.Length > 0)
            baseQ = long.TryParse(buscar, out var tk) ? baseQ.Where(e => e.Ticket == tk) : baseQ.Where(e => e.NumeroSobre.Contains(buscar));
        var conteo = await baseQ.GroupBy(e => e.Estado).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var filtrado = estado == null ? baseQ : baseQ.Where(e => e.Estado == estado);
        var total = estado == null ? conteo.Values.Sum() : conteo.GetValueOrDefault(estado);
        pagina = Math.Clamp(pagina, 1, Math.Max(1, (total + PorPagina - 1) / PorPagina));
        var filas = await filtrado.OrderByDescending(e => e.Actualizado).ThenByDescending(e => e.Id)
                                  .Skip((pagina - 1) * PorPagina).Take(PorPagina).ToListAsync(ct);
        var ids = filas.Select(f => f.Id).ToList();
        var intentos = await _db.Set<TipoReembolsoEnvioIntento>().AsNoTracking().Where(i => ids.Contains(i.EnvioId))
                                .OrderByDescending(i => i.Id).ToListAsync(ct);
        var vm = new EnviosVM
        {
            Estado = estado, Q = q, Pagina = pagina, Total = total, PorPagina = PorPagina, Conteo = conteo, Filas = filas,
            Intentos = intentos.GroupBy(i => i.EnvioId).ToDictionary(g => g.Key, g => g.ToList()),
            Config = await _envios.ConfigAsync(ct),
            Categorias = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().ToDictionaryAsync(c => c.Codigo, c => c.Nombre, ct),
        };
        // Para el enlace al ticket. Si no se puede leer, la lista sale igual, sin enlaces.
        try { vm.RaizZendesk = (await _zendesk.ObtenerAsync(app_tramites.Services.Zendesk.ParametrosZendesk.Reembolso, ct)).Raiz; }
        catch (Exception ex) when (ex is not OperationCanceledException) { vm.RaizZendesk = null; }
        return View(vm);
    }

    // POST /Studio/TipoReembolsoEnvios/Config — prendido/apagado, orígenes, intentos y ritmo. Queda en la bitácora.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Config(bool escribir, bool revisados, bool nexus, int maxIntentos, int porMinuto, bool respetarPersonas,
                                            string? estado, string? q, CancellationToken ct)
    {
        if (!PuedeZendesk) return Forbid();
        if (maxIntentos is < 1 or > 20 || porMinuto is < 1 or > 300)
        {
            TempData["Error"] = "Los intentos van de 1 a 20 y los envíos por minuto de 1 a 300.";
            return RedirectToAction(nameof(Index), new { estado, q });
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
        return RedirectToAction(nameof(Index), new { estado, q });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Reintentar(long id, string? estado, string? q, int pagina = 1, CancellationToken ct = default)
    {
        if (!PuedeZendesk) return Forbid();
        if (await _envios.ReintentarAsync(id, Usuario, ct)) TempData["Aviso"] = "Vuelve a la cola: se manda en la próxima vuelta (menos de un minuto si la escritura está prendida).";
        else TempData["Error"] = "Ese envío no se puede reintentar (ya se escribió, se canceló, no tiene ticket o el sobre ya tiene otro envío abierto).";
        return RedirectToAction(nameof(Index), new { estado, q, pagina });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ReintentarFallidos(string? estado, string? q, CancellationToken ct)
    {
        if (!PuedeZendesk) return Forbid();
        var n = await _envios.ReintentarFallidosAsync(Usuario, ct);
        TempData["Aviso"] = n == 0 ? "No había envíos fallidos para reintentar." : $"{n:N0} envío{(n == 1 ? "" : "s")} de vuelta en la cola.";
        return RedirectToAction(nameof(Index), new { estado, q });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Cancelar(long id, string? estado, string? q, int pagina = 1, CancellationToken ct = default)
    {
        if (!PuedeZendesk) return Forbid();
        if (await _envios.CancelarAsync(id, Usuario, ct)) TempData["Aviso"] = "Cancelado: ese tipo no se escribe en Zendesk.";
        else TempData["Error"] = "Solo se cancela un envío pendiente o fallido.";
        return RedirectToAction(nameof(Index), new { estado, q, pagina });
    }
}

public sealed class EnviosVM
{
    public string? Estado { get; set; }
    public string? Q { get; set; }
    public int Pagina { get; set; }
    public int Total { get; set; }
    public int PorPagina { get; set; }
    public Dictionary<string, int> Conteo { get; set; } = new();
    public List<TipoReembolsoEnvio> Filas { get; set; } = new();
    public Dictionary<long, List<TipoReembolsoEnvioIntento>> Intentos { get; set; } = new();
    public EnviosZendeskTipo.Config Config { get; set; } = null!;
    public Dictionary<string, string> Categorias { get; set; } = new();
    public string? RaizZendesk { get; set; }
}
