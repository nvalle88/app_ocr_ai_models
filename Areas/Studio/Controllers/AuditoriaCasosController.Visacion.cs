using app_ocr_ai_models.Areas.Studio.Models;
using app_ocr_ai_models.Services.Afiliado;
using app_tramites.Models.ModelAi;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// El formulario de visaciones: lo que el paciente declaró al contratar. Arriba, la declaración del CONTRATO DEL CASO (las
// tablas, desde jul-2025, o el PDF firmado de su ticket de visación en Zendesk) o el aviso de que ese contrato no tiene; debajo,
// las que firmó en OTROS contratos (por su cédula, en Zendesk), con cómo se relaciona cada contrato con el del caso. El chip y
// su cajón, los documentos (se abren en el visor del caso, sin ir a Zendesk) y el texto que reciben el dictamen, el chat y la
// carta. Si no hay nada en ninguna parte, el chip lo dice.
// =============================================================================
public sealed partial class AuditoriaCasosController
{
    /// <summary>El contrato del caso como lo busca el formulario: región, producto y número. Null si la ficha no lo tiene.</summary>
    private static (string Region, string Producto, int Numero)? ContratoDeFicha(FichaAfiliado? f)
    {
        if (f == null || string.IsNullOrWhiteSpace(f.Region) || string.IsNullOrWhiteSpace(f.Producto)) return null;
        return int.TryParse(new string((f.NumeroContrato ?? "").Where(char.IsDigit).ToArray()), out var n) && n > 0
            ? (f.Region!, f.Producto!, n) : null;
    }

    /// <summary>Los beneficiarios del contrato en Armonix: por si el PDF de la declaración no trae su cabecera.</summary>
    private static List<string> NombresDelContrato(FichaAfiliado f) =>
        f.Beneficiarios.Select(b => b.Nombre ?? "").Where(n => n.Length > 0).ToList();

    /// <summary>Los mismos, por número de persona: las tablas del formulario no traen nombres.</summary>
    private static Dictionary<int, string> NombresPorPersona(FichaAfiliado f) =>
        f.Beneficiarios.Where(b => !string.IsNullOrWhiteSpace(b.Nombre)).GroupBy(b => b.PersonaNumero).ToDictionary(g => g.Key, g => g.First().Nombre!);

    /// <summary>Lo que se lee para el formulario de visaciones. Lo que falle llega null.</summary>
    private sealed record LecturaVisacion(DeclaracionContrato? Tablas, List<TicketVisacionLeido>? Zendesk, List<TicketVisacionLeido>? Otras, int OtrasTotal);

