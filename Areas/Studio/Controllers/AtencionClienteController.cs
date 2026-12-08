using System.Globalization;
using app_ocr_ai_models.Services.Afiliado;
using app_ocr_ai_models.Services.Atencion;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// ATENCIÓN AL CLIENTE — el módulo del asesor que atiende llamadas.
//
// Busca a la persona (cédula, pasaporte, nombre, contrato o sobre) y abre su ficha, que es LA MISMA de Auditoría de Casos:
// la tarjeta del paciente con su contrato, plan, deducible y carencias, y debajo las fichas que cuentan (contratos,
// preexistencias, formulario de visaciones, sobres, quejas, crédito de farmacia, liquidaciones). Cada una llega sola, con su
// cantidad, y un clic abre su cajón lateral.
//
// No hay un caso: hay una persona. Las vistas y los scripts de Auditoría (Views/AuditoriaCasos/_*.cshtml, js/app/aud-*.js)
// se usan tal cual, sin tocarlos; lo que cambia es de dónde sale cada parte: de las acciones de este controlador
// (AtencionClienteController.Fichas.cs), que tienen los mismos nombres que las de Auditoría y reciben, en vez del código de un
// caso, la «llave» de la persona y del contrato que muestra la ficha (LlaveDe). Solo lee.
// =============================================================================

public sealed class AtencionIndexVm
{
    public string Texto { get; set; } = "";
    /// <summary>Filtros del listado (código de producto, «activo»/«inactivo», región): se aplican en el servidor.</summary>
    public string? Producto { get; set; }
    public string? Estado { get; set; }
    public string? Region { get; set; }
    /// <summary>Búsqueda por nombre: la página sale enseguida y los resultados se piden aquí (por tandas).</summary>
    public string? SeguirUrl { get; set; }
    /// <summary>Por qué no se pudo abrir la ficha desde un ticket de Zendesk (sale arriba de Buscar).</summary>
    public string? AvisoTicket { get; set; }
    public bool ConFiltros => !string.IsNullOrEmpty(Producto) || !string.IsNullOrEmpty(Estado) || !string.IsNullOrEmpty(Region);
    public ResultadoBusqueda? Resultado { get; set; }
    public HistorialAtencion Historial { get; set; } = new();
    /// <summary>La lista de atenciones de la primera pantalla (atencion.Atencion), una página, con sus filtros.</summary>
    public List<app_ocr_ai_models.Services.Atencion.Atencion> Atenciones { get; set; } = new();
    public int AtTotal { get; set; }
    public int AtPagina { get; set; } = 1;
    public const int AtTam = 20;
    /// <summary>1 (hoy), 7 o 30 días.</summary>
    public int AtDias { get; set; } = 7;
    public bool AtMias { get; set; }
    /// <summary>«abierta», «cerrada» o null (todas).</summary>
    public string? AtEstado { get; set; }
    public string? AtTexto { get; set; }
    public bool AtConFiltros => AtDias != 7 || AtMias || AtEstado != null || !string.IsNullOrWhiteSpace(AtTexto);
}

public sealed class AtencionClienteVm
{
    public ClienteHallado Cliente { get; set; } = default!;
    /// <summary>Lo que se buscó para llegar aquí (para volver a esa búsqueda).</summary>
    public string? Texto { get; set; }
    /// <summary>El ticket de Zendesk de la llamada, si se entró por él.</summary>
    public long? Ticket { get; set; }
    /// <summary>La atención se eligió «sin ticket».</summary>
    public bool SinTicket { get; set; }
    /// <summary>Se abrió una atención de la lista que ya no está en curso para este asesor (cerrada, vencida o de otro): se
    /// muestra como quedó, con su ticket, sin crear otra.</summary>
    public long? AtencionVista { get; set; }
    /// <summary>El contrato que muestra la ficha: el que se pidió, o el vigente, o el más reciente. Null si no tiene ninguno.</summary>
    public FilaRecorrido? Fila { get; set; }
    /// <summary>Ese contrato está a su nombre, pero no es beneficiario en él (lo contrata para otros).</summary>
    public bool Contrata { get; set; }
    /// <summary>La ficha de Armonix de ese contrato para esta persona: plan, deducible, carencias, preexistencias y beneficiarios.
    /// Null si Armonix no respondió: la tarjeta sale con lo que ya se sabe.</summary>
    public FichaAfiliado? Ficha { get; set; }
    /// <summary>La llave que reciben las partes de la ficha (persona + contrato), con forma de código de caso.</summary>
    public Guid Llave { get; set; }
    public bool ConSobres { get; set; }
    public bool ConQuejas { get; set; }
    public bool ConFarmacia { get; set; }
}

