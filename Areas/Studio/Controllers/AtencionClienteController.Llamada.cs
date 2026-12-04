using app_ocr_ai_models.Services.Atencion;
using app_ocr_ai_models.Services.Sobres;
using Microsoft.AspNetCore.Mvc;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// La llamada en la ficha: los tickets de Zendesk de la persona (por su cédula, como beneficiario o como cliente, de los
// últimos 90 días), el que se está atendiendo arriba y abierto, y cada ticket COMPLETO al abrirlo: sus campos (Observaciones,
// lo que dejó Samy y el IVR, el detalle de gestión…), toda la conversación —notas internas y respuestas al cliente— y sus
// documentos en el visor. Solo lee Zendesk. Si otro asesor atiende el mismo ticket en Nexus, se avisa.
// =============================================================================
public sealed class LlamadaVm
{
    public List<TicketLlamada> Tickets { get; init; } = new();
    public long? Atendiendo { get; init; }
    public List<(string Usuario, DateTime Cuando)> OtrosEnNexus { get; init; } = new();
    public string? Error { get; init; }
    public int Dias { get; init; }
    public Guid Llave { get; init; }
}

public sealed partial class AtencionClienteController
{
    private const int DiasDeTickets = 90;

    /// <summary>La lista de tickets de la persona (liviana: solo la cabecera de cada uno; la conversación se pide al abrirlo).</summary>
    [HttpGet]
    public async Task<IActionResult> Llamada(Guid caseCode, long? ticket = null, bool forzar = false, bool elegir = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        if (Servicio<LlamadaZendeskService>() is not { } zd) return NoContent();
        using var cts = Limite(ct, 25);
        var (cedulas, contratos) = GenteDeLaLlamada(x);
        var lista = await zd.DeLaGenteAsync(cedulas, contratos, DiasDeTickets, cts.Token, forzar);
        if (lista == null) return StatusCode(503);
        string? error = null;
        // El ticket que se atiende va aunque sea más viejo que 90 días o esté a nombre del titular.
        if (ticket is long tk && lista.All(t => t.Id != tk))
        {
            var (t, e) = await zd.TicketAsync(tk, cts.Token, forzar);
            if (t != null && TicketEsDe(x, t)) lista.Insert(0, t);
            else error = e ?? $"El ticket #{tk} no es de esta persona.";
        }
        var otros = ticket is long tk2 ? await _historial.OtrosEnTicketAsync(tk2, User.Identity?.Name, 3, cts.Token) : new();
        ViewData["elegir"] = elegir;
        ViewData["usuario"] = User.Identity?.Name;
        ViewData["contratos"] = ContratosDe(x);
        ViewData["quien"] = lista.ToDictionary(t => t.Id, t => DeQuien(x, t));
        ViewData["porContrato"] = contratos.Count > 0;
        return PartialView("_Llamada", new LlamadaVm
        {
            // Primero el que se atiende; después los asignados en Zendesk a quien mira (abiertos antes); luego los abiertos; luego por fecha.
            Tickets = lista.OrderByDescending(t => t.Id == ticket).ThenByDescending(t => t.EsDe(User.Identity?.Name) && t.Abierto)
                           .ThenByDescending(t => t.EsDe(User.Identity?.Name)).ThenByDescending(t => t.Abierto).ThenByDescending(t => t.Creado).ToList(),
            Atendiendo = ticket, OtrosEnNexus = otros, Error = error, Dias = DiasDeTickets, Llave = caseCode,
        });
    }

    /// <summary>Un ticket completo: campos, conversación (interna y pública) y documentos. Solo si es de esta persona.</summary>
    [HttpGet]
    public async Task<IActionResult> LlamadaTicket(Guid caseCode, long id, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        if (Servicio<LlamadaZendeskService>() is not { } zd) return NoContent();
        using var cts = Limite(ct, 30);
        var conv = await zd.ConversacionAsync(id, cts.Token, forzar);
        if (conv == null) return StatusCode(503);
        if (!TicketEsDe(x, conv.Ticket)) return NotFound("El ticket no es de esta persona.");
        ViewData["llave"] = caseCode;
        ViewData["contratos"] = ContratosDe(x);
        return PartialView("_LlamadaTicket", conv);
    }

