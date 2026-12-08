using app_ocr_ai_models.Services.Afiliado;
using app_ocr_ai_models.Services.Atencion;
using app_tramites.Services.Ai.Tools;
using Microsoft.AspNetCore.Mvc;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// Más cajones propios de Atención al cliente (como los de AtencionClienteController.Llamadas.cs): pagos y bloqueo del
// contrato, Vitality, certificados, red de atención y datos de contacto. Los cuatro primeros usan las consultas del chat del
// cliente (DatosDelClienteService). Cada acción devuelve [data-atn=chip] y [data-atn=panel] > .hp (atencion-cajones.js).
// 204: no aplica o no está activo; 503: la fuente no respondió.
// =============================================================================
public sealed partial class AtencionClienteController
{
    /// <summary>Las personas del contrato que muestra la ficha (y las fichas del cliente): con ellas se comprueba que el contrato es suyo.</summary>
    /// <summary>Lo que tardó cada paso de un buscador de cajón, en la cabecera Server-Timing (se ve en la pestaña Red del navegador):
    /// así se sabe si lo lento es abrir al cliente, su plan o la consulta, sin adivinar.</summary>
    private sealed class Tiempos
    {
        private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
        private readonly List<string> _partes = new();
        public void Marca(string paso) { _partes.Add($"{paso};dur={_sw.Elapsed.TotalMilliseconds:0}"); _sw.Restart(); }
        public void Poner(HttpResponse r) { if (_partes.Count > 0) r.Headers["Server-Timing"] = string.Join(", ", _partes); }
    }

    private static List<int> PersonasDe(Contexto x)
    {
        var l = new List<int>(x.Cliente.Fichas);
        if (x.Fila != null && x.Cliente.Beneficiarios.TryGetValue(BuscadorClientesService.Clave(x.Fila.C), out var bs)) l.AddRange(bs.Select(b => b.Persona));
        return l.Distinct().ToList();
    }

    private DatosDelClienteService Datos => HttpContext.RequestServices.GetRequiredService<DatosDelClienteService>();

    // ── Pagos: al día o bloqueado ────────────────────────────────────────────────────────────────────────

    [HttpGet]
    public async Task<IActionResult> Pagos(Guid caseCode, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        if (x.Contrato is not { } k) return NoContent();
        using var cts = Limite(ct, 40);
        var r = await Datos.MoraAsync(k.Numero, k.Region, k.Producto, PersonasDe(x), cts.Token, forzar);
        if (r == null) return StatusCode(503);
        ViewData["contrato"] = k.Numero;
        return PartialView("_Pagos", r.FirstOrDefault());
    }

    // ── Vitality ─────────────────────────────────────────────────────────────────────────────────────────

    [HttpGet]
    public async Task<IActionResult> Vitality(Guid caseCode, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        using var cts = Limite(ct, 40);
        var k = x.Contrato;
        var r = await Datos.VitalityAsync(PersonasDe(x), k?.Numero, k?.Region, k?.Producto, cts.Token, forzar);
        if (r == null) return StatusCode(503);
        // El nombre de cada persona (la consulta trae solo su número): de las personas del contrato y del cliente.
        var nombres = new Dictionary<int, string> { [x.Cliente.Persona] = x.Cliente.Nombre };
        foreach (var f in x.Cliente.Fichas) nombres.TryAdd(f, x.Cliente.Nombre);
        if (x.Fila != null && x.Cliente.Beneficiarios.TryGetValue(BuscadorClientesService.Clave(x.Fila.C), out var bs))
            foreach (var b in bs) nombres.TryAdd(b.Persona, b.Nombre);
        ViewData["nombres"] = nombres;
        ViewData["fichas"] = x.Cliente.Fichas;
        return PartialView("_Vitality", r);
    }

    // ── Certificados ─────────────────────────────────────────────────────────────────────────────────────

    [HttpGet]
    public async Task<IActionResult> Certificados(Guid caseCode, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        if (x.Contrato is not { } k) return NoContent();
        using var cts = Limite(ct, 40);
        var r = await Datos.CertificadosAsync(k.Numero, k.Region, k.Producto, PersonasDe(x), cts.Token, forzar);
        if (r == null) return StatusCode(503);
        ViewData["llave"] = caseCode;
        ViewData["contrato"] = k.Numero;
        return PartialView("_Certificados", r);
    }