[Area("Studio")]
[Authorize]
public sealed partial class AtencionClienteController : Controller
{
    private readonly BuscadorClientesService _buscador;
    private readonly HistorialAtencionService _historial;
    private readonly IMemoryCache _cache;
    private readonly ILogger<AtencionClienteController> _log;

    public AtencionClienteController(BuscadorClientesService buscador, HistorialAtencionService historial, IMemoryCache cache,
                                     ILogger<AtencionClienteController> log)
    {
        _buscador = buscador; _historial = historial; _cache = cache; _log = log;
    }

    /// <summary>Buscar cliente. Con una sola persona encontrada por su documento, contrato o sobre, se abre su ficha directamente.</summary>
    [HttpGet]
    public async Task<IActionResult> Index(string? q, int p = 1, bool seguir = false, string? producto = null, string? estado = null,
                                           string? region = null, bool volver = false, long? ticket = null,
                                           int dias = 7, bool mias = false, string? est = null, string? at = null, int pag = 1, CancellationToken ct = default)
    {
        // «#9812044» o «ticket 9812044» en la caja, o ?ticket= (la central puede abrir así): se entra por el ticket de la llamada.
        if (ticket == null && q is { } tq && System.Text.RegularExpressions.Regex.Match(tq.Trim(), @"^(?:#|ticket\s*#?)\s*(\d{5,12})$", System.Text.RegularExpressions.RegexOptions.IgnoreCase) is { Success: true } mt)
            ticket = long.Parse(mt.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        if (ticket is long tk && !seguir) return await DesdeTicketAsync(tk, ct);
        static string? Filtro(string? v) => string.IsNullOrWhiteSpace(v) || v.Length > 20 ? null : v.Trim().ToUpperInvariant();
        var vm = new AtencionIndexVm { Texto = (q ?? "").Trim(), Producto = Filtro(producto), Estado = Filtro(estado), Region = Filtro(region) };
        if (vm.Texto.Length > 0 && !seguir && BuscadorClientesService.Interpretar(vm.Texto).Como == "nombre")
        {
            vm.SeguirUrl = Url.Action(nameof(Index), new { q = vm.Texto, p, seguir = true, producto = vm.Producto, estado = vm.Estado, region = vm.Region });
            await InicioAsync(vm, dias, mias, est, at, pag, ct);
            return View(vm);
        }
        if (vm.Texto.Length > 0)
        {
            vm.Resultado = await _buscador.BuscarAsync(vm.Texto, p, ct);
            var r = vm.Resultado;
            // Al historial va la búsqueda terminada, una vez: no cada tanda de una búsqueda por nombre ni cada cambio de página.
            // Tampoco un apellido solo y demasiado común: no llevó a nadie y no sirve para volver.
            if (r.Buscado && r.Error == null && r.Completa && r.ApellidoComun == null && (seguir || p <= 1)) await _historial.BusquedaAsync(r);
            foreach (var c in r.Clientes) Guardar(c);
            // La pantalla pide sola la continuación de una búsqueda por nombre: solo cambia la parte de los resultados.
            if (seguir) return PartialView("_Resultados", vm);
            // Volviendo desde la ficha no se reabre: el asesor quiere ver la búsqueda.
            if (r.Clientes.Count == 1 && r.Como.Como != "nombre" && !vm.ConFiltros && !volver)
                return RedirectToAction(nameof(Atender), new { persona = r.Clientes[0].Persona, q = vm.Texto, contrato = ContratoBuscado(r.Clientes[0]) });
        }
        else if (seguir) return NoContent();
        await InicioAsync(vm, dias, mias, est, at, pag, ct);
        return View(vm);
    }

    /// <summary>
    /// Lo de la primera pantalla: la lista de atenciones (de todos los asesores o solo las mías, de hoy, 7 o 30 días, por estado
    /// y por texto), paginada en la base; y al costado las fichas que este asesor fue abriendo (que no son lo mismo).
    /// </summary>
    private async Task InicioAsync(AtencionIndexVm vm, int dias, bool mias, string? est, string? at, int pag, CancellationToken ct)
    {
        vm.AtDias = dias is 1 or 7 or 30 ? dias : 7;
        vm.AtMias = mias;
        vm.AtEstado = est is "abierta" or "cerrada" ? est : null;
        vm.AtTexto = string.IsNullOrWhiteSpace(at) ? null : at.Trim()[..Math.Min(at.Trim().Length, 60)];
        vm.AtPagina = Math.Max(1, pag);
        // «Hoy» es el día de Ecuador; los demás, los últimos N días.
        var desde = vm.AtDias == 1 ? app_ocr_ai_models.Services.HoraEcuador.AUtc(app_ocr_ai_models.Services.HoraEcuador.DeUtc(DateTime.UtcNow).Date)
                                   : DateTime.UtcNow.AddDays(-vm.AtDias);
        vm.Historial = await _historial.RecientesAsync(User.Identity?.Name, ct);
        (vm.Atenciones, vm.AtTotal) = await HttpContext.RequestServices.GetRequiredService<AtencionesService>()
            .ListarAsync(vm.AtMias ? User.Identity?.Name : null, desde, vm.AtEstado, vm.AtTexto, vm.AtPagina, AtencionIndexVm.AtTam, ct);
    }

    /// <summary>
    /// Entrar por el ticket de la llamada: se lee el ticket, se busca a la persona por la cédula que trae (la del beneficiario y,
    /// si no, la del cliente) y se abre su ficha con el contrato del ticket. Si no se puede, se dice por qué en Buscar.
    /// </summary>
    private async Task<IActionResult> DesdeTicketAsync(long ticket, CancellationToken ct)
    {
        IActionResult Aviso(string texto, string? q = null) => View(nameof(Index), new AtencionIndexVm { Texto = q ?? "", AvisoTicket = texto, Historial = new HistorialAtencion() });
        if (Servicio<LlamadaZendeskService>() is not { } zd) return Aviso("La lectura de tickets de Zendesk no está activa en este ambiente.");
        var (t, error) = await zd.TicketAsync(ticket, ct);
        if (t == null) return Aviso(error ?? $"No se pudo leer el ticket #{ticket}.");
        if (t.Cedula == null) return Aviso($"El ticket #{ticket} ({t.FormularioNombre}) no trae la cédula del cliente: búscalo por su nombre o su contrato.", t.Contrato?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var r = await _buscador.BuscarAsync(t.Cedula, 1, ct);
        foreach (var c in r.Clientes) Guardar(c);
        var quien = r.Clientes.FirstOrDefault(c => t.Contrato is int k && c.Salud.Concat(c.SaludContratada).Any(f => f.C.Numero == k)) ?? r.Clientes.FirstOrDefault();
        if (quien == null) return Aviso($"El ticket #{ticket} trae la cédula {t.Cedula}, pero no hay nadie con esa cédula en Armonix.", t.Cedula);
        return RedirectToAction(nameof(Cliente), new { persona = quien.Persona, q = t.Cedula, contrato = t.Contrato, ticket });
    }

    /// <summary>
    /// La ficha del cliente. Con la página sale la tarjeta (quién es y el contrato que se muestra: el pedido, el vigente o el más
    /// reciente); las fichas de abajo las pide la pantalla por partes, cada una a su acción.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Cliente(int persona, string? q, int? contrato = null, long? ticket = null, long? atencion = null, CancellationToken ct = default)
    {
        // Los catálogos de los combos de los buscadores (tarifario, red, vademécum, correlaciones), en segundo plano: cuando el asesor
        // abra uno ya están en memoria. Si ya están, no hace nada.
        Datos.Calentar();
        ClienteHallado? c;
        try { c = await ClienteAsync(persona, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "[Atención] No se pudo abrir la ficha de la persona {Persona}.", persona);
            return View(nameof(Index), new AtencionIndexVm
            {
                Texto = (q ?? "").Trim(),
                Resultado = new ResultadoBusqueda { Como = BuscadorClientesService.Interpretar(q), Error = "Armonix no respondió al abrir la ficha." }
            });
        }
        if (c == null) return RedirectToAction(nameof(Index), new { q });
        await _historial.ConsultaAsync(c);
        // La atención: el ticket que se eligió (0 = sin ticket) queda atado; si no viene, el de la atención abierta de este
        // asesor con esta persona. Así, al volver a entrar, sigue en el mismo ticket.
        var atenciones = HttpContext.RequestServices.GetRequiredService<AtencionesService>();
        // Desde la lista de atenciones: se entra con SU ticket y SU contrato, sin elegir de nuevo. Si es la abierta de este asesor,
        // sigue en ella; si está cerrada (o es de otro asesor), se muestra como quedó y «Atender de nuevo» la retoma a un clic.
        long? vista = null;
        if (atencion is long aid && ticket == null && await atenciones.PorIdAsync(aid, ct) is { } la
            && (la.Persona == c.Persona || c.Fichas.Contains(la.Persona)))
        {
            contrato ??= la.Contrato;
            ticket = la.Ticket ?? 0;
            if (!(la.Abierta && string.Equals(la.Usuario, User.Identity?.Name, StringComparison.OrdinalIgnoreCase))) vista = la.Id;
        }
        if (vista == null && ticket is long tk)
        {
            // Atender (o cambiar de ticket): queda en atencion.Atencion; el cambio, en su historial.
            await _historial.TicketAsync(tk, c.Persona);
            var (fAt, _) = ContratoDe(c, contrato ?? 0);
            await atenciones.AtenderAsync(User.Identity?.Name, c.Persona, c.Nombre, c.Documento, contrato ?? fAt?.C.Numero, tk > 0 ? tk : null, ct);
        }
        else if (vista == null && await atenciones.AbiertaAsync(User.Identity?.Name, c.Persona, ct) is { } abierta)
            ticket = abierta.Ticket ?? 0;
        // Atendiendo un ticket, la ficha se abre con el contrato del ticket (si la persona lo tiene).
        if (ticket is long tkc && tkc > 0 && contrato == null) contrato = await ContratoDelTicketAsync(c, tkc, ct);
        var (fila, contrata) = ContratoDe(c, contrato ?? 0);
        // La página sale sin esperar a Armonix: si la ficha del contrato ya se leyó, va; si no, sus partes (preexistencias) las
        // pide la pantalla después y llegan solas (PreexFicha).
        FichaAfiliado? ficha = fila == null ? null : FichaGuardada(c, fila, contrata);
        return View(new AtencionClienteVm
        {
            Cliente = c, Texto = q, Ticket = ticket > 0 ? ticket : null, SinTicket = ticket == 0, AtencionVista = vista, Fila = fila, Contrata = contrata, Ficha = ficha, Llave = LlaveDe(c.Persona, fila?.C.Numero ?? 0),
            ConSobres = Servicio<app_ocr_ai_models.Services.Sobres.DocumentosPreviosService>() != null,
            ConQuejas = Servicio<QuejasClienteService>() != null,
            ConFarmacia = Servicio<CreditoFarmaciaService>() != null,
        });
    }

    // ── La persona, su contrato y su llave ───────────────────────────────────────────────────────────────

    private void Guardar(ClienteHallado c)
    {
        foreach (var f in c.Fichas) _cache.Set($"atn:cliente:{f}", c, TimeSpan.FromMinutes(10));
    }

    /// <summary>La persona con sus contratos, guardada 10 minutos: cada parte de la ficha la necesita y no se vuelve a consultar.</summary>
    private async Task<ClienteHallado?> ClienteAsync(int persona, CancellationToken ct)
    {
        if (persona <= 0) return null;
        if (_cache.TryGetValue($"atn:cliente:{persona}", out ClienteHallado? ya) && ya != null) return ya;
        var c = await _buscador.ClienteAsync(persona, ct);
        if (c != null) Guardar(c);
        return c;
    }

    /// <summary>El número del contrato que coincidió con lo buscado (por contrato o por sobre), para abrir la ficha en él.</summary>
    internal static int? ContratoBuscado(ClienteHallado c)
    {
        var n = c.Coinciden.Select(k => int.TryParse(k.Split('|').Last(), out var x) ? x : 0).FirstOrDefault(x => x > 0);
        return n > 0 ? n : null;
    }

    /// <summary>
    /// El contrato que muestra la ficha: el pedido por su número, si es de la persona; si no, el suyo vigente; si no, uno vigente a
    /// su nombre (lo contrata para otros); si no, el más reciente. Null si no tiene ninguno.
    /// </summary>
    private static (FilaRecorrido? Fila, bool Contrata) ContratoDe(ClienteHallado c, int numero)
    {
        var propios = c.Salud.ToList();
        var suyos = c.SaludContratada.ToList();
        if (numero > 0)
        {
            if (propios.Concat(c.Servicios).FirstOrDefault(x => x.C.Numero == numero) is { } p) return (p, false);
            if (suyos.Concat(c.Contrata.Filas).FirstOrDefault(x => x.C.Numero == numero) is { } s) return (s, true);
        }
        if (propios.FirstOrDefault(x => x.Abierto) is { } a) return (a, false);
        if (suyos.FirstOrDefault(x => x.Abierto) is { } b) return (b, true);
        if (propios.FirstOrDefault() is { } d) return (d, false);
        if (suyos.FirstOrDefault() is { } e) return (e, true);
        return (c.Servicios.FirstOrDefault(), false);
    }

    /// <summary>La ficha de Armonix del contrato para la persona (plan, deducible, carencias, preexistencias, beneficiarios). 10 min.</summary>
    /// <summary>La ficha del contrato si ya está guardada (no consulta Armonix).</summary>
    private FichaAfiliado? FichaGuardada(ClienteHallado c, FilaRecorrido fila, bool contrata)
    {
        var quien = !contrata && fila.C.Ficha > 0 ? fila.C.Ficha : c.Persona;
        return _cache.TryGetValue($"atn:ficha:{quien}:{BuscadorClientesService.Clave(fila.C)}", out FichaAfiliado? ya) ? ya : null;
    }

    private async Task<FichaAfiliado?> FichaAsync(ClienteHallado c, FilaRecorrido fila, bool contrata, CancellationToken ct)
    {
        var quien = !contrata && fila.C.Ficha > 0 ? fila.C.Ficha : c.Persona;
        var clave = $"atn:ficha:{quien}:{BuscadorClientesService.Clave(fila.C)}";
        if (_cache.TryGetValue(clave, out FichaAfiliado? ya) && ya != null) return ya;
        var f = await HttpContext.RequestServices.GetRequiredService<FichaAfiliadoService>()
            .ResolverAsync(null, fila.C.Numero.ToString(CultureInfo.InvariantCulture), fila.C.Producto, fila.C.Region, quien, ct);
        if (f != null) _cache.Set(clave, f, TimeSpan.FromMinutes(10));
        return f;
    }

    // Las vistas de Auditoría piden en cada enlace el código de un caso (un Guid). Aquí ese lugar lo ocupa una llave con la
    // persona y el número del contrato que muestra la ficha; lo demás de la llave es una marca fija para reconocerla.
    private const short MarcaB = unchecked((short)0xA7E0), MarcaC = 0x4C11;
    private static readonly byte[] MarcaD = { 0xA7, 0xC1, 0x1E, 0x01 };

    internal static Guid LlaveDe(int persona, int contrato)
    {
        var d = new byte[8];
        BitConverter.TryWriteBytes(d.AsSpan(0, 4), contrato);
        MarcaD.CopyTo(d, 4);
        return new Guid(persona, MarcaB, MarcaC, d);
    }

    internal static (int Persona, int Contrato)? DeLlave(Guid llave)
    {
        var b = llave.ToByteArray();   // a (4) · b (2) · c (2) · d (8)
        if (BitConverter.ToInt16(b, 4) != MarcaB || BitConverter.ToInt16(b, 6) != MarcaC || !b.AsSpan(12, 4).SequenceEqual(MarcaD)) return null;
        var persona = BitConverter.ToInt32(b, 0);
        return persona > 0 ? (persona, BitConverter.ToInt32(b, 8)) : null;
    }

    /// <summary>De quién es la parte que se pide: la persona, el contrato que muestra su ficha y si lo contrata sin ser beneficiaria.</summary>
    private sealed record Contexto(ClienteHallado Cliente, FilaRecorrido? Fila, bool Contrata)
    {
        public (string Region, string Producto, int Numero)? Contrato => Fila == null ? null : (Fila.C.Region, Fila.C.Producto, Fila.C.Numero);
    }

    private async Task<Contexto?> ContextoAsync(Guid llave, CancellationToken ct)
    {
        if (DeLlave(llave) is not { } k) return null;
        var c = await ClienteAsync(k.Persona, ct);
        if (c == null) return null;
        var (fila, contrata) = ContratoDe(c, k.Contrato);
        return new Contexto(c, fila, contrata);
    }

    // ── Lo que comparten las partes ──────────────────────────────────────────────────────────────────────

    private T? Servicio<T>() where T : class => HttpContext.RequestServices.GetService<T>();

    /// <summary>
    /// Una vista de Auditoría (se busca también en Views/AuditoriaCasos: VistasDeAuditoria) con sus enlaces apuntando a las
    /// acciones de este controlador, que se llaman igual. Las vistas escriben «/Studio/AuditoriaCasos/…» con el nombre fijo.
    /// </summary>
    /// <param name="decir">La frase «Para decirle al cliente», que se pone al inicio del cuerpo del cajón (o de la respuesta, si no tiene cajón).</param>
    private async Task<IActionResult> ParteAsync(string vista, object modelo, string? decir = null)
    {
        var motor = HttpContext.RequestServices.GetRequiredService<ICompositeViewEngine>();
        var hallada = motor.FindView(ControllerContext, vista, isMainPage: false);
        if (!hallada.Success) throw new InvalidOperationException($"No está la vista «{vista}».");
        await using var salida = new StringWriter();
        var datos = new ViewDataDictionary(ViewData) { Model = modelo };
        await hallada.View.RenderAsync(new ViewContext(ControllerContext, hallada.View, datos, TempData, salida, new HtmlHelperOptions()));
        var html = ALoMio(salida.ToString());
        if (decir != null)
        {
            var bloque = "<div class=\"atc-decir\"><i class=\"fa fa-commenting-o\" aria-hidden=\"true\"></i><div><small>Para decirle al cliente</small><p>"
                         + System.Net.WebUtility.HtmlEncode(decir) + "</p></div></div>";
            var cuerpo = html.IndexOf("class=\"hp-cuerpo", StringComparison.Ordinal);
            var fin = cuerpo < 0 ? -1 : html.IndexOf('>', cuerpo);
            html = fin < 0 ? bloque + html : html.Insert(fin + 1, bloque);
        }
        return Content(html, "text/html; charset=utf-8");
    }

    /// <summary>
    /// Los enlaces a Auditoría, a este controlador. Y las frases de las vistas que hablan del «caso» o de «este sobre»: aquí no
    /// hay caso, hay una persona y el contrato que muestra su ficha. (El orden importa: las frases largas van antes.)
    /// </summary>
    private static string ALoMio(string html)
    {
        html = html.Replace("/Studio/AuditoriaCasos/", "/Studio/AtencionCliente/");
        foreach (var (de, a) in Frases) html = html.Replace(de, a);
        return System.Text.RegularExpressions.Regex.Replace(html, @"los (\d+) meses antes de este sobre y los que llegaron después, hasta hoy", "los últimos $1 meses");
    }

    private static readonly (string De, string A)[] Frases =
    {
        ("Arriba, la del contrato del caso; abajo", "Arriba, la de este contrato; abajo"),
        ("del contrato del caso", "de este contrato"),
        ("el contrato del caso", "este contrato"),
        ("Contrato del caso", "Este contrato"),
        ("Paciente del caso. ", ""),
        ("el plan del caso", "el plan de la ficha"),
        ("el del caso", "el de la ficha"),
        ("la del caso", "la de este contrato"),
        ("al del caso", "a este contrato"),
        ("Sobres anteriores: ", "Sobres de reembolso: "),
        ("Sin sobres anteriores en", "Sin sobres de reembolso en"),
        ("Documentos de sobres anteriores", "Sobres de reembolso y sus documentos"),
        ("¿Faltan documentos? Búscalos en sus reembolsos anteriores", "Busca un documento en sus reembolsos"),
        (" (aparte de este)", ""),
        ("Búsquedas guardadas de este caso", "Búsquedas de esta sesión"),
        ("(la búsqueda queda guardada en el caso)", "(la búsqueda queda en la lista de abajo)"),
    };
}
