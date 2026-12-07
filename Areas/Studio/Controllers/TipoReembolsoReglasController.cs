using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.Seguridad;
using app_ocr_ai_models.Services.TipoReembolso;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// Tipos de reembolso: cada tipo con todo lo que lo decide, editable sin publicar.
//   · Los tipos son datos: se crea uno nuevo y se configura entero aquí (nombre, valor en Zendesk, qué es).
//   · Hasta dónde llega cada tipo: datos del sobre siempre; con documentos y con IA si se prende, con su confianza
//     mínima y el acierto mínimo de sus reglas aprendidas. No hay umbrales «generales».
//   · Sus listas: diagnósticos, productos y frases del documento que dicen el tipo (las de siempre —parto, HH,
//     cáncer, producto Onco— siguen con su paso fijo); y sus reglas, aprendidas o agregadas a mano.
//   · Cada cambio queda en la bitácora, sube VERSION_REGLAS (los sobres se vuelven a evaluar) y limpia la caché.
// Ver: Auditoría de Casos, Calidad o el admin. Cambiar: solo TIPO_REEMBOLSO_ADMIN. Nexus NO escribe en Zendesk.
// =============================================================================

[Area("Studio")]
[Authorize]
public sealed class TipoReembolsoReglasController : Controller
{
    private const int PorPagina = 50;
    private readonly ApplicationDbContext _db;
    private readonly TipoReembolsoService _svc;

    public TipoReembolsoReglasController(ApplicationDbContext db, TipoReembolsoService svc) { _db = db; _svc = svc; }

    private string Usuario => User.Identity?.Name ?? "anónimo";
    private bool PuedeReglas   => PermisosNexus.Tiene(User, Funcionalidades.TipoReembolsoReglas);
    private bool PuedeIa       => PermisosNexus.Tiene(User, Funcionalidades.TipoReembolsoIa);
    private bool PuedeCorridas => PermisosNexus.Tiene(User, Funcionalidades.TipoReembolsoCorridas);
    private static readonly CultureInfo Es = CultureInfo.GetCultureInfo("es-EC");

    /// <summary>Pasos fijos del motor que pertenecen a un tipo: sus montos y sus listas de siempre.</summary>
    public static readonly IReadOnlyDictionary<string, (string[] Parametros, string[] Listas)> Fijos = new Dictionary<string, (string[], string[])>
    {
        [MotorTipoReembolso.Onco] = (Array.Empty<string>(), new[] { "PRODUCTO_ONCO", "DX_CANCER" }),
        [MotorTipoReembolso.Ambulatorio] = (new[] { "MONTO_ZONA" }, Array.Empty<string>()),
        [MotorTipoReembolso.Hospitalario] = (new[] { "MONTO_ALTO", "FECHAS_MAX_DIAS" }, new[] { "DX_PARTO" }),
        [MotorTipoReembolso.HH] = (Array.Empty<string>(), new[] { "DX_HH" }),
    };

    /// <summary>Listas que tiene cualquier tipo, también uno nuevo.</summary>
    public static readonly string[] ListasPorTipo = { "DX", "PRODUCTO", "FRASE" };

    /// <summary>Topes de las corridas (pantalla del administrador, no de un tipo).</summary>
    public static readonly string[] Topes = { "OCR_MAX_LOTE", "IA_MAX_LOTE", "IA_MAX_CARACTERES" };

    public static readonly IReadOnlyDictionary<string, ParametroUi> Parametros = new Dictionary<string, ParametroUi>
    {
        ["MONTO_ATE_HOS"] = new("Monto mínimo con «Atención hospitalaria»", "Si el cliente marcó «Atención hospitalaria» y el sobre vale menos que esto, es Ambulatorio.", "usd", 1, 100000),
        ["MONTO_ZONA"] = new("Monto máximo ambulatorio", "Si el cliente no marcó «Atención hospitalaria» y el sobre no pasa de esto, es Ambulatorio.", "usd", 1, 100000),
        ["MONTO_ALTO"] = new("Monto que ya es hospitalario", "Un sobre que pasa de este monto es Hospitalario sin mirar más.", "usd", 100, 1000000),
        ["FECHAS_MAX_DIAS"] = new("Días máximos entre ingreso y alta", "En el documento, ingreso y alta más separados que esto no se toman como la misma internación.", "dias", 1, 365),
        ["IA_MAX_CARACTERES"] = new("Texto del documento que se manda a la IA", "Tope por sobre, en caracteres. Más texto cuesta más.", "num", 2000, 200000),
        ["OCR_MAX_LOTE"] = new("Sobres que se leen por corrida", "Leer un sobre sube sus archivos al blob. El resto queda para la siguiente corrida.", "num", 0, 5000),
        ["IA_MAX_LOTE"] = new("Preguntas a la IA por corrida", "El resto queda para revisión o para la siguiente corrida.", "num", 0, 5000),
    };