    /// <summary>Un certificado en PDF (lo genera Armonix), solo si es del contrato que muestra la ficha.</summary>
    [HttpGet]
    public async Task<IActionResult> Certificado(Guid caseCode, string? numero)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x?.Contrato is not { } k || string.IsNullOrWhiteSpace(numero)
            || !System.Text.RegularExpressions.Regex.IsMatch(numero, @"^[A-Za-z]{3}-\d{1,10}-[A-Za-z]{2,4}-\d{1,9}$")) return NotFound();
        var baseUrl = (HttpContext.RequestServices.GetRequiredService<IConfiguration>()["Saludsa:BaseUrls:ApiArmonix"] ?? "").TrimEnd('/');
        if (baseUrl.Length == 0) return StatusCode(503, "Falta la dirección de Armonix.");
        using var cts = Limite(ct, 60);
        try
        {
            if (!await Datos.CertificadoDelContratoAsync(numero, k.Numero, k.Region, k.Producto, cts.Token)) return NotFound("Ese certificado no es de este contrato.");
            var cabeceras = await HttpContext.RequestServices.GetRequiredService<ISaludsaTokenProvider>().GetAuthHeadersAsync(cts.Token);
            using var http = HttpContext.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient("SaludsaInternalApi");
            using var msg = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/certificados/downloadByNumeroCertificado/{Uri.EscapeDataString(numero)}");
            foreach (var (n, v) in cabeceras) msg.Headers.TryAddWithoutValidation(n, v);
            using var resp = await http.SendAsync(msg, cts.Token);
            var pdf = resp.IsSuccessStatusCode ? await resp.Content.ReadAsByteArrayAsync(cts.Token) : null;
            if (pdf == null || pdf.Length < 5 || pdf[0] != 0x25)
            {
                _log.LogWarning("[Atención] Armonix respondió {Codigo} ({Bytes} bytes) al certificado {Numero}.", (int)resp.StatusCode, pdf?.Length ?? 0, numero);
                return StatusCode(502, "Armonix no devolvió el certificado: vuelve a intentar.");
            }
            return ServirArchivo(pdf, $"Certificado_{numero}.pdf");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "[Atención] No se pudo traer el certificado {Numero}.", numero);
            return StatusCode(502, "Armonix no devolvió el certificado: vuelve a intentar.");
        }
    }

    // ── Red de atención ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>El plan con el que se mira la red: el de la ficha de Armonix (con su nivel) o, si no está, el del contrato.</summary>
    private async Task<(string Producto, string? Plan, int? Version, int? Nivel)?> PlanAsync(Contexto x, CancellationToken ct)
    {
        if (x.Fila == null) return null;
        FichaAfiliado? f = null;
        try { f = await FichaAsync(x.Cliente, x.Fila, x.Contrata, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _log.LogWarning(ex, "[Atención] Sin la ficha para la red."); }
        return (x.Fila.C.Producto, f?.CodigoPlanInterno ?? x.Fila.C.CodigoPlan, f?.VersionPlan ?? x.Fila.C.VersionPlan, f?.NivelContrato);
    }

    /// <summary>
    /// El cajón de la red: el buscador con todos sus filtros (combos de selección múltiple, red_opciones). Arranca con la ciudad
    /// donde vive el cliente (Cl03Personas.DomicilioCiudad), si ahí hay prestadores en convenio: casi siempre pregunta por la suya.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Red(Guid caseCode)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        using var cts = Limite(ct, 30);
        if (await PlanAsync(x, cts.Token) is not { } p) return NoContent();
        var opciones = Datos.OpcionesAsync("red", CancellationToken.None);
        var ciudades = new List<OpcionFiltro>();
        try
        {
            if (await Datos.CiudadDeAsync(x.Cliente.Persona, cts.Token) is { } c)
            {
                // Solo si en esa ciudad hay prestadores en convenio (si el catálogo no llega a tiempo, se pone igual).
                var cat = await Task.WhenAny(opciones, Task.Delay(TimeSpan.FromSeconds(6), ct)) == opciones ? opciones.Result?.GetValueOrDefault("ciudad") : null;
                var op = cat?.FirstOrDefault(o => o.Valor == c.Codigo.ToString());
                if (cat == null || op != null) ciudades.Add(op ?? new OpcionFiltro(c.Codigo.ToString(), c.Nombre, null, 0));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _log.LogWarning(ex, "[Atención] Sin la ciudad del cliente para la red."); }
        ViewData["llave"] = caseCode;
        ViewData["plan"] = p;
        ViewData["nombrePlan"] = x.Fila!.NombreDelPlan;
        ViewData["ciudadCliente"] = ciudades;
        return PartialView("_Red");
    }

    /// <summary>Los prestadores que cumplen los filtros, paginados en la base, mirando si están en la red del plan del cliente.</summary>
    [HttpGet]
    public async Task<IActionResult> RedBuscar(Guid caseCode, string[]? ciudad, string[]? tipo, string[]? especialidad, string[]? sector,
        string[]? prestador, string[]? centro, string? convenio, string? red, string? orden, int pag = 1)
    {
        var ct = HttpContext.RequestAborted;
        var t = new Tiempos();
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        t.Marca("cliente");
        var f = new FiltroRed
        {
            Ciudades = OpcionesFiltro.Numeros(ciudad), Tipos = OpcionesFiltro.Lista(tipo), Especialidades = OpcionesFiltro.Lista(especialidad),
            Sectores = OpcionesFiltro.Lista(sector).Select(s => OpcionesFiltro.SinTildes(s).ToUpperInvariant()).ToList(),
            Prestadores = OpcionesFiltro.Numeros(prestador), Centros = OpcionesFiltro.Numeros(centro),
            Convenio = convenio is "si" or "no" ? convenio : null, Red = red is "red" or "fuera" ? red : null,
            Orden = orden == "nombre" ? "nombre" : "red", Pagina = Math.Max(1, pag),
        };
        ViewData["filtro"] = f;
        if (!f.HayQueBuscar) return PartialView("_RedResultados", null);
        using var cts = Limite(ct, 45);
        if (await PlanAsync(x, cts.Token) is not { } p) return NoContent();
        t.Marca("plan");
        var r = await Datos.RedAtencionAsync(f, p.Producto, p.Plan, p.Version, p.Nivel, cts.Token);
        if (r == null) return StatusCode(503);
        t.Marca("consulta");
        // Si en las ciudades elegidas no hay nada que le convenga (Daule: un solo pediatra, fuera de su red), se le ofrece la ciudad con
        // más prestadores de la misma provincia (Guayaquil), para sumarla con un clic.
        if (f.Ciudades.Count > 0 && f.Red != "fuera" && f.Pagina == 1 && !r.Any(z => z.I("Conviene") == 1)
            && (await Datos.OpcionesAsync("red", cts.Token))?.GetValueOrDefault("ciudad") is { } cat)
        {
            var elegidas = cat.Where(o => f.Ciudades.Contains(int.TryParse(o.Valor, out var n) ? n : 0)).ToList();
            ViewData["tambienEn"] = elegidas.Where(o => o.Detalle != null)
                .Select(o => cat.Where(y => y.Detalle == o.Detalle && !f.Ciudades.Contains(int.TryParse(y.Valor, out var n) ? n : 0)).MaxBy(y => y.Peso))
                .Where(o => o != null && o.Peso >= 5).Distinct().ToList();
            t.Marca("cerca");
        }
        t.Poner(Response);
        return PartialView("_RedResultados", r);
    }

    /// <summary>
    /// Las opciones de un combo de un buscador de cajón al teclear (red, vademécum, correlaciones, tarifario): se buscan en el servidor,
    /// sin tildes y por cada palabra, sobre el catálogo que se lee una vez cada 12 horas. Hasta 30, las más usadas primero. El combo
    /// «Prestador» de la red suma, si hace falta, los que NO tienen convenio (que no están en el catálogo), buscados en la base.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> Opciones(Guid caseCode, string catalogo, string campo, string? q)
    {
        var ct = HttpContext.RequestAborted;
        if (await ContextoAsync(caseCode, ct) == null) return NotFound();
        using var cts = Limite(ct, 40);
        var todas = await Datos.OpcionesAsync(catalogo ?? "", cts.Token);
        if (todas == null) return StatusCode(503);
        var r = todas.TryGetValue(campo ?? "", out var lista) ? OpcionesFiltro.Buscar(lista, q).ToList() : new List<OpcionFiltro>();
        if (string.Equals(catalogo, "red", StringComparison.OrdinalIgnoreCase) && campo == "prestador" && r.Count < 30 && (q ?? "").Trim().Length >= 4)
            try { r.AddRange((await Datos.PrestadoresFueraDeConvenioAsync(q!, cts.Token)).Where(o => r.All(y => y.Valor != o.Valor)).Take(30 - r.Count)); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _log.LogWarning(ex, "[Atención] Sin los prestadores sin convenio para el combo."); }
        return Json(r.Select(o => new { v = o.Valor, n = o.Nombre, d = o.Detalle }));
    }

    // ── Tarifario, vademécum y correlaciones: cajones con buscador (como la red) ─────────────────────────

    /// <summary>El cajón del tarifario: vacío, con el buscador. Se busca con el plan del contrato de la ficha (para decir si está en su red).</summary>
    [HttpGet]
    public async Task<IActionResult> Tarifario(Guid caseCode)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        if (string.IsNullOrWhiteSpace(HttpContext.RequestServices.GetRequiredService<IConfiguration>().GetConnectionString("SaludsaCreditoFarmacia"))) return NoContent();
        ViewData["llave"] = caseCode;
        ViewData["nombrePlan"] = x.Fila?.NombreDelPlan;
        // Las opciones de los combos se leen una vez cada 12 h (unos segundos en frío). Hacen falta ya: el filtro «Tipo de tarifa»
        // llega puesto con las tarifas de SU plan (decidido el 3-dic-2026: la frase para el cliente no cita una tarifa de otro nivel
        // ni una hospitalaria). Si el catálogo no llega a tiempo, el filtro va vacío y el asesor lo pone a mano.
        var opciones = Datos.OpcionesTarifarioAsync(CancellationToken.None);
        if (await Task.WhenAny(opciones, Task.Delay(TimeSpan.FromSeconds(8), ct)) == opciones && opciones.Result?.GetValueOrDefault("tarifa") is { } tarifas)
            ViewData["tarifasPlan"] = TarifasDelPlan(x.Fila?.C.CodigoPlan, x.Fila?.NombreDelPlan, x.Fila?.C.Producto, tarifas);
        return PartialView("_Tarifario");
    }

    /// <summary>
    /// Las tarifas del tarifario que aplican al plan: «Todos los planes», la del NIVEL del plan (Elite 5 / N5-C → «Nivel 5») y la de su
    /// familia (Star, Sky, Smart, Pool), en sus variantes ambulatoria y hospitalaria (la cobertura la elige el asesor aparte).
    /// La tabla que lo diría por precio (Tarifario.CodigoProductoPlan + NivelPlan) cubre 128 de 111.675 precios vigentes (medido el
    /// 3-dic-2026): no sirve de regla, por eso se deduce del nombre del tipo de tarifa.
    /// </summary>
    internal static List<OpcionFiltro> TarifasDelPlan(string? codigoPlan, string? nombrePlan, string? producto, IReadOnlyList<OpcionFiltro> tarifas)
    {
        int? nivel = null;
        var cod = System.Text.RegularExpressions.Regex.Match(codigoPlan ?? "", @"^N([3-8])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var nom = System.Text.RegularExpressions.Regex.Match(nombrePlan ?? "", @"\b([3-8])[A-Z]?\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (cod.Success) nivel = int.Parse(cod.Groups[1].Value);
        else if (nom.Success) nivel = int.Parse(nom.Groups[1].Value);
        var familias = new List<string> { "todos los planes" };
        if (nivel is int n) familias.Add($"nivel {n}");
        foreach (var fam in new[] { "Star", "Sky", "Smart" })
            if ((nombrePlan ?? "").Contains(fam, StringComparison.OrdinalIgnoreCase)) familias.Add(fam.ToLowerInvariant());
        if (string.Equals(producto, "POO", StringComparison.OrdinalIgnoreCase)) familias.Add("pool");
        return tarifas.Where(t => familias.Contains(t.Nombre.Trim().ToLowerInvariant()))
                      .Where(t => t.Detalle is null || !t.Detalle.Contains("Ambos", StringComparison.OrdinalIgnoreCase))
                      .OrderBy(t => familias.IndexOf(t.Nombre.Trim().ToLowerInvariant())).ThenBy(t => t.Detalle).ToList();
    }

    [HttpGet]
    public async Task<IActionResult> TarifarioBuscar(Guid caseCode, string? prestacion, string[]? ciudad, string[]? servicio, string[]? prestador,
        string[]? tarifa, string? cobertura, string? red, string? convenio, string? desde, string? hasta, bool conPrecio = false,
        string? orden = null, bool todos = false, int pag = 1)
    {
        // El tipo de servicio del tarifario (Tarifario.TipoServicio): el que eligió el asesor o el que dice la prestación. La consulta
        // del chat quita de la prestación las palabras del servicio («ecografía»): sin el servicio, «ecografía abdominal» trae rayos X.
        static string? Servicio(string? p)
        {
            var t = (p ?? "").ToLowerInvariant();
            return t.Contains("ecogra") || t.Contains("ultrason") ? "ed" : t.Contains("resonan") ? "rm" : t.Contains("tomogra") ? "t"
                 : t.Contains("rayos") || t.Contains("radiogra") ? "rx" : t.Contains("mamogra") ? "ma" : t.Contains("densito") ? "des"
                 : t.Contains("laborator") || t.Contains("sangre") || t.Contains("orina") ? "lc" : t.Contains("terapia") ? "te"
                 : t.Contains("consulta") ? "cm" : t.Contains("vacuna") ? "va" : null;
        }
        static List<string> L(string[]? v) => (v ?? Array.Empty<string>()).SelectMany(x => (x ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Distinct().Take(30).ToList();
        static decimal? Num(string? v) => decimal.TryParse((v ?? "").Replace(',', '.'), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var d) && d >= 0 ? d : null;
        var filtro = new FiltroTarifario
        {
            Prestacion = prestacion?.Trim(), Servicios = L(servicio), Ciudades = L(ciudad),
            Prestadores = L(prestador).Select(v => int.TryParse(v, out var n) ? n : 0).Where(n => n > 0).ToList(), Tarifas = L(tarifa),
            Cobertura = cobertura is "Ambulatorio" or "Hospitalario" ? cobertura : null, Red = red is "red" or "fuera" ? red : null,
            Convenio = convenio is "si" or "no" ? convenio : null, Desde = Num(desde), Hasta = Num(hasta), ConPrecio = conPrecio,
            Orden = orden is "caro" or "prestador" ? orden : "barato", Todos = todos, Pagina = Math.Max(1, pag),
        };
        // Sin tipo de servicio elegido, el que dice la prestación (como antes): sin él, «ecografía abdominal» trae rayos X.
        if (filtro.Servicios.Count == 0 && Servicio(prestacion) is { } inferido) { filtro.Servicios.Add(inferido); ViewData["servicioInferido"] = inferido; }
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        ViewData["prestacion"] = prestacion;
        ViewData["ciudad"] = string.Join(", ", filtro.Ciudades);
        ViewData["filtro"] = filtro;
        if (!filtro.HayQueBuscar) return PartialView("_TarifarioResultados", null);
        using var cts = Limite(ct, 45);
        FichaAfiliado? f = null;
        if (x.Fila != null)
            try { f = await FichaAsync(x.Cliente, x.Fila, x.Contrata, cts.Token); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _log.LogWarning(ex, "[Atención] Sin la ficha para el tarifario."); }
        var producto = x.Fila?.C.Producto ?? "";
        var plan = f?.CodigoPlanInterno ?? x.Fila?.C.CodigoPlan;
        var version = f?.VersionPlan ?? x.Fila?.C.VersionPlan;
        // Los precios y lo que le cubre su plan, a la vez: la cobertura no detiene los precios (si falla, salen sin ella).
        var precios = Datos.TarifarioAtencionAsync(filtro, producto, plan, version, cts.Token);
        var cobTarea = (prestacion ?? "").Trim().Length >= 3 ? CoberturaDeTarifaAsync(x, f, prestacion!, producto, plan, version, cts.Token) : Task.FromResult<CoberturaTarifa?>(null);
        var r = await precios;
        if (r == null) return StatusCode(503);
        ViewData["cobertura"] = await cobTarea;
        return PartialView("_TarifarioResultados", r);
    }

    /// <summary>
    /// Las opciones de un combo del tarifario al teclear (servicio, tarifa, prestador, ciudad): se busca en el servidor, sin tildes y
    /// por cada palabra, sobre el catálogo que se lee una vez cada 12 horas. Hasta 30, las más usadas primero.
    /// </summary>
    [HttpGet]
    public Task<IActionResult> TarifarioOpciones(Guid caseCode, string campo, string? q) => Opciones(caseCode, "tarifario", campo, q);

    /// <summary>Lo que le cubre su plan de la prestación que se buscó y lo que le falta del deducible ambulatorio. Null si no se pudo
    /// saber (sin plan, o la base no respondió): la pantalla muestra los precios igual y dice que la cobertura no salió.</summary>
    private async Task<CoberturaTarifa?> CoberturaDeTarifaAsync(Contexto x, FichaAfiliado? f, string prestacion, string producto, string? plan, int? version, CancellationToken ct)
    {
        if (x.Contrata || string.IsNullOrWhiteSpace(plan) || producto.Length == 0) return null;
        try
        {
            // 1. Del nombre que dijo el cliente a la prestación del catálogo y su beneficio. Solo si coinciden TODAS las palabras: si
            //    no, el porcentaje se elige con lo que escribió (imagen, laboratorio…), que la consulta reconoce sola.
            var cat = (await Datos.PrestacionAsync(prestacion, ct))?.FirstOrDefault();
            var exacta = cat != null && string.Equals(cat.S("Coincide"), "todas las palabras", StringComparison.OrdinalIgnoreCase);
            var codigo = exacta ? cat!.S("CodigoBeneficio") : null;
            // 2. El porcentaje de su plan, con la frase de la consulta.
            var filas = await Datos.CoberturaAsync(producto, plan, version, prestacion, codigo, PersonasDe(x), ct);
            if (filas == null) return null;
            var c = filas.FirstOrDefault(z => codigo != null && string.Equals(z.S("CodigoBeneficio"), codigo, StringComparison.OrdinalIgnoreCase))
                    ?? filas.FirstOrDefault(z => z.S("CodigoBeneficio") != null) ?? filas.FirstOrDefault();
            if (c == null) return null;
            // 3. El deducible ambulatorio: el de tipo Ambulatorio o, si no, el que vale para los dos; lo usado del año, de la ficha.
            decimal? monto = null, falta = null;
            if (f != null && x.Fila != null && x.Contrato is { } k)
            {
                var d = f.Deducibles.Where(z => z.Monto > 0).FirstOrDefault(z => string.Equals(z.Tipo, "Ambulatorio", StringComparison.OrdinalIgnoreCase))
                        ?? f.Deducibles.Where(z => z.Monto > 0).FirstOrDefault(z => z.Tipo == null || string.Equals(z.Tipo, "Ambos", StringComparison.OrdinalIgnoreCase));
                monto = d?.Monto ?? (f.DeducibleMonto > 0 ? f.DeducibleMonto : null);
                if (monto is decimal m)
                {
                    var cl = x.Cliente;
                    var docs = new List<string>();
                    if (cl.Documento is string doc) { docs.Add(doc); if (doc.Length == 10 && doc[0] == '0') docs.Add(doc[1..]); if (doc.Length == 9) docs.Add("0" + doc); }
                    var fp = await HttpContext.RequestServices.GetRequiredService<FichaPlanService>()
                        .DeAsync(cl.Fichas, docs, k.Region, k.Producto, k.Numero, plan, version, x.Fila.C.Inicio, ct, false);
                    if (fp != null)
                    {
                        var usado = d != null && string.Equals(d.Tipo, "Ambulatorio", StringComparison.OrdinalIgnoreCase)
                            ? fp.DeducibleUsado.GetValueOrDefault("AMBULATORIO") : fp.DeducibleUsado.Values.Sum();
                        falta = Math.Max(0, m - usado);
                    }
                }
            }
            return new CoberturaTarifa
            {
                Prestacion = exacta ? cat!.S("Prestacion") : null,
                Beneficio = exacta ? cat!.S("Beneficio") : c.S("Prestacion"),
                CodigoBeneficio = c.S("CodigoBeneficio"),
                Con = c.M("PorcentajeConConvenio"), Sin = c.M("PorcentajeSinConvenio"),
                Deducible = c.S("Deducible"), Frase = c.S("QueSignifica"), Alerta = c.S("Alerta"),
                TopeAnual = c.M("TopeAnual"), CarenciaDias = c.I("CarenciaDias"),
                DeducibleMonto = monto, DeducibleFalta = falta,
                Incluido = x.Fila?.Desde is DateTime inc && inc.Year > 1900 ? inc : null,
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "[Atención] Sin la cobertura para el tarifario.");
            return null;
        }
    }

    [HttpGet]
    public async Task<IActionResult> Vademecum(Guid caseCode)
    {
        var ct = HttpContext.RequestAborted;
        if (await ContextoAsync(caseCode, ct) == null) return NotFound();
        if (string.IsNullOrWhiteSpace(HttpContext.RequestServices.GetRequiredService<IConfiguration>().GetConnectionString("SaludsaCreditoFarmacia"))) return NoContent();
        ViewData["llave"] = caseCode;
        return PartialView("_Vademecum");
    }

    /// <summary>
    /// Las medicinas que cumplen los filtros, paginadas en la base, y para cada una: cuánto le cubre SU plan (porcentaje_por_beneficio,
    /// una vez por cada combinación de beneficio + genérica/marca + continua de la página: son 4 códigos en todo el catálogo) y con
    /// cuántos diagnósticos va (Lr46, por índice). Lo de cada una que no salga no detiene la lista.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> VademecumBuscar(Guid caseCode, string? nombre, string[]? principio, string[]? farmacia, string? tipo,
        string? tratamiento, bool continuo = false, bool conCredito = false, bool inactivas = false, int pag = 1)
    {
        var ct = HttpContext.RequestAborted;
        var t = new Tiempos();
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        t.Marca("cliente");
        var f = new FiltroVademecum
        {
            Nombre = nombre?.Trim(), Principios = OpcionesFiltro.Lista(principio, porComa: false), Farmacias = OpcionesFiltro.Numeros(farmacia),
            Tipo = tipo is "GENERICO" or "MARCA" ? tipo : null, Tratamiento = tratamiento is "AGUDO" or "CRÓNICO" or "MIXTO" ? tratamiento : null,
            Continuo = continuo, ConCredito = conCredito, Inactivas = inactivas, Pagina = Math.Max(1, pag),
        };
        ViewData["filtro"] = f;
        if (!f.HayQueBuscar) return PartialView("_VademecumResultados", null);
        using var cts = Limite(ct, 40);
        // El plan (de la ficha) se resuelve mientras corre la búsqueda: la cobertura lo necesita apenas lleguen las medicinas.
        var planTarea = x.Contrata ? Task.FromResult<(string Producto, string? Plan, int? Version, int? Nivel)?>(null) : PlanAsync(x, cts.Token);
        var r = await Datos.VademecumAtencionAsync(f, cts.Token);
        if (r == null) return StatusCode(503);
        t.Marca("consulta");
        var corr = Datos.CorrelacionesDeProcedimientosAsync(r.Select(z => z.I("CodigoProcedimiento") ?? 0), cts.Token);
        // En qué farmacia va cada una, con su código y nombre allá; y el porcentaje que el crédito de farmacia aprobó en su plan.
        var codigos = r.Select(z => z.S("CodigoSaludsa") ?? "").Where(z => z.Length > 0).ToList();
        var farmacias = Datos.VademecumFarmaciasAsync(codigos, cts.Token);
        var cob = new Dictionary<string, Fila>();
        var plan = await planTarea;
        var credito = plan is { } pc && !string.IsNullOrWhiteSpace(pc.Plan)
            ? Datos.VademecumCreditoAsync(codigos, r.SelectMany(z => (z.S("BeneficiosParaElPorcentaje") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)),
                                          pc.Producto, pc.Plan!, pc.Version, cts.Token)
            : Task.FromResult<List<Fila>?>(null);
        if (plan is { } p && !string.IsNullOrWhiteSpace(p.Plan))
        {
            var claves = r.Select(ClaveCobertura).Distinct().Take(6).ToList();
            var tareas = claves.Select(async k =>
            {
                var partes = k.Split('|');
                var que = "medicina" + (partes[1] == "GENERICO" ? " generica" : " de marca") + (partes[2] == "1" ? " continua" : "");
                var filas = await Datos.CoberturaAsync(p.Producto, p.Plan, p.Version, que, partes[0], PersonasDe(x), cts.Token);
                return (k, filas?.FirstOrDefault(z => z.S("CodigoBeneficio") != null) ?? filas?.FirstOrDefault());
            }).ToList();
            foreach (var (k, fila) in await Task.WhenAll(tareas)) if (fila != null) cob[k] = fila;
        }
        try { ViewData["correlaciones"] = await corr; }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _log.LogWarning(ex, "[Atención] Sin las correlaciones de las medicinas."); }
        ViewData["coberturaMed"] = cob;
        try { ViewData["farmaciasMed"] = (await farmacias)?.GroupBy(z => z.S("CodigoSaludsa") ?? "").ToDictionary(g => g.Key, g => g.ToList()); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _log.LogWarning(ex, "[Atención] Sin los códigos de las farmacias."); }
        try { ViewData["creditoMed"] = (await credito)?.Where(z => z.S("Clave") != null).ToDictionary(z => z.S("Clave")!, z => z); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _log.LogWarning(ex, "[Atención] Sin el porcentaje del crédito de farmacia."); }
        ViewData["planMed"] = plan is { } pp ? $"{pp.Producto} {pp.Plan}{(pp.Version is int vv ? $" v{vv}" : "")}" : null;
        // Desde cuándo está en el plan: con los días de carencia de la cobertura, dice hasta cuándo no se la cubren todavía.
        ViewData["incluido"] = x.Fila?.Desde is DateTime inc && inc.Year > 1900 ? inc : null;
        t.Marca("cobertura");
        t.Poner(Response);
        return PartialView("_VademecumResultados", r);
    }

    /// <summary>La combinación que decide el porcentaje de una medicina: sus beneficios, genérica o de marca, y si es continua.</summary>
    internal static string ClaveCobertura(Fila m) => $"{m.S("BeneficiosParaElPorcentaje")}|{m.S("GenericoOComercial")}|{(m.I("Continuo") == 1 ? "1" : "0")}";

    [HttpGet]
    public async Task<IActionResult> Correlaciones(Guid caseCode)
    {
        var ct = HttpContext.RequestAborted;
        if (await ContextoAsync(caseCode, ct) == null) return NotFound();
        ViewData["llave"] = caseCode;
        return PartialView("_Correlaciones");
    }

    [HttpGet]
    public async Task<IActionResult> CorrelacionesBuscar(Guid caseCode, string[]? dx, string[]? prestacion, string[]? principio, string? proceso, bool aplica = false, int pag = 1,
        bool compacto = false)
    {
        var ct = HttpContext.RequestAborted;
        if (await ContextoAsync(caseCode, ct) == null) return NotFound();
        var f = new FiltroCorrelaciones
        {
            Diagnosticos = OpcionesFiltro.Lista(dx).Select(d => d.ToUpperInvariant()).ToList(), Prestaciones = OpcionesFiltro.Numeros(prestacion),
            Principios = OpcionesFiltro.Lista(principio, porComa: false),
            Proceso = proceso is "portal" or "farmacia" ? proceso : null, Aplica = aplica, Pagina = Math.Max(1, pag),
            // Compacto: los diagnósticos de UNA medicina, dentro de su tarjeta del vademécum (4-dic-2026: antes saltaba a otro cajón).
            TamPagina = compacto ? 80 : FiltroCorrelaciones.Tam,
        };
        ViewData["filtro"] = f;
        if (!f.HayQueBuscar) return PartialView("_CorrelacionesResultados", null);
        using var cts = Limite(ct, 45);
        // Sin las reglas no se puede decir si aplica: mejor no responder que decir «sí» a una que el crédito de farmacia niega.
        var reglasTarea = Datos.ReglasCorrelacionAsync(cts.Token);
        // El principio activo vive en el catálogo de farmacia (otra base): primero sus medicinas, y con sus códigos se busca en Lr46.
        if (f.Principios.Count > 0)
        {
            var meds = await Datos.MedicinasCorrelacionAsync(f.Principios, null, cts.Token);
            if (meds == null) return StatusCode(503);
            f.MedicinasDePrincipios = meds.Keys.ToList();
            // Un principio sin medicinas vigentes no puede ampliar la búsqueda a todo lo del diagnóstico.
            if (f.MedicinasDePrincipios.Count == 0 && f.Prestaciones.Count == 0) return PartialView("_CorrelacionesResultados", new List<Fila>());
        }
        var reglas = await reglasTarea;
        if (reglas == null) return StatusCode(503);
        ViewData["reglas"] = reglas;
        var r = await Datos.CorrelacionesAtencionAsync(f, reglas, cts.Token);
        if (r == null) return StatusCode(503);
        if (compacto) return r.Count == 0 ? NoContent() : PartialView("_VademecumDiagnosticos", r);
        // El principio activo de cada medicina de la página, para mostrarlo debajo del nombre. Si no sale, la lista se muestra igual.
        try { ViewData["medicinas"] = await Datos.MedicinasCorrelacionAsync(null, r.Where(z => z.S("Donde") == "farmacia").Select(z => z.I("NumeroProcedimiento") ?? 0), cts.Token); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _log.LogWarning(ex, "[Atención] Sin el principio activo de las medicinas."); }
        return PartialView("_CorrelacionesResultados", r);
    }

    // ── La ficha completa del contrato: cliente especial, observaciones, deducibles, topes y terapias, exclusiones ──

    [HttpGet]
    public async Task<IActionResult> FichaPlan(Guid caseCode, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x?.Fila == null || x.Contrato is not { } k) return NoContent();
        using var cts = Limite(ct, 40);
        FichaAfiliado? f = null;
        try { f = await FichaAsync(x.Cliente, x.Fila, x.Contrata, cts.Token); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _log.LogWarning(ex, "[Atención] Sin la ficha para el plan."); }
        // Los documentos de la persona tal como los guarda Armonix: la cédula con y sin el cero inicial, y el pasaporte.
        var c = x.Cliente;
        var docs = new List<string>();
        if (c.Documento is string d) { docs.Add(d); if (d.Length == 10 && d[0] == '0') docs.Add(d[1..]); if (d.Length == 9) docs.Add("0" + d); }
        // El perfil de Zendesk (VIP, capacidades especiales, queja en redes) se lee en paralelo: si falla, la ficha sale igual.
        var perfilTarea = Servicio<LlamadaZendeskService>() is { } zd ? zd.PerfilAsync(docs, cts.Token, forzar) : Task.FromResult<PerfilZendesk?>(null);
        var plan = await HttpContext.RequestServices.GetRequiredService<FichaPlanService>()
            .DeAsync(c.Fichas, docs, k.Region, k.Producto, k.Numero, f?.CodigoPlanInterno ?? x.Fila.C.CodigoPlan, f?.VersionPlan ?? x.Fila.C.VersionPlan,
                     x.Fila.C.Inicio, cts.Token, forzar);
        if (plan == null) return StatusCode(503);
        try { plan.Pagos = (await Datos.MoraAsync(k.Numero, k.Region, k.Producto, PersonasDe(x), cts.Token, forzar))?.FirstOrDefault(); }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _log.LogWarning(ex, "[Atención] Sin pagos para la ficha."); }
        ViewData["ficha"] = f;
        ViewData["contrata"] = x.Contrata;
        ViewData["vigente"] = f?.ContratoVigente ?? (x.Fila.Abierto || x.Fila.SigueSinEl);
        ViewData["abierto"] = x.Fila.Abierto;
        try { ViewData["zdPerfil"] = await perfilTarea; }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { _log.LogWarning(ex, "[Atención] Sin el perfil de Zendesk."); }
        return PartialView("_FichaPlan", plan);
    }

    // ── Las sesiones de una terapia, con el estado de cada reclamo (se trae al abrir «Ver sesiones» en la ficha) ──

    [HttpGet]
    public async Task<IActionResult> TerapiaSesiones(Guid caseCode, string beneficio, DateTime? desde, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        if (string.IsNullOrWhiteSpace(beneficio) || beneficio.Length > 10) return BadRequest();
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        using var cts = Limite(ct, 30);
        var r = await Datos.TerapiaSesionesAsync(x.Cliente.Fichas, beneficio.Trim(), desde, cts.Token, forzar);
        if (r == null) return StatusCode(503);
        if (r.Count == 0) return NoContent();
        return PartialView("_TerapiaSesiones", r);
    }

    // ── Datos de contacto ────────────────────────────────────────────────────────────────────────────────

    [HttpGet]
    public async Task<IActionResult> Contacto(Guid caseCode, bool forzar = false)
    {
        var ct = HttpContext.RequestAborted;
        var x = await ContextoAsync(caseCode, ct);
        if (x == null) return NotFound();
        using var cts = Limite(ct, 30);
        var r = await Datos.ContactoAsync(x.Cliente.Fichas, x.Cliente.Nombre, cts.Token, forzar);
        if (r == null) return StatusCode(503);
        return PartialView("_Contacto", r);
    }
}