    /// <summary>Un documento del ticket (lo que mandó el cliente, la carta, la captura), pasando por Nexus.</summary>
    [HttpGet]
    public async Task<IActionResult> AdjuntoLlamada(Guid caseCode, long ticket, long adjunto)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null || Servicio<LlamadaZendeskService>() is not { } zd) return NotFound();
        var (t, _) = await zd.TicketAsync(ticket, ct);
        if (t == null || !TicketEsDe(x, t)) return NotFound("El documento no es de un ticket de esta persona.");
        var r = await HttpContext.RequestServices.GetRequiredService<VinculoSobreService>().AbrirAdjuntoDelTicketAsync(ticket, adjunto, ct);
        if (r == null) return NotFound("El documento ya no está en Zendesk.");
        return await ServirAdjuntoAsync(r.Value, ct);
    }

    /// <summary>Los números de contrato de la persona (no son tickets aunque lleven «#»).</summary>
    private static HashSet<string> ContratosDe(Contexto x) =>
        x.Cliente.Salud.Concat(x.Cliente.SaludContratada).Concat(x.Cliente.Servicios)
            .Select(f => f.C.Numero.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToHashSet();

    /// <summary>Un contrato con más beneficiarios que esto es de grupo (corporativo, pool): sus tickets por número de contrato
    /// serían de los compañeros de trabajo, no de la familia. De esos solo se buscan la persona y su familia directa por cédula.</summary>
    private const int MaxBeneficiariosParaContrato = 12;

    private static string N(string? s) => (s ?? "").Trim().TrimStart('0');

    /// <summary>A quién se buscan los tickets de la llamada: la persona y los beneficiarios de sus contratos de salud (por cédula),
    /// y esos contratos (por número), salvo los de grupo.</summary>
    private static (List<string> Cedulas, List<int> Contratos) GenteDeLaLlamada(Contexto x)
    {
        var filas = x.Cliente.Salud.Concat(x.Cliente.SaludContratada).ToList();
        var deFamilia = filas.Where(f => !x.Cliente.TotalBeneficiarios.TryGetValue(BuscadorClientesService.Clave(f.C), out var n) || n <= MaxBeneficiariosParaContrato).ToList();
        var cedulas = new List<string> { x.Cliente.Documento ?? "" };
        foreach (var f in deFamilia)
            if (x.Cliente.Beneficiarios.TryGetValue(BuscadorClientesService.Clave(f.C), out var l))
                cedulas.AddRange(l.Where(b => b.Documento != null).OrderByDescending(b => b.Activo).Select(b => b.Documento!));
        return (cedulas.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct().Take(16).ToList(), deFamilia.Select(f => f.C.Numero).Distinct().ToList());
    }

    /// <summary>Los beneficiarios de los contratos de la persona, por cédula sin el cero.</summary>
    private static Dictionary<string, BeneficiarioHallado> FamiliaDe(Contexto x)
    {
        var d = new Dictionary<string, BeneficiarioHallado>();
        foreach (var l in x.Cliente.Beneficiarios.Values)
            foreach (var b in l)
                if (N(b.Documento) is { Length: >= 6 } k && b.Persona != x.Cliente.Persona) d.TryAdd(k, b);
        return d;
    }

    /// <summary>De quién es el ticket, para marcarlo en la lista: de la persona, de un beneficiario suyo o de uno de sus contratos.</summary>
    private static string? DeQuien(Contexto x, TicketLlamada t)
    {
        var doc = N(x.Cliente.Documento);
        if (doc.Length >= 6 && N(t.CedulaBeneficiario) == doc) return null;   // suyo: no se marca
        var familia = FamiliaDe(x);
        if (familia.TryGetValue(N(t.CedulaBeneficiario), out var b)) return $"De {Primero(b.Nombre)} ({Relacion(b)})";
        if (doc.Length >= 6 && N(t.CedulaCliente) == doc)
            return t.NombreBeneficiario is { Length: > 0 } nb ? $"De {Primero(nb)}, como titular" : "Como titular";
        if (familia.TryGetValue(N(t.CedulaCliente), out var c)) return $"Lo pidió {Primero(c.Nombre)} ({Relacion(c)})";
        return t.Contrato is int k ? $"Del contrato {k}" + (t.NombreBeneficiario is { Length: > 0 } n2 ? $" · {Primero(n2)}" : "") : null;
        static string Relacion(BeneficiarioHallado b) => b.EsTitular ? "titular" : b.Relacion.ToLowerInvariant();
        static string Primero(string nombre)
        {
            // «APELLIDO APELLIDO NOMBRE NOMBRE» → «Nombre Apellido»: lo que se dice al teléfono.
            var w = nombre.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            string T(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..].ToLowerInvariant();
            return w.Length >= 3 ? $"{T(w[2])} {T(w[0])}" : string.Join(" ", w.Select(T));
        }
    }

    /// <summary>¿El ticket es de esta persona? Por su cédula o la de un beneficiario suyo (como beneficiario o como cliente, con
    /// o sin el cero) o por uno de sus contratos.</summary>
    private static bool TicketEsDe(Contexto x, TicketLlamada t)
    {
        var doc = N(x.Cliente.Documento);
        if (doc.Length >= 6 && (N(t.CedulaBeneficiario) == doc || N(t.CedulaCliente) == doc)) return true;
        var familia = FamiliaDe(x);
        if (familia.ContainsKey(N(t.CedulaBeneficiario)) || familia.ContainsKey(N(t.CedulaCliente))) return true;
        return t.Contrato is int k && x.Cliente.Salud.Concat(x.Cliente.SaludContratada).Any(f => f.C.Numero == k);
    }
}