    public static readonly IReadOnlyDictionary<string, ListaUi> Listas = new Dictionary<string, ListaUi>
    {
        ["PRODUCTO_ONCO"] = new("Productos oncológicos", "Con uno de estos productos y un diagnóstico de cáncer, el sobre es Onco antes que nada.", "Código del producto (ONC)", "producto"),
        ["DX_CANCER"] = new("Diagnósticos de cáncer", "Se compara por el inicio del código: «C» abarca de C00 a C97.", "Inicio del código (C, D0, D37…)", "prefijo"),
        ["DX_PARTO"] = new("Diagnósticos de parto", "Con uno de estos, el sobre es Hospitalario aunque el monto sea bajo.", "Código (O82)", "dx"),
        ["DX_HH"] = new("Diagnósticos de la lista HH", "Ingreso y alta el mismo día con uno de estos diagnósticos es HH; sin ellos, Hospital del día.", "Código (J34)", "dx"),
        ["DX"] = new("Diagnósticos que dicen el tipo", "Un sobre con uno de estos diagnósticos (o uno que empiece así) vota por este tipo.", "Código o inicio (O82, C, D0)", "prefijo"),
        ["PRODUCTO"] = new("Productos que dicen el tipo", "Un sobre de uno de estos productos vota por este tipo.", "Código del producto (ONC)", "producto"),
        ["FRASE"] = new("Frases del documento", "Se buscan sin tildes y sin importar mayúsculas. Las que deciden solas votan por este tipo si el tipo decide con documentos; las demás solo sirven para armar reglas.", "Palabra o frase (epicrisis)", "frase"),
    };

    // GET /Studio/TipoReembolsoReglas?tipo=HOSPITALARIO&q=&estado=&pagina=
    public async Task<IActionResult> Index(string? tipo, string? q, string? estado, int pagina = 1, CancellationToken ct = default)
    {
        var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().OrderBy(c => c.Orden).ToListAsync(ct);
        var actual = cats.FirstOrDefault(c => c.Codigo == tipo) ?? cats.FirstOrDefault(c => c.Activa) ?? cats.FirstOrDefault();
        if (actual is null) return View(new ReglasTipoVM { PuedeEditar = PuedeReglas });
        tipo = actual.Codigo;

        var conteo = await _db.Set<TipoReembolsoRegla>().AsNoTracking().GroupBy(r => r.Categoria)
                              .Select(g => new { g.Key, Activas = g.Count(r => r.Activa) }).ToDictionaryAsync(x => x.Key, x => x.Activas, ct);

        var reglas = _db.Set<TipoReembolsoRegla>().AsNoTracking().Where(r => r.Categoria == tipo);
        if (estado == "activas") reglas = reglas.Where(r => r.Activa);
        else if (estado == "apagadas") reglas = reglas.Where(r => !r.Activa);
        else if (estado == "manuales") reglas = reglas.Where(r => r.Origen == "MANUAL");
        if (!string.IsNullOrWhiteSpace(q))
        {
            // Se busca por el texto de la señal: «O82», «epicrisis», «1000», «LAB_IMA» o el RUC.
            var t = q.Trim();
            var cli = SenalesLegibles.CategoriasCliente.Where(c => c.Value.Contains(t, StringComparison.OrdinalIgnoreCase)).Select(c => c.Key).FirstOrDefault();
            var norm = MotorTipoReembolso.Normalizar(t).Replace(".", "");
            reglas = reglas.Where(r => r.Senal.Contains(t) || r.Senal.Contains(norm) || (cli != null && r.Senal.Contains(cli)));
        }
        var total = await reglas.CountAsync(ct);
        pagina = Math.Clamp(pagina, 1, Math.Max(1, (total + PorPagina - 1) / PorPagina));

        var valores = await _db.Set<TipoReembolsoParametro>().AsNoTracking().ToDictionaryAsync(p => p.Clave, ct);
        var fijos = Fijos.GetValueOrDefault(tipo);
        var listas = await _db.Set<TipoReembolsoLista>().AsNoTracking()
                              .Where(x => x.Categoria == tipo || (x.Lista == "FRASE" && x.Categoria == null)).ToListAsync(ct);
        var vm = new ReglasTipoVM
        {
            Tipo = tipo, Actual = actual, Tipos = cats, Q = q, Estado = estado, Pagina = pagina, Total = total, PorPagina = PorPagina,
            PuedeEditar = PuedeReglas, ReglasActivas = conteo,
            Parametros = (fijos.Parametros ?? Array.Empty<string>()).Select(k => (k, valores.GetValueOrDefault(k))).ToList(),
            Reglas = await reglas.OrderByDescending(r => r.Activa).ThenByDescending(r => r.Precision ?? 2m)
                                 .ThenBy(r => r.Senal).Skip((pagina - 1) * PorPagina).Take(PorPagina).ToListAsync(ct),
            Frases = await _db.Set<TipoReembolsoLista>().AsNoTracking().Where(x => x.Lista == "FRASE" && x.Activa)
                              .Select(x => x.Etiqueta ?? x.Valor).Distinct().OrderBy(x => x).ToListAsync(ct),
            Todos = valores.ToDictionary(x => x.Key, x => x.Value.Valor),
            FrasesSinTipo = listas.Where(x => x.Lista == "FRASE" && x.Categoria == null).OrderBy(x => x.Etiqueta ?? x.Valor).ToList(),
        };
        vm.Confianzas = await ConfianzasAsync(tipo, valores, ct);
        foreach (var l in (fijos.Listas ?? Array.Empty<string>()).Concat(ListasPorTipo))
            vm.Listas.Add((l, listas.Where(x => x.Lista == l && x.Categoria == tipo)
                                    .OrderByDescending(x => x.Activa).ThenByDescending(x => x.Decide).ThenBy(x => l == "FRASE" ? (x.Etiqueta ?? x.Valor) : x.Valor).ToList()));
        return View(vm);
    }

