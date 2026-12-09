using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace app_ocr_ai_models.Services.TipoReembolso;

// =============================================================================
// Paso «3 modelo»: decide los sobres que los documentos y el cliente no alcanzan a decidir, sin IA.
// Es una regresión logística (pesos fijos, Data/Modelos/tipo-reembolso-modelo.json) aprendida de 13.700 sobres de
// mayo a septiembre de 2026, con el tipo de Zendesk corregido donde estaba mal: 1.237 sobres revisados uno por uno con
// las reglas de negocio del 9-dic-2026. Lee lo mismo que ya calculó el motor (el análisis de cada tipo, lo que está en
// contra, el cliente, las facturas electrónicas, las fechas), no el texto suelto.
// Medido entrenando con los meses anteriores: 98,8 % en julio, 98,7 % en agosto y 98,8 % en septiembre, contando
// también lo que decide el motor y sin mandar nada a revisión.
// Oncológico solo si hay tratamiento (en los documentos o en una factura electrónica): un paciente con cáncer que va a
// control, exámenes o farmacia común es Ambulatorio.
// Los rasgos se arman igual que decidir/feats.py; si se cambia uno aquí, hay que volver a entrenar.
// =============================================================================
public static class ModeloTipoReembolso
{
    public const string Regla = "MODELO";
    private const RegexOptions Op = RegexOptions.CultureInvariant | RegexOptions.Compiled;
    private static readonly TimeSpan Tope = TimeSpan.FromSeconds(1);

    private sealed record Pesos(string Version, Dictionary<string, double> Sesgo, Dictionary<string, Dictionary<string, double>> PorTipo);

    private static readonly Lazy<Pesos?> _pesos = new(Cargar);

    /// <summary>Versión de los pesos cargados, o null si la aplicación no los trae.</summary>
    public static string? Version => _pesos.Value?.Version;

