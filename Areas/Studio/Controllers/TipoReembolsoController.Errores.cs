using System.Globalization;
using System.Text;
using app_ocr_ai_models.Services;
using app_ocr_ai_models.Services.TipoReembolso;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// Sobres con error (permiso de Corridas): los sobres que no se pudieron clasificar, en qué paso se quedaron (leer el
// sobre, traer los adjuntos de Zendesk, leer un documento, preguntar a la IA), por qué y cuántas veces. La corrida los
// reintenta sola hasta 3 veces; después esperan a una persona.
//   · Relanzar (uno, los marcados o todos los del filtro) arma una corrida como cualquier otra: va a la cola detrás de
//     la que esté corriendo, 4 sobres a la vez, con sus topes y su freno. Nunca todos de golpe: como mucho
//     OCR_MAX_LOTE sobres por vez, los que llevan más tiempo con error primero.
//   · «Clasificar con lo que se leyó»: si un documento no se puede leer, una persona puede decidir clasificar sin él.
// =============================================================================

public sealed partial class TipoReembolsoController
{
    // GET /Studio/TipoReembolso/Errores?paso=DOCUMENTO&espera=true&q=NA-123&pagina=2
    public async Task<IActionResult> Errores(string? paso, bool espera = false, string? q = null, int pagina = 1, CancellationToken ct = default)
    {
        if (!PuedeCorridas) return Forbid();
        if (paso != null && !PasosError.Todos.Contains(paso)) paso = null;
        var conteo = await FiltrarErrores(null, espera, q).GroupBy(e => e.Paso).Select(g => new { g.Key, N = g.Count() })
                                                          .ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var total = paso == null ? conteo.Values.Sum() : conteo.GetValueOrDefault(paso);
        pagina = Math.Clamp(pagina, 1, Math.Max(1, (total + PorPagina - 1) / PorPagina));
        var vm = new ErroresVM
        {
            Paso = paso, Espera = espera, Q = q, Pagina = pagina, Total = total, PorPagina = PorPagina, Conteo = conteo,
            Esperan = await FiltrarErrores(paso, true, q).CountAsync(ct),
            Filas = await FiltrarErrores(paso, espera, q).OrderByDescending(e => e.Ultimo).ThenBy(e => e.NumeroSobre)
                                                         .Skip((pagina - 1) * PorPagina).Take(PorPagina).ToListAsync(ct),
            MaxRelanzar = await MaxRelanzarAsync(ct),
            HayCorrida = await _db.Set<TipoReembolsoLote>().AnyAsync(l => l.Estado == EstadosLote.EnCola || l.Estado == EstadosLote.Corriendo, ct),
        };
        return View(vm);
    }

    // GET /Studio/TipoReembolso/ErroresCsv?paso=&espera=&q= — lo mismo que la lista filtrada, en CSV.
    public async Task<IActionResult> ErroresCsv(string? paso, bool espera = false, string? q = null, CancellationToken ct = default)
    {
        if (!PuedeCorridas) return Forbid();
        if (paso != null && !PasosError.Todos.Contains(paso)) paso = null;
        var filas = await FiltrarErrores(paso, espera, q).OrderByDescending(e => e.Ultimo).Take(20000).ToListAsync(ct);
        static string C(string? v) => v is null ? "" : v.Contains(';') || v.Contains('"') || v.Contains('\n') ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
        static string H(DateTime d) => HoraEcuador.DeUtc(d).ToString("yyyy-MM-dd HH:mm");
        var sb = new StringBuilder();
        sb.AppendLine("Sobre;Ticket;Dónde se quedó;Qué pasó;Intentos;Qué sigue;Primera vez;Última vez;Último en intentarlo");
        foreach (var e in filas)
            sb.AppendLine(string.Join(';', new[]
            {
                C(e.NumeroSobre), e.Ticket?.ToString(CultureInfo.InvariantCulture) ?? "", C(PasosError.Nombre(e.Paso)), C(e.Mensaje),
                e.Intentos.ToString(CultureInfo.InvariantCulture), QueSigue(e), H(e.Primero), H(e.Ultimo), C(e.Usuario),
            }));
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
        return File(bytes, "text/csv; charset=utf-8", $"tipo-reembolso-errores-{HoraEcuador.DeUtc(DateTime.UtcNow):yyyy-MM-dd-HHmm}.csv");
    }

