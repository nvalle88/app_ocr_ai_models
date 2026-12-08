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

    /// <summary>Lo fijo del análisis de los documentos que pertenece a un tipo: sus parámetros y sus listas de siempre.</summary>
    public static readonly IReadOnlyDictionary<string, (string[] Parametros, string[] Listas)> Fijos = new Dictionary<string, (string[], string[])>
    {
        [MotorTipoReembolso.Onco] = (Array.Empty<string>(), new[] { "PRODUCTO_ONCO", "DX_CANCER" }),
        [MotorTipoReembolso.Ambulatorio] = (new[] { "MONTO_ZONA", "MONTO_REVISAR_ATE_HOS", "DIAS_MISMO_EVENTO" }, Array.Empty<string>()),
        [MotorTipoReembolso.Hospitalario] = (new[] { "REVISAR_HOSPITALARIO", "FECHAS_MAX_DIAS", "DIAS_MISMO_EVENTO" }, new[] { TipoReembolsoService.ListaCobroInternacion, "DX_PARTO" }),
        [MotorTipoReembolso.HospitalDia] = (Array.Empty<string>(), new[] { TipoReembolsoService.ListaCobroQuirofano }),
        [MotorTipoReembolso.HH] = (new[] { "REVISAR_HH" }, new[] { "DX_HH" }),
        [MotorTipoReembolso.Mixto] = (new[] { "DIAS_MISMO_EVENTO" }, Array.Empty<string>()),
    };

    /// <summary>Listas que tiene cualquier tipo, también uno nuevo. Los diagnósticos y productos «que dicen el tipo»
    /// eran lo que llenó el cliente en el App: desde 2026.12.4 no deciden, así que ya no se muestran.</summary>
    public static readonly string[] ListasPorTipo = { "FRASE" };

    /// <summary>
    /// El interruptor de la IA: si está apagado, ninguna corrida (automática o a mano) le pregunta, aunque el tipo diga
    /// «Decide con IA», y lo que no deciden los documentos va para revisión.
    /// </summary>
    public const string IaClave = "AUTO_USAR_IA";

    // GET /Studio/TipoReembolsoReglas/Cie10?q=cesarea — lo que se ofrece al escribir un diagnóstico (catálogo CIE-10).
    [HttpGet]
    public IActionResult Cie10(string? q) =>
        Json(CatalogoCie10.Buscar(q).Select(c => new { c = c.Codigo, n = c.Nombre }));

    /// <summary>Topes de las corridas (pantalla del administrador, no de un tipo).</summary>
    public static readonly string[] Topes = { "OCR_MAX_LOTE", "IA_MAX_LOTE", "IA_MAX_CARACTERES" };

    public static readonly IReadOnlyDictionary<string, ParametroUi> Parametros = new Dictionary<string, ParametroUi>
    {
        ["MONTO_ZONA"] = new("Monto máximo de Ambulatorio", "Si las facturas leídas en los documentos suman más, el sobre no es Ambulatorio: va a otro tipo o a revisión. Es el total de las facturas, no lo que declaró el cliente. 0 = sin tope.", "usd", 0, 1000000),
        ["MONTO_REVISAR_ATE_HOS"] = new("Monto que hace revisar un Ambulatorio con atención hospitalaria", "Si sale Ambulatorio pero el cliente marcó «Atención hospitalaria» y declaró este monto o más, el sobre va a revisión: suele ser una atención hospitalaria a la que le faltan documentos. 0 = no se revisa.", "usd", 0, 1000000),
        ["REVISAR_HOSPITALARIO"] = new("Hospitalario lo revisa siempre una persona", "Aunque los documentos confirmen Hospitalario, el sobre va a revisión con «Hospitalario» como sugerencia. Medido de mayo a septiembre de 2026: cuando el motor decía Hospitalario, acertaba menos de la mitad de las veces. Se cambia a «No» cuando el motor lo decida bien.", "sino", 0, 1),
        ["REVISAR_HH"] = new("HH lo revisa siempre una persona", "Aunque los documentos confirmen HH, el sobre va a revisión con «HH» como sugerencia. Medido de mayo a septiembre de 2026: cuando el motor decía HH, acertaba una de cada tres veces. Se cambia a «No» cuando el motor lo decida bien.", "sino", 0, 1),
        ["FECHAS_MAX_DIAS"] = new("Días máximos entre ingreso y alta", "En el documento, ingreso y alta más separados que esto no se toman como la misma internación.", "dias", 1, 365),
        ["DIAS_MISMO_EVENTO"] = new("Días del mismo evento", "Una factura fechada hasta estos días antes del ingreso o después del alta es de la misma atención. Más lejos, una factura ambulatoria hace pensar en Mixto, y una internación lejos de todas las facturas es de otra atención (por ejemplo, una epicrisis vieja adjunta a un control).", "dias", 0, 90),
        ["IA_MAX_CARACTERES"] = new("Texto del documento que se manda a la IA", "Tope por sobre, en caracteres. Más texto cuesta más.", "num", 2000, 200000),
        ["OCR_MAX_LOTE"] = new("Sobres que se leen por corrida", "Cuántos sobres se leen por corrida, y cuántos se relanzan por vez desde «Con error». El resto queda para la siguiente corrida.", "num", 0, 5000),
        ["IA_MAX_LOTE"] = new("Preguntas a la IA por corrida", "El resto queda para revisión o para la siguiente corrida.", "num", 0, 5000),
    };

    public static readonly IReadOnlyDictionary<string, ListaUi> Listas = new Dictionary<string, ListaUi>
    {
        ["PRODUCTO_ONCO"] = new("Productos oncológicos", "El producto del contrato. Con uno de estos, Onco necesita un diagnóstico de cáncer que haya puesto el cliente, o un cáncer y un tratamiento escritos en los documentos.", "Código del producto (ONC)", "producto"),
        ["DX_CANCER"] = new("Diagnósticos de cáncer", "Se buscan por el inicio del código, en los documentos y en lo que puso el cliente: «C» abarca de C00 a C97. En los documentos también cuentan palabras como carcinoma, linfoma o leucemia.", "Busca el diagnóstico o escribe su inicio (C, D0)", "prefijo"),
        ["DX_PARTO"] = new("Diagnósticos de Hospitalario", "Uno de estos diagnósticos escrito en los documentos, con una factura de hospital o clínica, hace el sobre Hospitalario aunque falten las fechas. Las palabras «cesárea» y «parto normal» también cuentan.", "Busca el diagnóstico por código o nombre", "dx"),
        ["DX_HH"] = new("Diagnósticos de HH", "Hospital del día con uno de estos diagnósticos escrito en los documentos es HH. El que pone el cliente en el App no cuenta.", "Busca el diagnóstico por código o nombre", "dx"),
        [TipoReembolsoService.ListaCobroInternacion] = new("Lo que cobra internación", "Un renglón de la factura con una de estas palabras y un valor es un cobro de internación: con una noche en los documentos hace el sobre Hospitalario, y no deja confirmar Ambulatorio. Se buscan sin tildes y sin importar mayúsculas. Tiene que quedar al menos uno.", "Palabra o frase de la factura (día cama)", "frase"),
        [TipoReembolsoService.ListaCobroQuirofano] = new("Lo que cobra quirófano", "Un renglón de la factura con una de estas palabras y un valor es un cobro de quirófano: con ingreso y alta el mismo día hace pensar en Hospital del día o HH, y no deja confirmar Ambulatorio. Se buscan sin tildes y sin importar mayúsculas. Tiene que quedar al menos uno.", "Palabra o frase de la factura (derecho de sala)", "frase"),
        ["DX"] = new("Diagnósticos que dicen el tipo", "Un sobre con uno de estos diagnósticos (o uno que empiece así) vota por este tipo.", "Código o inicio (O82, C, D0)", "prefijo"),
        ["PRODUCTO"] = new("Productos que dicen el tipo", "Un sobre de uno de estos productos vota por este tipo.", "Código del producto (ONC)", "producto"),
        ["FRASE"] = new("Frases del documento", "Se buscan sin tildes y sin importar mayúsculas. En HH son sus procedimientos y cuentan como el diagnóstico HH; en los demás tipos se muestran en el análisis del sobre y no deciden.", "Palabra o frase (epicrisis)", "frase"),
    };

    // GET /Studio/TipoReembolsoReglas?tipo=HOSPITALARIO&q=&estado=&pagina=
    public async Task<IActionResult> Index(string? tipo, string? q, string? estado, int pagina = 1, CancellationToken ct = default)
    {
        var cats = await _db.Set<TipoReembolsoCategoria>().AsNoTracking().OrderBy(c => c.Orden).ToListAsync(ct);
        var actual = cats.FirstOrDefault(c => c.Codigo == tipo) ?? cats.FirstOrDefault(c => c.Activa) ?? cats.FirstOrDefault();
        if (actual is null) return View(new ReglasTipoVM { PuedeEditar = PuedeReglas });
        tipo = actual.Codigo;

        // Las reglas aprendidas no se muestran como lista: de ellas solo cuentan los diagnósticos del cliente (DelClienteAsync).
        var valores = await _db.Set<TipoReembolsoParametro>().AsNoTracking().ToDictionaryAsync(p => p.Clave, ct);
        var fijos = Fijos.GetValueOrDefault(tipo);
        var listas = await _db.Set<TipoReembolsoLista>().AsNoTracking()
                              .Where(x => x.Categoria == tipo || (x.Lista == "FRASE" && x.Categoria == null)).ToListAsync(ct);
        var vm = new ReglasTipoVM
        {
            Tipo = tipo, Actual = actual, Tipos = cats,
            PuedeEditar = PuedeReglas, IaPrendida = valores.GetValueOrDefault(IaClave)?.Valor == "1",
            Parametros = (fijos.Parametros ?? Array.Empty<string>()).Select(k => (k, valores.GetValueOrDefault(k))).ToList(),
            Frases = await _db.Set<TipoReembolsoLista>().AsNoTracking().Where(x => x.Lista == "FRASE" && x.Activa)
                              .Select(x => x.Etiqueta ?? x.Valor).Distinct().OrderBy(x => x).ToListAsync(ct),
            Todos = valores.ToDictionary(x => x.Key, x => x.Value.Valor),
            FrasesSinTipo = listas.Where(x => x.Lista == "FRASE" && x.Categoria == null).OrderBy(x => x.Etiqueta ?? x.Valor).ToList(),
        };
        foreach (var l in (fijos.Listas ?? Array.Empty<string>()).Concat(ListasPorTipo))
            vm.Listas.Add((l, listas.Where(x => x.Lista == l && x.Categoria == tipo)
                                    .OrderByDescending(x => x.Activa).ThenByDescending(x => x.Decide).ThenBy(x => l == "FRASE" ? (x.Etiqueta ?? x.Valor) : x.Valor).ToList()));
        if (tipo == MotorTipoReembolso.Ambulatorio) vm.NoAmbulatorio = await NoAmbulatorioAsync(cats, ct);
        else vm.DelCliente = await DelClienteAsync(tipo, valores, ct);
        return View(vm);
    }

    /// <summary>
    /// Los diagnósticos del cliente que cuentan para este tipo en el análisis del cliente (el mismo criterio que
    /// AnalisisPorTipo.AnalizarCliente): reglas aprendidas prendidas de un solo diagnóstico, con precisión de al menos
    /// CLIENTE_PRECISION y precisión mínima de al menos PRECISION_MINIMA.
    /// </summary>
    private async Task<List<ReglasTipoVM.DxCliente>> DelClienteAsync(string tipo, Dictionary<string, TipoReembolsoParametro> valores, CancellationToken ct)
    {
        static decimal Num(Dictionary<string, TipoReembolsoParametro> v, string k, decimal def) =>
            v.TryGetValue(k, out var p) && decimal.TryParse(p.Valor.Replace(',', '.'), System.Globalization.NumberStyles.Number,
                                                            System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : def;
        var pCli = Num(valores, "CLIENTE_PRECISION", 0.90m); var pMin = Num(valores, "PRECISION_MINIMA", 0.80m);
        var reglas = await _db.Set<TipoReembolsoRegla>().AsNoTracking()
                              .Where(r => r.Activa && r.Categoria == tipo && r.Senal.StartsWith("dx ") && !r.Senal.StartsWith("dx grupo")
                                          && !r.Senal.Contains(" & ") && r.Precision >= pCli && r.PrecisionMinima >= pMin)
                              .OrderByDescending(r => r.Muestra).ToListAsync(ct);
        return reglas.Select(r => { var dx = r.Senal[3..].Trim().ToUpperInvariant();
                                    return new ReglasTipoVM.DxCliente(dx, CatalogoCie10.Nombre(dx), r.Aciertos, r.Muestra, r.Precision); }).ToList();
    }

    /// <summary>
    /// Lo de los otros tipos que no deja confirmar Ambulatorio (el mismo criterio de AnalisisPorTipo): lo prendido en las
    /// listas de HH (diagnósticos y procedimientos), Hospitalario y Onco (diagnósticos y productos). Se muestra en
    /// Ambulatorio y se cambia en cada tipo.
    /// </summary>
    private async Task<List<ReglasTipoVM.GrupoOtroTipo>> NoAmbulatorioAsync(List<TipoReembolsoCategoria> cats, CancellationToken ct)
    {
        var de = new (string Tipo, string Lista)[]
        {
            (MotorTipoReembolso.HH, "DX_HH"), (MotorTipoReembolso.HH, "FRASE"),
            (MotorTipoReembolso.Hospitalario, TipoReembolsoService.ListaCobroInternacion), (MotorTipoReembolso.Hospitalario, "DX_PARTO"),
            (MotorTipoReembolso.HospitalDia, TipoReembolsoService.ListaCobroQuirofano),
            (MotorTipoReembolso.Onco, "DX_CANCER"), (MotorTipoReembolso.Onco, "PRODUCTO_ONCO"),
        };
        var listas = await _db.Set<TipoReembolsoLista>().AsNoTracking()
                              .Where(x => x.Activa && (x.Lista == "DX_HH" || x.Lista == "DX_PARTO" || x.Lista == "DX_CANCER" || x.Lista == "PRODUCTO_ONCO"
                                                        || x.Lista == TipoReembolsoService.ListaCobroInternacion || x.Lista == TipoReembolsoService.ListaCobroQuirofano
                                                        || (x.Lista == "FRASE" && x.Categoria == MotorTipoReembolso.HH)))
                              .ToListAsync(ct);
        var grupos = new List<ReglasTipoVM.GrupoOtroTipo>();
        foreach (var t in de.Select(d => d.Tipo).Distinct())
        {
            var items = new List<(string Valor, string? Detalle)>();
            foreach (var (_, lista) in de.Where(d => d.Tipo == t))
                foreach (var x in listas.Where(x => x.Lista == lista).OrderBy(x => lista == "FRASE" ? (x.Etiqueta ?? x.Valor) : x.Valor))
                    items.Add(lista switch
                    {
                        "FRASE" => ("Procedimiento: " + (x.Etiqueta ?? x.Valor), "Escrito en los documentos"),
                        "PRODUCTO_ONCO" => ("Producto " + x.Valor, x.Etiqueta),
                        TipoReembolsoService.ListaCobroInternacion => ("Factura que cobra " + (x.Etiqueta ?? x.Valor), "Cobro de internación"),
                        TipoReembolsoService.ListaCobroQuirofano => ("Factura que cobra " + (x.Etiqueta ?? x.Valor), "Cobro de quirófano"),
                        _ => (x.Valor, CatalogoCie10.Describir(x.Valor)),
                    });
            if (items.Count > 0) grupos.Add(new(t, cats.FirstOrDefault(c => c.Codigo == t)?.Nombre ?? t, items));
        }
        return grupos;
    }

    // POST — un tipo nuevo. Nace activo y sin IA, con los umbrales de hoy.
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

    // POST — si la IA puede decir el tipo, desde qué confianza y cómo se le explica.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> TipoEmbudo(string codigo, bool decideConIa, string? iaConfianza, string? definicionIa, CancellationToken ct)
    {
        if (!PuedeReglas) return Forbid();
        var t = await _db.Set<TipoReembolsoCategoria>().FirstOrDefaultAsync(c => c.Codigo == codigo, ct);
        if (t is null) return NotFound();
        var conf = Porcentaje(iaConfianza);
        if (conf is null) { TempData["Error"] = "La confianza va entre 50 y 100 %."; return Volver(codigo); }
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
        Campo("DecideConIa", Si(t.DecideConIa), Si(decideConIa));
        Campo("IaConfianzaMinima", P(t.IaConfianzaMinima), P(conf));
        Campo("DefinicionIa", t.DefinicionIa, definicionIa);
        if (cambios == 0) return Volver(codigo);
        t.DecideConIa = decideConIa; t.IaConfianzaMinima = conf;
        t.DefinicionIa = definicionIa; t.ModificadoPor = Usuario; t.Modificado = DateTime.UtcNow;
        await GuardarAsync(ct);
        TempData["Aviso"] = $"«{t.Nombre}»: " + (decideConIa ? $"la IA lo puede decir desde {conf:P0} de confianza" : "la IA no lo dice") + ".";
        return Volver(codigo);
    }

    // POST — un parámetro (días) o un tope.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Parametro(string clave, string valor, string? tipo, string? volver, CancellationToken ct)
    {
        if (Topes.Contains(clave) ? !PuedeCorridas : !PuedeReglas) return Forbid();
        IActionResult Ir() => volver != null && Url.IsLocalUrl(volver) ? Redirect(volver) : Volver(tipo);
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
                // Solo lo que está en el catálogo CIE-10 de Saludsa; el nombre sale del catálogo, no de lo que se escribió.
                guardar = CatalogoCie10.Codigo(valor);
                if (CatalogoCie10.Nombre(guardar) is not { } nom)
                { TempData["Error"] = $"«{Cortar(valor, 40)}» no es un diagnóstico del catálogo CIE-10. Búscalo por su código o su nombre y elígelo de la lista."; return Volver(tipo); }
                et = nom;
                break;
            case "prefijo":
                guardar = valor.Trim().ToUpperInvariant().Replace(".", "");
                if (guardar.Length > 3) guardar = CatalogoCie10.Codigo(guardar);
                if (CatalogoCie10.Describir(guardar) is not { } que)
                { TempData["Error"] = $"«{Cortar(valor, 40)}» no es un diagnóstico ni el inicio de uno en el catálogo CIE-10 (por ejemplo C, D0 o C50)."; return Volver(tipo); }
                et = que;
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
        "activo" + (it.Categoria != null ? $" en {cats.GetValueOrDefault(it.Categoria, it.Categoria)}" : "");

    // POST — prende o apaga un valor de una lista. No se borra: queda en la bitácora y se puede volver a prender.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ListaActivar(int id, bool activa, string tipo, CancellationToken ct)
    {
        if (!PuedeReglas) return Forbid();
        var it = await _db.Set<TipoReembolsoLista>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (it is null || it.Activa == activa) return Volver(tipo);
        // De lo que cobra la factura tiene que quedar al menos uno: sin ninguno el motor vuelve a los de siempre.
        if (!activa && it.Lista is TipoReembolsoService.ListaCobroInternacion or TipoReembolsoService.ListaCobroQuirofano
            && !await _db.Set<TipoReembolsoLista>().AnyAsync(x => x.Lista == it.Lista && x.Activa && x.Id != it.Id, ct))
        { TempData["Error"] = $"«{it.Etiqueta ?? it.Valor}» es el último de «{Listas[it.Lista].Nombre}»: agrega otro antes de apagarlo."; return Volver(tipo); }
        Bitacora("TipoReembolsoLista", $"{it.Lista} {it.Valor}", it.Activa ? "activo" : "apagado", activa ? "activo" : "apagado");
        it.Activa = activa; it.ModificadoPor = Usuario; it.Modificado = DateTime.UtcNow;
        await GuardarAsync(ct);
        TempData["Aviso"] = $"«{it.Etiqueta ?? it.Valor}» {(activa ? "prendido" : "apagado")}.";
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
    /// <summary>El interruptor de la IA (<see cref="TipoReembolsoReglasController.IaClave"/>).</summary>
    public bool IaPrendida { get; set; }
    public List<(string Clave, TipoReembolsoParametro? Valor)> Parametros { get; set; } = new();
    public List<(string Lista, List<TipoReembolsoLista> Items)> Listas { get; set; } = new();
    public List<string> Frases { get; set; } = new();
    public List<TipoReembolsoLista> FrasesSinTipo { get; set; } = new();
    /// <summary>Todos los parámetros (clave → valor), para citar los días en los pasos.</summary>
    public Dictionary<string, string> Todos { get; set; } = new();
    /// <summary>Solo en Ambulatorio: lo de los otros tipos que no lo deja confirmar.</summary>
    public List<GrupoOtroTipo> NoAmbulatorio { get; set; } = new();

    public sealed record GrupoOtroTipo(string Tipo, string Nombre, List<(string Valor, string? Detalle)> Items);
    /// <summary>Diagnósticos que, puestos por el cliente, apuntan a este tipo (de lo aprendido).</summary>
    public List<DxCliente> DelCliente { get; set; } = new();
    public sealed record DxCliente(string Dx, string? Nombre, int? Aciertos, int? Muestra, decimal? Precision);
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