    /// <summary>
    /// Las reglas que votan por este tipo, con el % que les pusimos y lo medido: de los sobres que revisó una persona, en
    /// cuántos votó la regla y en cuántos la persona dijo ese mismo tipo. Se lee del voto guardado en cada evaluación, así
    /// la regla del OCR se mide aunque haya decidido otra antes.
    /// </summary>
    private async Task<List<ConfianzaReglaVM>> ConfianzasAsync(string tipo, Dictionary<string, TipoReembolsoParametro> valores, CancellationToken ct)
    {
        var nombres = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().ToDictionaryAsync(c => c.Codigo, c => c.Nombre, ct);
        var claves = ReglaFija.Fijas.Where(f => f.Tipo == tipo).Select(f => (f.Clave, f.Fuente)).ToList();
        claves.Add((ReglaFija.Lista(tipo), "Listas del tipo"));
        var filas = claves.Select(k =>
        {
            valores.TryGetValue(ReglaFija.Prefijo + k.Clave, out var p);
            decimal? v = p != null && decimal.TryParse(p.Valor, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : null;
            return new ConfianzaReglaVM { Clave = k.Clave, Nombre = ReglaFija.Nombre(k.Clave, nombres), Fuente = k.Fuente, Valor = v,
                                          ModificadoPor = p?.ModificadoPor, Modificado = p?.Modificado, Editable = true };
        }).ToList();
        filas.Add(new ConfianzaReglaVM { Clave = ReglaFija.Ia, Nombre = ReglaFija.Nombre(ReglaFija.Ia), Fuente = "Documentos (IA)", Editable = false });

        // La última revisión de cada sobre contra los votos de la evaluación que se revisó.
        var revisadas = await (from r in _db.Set<TipoReembolsoRevision>().AsNoTracking()
                               where r.Id == _db.Set<TipoReembolsoRevision>().Where(x => x.NumeroSobre == r.NumeroSobre).Max(x => x.Id)
                               join e in _db.Set<TipoReembolsoEvaluacion>().AsNoTracking() on r.EvaluacionId equals e.Id
                               where e.EvidenciaJson != null && e.EvidenciaJson.Contains("\"votos\"")
                               select new { r.Categoria, e.EvidenciaJson }).Take(20000).ToListAsync(ct);
        var op = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        foreach (var x in revisadas)
        {
            EvidenciaTipo? ev;
            try { ev = System.Text.Json.JsonSerializer.Deserialize<EvidenciaTipo>(x.EvidenciaJson!, op); } catch (System.Text.Json.JsonException) { continue; }
            foreach (var voto in ev?.Votos ?? new())
            {
                if (voto.Tipo != tipo || filas.FirstOrDefault(f => f.Clave == voto.Regla) is not { } f) continue;
                f.Medidos++;
                if (x.Categoria == tipo) f.Aciertos++;
            }
        }
        return filas;
    }

    // POST — un tipo nuevo. Nace activo, sin documentos ni IA, con los umbrales de hoy.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> TipoCrear(string nombre, string? valorZendesk, string? descripcion, CancellationToken ct)
    {
        if (!PuedeReglas) return Forbid();
        nombre = (nombre ?? "").Trim();
        if (nombre.Length < 2 || nombre.Length > 60) { TempData["Error"] = "El nombre va entre 2 y 60 letras."; return Volver(null); }
        var cats = await _db.Set<TipoReembolsoCategoria>().ToListAsync(ct);
        if (cats.Any(c => string.Equals(c.Nombre, nombre, StringComparison.OrdinalIgnoreCase)))
        { TempData["Error"] = $"Ya hay un tipo «{nombre}»."; return Volver(null); }
        var baseCod = Regex.Replace(MotorTipoReembolso.Normalizar(nombre).ToUpperInvariant(), "[^A-Z0-9]+", "_").Trim('_');
        if (baseCod.Length == 0) baseCod = "TIPO";
        baseCod = baseCod.Length > 17 ? baseCod[..17] : baseCod;
        var codigo = baseCod; var n = 2;
        while (cats.Any(c => c.Codigo == codigo)) codigo = $"{baseCod}_{n++}";
        var zd = string.IsNullOrWhiteSpace(valorZendesk) ? MotorTipoReembolso.Normalizar(nombre).Replace(' ', '_') : valorZendesk.Trim();
        var p = await _db.Set<TipoReembolsoParametro>().AsNoTracking().ToDictionaryAsync(x => x.Clave, x => x.Valor, ct);
        _db.Add(new TipoReembolsoCategoria
        {
            Codigo = codigo, Nombre = nombre, ValorZendesk = Cortar(zd, 60)!, Orden = cats.Count == 0 ? 1 : cats.Max(c => c.Orden) + 1, Activa = true,
            Descripcion = Cortar(descripcion?.Trim(), 400), DefinicionIa = Cortar(descripcion?.Trim(), 1000),
            PrecisionMinima = Fraccion(p.GetValueOrDefault("PRECISION_MINIMA"), 0.80m),
            IaConfianzaMinima = Fraccion(p.GetValueOrDefault("IA_CONFIANZA_MINIMA"), 0.75m),
            ModificadoPor = Usuario, Modificado = DateTime.UtcNow,
        });
        Bitacora("TipoReembolsoCategoria", codigo + " Nombre", null, nombre);
        await GuardarAsync(ct);
        TempData["Aviso"] = $"Tipo «{nombre}» creado. Agrégale diagnósticos, frases o reglas para que Nexus lo pueda decidir.";
        return Volver(codigo);
    }

    // POST — nombre, valor en Zendesk, qué es y si está activo.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> TipoDatos(string codigo, string nombre, string valorZendesk, string? descripcion, bool activa, CancellationToken ct)
    {
        if (!PuedeReglas) return Forbid();
        var t = await _db.Set<TipoReembolsoCategoria>().FirstOrDefaultAsync(c => c.Codigo == codigo, ct);
        if (t is null) return NotFound();
        nombre = (nombre ?? "").Trim(); valorZendesk = (valorZendesk ?? "").Trim();
        if (nombre.Length < 2 || nombre.Length > 60) { TempData["Error"] = "El nombre va entre 2 y 60 letras."; return Volver(codigo); }
        if (valorZendesk.Length == 0) { TempData["Error"] = "Falta el valor del campo «Tipo de Reembolso» en Zendesk."; return Volver(codigo); }
        if (await _db.Set<TipoReembolsoCategoria>().AnyAsync(c => c.Codigo != codigo && c.Nombre == nombre, ct))
        { TempData["Error"] = $"Ya hay otro tipo «{nombre}»."; return Volver(codigo); }
        var cambios = 0;
        void Campo(string campo, string? antes, string? despues)
        {
            if (antes == despues) return;
            Bitacora("TipoReembolsoCategoria", $"{codigo} {campo}", antes, despues); cambios++;
        }
        descripcion = string.IsNullOrWhiteSpace(descripcion) ? null : Cortar(descripcion.Trim(), 400);
        Campo("Nombre", t.Nombre, nombre); Campo("ValorZendesk", t.ValorZendesk, valorZendesk);
        Campo("Descripcion", t.Descripcion, descripcion); Campo("Activa", t.Activa ? "sí" : "no", activa ? "sí" : "no");
        if (cambios == 0) return Volver(codigo);
        t.Nombre = nombre; t.ValorZendesk = Cortar(valorZendesk, 60)!; t.Descripcion = descripcion; t.Activa = activa;
        t.ModificadoPor = Usuario; t.Modificado = DateTime.UtcNow;
        await GuardarAsync(ct);
        TempData["Aviso"] = $"«{nombre}» guardado{(activa ? "" : ": apagado, Nexus ya no lo asigna")}.";
        return Volver(codigo);
    }

    // POST — hasta dónde llega el tipo: documentos, IA, sus umbrales y cómo se le explica a la IA.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> TipoEmbudo(string codigo, bool decideConDocumentos, bool decideConIa, string? iaConfianza, string? precisionMinima,
                                                string? definicionIa, CancellationToken ct)
    {
        if (!PuedeReglas) return Forbid();
        var t = await _db.Set<TipoReembolsoCategoria>().FirstOrDefaultAsync(c => c.Codigo == codigo, ct);
        if (t is null) return NotFound();
        var conf = Porcentaje(iaConfianza); var prec = Porcentaje(precisionMinima);
        if (conf is null || prec is null) { TempData["Error"] = "Los porcentajes van entre 50 y 100."; return Volver(codigo); }
        definicionIa = string.IsNullOrWhiteSpace(definicionIa) ? null : Cortar(definicionIa.Trim(), 1000);
        if (decideConIa && definicionIa is null && string.IsNullOrWhiteSpace(t.Descripcion))
        { TempData["Error"] = "Para que la IA decida este tipo, escribe cómo se le explica."; return Volver(codigo); }
        var cambios = 0;
        void Campo(string campo, string? antes, string? despues)
        {
            if (antes == despues) return;
            Bitacora("TipoReembolsoCategoria", $"{codigo} {campo}", antes, despues); cambios++;
        }
        static string Si(bool b) => b ? "sí" : "no";
        static string? P(decimal? d) => d?.ToString("0.###", CultureInfo.InvariantCulture);
        Campo("DecideConDocumentos", Si(t.DecideConDocumentos), Si(decideConDocumentos));
        Campo("DecideConIa", Si(t.DecideConIa), Si(decideConIa));
        Campo("IaConfianzaMinima", P(t.IaConfianzaMinima), P(conf)); Campo("PrecisionMinima", P(t.PrecisionMinima), P(prec));
        Campo("DefinicionIa", t.DefinicionIa, definicionIa);
        if (cambios == 0) return Volver(codigo);
        t.DecideConDocumentos = decideConDocumentos; t.DecideConIa = decideConIa; t.IaConfianzaMinima = conf; t.PrecisionMinima = prec;
        t.DefinicionIa = definicionIa; t.ModificadoPor = Usuario; t.Modificado = DateTime.UtcNow;
        await GuardarAsync(ct);
        TempData["Aviso"] = $"«{t.Nombre}»: " + (decideConDocumentos ? "decide con documentos" : "no lee documentos") + ", " + (decideConIa ? "decide con IA" : "sin IA") + ".";
        return Volver(codigo);
    }