    /// <summary>
    /// A la vez: las tablas del contrato del caso, sus tickets de visación en Zendesk y los del paciente en otros contratos (por
    /// su cédula). Lo que falle llega null.
    /// </summary>
    private async Task<LecturaVisacion> LeerVisacionAsync(FichaAfiliado ficha, (string Region, string Producto, int Numero) k, CancellationToken ct, bool forzar = false)
    {
        var tablas = _declaracion != null ? _declaracion.DelContratoAsync(k.Region, k.Producto, k.Numero, ct, forzar) : Task.FromResult<DeclaracionContrato?>(null);
        var zendesk = _visacionZendesk != null ? _visacionZendesk.DelContratoAsync(k.Producto, k.Numero, NombresDelContrato(ficha), ct, forzar)
                                               : Task.FromResult<List<TicketVisacionLeido>?>(null);
        var otras = _visacionZendesk != null ? _visacionZendesk.DeOtrosContratosAsync(ficha.PacienteCedula, k.Numero, ct, forzar)
                                             : Task.FromResult<(List<TicketVisacionLeido> Leidos, int Total)?>(null);
        DeclaracionContrato? t = null;
        List<TicketVisacionLeido>? z = null;
        (List<TicketVisacionLeido> Leidos, int Total)? o = null;
        try { t = await tablas; }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _logger.LogWarning(ex, "No se pudo leer el formulario de visaciones en las tablas."); }
        try { z = await zendesk; }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _logger.LogWarning(ex, "No se pudo leer el ticket de visación en Zendesk."); }
        try { o = await otras; }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _logger.LogWarning(ex, "No se pudieron buscar las visaciones del paciente en otros contratos."); }
        return new LecturaVisacion(t, z, o?.Leidos, o?.Total ?? 0);
    }

    /// <summary>Sin formulario en las tablas y sin respuesta de Zendesk no se sabe si el contrato del caso tiene declaración.</summary>
    private static bool VisacionSinRespuesta(LecturaVisacion l) =>
        l.Zendesk == null && l.Tablas is not { TieneFormulario: true } || l.Tablas == null && l.Zendesk is { Count: 0 };

    private static VisacionVM? ArmarVisacion(Guid caseCode, FichaAfiliado ficha, int paciente, (string Region, string Producto, int Numero) k, LecturaVisacion l) =>
        VisacionVM.Armar(caseCode, $"{k.Producto} {k.Numero}", l.Tablas, paciente, ficha.PacienteNombre, l.Zendesk, l.Otras, l.OtrasTotal, NombresPorPersona(ficha));

    // GET /Studio/AuditoriaCasos/Visacion?caseCode=&forzar= — el formulario de visaciones, en segundo plano al abrir el caso: el
    // chip y su cajón. 204 si el paciente no está identificado; 503 si no se sabe (la pantalla ofrece «Reintentar»). forzar = el ↻
    // del chip: vuelve a leer sin lo guardado.
    [HttpGet]
    public async Task<IActionResult> Visacion(Guid caseCode, bool forzar = false)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        if (_declaracion == null && _visacionZendesk == null) return NoContent();
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return NotFound();
        var ficha = LeerFicha(caso);
        if (ficha?.PacienteNumero is not int paciente || ficha.PacientePorIdentificar || ContratoDeFicha(ficha) is not { } k) return NoContent();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(40));
        var l = await LeerVisacionAsync(ficha, k, cts.Token, forzar);
        if (VisacionSinRespuesta(l)) return StatusCode(503);
        var vm = ArmarVisacion(caseCode, ficha, paciente, k, l);
        if (vm == null) return StatusCode(503);   // el contrato no tiene y no se pudo buscar en los otros
        if (!vm.NoEncontrado) await RelacionarContratosAsync(vm, ficha, paciente, k, caso, cts.Token);
        return PartialView("_Visacion", vm);
    }

    /// <summary>
    /// El contrato del caso y los de las otras declaraciones con su producto, plan y número, y cómo se relaciona cada uno con el
    /// del caso (del recorrido del paciente en Armonix). Si Armonix no responde, el del caso sale de la ficha y los otros con su
    /// número solo.
    /// </summary>
    private async Task RelacionarContratosAsync(VisacionVM vm, FichaAfiliado ficha, int paciente, (string Region, string Producto, int Numero) k,
                                                ProcessCase caso, CancellationToken ct)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        vm.DetalleCaso = VisacionVM.Describir(k.Producto, k.Numero.ToString(inv), ficha.CodigoPlanInterno, ficha.VersionPlan);
        if (_recorrido == null) return;
        try
        {
            var r = await _recorrido.DeLaPersonaAsync(paciente, FechaAtencionDelCaso(caso), (k.Region, k.Producto, k.Numero), ct, completo: false);
            if (r == null) return;
            vm.Relacionar(r.Filas.Where(f => f.Clase == "salud").GroupBy(f => f.C.Numero).Select(g => g.OrderByDescending(f => f.EsDelCaso).First())
                .Select(f => new VisacionVM.ContratoDelPaciente(f.C.Numero, VisacionVM.Describir(f.C.Producto, f.C.Numero.ToString(inv), f.C.CodigoPlan, f.C.VersionPlan),
                                                               f.Desde, f.Hasta, f.EsDelCaso, f.EsTitular ? null : f.Relacion.ToLowerInvariant()))
                .ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        { _logger.LogWarning(ex, "Sin los contratos del paciente para la visación de {CaseCode}.", caso.CaseCode); }
    }

    // GET /Studio/AuditoriaCasos/AdjuntoVisacion?caseCode=&ticket=&adjunto= — un documento de un ticket de visación, para el visor
    // del caso. Pasa por el servidor (el token no sale al navegador) y SOLO si el ticket es de visación del contrato del caso o del
    // paciente (por su cédula: sus declaraciones en otros contratos).
    [HttpGet]
    public async Task<IActionResult> AdjuntoVisacion(Guid caseCode, long ticket, long adjunto)
    {
        { var a = await AccesoAsync(caseCode); if (!a.puede) return SinAcceso(a.dueno); }
        var ct = HttpContext.RequestAborted;
        var caso = await _db.ProcessCase.AsNoTracking().Include(c => c.Notes).FirstOrDefaultAsync(c => c.CaseCode == caseCode, ct);
        if (caso == null) return NotFound();
        var ficha = LeerFicha(caso);
        if (ContratoDeFicha(ficha) is not { } k) return NotFound();
        var tickets = await _vinculo.TicketsDeVisacionAsync(k.Producto, k.Numero, ct);
        if (tickets == null || !tickets.Any(t => t.Ticket == ticket))
            tickets = await _vinculo.TicketsDeVisacionPorCedulaAsync(ficha?.PacienteCedula, ct);
        if (tickets == null || !tickets.Any(t => t.Ticket == ticket)) return NotFound("El documento no es del ticket de visación de este contrato ni de este paciente.");
        var r = await _vinculo.AbrirAdjuntoDelTicketAsync(ticket, adjunto, ct);
        if (r == null) return NotFound("El documento ya no está en Zendesk.");
        return await ServirAdjuntoAsync(r.Value, ct);   // la miniatura y el visor no vuelven a Zendesk (caché de 30 min)
    }

    /// <summary>El formulario de visaciones para el modelo (dictamen, chat y carta). Null si no hay nada que decir.</summary>
    private async Task<string?> TextoDeclaracionAsync(ProcessCase caso, CancellationToken ct)
    {
        const string Cabecera = "## Formulario de visaciones (la declaración de salud que firmó el paciente al contratar, y su visación)\n";
        const string NoSeLeyo = "## Formulario de visaciones del contrato\n- No se pudo leer el formulario de visaciones: no afirmes nada sobre lo declarado al contratar.";
        var ficha = LeerFicha(caso);
        if (ficha?.PacienteNumero is not int paciente || ficha.PacientePorIdentificar || ContratoDeFicha(ficha) is not { } k) return null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(40));
        var l = await LeerVisacionAsync(ficha, k, cts.Token);
        if (VisacionSinRespuesta(l)) return NoSeLeyo;
        var vm = ArmarVisacion(caso.CaseCode, ficha, paciente, k, l);
        if (vm == null) return NoSeLeyo;
        if (vm.NoEncontrado)
            return "## Formulario de visaciones del contrato\n- No se encontró la declaración de salud (ni el formulario en las tablas ni un ticket de visación, por el contrato ni por la cédula del paciente): no afirmes qué declaró al contratar; lo declarado puede estar en las preexistencias «Declarada» de Armonix.";
        await RelacionarContratosAsync(vm, ficha, paciente, k, caso, cts.Token);

        var partes = new List<string>();
        // La del contrato del caso: es la que vale.
        if (vm.CasoSinDeclaracion)
            partes.Add($"- El contrato del caso ({vm.DetalleCaso ?? vm.Contrato}) NO tiene declaración de salud propia (se buscó en Armonix y en Zendesk): no afirmes qué declaró en este contrato.");
        else
        {
            if (DeclaracionSaludService.TextoParaModelo(l.Tablas, paciente) is { } t) partes.Add(t);
            if (vm.Ticket != null) partes.Add(DeclaracionSaludService.TextoZendeskParaModelo(vm.Ticket, vm.Vista is { Fuente: "pdf" } ? vm.Vista : null));
            foreach (var otro in vm.OtrosTickets) partes.Add(DeclaracionSaludService.TextoZendeskParaModelo(otro, null));
        }
        // Las de otros contratos: no son la del caso, pero lo que declaró ahí lo sabía (una preexistencia que aquí no escribió).
        if (vm.Otras.Count > 0)
            partes.Add("- Declaraciones que el paciente firmó en OTROS contratos (no son la del contrato del caso):");
        foreach (var o in vm.Otras)
        {
            partes.Add(DeclaracionSaludService.TextoZendeskParaModelo(o.Ticket, o.Vista,
                o.Numero == null ? "un ticket que no dice su contrato" : $"el contrato {o.Contrato}{(o.Relacion != null ? $" ({o.Relacion})" : "")}"));
            if (o.Frase != null) partes.Add($"- {o.Frase}");
            foreach (var s in o.Si.Where(s => s.LaDelCasoNoLoDice))
                partes.Add($"- OJO: en esa declaración dijo «{s.Fila.Celdas[0].Detalle ?? "sí"}» ({s.Fila.Corta}) y la del contrato del caso no lo dice.");
        }
        if (vm.OtrasTotal > vm.Otras.Count)
            partes.Add($"- Hay {vm.OtrasTotal - vm.Otras.Count} declaraciones más viejas en otros contratos que no se leyeron.");
        if (vm.OtrasNoRespondio)
            partes.Add("- No se pudo buscar si firmó declaraciones en otros contratos (Zendesk no respondió).");
        return partes.Count == 0 ? null : Cabecera + string.Join("\n", partes);
    }
}
