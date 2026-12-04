using System.Globalization;
using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.Seguridad;
using app_ocr_ai_models.Services.TipoReembolso;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Areas.Studio.Controllers;

// =============================================================================
// Reglas por tipo de reembolso: lo que decide cada una de las 6 categorías, editable sin publicar.
//   · Montos (parámetros), diagnósticos y productos (listas), frases del documento y reglas aprendidas o manuales.
//   · Todo en palabras de negocio: «Diagnóstico O82 y monto menor a US$ 1.000», no «dx O82 & monto < 1000».
//   · Cada cambio queda en la bitácora (TipoReembolsoCambio), sube VERSION_REGLAS —así los sobres ya clasificados se
//     vuelven a evaluar en la próxima corrida— y limpia la configuración en memoria.
// Ver: Auditoría de Casos, Calidad o el admin. Cambiar: solo TIPO_REEMBOLSO_ADMIN.
// Nexus NO escribe en Zendesk: aquí solo se cambian las tablas del clasificador.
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
    private bool EsAdmin => PermisosNexus.Tiene(User, Funcionalidades.TipoReembolsoAdmin);

    public const string Generales = "GENERALES";

    /// <summary>Qué montos y listas pesan en cada tipo. El orden es el de la pantalla.</summary>
    public static readonly IReadOnlyDictionary<string, (string[] Parametros, string[] Listas)> PorTipo = new Dictionary<string, (string[], string[])>
    {
        [MotorTipoReembolso.Onco] = (Array.Empty<string>(), new[] { "PRODUCTO_ONCO", "DX_CANCER" }),
        [MotorTipoReembolso.Ambulatorio] = (new[] { "MONTO_ATE_HOS", "MONTO_ZONA" }, Array.Empty<string>()),
        [MotorTipoReembolso.Hospitalario] = (new[] { "MONTO_ALTO", "FECHAS_MAX_DIAS" }, new[] { "DX_PARTO" }),
        [MotorTipoReembolso.HospitalDia] = (Array.Empty<string>(), Array.Empty<string>()),
        [MotorTipoReembolso.HH] = (Array.Empty<string>(), new[] { "DX_HH" }),
        [MotorTipoReembolso.Mixto] = (Array.Empty<string>(), Array.Empty<string>()),
        [Generales] = (new[] { "PRECISION_MINIMA", "IA_CONFIANZA_MINIMA", "IA_MAX_CARACTERES", "OCR_MAX_LOTE", "IA_MAX_LOTE" }, new[] { "FRASE" }),
    };

    /// <summary>Cómo se muestra y se valida cada parámetro editable.</summary>
    public static readonly IReadOnlyDictionary<string, ParametroUi> Parametros = new Dictionary<string, ParametroUi>
    {
        ["MONTO_ATE_HOS"] = new("Monto mínimo con «Atención hospitalaria»", "Si el cliente marcó «Atención hospitalaria» y el sobre vale menos que esto, es Ambulatorio.", "usd", 1, 100000),
        ["MONTO_ZONA"] = new("Monto máximo ambulatorio", "Si el cliente no marcó «Atención hospitalaria» y el sobre no pasa de esto, es Ambulatorio.", "usd", 1, 100000),
        ["MONTO_ALTO"] = new("Monto que ya es hospitalario", "Un sobre que pasa de este monto es Hospitalario sin mirar más.", "usd", 100, 1000000),
        ["FECHAS_MAX_DIAS"] = new("Días máximos entre ingreso y alta", "En el documento, ingreso y alta más separados que esto no se toman como la misma internación.", "dias", 1, 365),
        ["PRECISION_MINIMA"] = new("Acierto mínimo de una regla aprendida", "Una regla aprendida de los datos decide solo si acertó al menos este porcentaje. Las reglas manuales deciden siempre.", "pct", 50, 100),
        ["IA_CONFIANZA_MINIMA"] = new("Confianza mínima de la IA", "Debajo de esto la IA no decide: el sobre queda para revisión con su sugerencia a la vista.", "pct", 50, 100),
        ["IA_MAX_CARACTERES"] = new("Texto del documento que se manda a la IA", "Tope por sobre, en caracteres. Más texto cuesta más tokens.", "num", 2000, 200000),
        ["OCR_MAX_LOTE"] = new("Sobres que se leen con OCR por corrida", "El resto queda para la siguiente corrida.", "num", 0, 5000),
        ["IA_MAX_LOTE"] = new("Preguntas a la IA por corrida", "El resto queda para revisión o para la siguiente corrida.", "num", 0, 5000),
    };

    public static readonly IReadOnlyDictionary<string, ListaUi> Listas = new Dictionary<string, ListaUi>
    {
        ["PRODUCTO_ONCO"] = new("Productos oncológicos", "Con uno de estos productos y un diagnóstico de cáncer, el sobre es Onco.", "Código del producto (ONC)", "producto"),
        ["DX_CANCER"] = new("Diagnósticos de cáncer", "Se compara por el inicio del código: «C» abarca de C00 a C97.", "Inicio del código (C, D0, D37…)", "prefijo"),
        ["DX_PARTO"] = new("Diagnósticos de parto", "Con uno de estos, el sobre es Hospitalario aunque el monto sea bajo.", "Código (O82)", "dx"),
        ["DX_HH"] = new("Diagnósticos de la lista HH", "Ingreso y alta el mismo día con uno de estos diagnósticos es HH; sin ellos, Hospital del día.", "Código (J34)", "dx"),
        ["FRASE"] = new("Frases que se buscan en el documento", "Se buscan sin tildes y sin importar mayúsculas. Las reglas las usan como «El documento dice…».", "Palabra o frase (epicrisis)", "frase"),
    };

    // GET /Studio/TipoReembolsoReglas?tipo=HOSPITALARIO&q=&pagina=
    public async Task<IActionResult> Index(string? tipo, string? q, string? estado, int pagina = 1, CancellationToken ct = default)
    {
        var cfg = await _svc.ConfiguracionAsync(ct);
        tipo = tipo is not null && PorTipo.ContainsKey(tipo) ? tipo : MotorTipoReembolso.Hospitalario;
        var (pars, lis) = PorTipo[tipo];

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
        var total = tipo == Generales ? 0 : await reglas.CountAsync(ct);
        pagina = Math.Clamp(pagina, 1, Math.Max(1, (total + PorPagina - 1) / PorPagina));

        var valores = await _db.Set<TipoReembolsoParametro>().AsNoTracking().ToDictionaryAsync(p => p.Clave, ct);
        var vm = new ReglasTipoVM
        {
            Tipo = tipo, Q = q, Estado = estado, Pagina = pagina, Total = total, PorPagina = PorPagina, EsAdmin = EsAdmin,
            Categorias = cfg.NombreCategoria, ReglasActivas = conteo,
            Parametros = pars.Select(k => (k, valores.GetValueOrDefault(k))).ToList(),
            Listas = new(),
            Reglas = tipo == Generales ? new() : await reglas.OrderByDescending(r => r.Activa).ThenByDescending(r => r.Precision ?? 2m)
                                                             .ThenBy(r => r.Senal).Skip((pagina - 1) * PorPagina).Take(PorPagina).ToListAsync(ct),
            Frases = cfg.Frases.Select(f => f.Etiqueta).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList(),
            PrecisionMinima = cfg.PrecisionMinima,
            Todos = valores.ToDictionary(x => x.Key, x => x.Value.Valor),
        };
        foreach (var l in lis)
            vm.Listas.Add((l, await _db.Set<TipoReembolsoLista>().AsNoTracking().Where(x => x.Lista == l)
                                     .OrderByDescending(x => x.Activa).ThenBy(x => x.Valor).ToListAsync(ct)));
        return View(vm);
    }

    // POST — un monto, un porcentaje o un tope.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Parametro(string clave, string valor, string tipo, CancellationToken ct)
    {
        if (!EsAdmin) return Forbid();
        if (!Parametros.TryGetValue(clave, out var ui)) return BadRequest();
        if (!decimal.TryParse((valor ?? "").Replace("US$", "").Replace("%", "").Trim().Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var n)
            || n < ui.Minimo || n > ui.Maximo)
        {
            TempData["Error"] = $"«{ui.Nombre}» va entre {ui.Minimo.ToString("N0", CultureInfo.GetCultureInfo("es-EC"))} y {ui.Maximo.ToString("N0", CultureInfo.GetCultureInfo("es-EC"))}.";
            return Volver(tipo);
        }
        // Los porcentajes se guardan como fracción (0.80), igual que los lee el motor.
        var guardar = ui.Formato == "pct" ? (n / 100m).ToString("0.###", CultureInfo.InvariantCulture)
                    : ui.Formato == "usd" ? n.ToString("0.##", CultureInfo.InvariantCulture) : ((int)n).ToString(CultureInfo.InvariantCulture);
        var p = await _db.Set<TipoReembolsoParametro>().FirstOrDefaultAsync(x => x.Clave == clave, ct);
        if (p?.Valor == guardar) return Volver(tipo);
        Bitacora("TipoReembolsoParametro", clave, p?.Valor, guardar);
        if (p is null) _db.Add(new TipoReembolsoParametro { Clave = clave, Valor = guardar, ModificadoPor = Usuario, Modificado = DateTime.UtcNow });
        else { p.Valor = guardar; p.ModificadoPor = Usuario; p.Modificado = DateTime.UtcNow; }
        await GuardarAsync(ct);
        TempData["Aviso"] = $"«{ui.Nombre}» guardado. Los sobres se vuelven a evaluar en la próxima corrida.";
        return Volver(tipo);
    }

    // POST — agrega un diagnóstico, producto o frase (o reactiva el que ya estaba).
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ListaAgregar(string lista, string valor, string? etiqueta, string tipo, CancellationToken ct)
    {
        if (!EsAdmin) return Forbid();
        if (!Listas.TryGetValue(lista, out var ui)) return BadRequest();
        valor = (valor ?? "").Trim();
        string guardar; string? et = string.IsNullOrWhiteSpace(etiqueta) ? null : etiqueta.Trim();
        switch (ui.Formato)
        {
            case "dx":
                guardar = valor.ToUpperInvariant().Replace(".", "");
                if (!System.Text.RegularExpressions.Regex.IsMatch(guardar, @"^[A-Z]\d{2}$")) { TempData["Error"] = "El diagnóstico va como letra y dos números (por ejemplo J34)."; return Volver(tipo); }
                break;
            case "prefijo":
                guardar = valor.ToUpperInvariant().Replace(".", "");
                if (!System.Text.RegularExpressions.Regex.IsMatch(guardar, @"^[A-Z]\d{0,2}$")) { TempData["Error"] = "Escribe la letra o el inicio del código (C, D0, D37)."; return Volver(tipo); }
                break;
            case "producto":
                guardar = valor.ToUpperInvariant();
                if (!System.Text.RegularExpressions.Regex.IsMatch(guardar, @"^[A-Z0-9]{2,10}$")) { TempData["Error"] = "El producto va como su código (por ejemplo ONC)."; return Volver(tipo); }
                break;
            default:
                if (valor.Length < 3) { TempData["Error"] = "La frase necesita al menos 3 letras."; return Volver(tipo); }
                var (e, rx) = SenalesLegibles.Frase(valor);
                guardar = rx; et ??= e;
                break;
        }
        var it = await _db.Set<TipoReembolsoLista>().FirstOrDefaultAsync(x => x.Lista == lista && x.Valor == guardar, ct);
        if (it?.Activa == true) { TempData["Aviso"] = $"«{et ?? guardar}» ya estaba en la lista."; return Volver(tipo); }
        Bitacora("TipoReembolsoLista", $"{lista} {guardar}", it is null ? null : "apagado", "activo" + (et != null ? $" ({et})" : ""));
        if (it is null) _db.Add(new TipoReembolsoLista { Lista = lista, Valor = guardar, Etiqueta = et, Activa = true, ModificadoPor = Usuario, Modificado = DateTime.UtcNow });
        else { it.Activa = true; it.Etiqueta = et ?? it.Etiqueta; it.ModificadoPor = Usuario; it.Modificado = DateTime.UtcNow; }
        await GuardarAsync(ct);
        TempData["Aviso"] = $"«{et ?? guardar}» agregado a {ui.Nombre.ToLowerInvariant()}.";
        return Volver(tipo);
    }

    // POST — prende o apaga un valor de una lista. No se borra: queda en la bitácora y se puede volver a prender.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ListaActivar(int id, bool activa, string tipo, CancellationToken ct)
    {
        if (!EsAdmin) return Forbid();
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
        if (!EsAdmin) return Forbid();
        if (tipo == Generales || !PorTipo.ContainsKey(tipo)) return BadRequest();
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
            var nombres = (await _svc.ConfiguracionAsync(ct)).NombreCategoria;
            TempData["Error"] = $"Ya hay una regla igual: «{SenalesLegibles.Regla(senal)}» → {nombres.GetValueOrDefault(existe.Categoria, existe.Categoria)}" +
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
        if (!EsAdmin) return Forbid();
        var r = await _db.Set<TipoReembolsoRegla>().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (r is null || r.Activa == activa) return Volver(tipo, q, estado, pagina);
        Bitacora("TipoReembolsoRegla", r.Senal, r.Activa ? "activa" : "apagada", activa ? "activa" : "apagada");
        r.Activa = activa; r.ModificadoPor = Usuario; r.Modificado = DateTime.UtcNow;
        await GuardarAsync(ct);
        TempData["Aviso"] = $"Regla {(activa ? "prendida" : "apagada")}: «{SenalesLegibles.Regla(r.Senal)}».";
        return Volver(tipo, q, estado, pagina);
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
            Categorias = (await _svc.ConfiguracionAsync(ct)).NombreCategoria,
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

    private IActionResult Volver(string? tipo, string? q = null, string? estado = null, int pagina = 1) =>
        RedirectToAction(nameof(Index), new { tipo, q, estado, pagina = pagina > 1 ? pagina : (int?)null });
}

public sealed record ParametroUi(string Nombre, string Ayuda, string Formato, decimal Minimo, decimal Maximo);
public sealed record ListaUi(string Nombre, string Ayuda, string Ejemplo, string Formato);

public sealed class ReglasTipoVM
{
    public string Tipo { get; set; } = "";
    public string? Q { get; set; }
    public string? Estado { get; set; }
    public int Pagina { get; set; }
    public int Total { get; set; }
    public int PorPagina { get; set; }
    public bool EsAdmin { get; set; }
    public decimal PrecisionMinima { get; set; }
    public Dictionary<string, string> Categorias { get; set; } = new();
    public Dictionary<string, int> ReglasActivas { get; set; } = new();
    public List<(string Clave, TipoReembolsoParametro? Valor)> Parametros { get; set; } = new();
    public List<(string Lista, List<TipoReembolsoLista> Items)> Listas { get; set; } = new();
    public List<TipoReembolsoRegla> Reglas { get; set; } = new();
    public List<string> Frases { get; set; } = new();
    /// <summary>Todos los parámetros (clave → valor), para citar en los pasos los de otros tipos.</summary>
    public Dictionary<string, string> Todos { get; set; } = new();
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