    // POST — un monto, un porcentaje o un tope.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Parametro(string clave, string valor, string? tipo, string? volver, CancellationToken ct)
    {
        if (Topes.Contains(clave) ? !PuedeCorridas : !PuedeReglas) return Forbid();
        IActionResult Ir() => volver != null && Url.IsLocalUrl(volver) ? Redirect(volver) : Volver(tipo);
        if (clave.StartsWith(ReglaFija.Prefijo, StringComparison.Ordinal)) return await ConfianzaReglaAsync(clave, valor, Ir, ct);
        if (!Parametros.TryGetValue(clave, out var ui)) return BadRequest();
        if (!decimal.TryParse((valor ?? "").Replace("US$", "").Replace("%", "").Trim().Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var n)
            || n < ui.Minimo || n > ui.Maximo)
        {
            TempData["Error"] = $"«{ui.Nombre}» va entre {ui.Minimo.ToString("N0", Es)} y {ui.Maximo.ToString("N0", Es)}.";
            return Ir();
        }
        var guardar = ui.Formato == "pct" ? (n / 100m).ToString("0.###", CultureInfo.InvariantCulture)
                    : ui.Formato == "usd" ? n.ToString("0.##", CultureInfo.InvariantCulture) : ((int)n).ToString(CultureInfo.InvariantCulture);
        var p = await _db.Set<TipoReembolsoParametro>().FirstOrDefaultAsync(x => x.Clave == clave, ct);
        if (p?.Valor == guardar) return Ir();
        Bitacora("TipoReembolsoParametro", clave, p?.Valor, guardar);
        if (p is null) _db.Add(new TipoReembolsoParametro { Clave = clave, Valor = guardar, ModificadoPor = Usuario, Modificado = DateTime.UtcNow });
        else { p.Valor = guardar; p.ModificadoPor = Usuario; p.Modificado = DateTime.UtcNow; }
        await GuardarAsync(ct);
        TempData["Aviso"] = $"«{ui.Nombre}» guardado.";
        return Ir();
    }

