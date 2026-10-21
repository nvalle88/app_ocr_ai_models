using app_ocr_ai_models.Data;
using app_tramites.Services.Ai;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Services.Calidad;

// ============================================================
// Cuánto cuesta Claude por caso, a la vista en Calidad.
//
// Medido el 7-oct-2026 (28-sep → 6-oct): un caso salía en US$ 1,72 de promedio y Azure facturaba 1,4 veces lo
// que registraba la base, porque lo cortado (el auditor cerraba la pantalla) se cobraba sin dejar tokens.
// Desde ese cambio cada vuelta cortada también se apunta, y aquí se ve: lo gastado, por caso y por dictamen,
// los cortes y las regeneraciones, y cuánto de la entrada ya se lee de caché. Solo lee.
// ============================================================

/// <summary>US$ por millón de tokens. Por defecto, la lista de Claude Opus 4.8 en Azure Foundry (comprobada contra
/// la factura de Azure el 7-oct-2026: los días sin consumo fuera de lo registrado cuadran al centavo).</summary>
public sealed class PreciosClaude
{
    public decimal Entrada { get; set; } = 5m;
    public decimal EscrituraCache { get; set; } = 6.25m;
    public decimal LecturaCache { get; set; } = 0.50m;
    public decimal Salida { get; set; } = 25m;

    public decimal Costo(long entrada, long lecturaCache, long escrituraCache, long salida) =>
        (entrada * Entrada + lecturaCache * LecturaCache + escrituraCache * EscrituraCache + salida * Salida) / 1_000_000m;

    public static PreciosClaude De(ModeloClaude m) =>
        new() { Entrada = m.Entrada, Salida = m.Salida, LecturaCache = m.LecturaCache, EscrituraCache = m.EscrituraCache };
}

/// <summary>Una llamada a un agente de Claude, con lo que consumió (Usage) y cuántas consultas hizo.</summary>
public sealed record EjecucionConsumo(long Id, Guid CaseCode, string Agente, string Clase, string Estado, DateTime Inicio,
                                      int Usos, long Entrada, long LecturaCache, long EscrituraCache, long Salida, int Consultas,
                                      string? Modelo = null);

public sealed class TableroConsumoVM
{
    public int Dias { get; set; }
    public decimal Total { get; set; }
    public List<(DateTime Dia, decimal Usd, int Dictamenes)> PorDia { get; set; } = new();
    public int Casos { get; set; }
    public decimal CasoMediana { get; set; }
    public decimal CasoPromedio { get; set; }
    public decimal CasoP90 { get; set; }
    public int Dictamenes { get; set; }
    public decimal DictamenMediana { get; set; }
    public decimal DictamenPromedio { get; set; }
    public int ConsultasPorDictamen { get; set; }
    public int Preguntas { get; set; }
    public decimal PreguntaMediana { get; set; }
    /// <summary>Generaciones que no terminaron (cortadas o fallidas) y lo que se alcanzó a registrar de ellas.</summary>
    public int Cortadas { get; set; }
    public int CortadasSinRegistro { get; set; }
    public decimal CortadasUsd { get; set; }
    /// <summary>Casos con más de un dictamen completo en el periodo, y de esos, los regenerados en menos de 10 minutos.</summary>
    public int CasosRegenerados { get; set; }
    public int RegeneradosEnSeguida { get; set; }
    /// <summary>Qué parte de la entrada se leyó de caché (0,1x) en vez de pagarse completa.</summary>
    public decimal PorcentajeCache { get; set; }
    public List<(string Agente, int Llamadas, decimal Usd)> PorAgente { get; set; } = new();
    /// <summary>Gasto por modelo (cada llamada a su precio). Las de antes de registrarse el modelo cuentan como Opus.</summary>
    public List<(string Modelo, int Llamadas, decimal Usd)> PorModelo { get; set; } = new();
    public List<ModeloClaude> Modelos { get; set; } = new();
    public List<(Guid CaseCode, DateTime Inicio, decimal Usd, int Consultas)> MasCaros { get; set; } = new();
    public PreciosClaude Precios { get; set; } = new();
}

public sealed class ConsumoClaudeService
{
    public const string ClaseDictamen = "dictamen", ClaseCopiloto = "copiloto", ClaseControl = "control", ClaseCarta = "carta", ClaseOtro = "otro";
    private const string AgenteAuditor = "AGENTE_AUDITOR_CASOS";