    public static string QueSigue(TipoReembolsoError e) =>
        e.Intentos >= PasosError.MaxIntentos ? "Espera a una persona" : "Se reintenta en la próxima corrida";

    // POST /Studio/TipoReembolso/Relanzar — sobres=NA-1&sobres=NA-2, o todos=true con los filtros de la lista.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Relanzar(string[]? sobres, bool todos, string? paso, bool espera, string? q, int pagina = 1,
                                              string? volver = null, CancellationToken ct = default)
    {
        if (!PuedeCorridas) return Forbid();
        if (paso != null && !PasosError.Todos.Contains(paso)) paso = null;
        IActionResult Volver() => volver != null && Url.IsLocalUrl(volver) ? Redirect(volver)
                                : RedirectToAction(nameof(Errores), new { paso, espera = espera ? "true" : null, q, pagina });
        var max = await MaxRelanzarAsync(ct);
        List<TipoReembolsoError> elegidos;
        if (todos)
            elegidos = await FiltrarErrores(paso, espera, q).OrderBy(e => e.Primero).Take(max + 1).ToListAsync(ct);
        else
        {
            var lista = (sobres ?? Array.Empty<string>()).Select(s => (s ?? "").Trim().ToUpperInvariant()).Where(s => s.Length > 0).Distinct().ToList();
            elegidos = await _db.Set<TipoReembolsoError>().AsNoTracking().Where(e => lista.Contains(e.NumeroSobre))
                                .OrderBy(e => e.Primero).ToListAsync(ct);
        }
        if (elegidos.Count == 0) { TempData["Error"] = todos ? "No hay sobres con error con estos filtros." : "Marca al menos un sobre."; return Volver(); }
        var quedan = Math.Max(0, (todos ? await FiltrarErrores(paso, espera, q).CountAsync(ct) : elegidos.Count) - max);
        elegidos = elegidos.Take(max).ToList();

        // El ticket y lo que se sabe de él salen de la última corrida en que estuvo el sobre.
        var nums = elegidos.Select(e => e.NumeroSobre).ToList();
        var ultimos = await _db.Set<TipoReembolsoLoteItem>().Where(i => i.NumeroSobre != null && nums.Contains(i.NumeroSobre))
                               .GroupBy(i => i.NumeroSobre).Select(g => g.Max(i => i.Id)).ToListAsync(ct);
        var items = (await _db.Set<TipoReembolsoLoteItem>().AsNoTracking().Where(i => ultimos.Contains(i.Id)).ToListAsync(ct))
                    .ToDictionary(i => i.NumeroSobre!, StringComparer.OrdinalIgnoreCase);
        var tickets = new List<TicketBandeja>();
        var sinTicket = 0;
        foreach (var e in elegidos)
        {
            items.TryGetValue(e.NumeroSobre, out var it);
            if ((e.Ticket ?? it?.Ticket) is not long tk) { sinTicket++; continue; }
            if (tickets.Any(t => t.Ticket == tk)) continue;
            tickets.Add(new TicketBandeja
            {
                Ticket = tk, NumeroSobre = e.NumeroSobre, Estado = it?.EstadoTicket, Agente = it?.Agente, Beneficiario = it?.Beneficiario,
                Valor = it?.ValorZendesk, CategoriaZendesk = it?.CategoriaZendesk,
            });
        }
        if (tickets.Count == 0)
        {
            TempData["Error"] = "Ninguno de esos sobres tiene ticket en Zendesk todavía: se clasifican cuando aparezcan en la bandeja.";
            return Volver();
        }
        var hayCorrida = await _db.Set<TipoReembolsoLote>().AnyAsync(l => l.Estado == EstadosLote.EnCola || l.Estado == EstadosLote.Corriendo, ct);
        var referencia = tickets.Count == 1 ? tickets[0].NumeroSobre : $"{tickets.Count} sobres con error";
        await _cola.CrearAsync(_db, ColaTipoReembolso.FuenteRelanzar, referencia, tickets, Usuario, true, true, ct);
        var aviso = new StringBuilder(tickets.Count == 1 ? "Relanzado" : $"{tickets.Count:N0} sobres relanzados");
        aviso.Append(hayCorrida ? ": van detrás de la corrida que está en curso." : ": la corrida ya empezó.");
        if (sinTicket > 0) aviso.Append($" {sinTicket:N0} no tienen ticket todavía y quedan para cuando aparezcan en la bandeja.");
        if (quedan > 0) aviso.Append($" Se relanzan como mucho {max:N0} por vez: quedan {quedan:N0}, para cuando termine esta corrida.");
        TempData["Aviso"] = aviso.ToString();
        return Volver();
    }

    // POST /Studio/TipoReembolso/ClasificarConLoLeido — un documento no se puede leer: se clasifica sin él (lo decide una persona).
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ClasificarConLoLeido(string numero, string? volver, CancellationToken ct)
    {
        if (!PuedeCorridas) return Forbid();
        numero = (numero ?? "").Trim().ToUpperInvariant();
        var r = await _svc.EvaluarConDetalleAsync(numero, null, "RECALIFICAR", Usuario,
                                                  new OpcionesEvaluacion { Forzar = true, LeerOcr = true, UsarIa = true, SinLosQueFallaron = true }, ct);
        if (r.ErrorPaso != null) TempData["Error"] = $"Tampoco se pudo: {PasosError.Nombre(r.ErrorPaso).ToLowerInvariant()}. {r.ErrorMensaje}";
        else TempData["Aviso"] = "Clasificado con los documentos que sí se pudieron leer.";
        return VolverA(numero, volver);
    }

    private IQueryable<TipoReembolsoError> FiltrarErrores(string? paso, bool espera, string? q)
    {
        var f = _db.Set<TipoReembolsoError>().AsNoTracking();
        if (paso != null) f = f.Where(e => e.Paso == paso);
        if (espera) f = f.Where(e => e.Intentos >= PasosError.MaxIntentos);
        var b = (q ?? "").Trim().ToUpperInvariant();
        if (b.Length > 0) f = long.TryParse(b, out var tk) ? f.Where(e => e.Ticket == tk) : f.Where(e => e.NumeroSobre.Contains(b));
        return f;
    }

    /// <summary>Cuántos sobres se relanzan por vez: el tope de sobres leídos por corrida (OCR_MAX_LOTE), entre 1 y 1000.</summary>
    private async Task<int> MaxRelanzarAsync(CancellationToken ct)
    {
        var v = await _db.Set<TipoReembolsoParametro>().AsNoTracking().Where(p => p.Clave == "OCR_MAX_LOTE").Select(p => p.Valor).FirstOrDefaultAsync(ct);
        return Math.Clamp(int.TryParse(v, out var n) ? n : 200, 1, 1000);
    }
}

public sealed class ErroresVM
{
    public string? Paso { get; set; }
    public bool Espera { get; set; }
    public string? Q { get; set; }
    public int Pagina { get; set; }
    public int Total { get; set; }
    public int PorPagina { get; set; }
    public Dictionary<string, int> Conteo { get; set; } = new();
    /// <summary>Con los filtros de paso y búsqueda, cuántos ya agotaron sus reintentos.</summary>
    public int Esperan { get; set; }
    public List<TipoReembolsoError> Filas { get; set; } = new();
    public int MaxRelanzar { get; set; }
    public bool HayCorrida { get; set; }
}