    /// <summary>El % de una regla fija o de la lista de un tipo (0 a 100). Vacío = sin medir: la regla decide como siempre.</summary>
    private async Task<IActionResult> ConfianzaReglaAsync(string clave, string? valor, Func<IActionResult> ir, CancellationToken ct)
    {
        var regla = clave[ReglaFija.Prefijo.Length..];
        var tipos = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().Select(c => c.Codigo).ToListAsync(ct);
        if (!ReglaFija.Fijas.Any(f => f.Clave == regla) && !tipos.Any(c => ReglaFija.Lista(c) == regla)) return BadRequest();
        var nombre = ReglaFija.Nombre(regla);
        string? guardar = null;
        var txt = (valor ?? "").Replace("%", "").Trim().Replace(',', '.');
        if (txt.Length > 0)
        {
            if (!decimal.TryParse(txt, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) || n < 0 || n > 100)
            { TempData["Error"] = $"La confianza de «{nombre}» va entre 0 y 100 %, o vacía si todavía no se mide."; return ir(); }
            guardar = (n / 100m).ToString("0.####", CultureInfo.InvariantCulture);
        }
        var p = await _db.Set<TipoReembolsoParametro>().FirstOrDefaultAsync(x => x.Clave == clave, ct);
        if (p?.Valor == guardar) return ir();
        Bitacora("TipoReembolsoParametro", clave, p?.Valor, guardar);
        if (guardar is null) { if (p != null) _db.Remove(p); }
        else if (p is null) _db.Add(new TipoReembolsoParametro { Clave = clave, Valor = guardar, ModificadoPor = Usuario, Modificado = DateTime.UtcNow });
        else { p.Valor = guardar; p.ModificadoPor = Usuario; p.Modificado = DateTime.UtcNow; }
        await GuardarAsync(ct);
        TempData["Aviso"] = guardar is null ? $"«{nombre}»: sin medir, decide como siempre." : $"«{nombre}»: {txt} % de confianza.";
        return ir();
    }

    // POST — agrega un diagnóstico, producto o frase al tipo (o reactiva / trae el que ya estaba).
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ListaAgregar(string lista, string valor, string? etiqueta, string tipo, bool decide, CancellationToken ct)
    {
        if (!PuedeReglas) return Forbid();
        if (!Listas.TryGetValue(lista, out var ui)) return BadRequest();
        var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().ToDictionaryAsync(c => c.Codigo, c => c.Nombre, ct);
        if (!cats.ContainsKey(tipo)) return BadRequest();
        valor = (valor ?? "").Trim();
        string guardar; string? et = string.IsNullOrWhiteSpace(etiqueta) ? null : etiqueta.Trim();
        switch (ui.Formato)
        {
            case "dx":
                guardar = valor.ToUpperInvariant().Replace(".", "");
                if (!Regex.IsMatch(guardar, @"^[A-Z]\d{2}$")) { TempData["Error"] = "El diagnóstico va como letra y dos números (por ejemplo J34)."; return Volver(tipo); }
                break;
            case "prefijo":
                guardar = valor.ToUpperInvariant().Replace(".", "");
                if (!Regex.IsMatch(guardar, @"^[A-Z]\d{0,2}$")) { TempData["Error"] = "Escribe el código o su inicio (O82, C, D0)."; return Volver(tipo); }
                break;
            case "producto":
                guardar = valor.ToUpperInvariant();
                if (!Regex.IsMatch(guardar, @"^[A-Z0-9]{2,10}$")) { TempData["Error"] = "El producto va como su código (por ejemplo ONC)."; return Volver(tipo); }
                break;
            default:
                if (valor.Length < 3) { TempData["Error"] = "La frase necesita al menos 3 letras."; return Volver(tipo); }
                var (e, rx) = SenalesLegibles.Frase(valor);
                guardar = rx; et ??= e;
                break;
        }
        var porTipo = ListasPorTipo.Contains(lista);
        var decideFinal = lista == "FRASE" ? decide : porTipo;
        var it = await _db.Set<TipoReembolsoLista>().FirstOrDefaultAsync(x => x.Lista == lista && x.Valor == guardar, ct);
        // Una frase que ya estaba (sin tipo) se trae por su etiqueta, no se duplica.
        if (it is null && lista == "FRASE" && et != null)
            it = await _db.Set<TipoReembolsoLista>().FirstOrDefaultAsync(x => x.Lista == "FRASE" && x.Etiqueta == et, ct);
        if (it is { Activa: true } && it.Categoria != null && it.Categoria != tipo)
        {
            TempData["Error"] = $"«{et ?? guardar}» ya está en «{cats.GetValueOrDefault(it.Categoria, it.Categoria)}». Quítalo de allá primero.";
            return Volver(tipo);
        }
        if (it is { Activa: true } && it.Categoria == tipo && it.Decide == decideFinal) { TempData["Aviso"] = $"«{et ?? guardar}» ya estaba."; return Volver(tipo); }
        Bitacora("TipoReembolsoLista", $"{lista} {guardar}", it is null ? null : it.Activa ? Estado(it, cats) : "apagado",
                 "activo" + (et != null ? $" ({et})" : "") + $" en {cats[tipo]}" + (lista == "FRASE" ? (decideFinal ? ", decide sola" : ", solo en reglas") : ""));
        if (it is null)
            _db.Add(new TipoReembolsoLista { Lista = lista, Valor = guardar, Etiqueta = et, Activa = true, Categoria = tipo, Decide = decideFinal, ModificadoPor = Usuario, Modificado = DateTime.UtcNow });
        else { it.Activa = true; it.Categoria = tipo; it.Decide = decideFinal; it.Etiqueta = et ?? it.Etiqueta; it.ModificadoPor = Usuario; it.Modificado = DateTime.UtcNow; }
        await GuardarAsync(ct);
        TempData["Aviso"] = $"«{et ?? guardar}» agregado a {cats[tipo]}.";
        return Volver(tipo);
    }