    private readonly OCRDbContext _ocr;
    private readonly IReadOnlyList<ModeloClaude> _modelos;

    public ConsumoClaudeService(OCRDbContext ocr, IConfiguration config)
    {
        _ocr = ocr;
        _modelos = ModelosClaude.Catalogo(config);
    }

    public async Task<TableroConsumoVM> ArmarAsync(int dias, CancellationToken ct)
    {
        dias = Math.Clamp(dias, 7, 3650);
        var desde = DateTime.UtcNow.AddDays(-dias);
        var filas = await _ocr.StepExecution.AsNoTracking()
            .Where(s => s.StartDate >= desde && s.ModelCodeNavigation.AgentConfig.Provider == "Anthropic")
            .Select(s => new
            {
                s.ExecutionId, s.CaseCode, s.ModelCode, s.Status, s.StartDate,
                Copiloto = s.RequestContent != null && s.RequestContent.StartsWith("[pregúntale-al-caso]"),
                Control  = s.RequestContent != null && s.RequestContent.StartsWith(ColaCorridasControl.MarcaEjecucion),
                Carta    = s.RequestContent != null && s.RequestContent.StartsWith(app_ocr_ai_models.Services.Auditoria.CartaCliente.MarcaEjecucion),
                Usos           = s.Usage.Count(),
                Entrada        = s.Usage.Sum(u => (long?)u.PromptTokens) ?? 0,
                LecturaCache   = s.Usage.Sum(u => (long?)u.CacheReadTokens) ?? 0,
                EscrituraCache = s.Usage.Sum(u => (long?)u.CacheCreationTokens) ?? 0,
                Salida         = s.Usage.Sum(u => (long?)u.CompletionTokens) ?? 0,
                Consultas      = s.ToolInvocation.Count()
            })
            .ToListAsync(ct);
        // Con qué modelo se hizo cada llamada (si la base ya lo guarda: script Req046z).
        var modeloDe = new Dictionary<long, string>();
        if (EsquemaOpcional.ModeloEnUsage)
            foreach (var u in await _ocr.Usage.AsNoTracking()
                         .Where(u => u.ExecutionId != null && u.Modelo != null && u.Execution!.StartDate >= desde)
                         .Select(u => new { u.ExecutionId, u.Modelo }).ToListAsync(ct))
                modeloDe[u.ExecutionId!.Value] = u.Modelo!;
        var ejecuciones = filas.Select(f => new EjecucionConsumo(f.ExecutionId, f.CaseCode, f.ModelCode,
                f.Carta ? ClaseCarta : f.ModelCode != AgenteAuditor ? ClaseOtro : f.Copiloto ? ClaseCopiloto : f.Control ? ClaseControl : ClaseDictamen,
                f.Status, f.StartDate, f.Usos, f.Entrada, f.LecturaCache, f.EscrituraCache, f.Salida, f.Consultas,
                modeloDe.TryGetValue(f.ExecutionId, out var m) ? m : null))
            .ToList();
        var vm = Armar(ejecuciones, modelo => PreciosClaude.De(ModelosClaude.Precio(_modelos, modelo)), dias, DateTime.UtcNow);
        vm.Modelos = _modelos.ToList();
        vm.PorModelo = vm.PorModelo.Select(x => (ModelosClaude.Nombre(_modelos, x.Modelo), x.Llamadas, x.Usd)).ToList();
        return vm;
    }

    /// <summary>La cuenta, sin base, con un solo precio para todas las llamadas.</summary>
    public static TableroConsumoVM Armar(IReadOnlyList<EjecucionConsumo> ej, PreciosClaude precios, int dias, DateTime ahora) =>
        Armar(ej, _ => precios, dias, ahora);