    private static Pesos? Cargar()
    {
        var asm = typeof(ModeloTipoReembolso).Assembly;
        var nombre = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("tipo-reembolso-modelo.json", StringComparison.Ordinal));
        if (nombre is null) return null;
        using var st = asm.GetManifestResourceStream(nombre)!;
        var raiz = JsonDocument.Parse(st).RootElement;
        var sesgo = raiz.GetProperty("sesgo").EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetDouble(), StringComparer.Ordinal);
        var pesos = raiz.GetProperty("pesos").EnumerateObject().ToDictionary(
            x => x.Name, x => x.Value.EnumerateObject().ToDictionary(y => y.Name, y => y.Value.GetDouble(), StringComparer.Ordinal), StringComparer.Ordinal);
        return new Pesos(raiz.GetProperty("version").GetString() ?? "", sesgo, pesos);
    }

    /// <summary>Probabilidad de cada tipo para el sobre ya evaluado por el motor (vacío si la aplicación no trae los pesos).</summary>
    public static Dictionary<string, double> Probabilidades(DatosSobreTipo s, ResultadoTipo r)
    {
        var p = _pesos.Value;
        if (p is null) return new();
        var f = Rasgos(s, r);
        var z = p.Sesgo.ToDictionary(x => x.Key, x => x.Value + f.Sum(kv => p.PorTipo.TryGetValue(x.Key, out var w) && w.TryGetValue(kv.Key, out var v) ? v * kv.Value : 0d));
        var max = z.Values.Max();
        var e = z.ToDictionary(x => x.Key, x => Math.Exp(x.Value - max));
        var suma = e.Values.Sum();
        return e.ToDictionary(x => x.Key, x => x.Value / suma, StringComparer.Ordinal);
    }

    /// <summary>
    /// Decide un sobre que el motor dejó en revisión: el tipo más probable entre los activos, salvo Oncológico sin
    /// tratamiento, que cede al siguiente. Devuelve null si no hay pesos o ningún tipo activo.
    /// </summary>
    public static (string Tipo, double Probabilidad)? Decidir(DatosSobreTipo s, ResultadoTipo r, ConfiguracionTipoReembolso c)
    {
        var pr = Probabilidades(s, r);
        var trat = ConTratamiento(s, r);
        foreach (var (tipo, prob) in pr.OrderByDescending(x => x.Value))
        {
            if (!c.Activo(tipo)) continue;
            if (tipo == MotorTipoReembolso.Onco && !trat) continue;
            return (tipo, prob);
        }
        return null;
    }

    private static readonly Regex RxTratamiento = new(
        @"quimioter|radioter|braquiter|inmunoter|hormonoter|tamoxif|letrozol|anastrozol|exemestan|zoladex|goserelin|leuprol|capecitab|xeloda|imatinib|ciclo\s+\d|oncol.gico\s+activo|carboplat|cisplat|oxalipl|paclitax|docetax|trastuzum|pembroliz|nivolum|bevacizum|rituxim|denosumab|bicalutam|enzalutam|abirater|temozolom|palbocic|ribocicl|abemacic",
        Op | RegexOptions.IgnoreCase, Tope);

    /// <summary>Tratamiento oncológico en los documentos o en un renglón de factura electrónica.</summary>
    public static bool ConTratamiento(DatosSobreTipo s, ResultadoTipo r)
    {
        if (r.Evidencia.Documentos.Any(d => d.TratamientoOnco.Count > 0)) return true;
        var renglones = string.Join(" ", s.Facturas.SelectMany(f => f.Renglones).Select(x => x.Descripcion));
        try { return RxTratamiento.IsMatch(renglones); } catch (RegexMatchTimeoutException) { return false; }
    }

    // ------------------------------------------------------------------ rasgos (igual que feats.rasgos + modelo.rasgos_motor)

    private static readonly Regex RxNorm1 = new(@"\(.*?\)|: .*|del \d\d/\d\d/\d{4}|\d+([.,]\d+)?", Op, Tope);
    private static readonly Regex RxEspacios = new(@"\s+", Op, Tope);
    private static readonly Regex RxLista = new(@"Diagnóstico \w+ de la lista de (\w+)", Op, Tope);

    /// <summary>La frase sin números ni fechas ni lo que va entre paréntesis, para que el mismo hallazgo pese igual.</summary>
    public static string Norm(string t)
    {
        t = RxNorm1.Replace(t, "");
        t = RxEspacios.Replace(t, " ").Trim();
        t = RxLista.Replace(t, "Dx lista $1");
        return t.Length > 60 ? t[..60] : t;
    }

    private static string Py(string? v) => v ?? "None";

    public static Dictionary<string, double> Rasgos(DatosSobreTipo s, ResultadoTipo r)
    {
        var f = new Dictionary<string, double>(StringComparer.Ordinal);
        var ev = r.Evidencia;
        foreach (var a in ev.Analisis)
            f[$"an_{a.Tipo}"] = a.Resultado == ResultadoAnalisis.Confirmado ? 2 : a.Resultado == ResultadoAnalisis.Probable ? 1 : 0;
        foreach (var a in ev.Analisis)
        {
            foreach (var h in a.EnContra) f[$"ec_{a.Tipo}_{Norm(h.Que)}"] = 1;
            f[$"nec_{a.Tipo}"] = a.EnContra.Count;
        }
        foreach (var q in ev.Cliente?.DeOtroTipo ?? new()) f[$"cl_{Norm(q)}"] = 1;
        var rf = ev.Facturas;
        f["xml_n"] = rf?.Electronicas.Count ?? 0; f["xml_sin"] = rf?.SinElectronica.Count ?? 0; f["noches"] = (double)(rf?.Noches ?? 0m);
        foreach (var o in rf?.DeOtroTipo ?? new()) f[$"cobro_{o}"] = 1;
        var docs = ev.Documentos;
        var total = AnalisisPorTipo.FacturasUnaVez(docs).Where(x => x.Total != null).Sum(x => x.Total!.Value);
        f["tot_fact"] = Math.Log(1 + (double)total);
        f["emisorHosp"] = docs.Any(d => d.EsFactura && d.EmisorHospital) ? 1 : 0;
        f["n_fact"] = docs.Count(d => d.EsFactura); f["conTexto"] = ev.DocumentosConTexto;
        foreach (var c in docs.SelectMany(d => d.Clases).Distinct()) f[$"clase_{c}"] = 1;
        var fe = ev.Fechas;
        f["dias_esc"] = fe?.DiasEscritos ?? 0; f["ingreso_alta"] = fe?.IngresoAlta ?? -1; f["eventos"] = fe?.EventosSeguidos ?? -1;
        f["n_ingresos"] = fe?.Ingresos.Count ?? 0; f["n_altas"] = fe?.Altas.Count ?? 0;
        var listas = new (string K, List<string> L)[]
        {
            ("internacion", docs.SelectMany(d => d.CobraInternacion).Distinct().ToList()),
            ("quirofano", docs.SelectMany(d => d.CobraQuirofano).Distinct().ToList()),
            ("cancer", docs.SelectMany(d => d.Cancer).Distinct().ToList()),
            ("tratamiento", docs.SelectMany(d => d.TratamientoOnco).Distinct().ToList()),
        };
        foreach (var (k, l) in listas)
        {
            foreach (var v in l) f[$"{k}_{v}"] = 1;
            f[$"n_{k}"] = l.Count;
        }
        f["parto"] = docs.Any(d => d.Parto) ? 1 : 0;
        foreach (var fr in ev.Analisis.SelectMany(a => a.Frases.Select(x => a.Tipo + ":" + x.Que)).Distinct()) f[$"fr_{fr}"] = 1;
        foreach (var d in docs.SelectMany(d => d.Diagnosticos).Distinct().Where(d => d.Length > 0)) { f[$"dxd_{d[0]}"] = 1; f[$"dxd3_{d}"] = 1; }
        f["valor"] = Math.Log(1 + (double)Math.Max(0m, s.Valor));
        foreach (var c in s.Categorias) f[$"cat_{c}"] = 1;
        foreach (var m in s.Marcas) f[$"marca_{m}"] = 1;
        f[$"prod_{Py(s.Producto)}"] = 1;
        foreach (var d in s.Diagnosticos.Where(d => d.Length > 0)) { f[$"dxc_{d[0]}"] = 1; f[$"dxc3_{d}"] = 1; }
        f["onco_antes"] = s.OncoAntes switch { true => 1, false => 0, null => -1 };
        f[$"regla_{Py(r.Regla)}"] = 1; f[$"sug_{Py(r.Sugerencia)}"] = 1;
        if (listas[3].L.Count > 0) f["trat"] = 1;
        else if (listas[2].L.Count > 0) f["cancer_sin_trat"] = 1;
        return f;
    }
}