    private static string Estado(TipoReembolsoLista it, Dictionary<string, string> cats) =>
        "activo" + (it.Categoria != null ? $" en {cats.GetValueOrDefault(it.Categoria, it.Categoria)}" : "") + (it.Lista == "FRASE" ? (it.Decide ? ", decide sola" : ", solo en reglas") : "");

    // POST — una frase decide sola o solo sirve para reglas.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ListaDecide(int id, bool decide, string tipo, CancellationToken ct)
    {
        if (!PuedeReglas) return Forbid();
        var it = await _db.Set<TipoReembolsoLista>().FirstOrDefaultAsync(x => x.Id == id && x.Lista == "FRASE", ct);
        if (it is null || it.Decide == decide) return Volver(tipo);
        Bitacora("TipoReembolsoLista", $"{it.Lista} {it.Valor}", it.Decide ? "decide sola" : "solo en reglas", decide ? "decide sola" : "solo en reglas");
        it.Decide = decide; it.ModificadoPor = Usuario; it.Modificado = DateTime.UtcNow;
        await GuardarAsync(ct);
        TempData["Aviso"] = $"«{it.Etiqueta ?? it.Valor}» {(decide ? "decide sola" : "ahora solo sirve en reglas")}.";
        return Volver(tipo);
    }

    // POST — prende o apaga un valor de una lista. No se borra: queda en la bitácora y se puede volver a prender.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ListaActivar(int id, bool activa, string tipo, CancellationToken ct)
    {
        if (!PuedeReglas) return Forbid();
        var it = await _db.Set<TipoReembolsoLista>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (it is null || it.Activa == activa) return Volver(tipo);
        Bitacora("TipoReembolsoLista", $"{it.Lista} {it.Valor}", it.Activa ? "activo" : "apagado", activa ? "activo" : "apagado");
        it.Activa = activa; it.ModificadoPor = Usuario; it.Modificado = DateTime.UtcNow;
        await GuardarAsync(ct);
        TempData["Aviso"] = $"«{it.Etiqueta ?? it.Valor}» {(activa ? "prendido" : "apagado")}.";
        return Volver(tipo);
    }

    // POST — una regla manual con una o dos condiciones. Decide siempre (no tiene acierto medido).
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ReglaAgregar(string tipo, string tipo1, string? valor1, string? tipo2, string? valor2, string? nota, CancellationToken ct)
    {
        if (!PuedeReglas) return Forbid();
        var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().ToDictionaryAsync(c => c.Codigo, c => c.Nombre, ct);
        if (!cats.ContainsKey(tipo)) return BadRequest();
        var (s1, e1) = SenalesLegibles.Armar(tipo1, valor1);
        if (s1 is null) { TempData["Error"] = e1; return Volver(tipo); }
        var partes = new List<string> { s1 };
        if (!string.IsNullOrEmpty(tipo2))
        {
            var (s2, e2) = SenalesLegibles.Armar(tipo2, valor2);
            if (s2 is null) { TempData["Error"] = e2; return Volver(tipo); }
            if (s2 != s1) partes.Add(s2);
        }
        var senal = string.Join(" & ", partes);
        var existe = await _db.Set<TipoReembolsoRegla>().FirstOrDefaultAsync(r => r.Senal == senal, ct);
        if (existe != null)
        {
            TempData["Error"] = $"Ya hay una regla igual: «{SenalesLegibles.Regla(senal)}» → {cats.GetValueOrDefault(existe.Categoria, existe.Categoria)}" +
                                (existe.Activa ? "." : " (apagada: préndela en vez de crear otra).");
            return Volver(tipo);
        }
        Bitacora("TipoReembolsoRegla", senal, null, $"{tipo} (manual)");
        _db.Add(new TipoReembolsoRegla
        {
            Senal = senal, Categoria = tipo, Origen = "MANUAL", Activa = true, Nota = string.IsNullOrWhiteSpace(nota) ? null : nota.Trim(),
            ModificadoPor = Usuario, Modificado = DateTime.UtcNow,
        });
        await GuardarAsync(ct);
        TempData["Aviso"] = $"Regla agregada: «{SenalesLegibles.Regla(senal)}».";
        return Volver(tipo);
    }