    /// <summary>La cuenta, sin base: lo que se ve en el tablero a partir de las llamadas del periodo, cada una al precio de su modelo.</summary>
    public static TableroConsumoVM Armar(IReadOnlyList<EjecucionConsumo> ej, Func<string?, PreciosClaude> precioDe, int dias, DateTime ahora)
    {
        var precios = precioDe(null);
        decimal Usd(EjecucionConsumo e) => precioDe(e.Modelo).Costo(e.Entrada, e.LecturaCache, e.EscrituraCache, e.Salida);
        // Terminó bien = registró su consumo y no quedó fallida. Cortada = falló, o quedó «Running» hace más de 30 min.
        bool Completa(EjecucionConsumo e) => e.Estado == "Completed" && e.Usos > 0;
        bool Cortada(EjecucionConsumo e) => e.Estado == "Failed" || (e.Estado == "Running" && e.Inicio < ahora.AddMinutes(-30));

        var vm = new TableroConsumoVM { Dias = dias, Precios = precios, Total = ej.Sum(Usd) };
        vm.PorDia = ej.GroupBy(e => HoraEcuador.DeUtc(e.Inicio).Date).OrderBy(g => g.Key)
            .Select(g => (g.Key, g.Sum(Usd), g.Count(e => e.Clase == ClaseDictamen && Completa(e)))).ToList();

        var dictamenes = ej.Where(e => e.Clase == ClaseDictamen && Completa(e)).ToList();
        vm.Dictamenes = dictamenes.Count;
        if (dictamenes.Count > 0)
        {
            vm.DictamenMediana  = Mediana(dictamenes.Select(Usd));
            vm.DictamenPromedio = dictamenes.Average(Usd);
            vm.ConsultasPorDictamen = (int)Mediana(dictamenes.Select(e => (decimal)e.Consultas));
        }
        var preguntas = ej.Where(e => e.Clase == ClaseCopiloto && Completa(e)).ToList();
        vm.Preguntas = preguntas.Count;
        if (preguntas.Count > 0) vm.PreguntaMediana = Mediana(preguntas.Select(Usd));

        // Por caso: TODO lo de Claude de los casos que tuvieron dictamen (dictámenes, copiloto, cortes, control…).
        var conDictamen = ej.Where(e => e.Clase == ClaseDictamen).Select(e => e.CaseCode).ToHashSet();
        var porCaso = ej.Where(e => conDictamen.Contains(e.CaseCode)).GroupBy(e => e.CaseCode).Select(g => g.Sum(Usd)).ToList();
        vm.Casos = porCaso.Count;
        if (porCaso.Count > 0)
        {
            vm.CasoMediana = Mediana(porCaso);
            vm.CasoPromedio = porCaso.Average();
            vm.CasoP90 = Percentil(porCaso, 0.9);
        }

        var cortadas = ej.Where(e => e.Clase == ClaseDictamen && Cortada(e)).ToList();
        vm.Cortadas = cortadas.Count;
        vm.CortadasSinRegistro = cortadas.Count(e => e.Usos == 0);
        vm.CortadasUsd = cortadas.Sum(Usd);

        foreach (var g in dictamenes.GroupBy(e => e.CaseCode).Where(g => g.Count() > 1))
        {
            vm.CasosRegenerados++;
            var orden = g.OrderBy(e => e.Inicio).ToList();
            if (orden.Zip(orden.Skip(1)).Any(p => (p.Second.Inicio - p.First.Inicio).TotalMinutes < 10)) vm.RegeneradosEnSeguida++;
        }

        var entradaTotal = ej.Sum(e => e.Entrada + e.LecturaCache + e.EscrituraCache);
        vm.PorcentajeCache = entradaTotal == 0 ? 0 : Math.Round(100m * ej.Sum(e => e.LecturaCache) / entradaTotal, 1);
        vm.PorAgente = ej.GroupBy(e => e.Agente).Select(g => (g.Key, g.Count(), g.Sum(Usd))).OrderByDescending(x => x.Item3).ToList();
        vm.PorModelo = ej.GroupBy(e => ModelosClaude.Resolver(e.Modelo)).Select(g => (g.Key, g.Count(), g.Sum(Usd)))
            .OrderByDescending(x => x.Item3).ToList();
        vm.MasCaros = dictamenes.OrderByDescending(Usd).Take(5).Select(e => (e.CaseCode, e.Inicio, Usd(e), e.Consultas)).ToList();
        return vm;
    }

    private static decimal Mediana(IEnumerable<decimal> v)
    {
        var o = v.OrderBy(x => x).ToList();
        if (o.Count == 0) return 0;
        return o.Count % 2 == 1 ? o[o.Count / 2] : (o[o.Count / 2 - 1] + o[o.Count / 2]) / 2;
    }

    private static decimal Percentil(IEnumerable<decimal> v, double p)
    {
        var o = v.OrderBy(x => x).ToList();
        return o.Count == 0 ? 0 : o[Math.Min(o.Count - 1, (int)Math.Round(p * (o.Count - 1)))];
    }
}