    // POST — prende o apaga una regla.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ReglaActivar(int id, bool activa, string tipo, string? q, string? estado, int pagina, CancellationToken ct)
    {
        if (!PuedeReglas) return Forbid();
        var r = await _db.Set<TipoReembolsoRegla>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (r is null || r.Activa == activa) return Volver(tipo, q, estado, pagina);
        Bitacora("TipoReembolsoRegla", r.Senal, r.Activa ? "activa" : "apagada", activa ? "activa" : "apagada");
        r.Activa = activa; r.ModificadoPor = Usuario; r.Modificado = DateTime.UtcNow;
        await GuardarAsync(ct);
        TempData["Aviso"] = $"Regla {(activa ? "prendida" : "apagada")}: «{SenalesLegibles.Regla(r.Senal)}».";
        return Volver(tipo, q, estado, pagina);
    }

    // ------------------------------------------------------------------ prompt de la IA: simulador y versiones

    // GET /Studio/TipoReembolsoReglas/Prompt — el prompt general de la IA, sus versiones y el simulador.
    [HttpGet]
    public async Task<IActionResult> Prompt(CancellationToken ct)
    {
        if (!PuedeIa) return Forbid();
        return View(await PromptVmAsync(null, null, null, null, ct));
    }

    // POST /Studio/TipoReembolsoReglas/Prompt — simula con el borrador. No guarda nada.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Prompt(string texto, string? numero, string[]? tipos, bool llamar, CancellationToken ct)
    {
        if (!PuedeIa) return Forbid();
        texto = (texto ?? "").Replace("\r\n", "\n");
        var elegidos = (tipos ?? Array.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).ToHashSet(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(numero))
            return View(await PromptVmAsync(texto, null, elegidos, "Escribe el número del sobre para probar (por ejemplo NA-1234567).", ct));
        if (elegidos.Count == 0)
            return View(await PromptVmAsync(texto, null, elegidos, "Marca al menos un tipo: son los que la IA puede responder.", ct));
        var sim = await _svc.SimularIaAsync(numero, texto, elegidos, llamar, ct);
        return View(await PromptVmAsync(texto, sim, elegidos, sim.Encontrado ? null : $"No se encontró el sobre {sim.NumeroSobre}.", ct));
    }

    // Si guardar no pasó, la página queda en esta dirección: recargarla vuelve al simulador.
    [HttpGet]
    public IActionResult PromptGuardar() => RedirectToAction(nameof(Prompt));

    // POST /Studio/TipoReembolsoReglas/PromptGuardar — versión nueva y vigente; se copia al agente.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> PromptGuardar(string texto, string? nota, CancellationToken ct)
    {
        if (!PuedeIa) return Forbid();
        try
        {
            var v = await _svc.GuardarPromptAsync(texto, nota, Usuario, ct);
            TempData["Aviso"] = $"Versión {v.Version} guardada. Es la que usan las corridas desde ahora.";
            return RedirectToAction(nameof(Prompt));
        }
        catch (ArgumentException ex)
        {
            return View(nameof(Prompt), await PromptVmAsync((texto ?? "").Replace("\r\n", "\n"), null, null, ex.Message, ct));
        }
    }

    private async Task<PromptTipoVM> PromptVmAsync(string? borrador, TipoReembolsoService.Simulacion? sim, HashSet<string>? elegidos, string? error,
                                                   CancellationToken ct)
    {
        var estado = await _svc.PromptAsync(Usuario, ct);
        var tipos = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().Where(t => t.Activa).OrderBy(t => t.Orden).ThenBy(t => t.Nombre).ToListAsync(ct);
        if (elegidos is null || elegidos.Count == 0)
        {
            // Los que hoy deciden con IA; si ninguno, todos menos Onco (que lo decide el producto, no la IA).
            elegidos = tipos.Where(t => t.DecideConIa).Select(t => t.Codigo).ToHashSet(StringComparer.Ordinal);
            if (elegidos.Count == 0) elegidos = tipos.Where(t => t.Codigo != MotorTipoReembolso.Onco).Select(t => t.Codigo).ToHashSet(StringComparer.Ordinal);
        }
        return new PromptTipoVM
        {
            Estado = estado, Borrador = borrador ?? estado.Vigente.Texto, Tipos = tipos, Elegidos = elegidos, Sim = sim, Error = error,
            NumeroSobre = sim?.NumeroSobre,
        };
    }

    // GET /Studio/TipoReembolsoReglas/Bitacora — quién cambió qué y cuándo (incluye la revisión automática).
    public async Task<IActionResult> Bitacora(string? q, int pagina = 1, CancellationToken ct = default)
    {
        var c = _db.Set<TipoReembolsoCambio>().AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q)) { var t = q.Trim(); c = c.Where(x => x.Clave.Contains(t) || x.Usuario.Contains(t) || (x.Despues != null && x.Despues.Contains(t))); }
        var total = await c.CountAsync(ct);
        pagina = Math.Clamp(pagina, 1, Math.Max(1, (total + PorPagina - 1) / PorPagina));
        var vm = new BitacoraTipoVM
        {
            Q = q, Pagina = pagina, Total = total, PorPagina = PorPagina,
            Cambios = await c.OrderByDescending(x => x.Id).Skip((pagina - 1) * PorPagina).Take(PorPagina).ToListAsync(ct),
            Categorias = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().ToDictionaryAsync(x => x.Codigo, x => x.Nombre, ct),
        };
        return View(vm);
    }

    private void Bitacora(string tabla, string clave, string? antes, string? despues) =>
        _db.Add(new TipoReembolsoCambio { Tabla = tabla, Clave = clave, Antes = antes, Despues = despues, Usuario = Usuario, FechaHora = DateTime.UtcNow });

    /// <summary>Guarda, sube VERSION_REGLAS (los sobres se vuelven a evaluar) y limpia la configuración en memoria.</summary>
    private async Task GuardarAsync(CancellationToken ct)
    {
        var v = await _db.Set<TipoReembolsoParametro>().FirstOrDefaultAsync(x => x.Clave == "VERSION_REGLAS", ct);
        if (v is null) _db.Add(new TipoReembolsoParametro { Clave = "VERSION_REGLAS", Valor = "2", ModificadoPor = Usuario, Modificado = DateTime.UtcNow });
        else
        {
            v.Valor = ((int.TryParse(v.Valor, out var n) ? n : 1) + 1).ToString(CultureInfo.InvariantCulture);
            v.ModificadoPor = Usuario; v.Modificado = DateTime.UtcNow;
        }
        await _db.SaveChangesAsync(ct);
        _svc.InvalidarConfiguracion();
    }

    private static decimal? Porcentaje(string? v) =>
        decimal.TryParse((v ?? "").Replace("%", "").Trim().Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var n) && n >= 50 && n <= 100
            ? Math.Round(n / 100m, 4) : null;

    private static decimal Fraccion(string? v, decimal def) =>
        decimal.TryParse((v ?? "").Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n : def;

    private static string? Cortar(string? s, int n) => s is null ? null : s.Length <= n ? s : s[..n];

    private IActionResult Volver(string? tipo, string? q = null, string? estado = null, int pagina = 1) =>
        RedirectToAction(nameof(Index), new { tipo, q, estado, pagina = pagina > 1 ? pagina : (int?)null });
}

public sealed record ParametroUi(string Nombre, string Ayuda, string Formato, decimal Minimo, decimal Maximo);
public sealed record ListaUi(string Nombre, string Ayuda, string Ejemplo, string Formato);

public sealed class ReglasTipoVM
{
    public string Tipo { get; set; } = "";
    public TipoReembolsoCategoria? Actual { get; set; }
    public List<TipoReembolsoCategoria> Tipos { get; set; } = new();
    public string? Q { get; set; }
    public string? Estado { get; set; }
    public int Pagina { get; set; }
    public int Total { get; set; }
    public int PorPagina { get; set; }
    public bool PuedeEditar { get; set; }
    public Dictionary<string, int> ReglasActivas { get; set; } = new();
    public List<(string Clave, TipoReembolsoParametro? Valor)> Parametros { get; set; } = new();
    public List<(string Lista, List<TipoReembolsoLista> Items)> Listas { get; set; } = new();
    public List<TipoReembolsoRegla> Reglas { get; set; } = new();
    public List<string> Frases { get; set; } = new();
    public List<TipoReembolsoLista> FrasesSinTipo { get; set; } = new();
    /// <summary>Todos los parámetros (clave → valor), para citar los montos en los pasos.</summary>
    public Dictionary<string, string> Todos { get; set; } = new();
    /// <summary>Las reglas que votan por este tipo: su % y lo medido con las revisiones.</summary>
    public List<ConfianzaReglaVM> Confianzas { get; set; } = new();
}

public sealed class ConfianzaReglaVM
{
    public string Clave { get; set; } = "";
    public string Nombre { get; set; } = "";
    public string Fuente { get; set; } = "";
    /// <summary>El % que le pusimos (0–1). Null = sin medir.</summary>
    public decimal? Valor { get; set; }
    public string? ModificadoPor { get; set; }
    public DateTime? Modificado { get; set; }
    public bool Editable { get; set; }
    /// <summary>Sobres revisados por una persona en los que esta regla votó por el tipo.</summary>
    public int Medidos { get; set; }
    /// <summary>De esos, en cuántos la persona dijo el mismo tipo.</summary>
    public int Aciertos { get; set; }
}

public sealed class PromptTipoVM
{
    public TipoReembolsoService.EstadoPrompt Estado { get; set; } = null!;
    public string Borrador { get; set; } = "";
    public List<TipoReembolsoCategoria> Tipos { get; set; } = new();
    public HashSet<string> Elegidos { get; set; } = new();
    public TipoReembolsoService.Simulacion? Sim { get; set; }
    public string? NumeroSobre { get; set; }
    public string? Error { get; set; }
}

public sealed class BitacoraTipoVM
{
    public string? Q { get; set; }
    public int Pagina { get; set; }
    public int Total { get; set; }
    public int PorPagina { get; set; }
    public List<TipoReembolsoCambio> Cambios { get; set; } = new();
    public Dictionary<string, string> Categorias { get; set; } = new();
}
