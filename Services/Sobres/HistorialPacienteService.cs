using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.Sobres;

/// <summary>Una línea de un reclamo del paciente, con su cabecera (lo que devuelve la consulta; también sirve para las pruebas).</summary>
public sealed record FilaHistorial(long Reclamo, int Alcance, string? Sobre, DateTime Fecha, int Estado,
                                   decimal Presentado, decimal NoCubierto, decimal Pagado, string? Dx1, string? Dx2, string? Dx3,
                                   string? DxLinea, string? Concepto, string? Prestador, string? Factura, decimal NoCubiertoLinea, string? Motivo,
                                   string? EstadoNombre = null);

/// <summary>Un reclamo anterior del paciente con el diagnóstico del sobre, de cualquier ficha y contrato (antecedente para la carta).</summary>
public sealed record ReclamoAntecedente(int Persona, string Producto, int Contrato, long Reclamo, int Alcance, string? Sobre, DateTime Fecha,
                                        List<string> Dx, string? Prestador, string? Concepto);

/// <summary>La factura de un alcance en Lr22, con su clave de acceso (de ella sale el RUC del emisor).</summary>
public sealed record FacturaArmonix(long Reclamo, int Alcance, string Factura, string? Clave);

/// <summary>Una factura de ESTE sobre, leída en sus documentos.</summary>
public sealed record FacturaDelSobre(string? Ruc, string? Numero);

/// <summary>Una atención anterior del paciente: un reclamo (con su alcance) liquidado en Armonix.</summary>
public sealed class AtencionPrevia
{
    public long Reclamo { get; init; }
    public int Alcance { get; init; }
    /// <summary>El sobre de reembolso; null = atención en la red (se paga al prestador).</summary>
    public string? Sobre { get; init; }
    public DateTime Fecha { get; init; }
    public string Estado { get; init; } = "";
    public decimal Presentado { get; init; }
    public decimal NoCubierto { get; init; }
    public decimal Pagado { get; init; }
    public List<string> Diagnosticos { get; init; } = new();
    /// <summary>Los diagnósticos que coinciden (por categoría de tres caracteres) con los de este sobre.</summary>
    public List<string> MismoDx { get; init; } = new();
    public string Prestador { get; init; } = "";
    public string? Ruc { get; init; }
    public string Concepto { get; init; } = "";
    public List<string> Facturas { get; init; } = new();
    /// <summary>Una de sus facturas es una de las de este sobre.</summary>
    public string? FacturaDeEsteSobre { get; init; }
}

/// <summary>Lo que ya se le negó al paciente, con el motivo que Armonix le dio (Lr04.Observaciones de la línea no cubierta).</summary>
public sealed record NegacionPrevia(string Motivo, string Concepto, int Veces, decimal Valor, DateTime Ultima, string? Sobre);

/// <summary>Un aviso que sale de una regla fija sobre el historial (no del modelo). Tono: "bad" o "warn".</summary>
public sealed record SenalHistorial(string Tono, string Corto, string Texto);

/// <summary>El historial del paciente en Armonix en los últimos meses, visto desde este sobre.</summary>
public sealed class HistorialPaciente
{
    public int Meses { get; init; }
    public DateTime Hoy { get; init; }
    public List<AtencionPrevia> Atenciones { get; init; } = new();
    public List<string> Cie10DelSobre { get; init; } = new();
    public Dictionary<string, string> Descripciones { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Los motivos de negativa más recientes (hasta 8).</summary>
    public List<NegacionPrevia> Negado { get; init; } = new();
    /// <summary>Todas las líneas no cubiertas con motivo en el periodo, y cuántos motivos distintos (Negado muestra solo los recientes).</summary>
    public int LineasNegadas { get; init; }
    public int MotivosNegados { get; init; }
    public List<SenalHistorial> Senales { get; init; } = new();
    /// <summary>Las liquidaciones del reclamo de este sobre, si ya se liquidó (las pone el controlador).</summary>
    public List<ReclamoLiquidado> Liquidaciones { get; set; } = new();
    /// <summary>El ticket de Zendesk de cada sobre (broker), con su enlace (lo pone el controlador).</summary>
    public Dictionary<string, (long Ticket, string Url)> Tickets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>El visor de documentos de un sobre en Armonix web, con «{sobre}» por reemplazar (lo pone el controlador).</summary>
    public string? ArmonixSobre { get; set; }

    public List<AtencionPrevia> MismoDx => Atenciones.Where(a => a.MismoDx.Count > 0).ToList();
    public List<AtencionPrevia> Otras => Atenciones.Where(a => a.MismoDx.Count == 0).ToList();
    public int Reembolsos => Atenciones.Count(a => a.Sobre != null);
    public int EnRed => Atenciones.Count(a => a.Sobre == null);
    public decimal Presentado => Atenciones.Sum(a => a.Presentado);
    public decimal NoCubierto => Atenciones.Sum(a => a.NoCubierto);
    public decimal Pagado => Atenciones.Sum(a => a.Pagado);
    public List<(string Nombre, int Veces)> Prestadores => Atenciones.Where(a => a.Prestador.Length > 0)
        .GroupBy(a => a.Prestador, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()).Take(3)
        .Select(g => (g.Key, g.Count())).ToList();

    /// <summary>«E784 Otra hiperlipidemia» (o solo el código si el catálogo no lo tiene).</summary>
    public string ConDescripcion(string codigo) =>
        Descripciones.TryGetValue(codigo, out var d) && !string.IsNullOrWhiteSpace(d) ? $"{codigo} {Capital(d)}" : codigo;

    /// <summary>Solo el nombre del diagnóstico («Lumbago con ciática»), o null si el catálogo no lo tiene.</summary>
    public string? NombreDx(string codigo) =>
        Descripciones.TryGetValue(codigo, out var d) && !string.IsNullOrWhiteSpace(d) ? Capital(d) : null;

    private static string Capital(string s) { s = s.Trim().ToLowerInvariant(); return s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..]; }
}

/// <summary>
/// Lo que un auditor mira del paciente antes de decidir un sobre, también cuando el sobre es nuevo y aún no se liquidó:
/// sus atenciones de los últimos 12 meses en Armonix (reembolsos y red), las del MISMO diagnóstico que este sobre, lo que ya
/// se le negó y por qué, y dos avisos con reglas fijas: la misma factura de este sobre ya liquidada en otra atención, y el
/// mismo prestador por el mismo diagnóstico tres o más veces en 30 días. Lo ven igual el auditor (chip que abre un panel)
/// y el modelo (como hechos). Solo lectura. Pedido del 13-oct-2026: con un sobre nuevo la pantalla no mostraba nada del paciente.
/// Medido sobre NA-2990758 (somatropina en Farmarapid): 75 atenciones, 23 con el mismo diagnóstico, 4 compras en septiembre.
/// </summary>
public sealed class HistorialPacienteService
{
    public const int Meses = 12;
    private readonly IConfiguration _config;
    private readonly ILogger<HistorialPacienteService> _log;

    private readonly IMemoryCache? _cache;

    public HistorialPacienteService(IConfiguration config, ILogger<HistorialPacienteService> log, IMemoryCache? cache = null)
    {
        _config = config; _log = log; _cache = cache;
    }

    // Anulados (2) fuera; los agrupados de Genia (201) también: repiten las líneas de los reclamos por diagnóstico y duplican montos.
    // El sobre del caso va aparte: si ya se liquidó, está en las liquidaciones de su reclamo. La PK de Lr02 y Lr04 empieza por la persona.
    // Solo reclamos CON líneas: un reclamo «Emitido» (30) sin detalle ni valor no se liquidó (NA-2669177, persona 458894) y salía vacío.
    private const string Consulta = @"
SELECT r.NumeroReclamo, r.NumeroAlcance, NULLIF(LTRIM(RTRIM(r.NumeroSobre)), ''), r.FechaIncurrencia, r.EstadoReclamo,
       ISNULL(r.MontoPresentado, 0), ISNULL(r.MontoNoCubierto, 0), ISNULL(r.MontoPagado, 0),
       r.CodigoDiagnostico, r.CodigoDiagnostico2, r.CodigoDiagnostico3,
       d.CodigoDiagnostico, p.NombreEspanol, d.NombrePrestador, d.NroFacturaPrestador, ISNULL(d.ValorNoCubierto, 0), d.Observaciones,
       e.NombreEstadoContrato
FROM Salud.dbo.Lr02Reclamos r WITH (NOLOCK)
LEFT JOIN Salud.dbo.Cl13EstadoContrato e WITH (NOLOCK) ON e.CodigoEstadoContrato = r.EstadoReclamo
JOIN Salud.dbo.Lr04DetalleReclamo d WITH (NOLOCK)
       ON d.PersonaNumero = r.PersonaNumero AND d.NumeroReclamo = r.NumeroReclamo AND d.NumeroAlcance = r.NumeroAlcance
LEFT JOIN Salud.dbo.Lr05Procedimientos p WITH (NOLOCK) ON p.NumeroProcedimiento = d.NumeroProcedimiento
WHERE r.PersonaNumero = @persona AND r.FechaIncurrencia >= @desde AND r.EstadoReclamo NOT IN (2, 201)
  AND (@sobre = '' OR ISNULL(r.NumeroSobre, '') <> @sobre)
ORDER BY r.FechaIncurrencia DESC, r.NumeroReclamo, r.NumeroAlcance, d.NumeroLineaDetalle;

SELECT f.NumeroReclamo, f.NumeroAlcance, f.Codigo1, f.Codigo2, f.Codigo3, f.NumeroAutorizacion
FROM Salud.dbo.Lr02Reclamos r WITH (NOLOCK)
JOIN Salud.dbo.Lr22FacturasReclamos f WITH (NOLOCK)
  ON f.NumeroReclamo = r.NumeroReclamo AND f.NumeroAlcance = r.NumeroAlcance AND f.FechaAnulacion IS NULL
WHERE r.PersonaNumero = @persona AND r.FechaIncurrencia >= @desde AND r.EstadoReclamo NOT IN (2, 201);";

    /// <summary>El historial del paciente. Null si no hay cadena de conexión. Se lee una vez cada media hora para la pantalla,
    /// el dictamen y el chat; la clave lleva TODO lo que cambia el resultado (persona, sobre, diagnósticos y facturas del sobre).
    /// <paramref name="forzar"/> (el ↻ del auditor) vuelve a consultar.</summary>
    public async Task<HistorialPaciente?> DelPacienteAsync(int personaNumero, string? numeroSobre, IReadOnlyCollection<string> cie10DelSobre,
                                                           IReadOnlyCollection<FacturaDelSobre> facturasDelSobre, CancellationToken ct, bool forzar = false)
    {
        if (_cache == null) return await LeerDelPacienteAsync(personaNumero, numeroSobre, cie10DelSobre, facturasDelSobre, ct);
        var clave = "hist:v1:" + ClaveHistorial(personaNumero, numeroSobre, cie10DelSobre, facturasDelSobre);
        if (!forzar && _cache.TryGetValue(clave, out HistorialPaciente? guardado) && guardado != null) return guardado;
        var leido = await LeerDelPacienteAsync(personaNumero, numeroSobre, cie10DelSobre, facturasDelSobre, ct);
        if (leido != null) _cache.Set(clave, leido, LiquidacionesReclamoService.Vigencia);
        return leido;
    }

    /// <summary>La clave de lo leído: persona, sobre, diagnósticos y facturas del sobre (ordenados: el orden no cambia el resultado).</summary>
    public static string ClaveHistorial(int personaNumero, string? numeroSobre, IEnumerable<string> cie10, IEnumerable<FacturaDelSobre> facturas) =>
        $"{personaNumero}|{(numeroSobre ?? "").Trim().ToUpperInvariant()}|" +
        string.Join(",", cie10.Select(c => c.Trim().ToUpperInvariant()).Distinct().OrderBy(c => c, StringComparer.Ordinal)) + "|" +
        string.Join(",", facturas.Select(f => $"{f.Ruc?.Trim()}:{f.Numero?.Trim()}").Distinct().OrderBy(f => f, StringComparer.Ordinal));

    private async Task<HistorialPaciente?> LeerDelPacienteAsync(int personaNumero, string? numeroSobre, IReadOnlyCollection<string> cie10DelSobre,
                                                                IReadOnlyCollection<FacturaDelSobre> facturasDelSobre, CancellationToken ct)
    {
        var cs = _config.GetConnectionString("SaludReclamos");
        if (string.IsNullOrWhiteSpace(cs)) return null;
        var hoy = DateTime.Today;
        var filas = new List<FilaHistorial>();
        var facturas = new List<FacturaArmonix>();
        var descripciones = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using (var cmd = cn.CreateCommand())
        {
            cmd.CommandTimeout = 30;
            cmd.CommandText = Consulta;
            cmd.Parameters.Add(new SqlParameter("@persona", System.Data.SqlDbType.Int) { Value = personaNumero });
            cmd.Parameters.Add(new SqlParameter("@desde", System.Data.SqlDbType.DateTime) { Value = hoy.AddMonths(-Meses) });
            cmd.Parameters.Add(new SqlParameter("@sobre", System.Data.SqlDbType.VarChar, 30) { Value = (numeroSobre ?? "").Trim() });
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            static string? Txt(SqlDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture)?.Trim();
            static decimal Dec(SqlDataReader r, int i) => r.IsDBNull(i) ? 0 : Convert.ToDecimal(r.GetValue(i));
            while (await rd.ReadAsync(ct))
                filas.Add(new FilaHistorial(Convert.ToInt64(rd.GetValue(0)), Convert.ToInt32(rd.GetValue(1)), Txt(rd, 2),
                    Convert.ToDateTime(rd.GetValue(3)), rd.IsDBNull(4) ? 0 : Convert.ToInt32(rd.GetValue(4)),
                    Dec(rd, 5), Dec(rd, 6), Dec(rd, 7), Txt(rd, 8), Txt(rd, 9), Txt(rd, 10),
                    Txt(rd, 11), Txt(rd, 12), Txt(rd, 13), Txt(rd, 14), Dec(rd, 15), Txt(rd, 16), Txt(rd, 17)));
            await rd.NextResultAsync(ct);
            while (await rd.ReadAsync(ct))
                facturas.Add(new FacturaArmonix(Convert.ToInt64(rd.GetValue(0)), Convert.ToInt32(rd.GetValue(1)),
                    LiquidacionesReclamoService.NumeroFactura(Txt(rd, 2), Txt(rd, 3), Txt(rd, 4)), Txt(rd, 5)));
        }
        // La descripción de cada CIE-10 (los de este sobre y los del historial), del catálogo de Armonix.
        var codigos = filas.SelectMany(f => new[] { f.Dx1, f.Dx2, f.Dx3, f.DxLinea }).Select(Cie10).Concat(cie10DelSobre)
                           .Where(c => c != null).Select(c => c!).Distinct(StringComparer.OrdinalIgnoreCase).Take(200).ToList();
        if (codigos.Count > 0)
        {
            await using var cmd = cn.CreateCommand();
            cmd.CommandTimeout = 30;
            var nombres = codigos.Select((c, i) => "@c" + i).ToList();
            cmd.CommandText = $"SELECT LTRIM(RTRIM(CodigoDiagnostico)), NombreEspanol FROM Salud.dbo.Lr13Diagnosticos WITH (NOLOCK) WHERE CodigoDiagnostico IN ({string.Join(",", nombres)})";
            for (var i = 0; i < codigos.Count; i++) cmd.Parameters.Add(new SqlParameter(nombres[i], System.Data.SqlDbType.VarChar, 10) { Value = codigos[i] });
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
                if (!rd.IsDBNull(0) && !rd.IsDBNull(1)) descripciones[rd.GetString(0).Trim()] = Convert.ToString(rd.GetValue(1))!.Trim();
        }
        return Armar(filas, facturas, cie10DelSobre, facturasDelSobre, descripciones, hoy);
    }

    /// <summary>Arma el historial y sus avisos. Función pura (las pruebas la llaman sin base).</summary>
    public static HistorialPaciente Armar(IEnumerable<FilaHistorial> filas, IEnumerable<FacturaArmonix> facturas, IEnumerable<string> cie10DelSobre,
                                          IEnumerable<FacturaDelSobre> facturasDelSobre, IReadOnlyDictionary<string, string> descripciones, DateTime hoy)
    {
        var delSobre = cie10DelSobre.Select(Cie10).Where(c => c != null).Select(c => c!).Distinct().OrderBy(c => c).ToList();
        var categorias = delSobre.Select(c => c[..3]).ToHashSet();
        // Las facturas de este sobre por número normalizado (y su RUC si se leyó).
        var nuestras = facturasDelSobre.Select(f => (Clave: ClaveFactura(f.Numero), Ruc: Ruc(f.Ruc))).Where(f => f.Clave != null).ToList();
        var rucLr22 = facturas.Where(f => f.Clave is { Length: 49 } c && c.All(char.IsDigit))
                              .GroupBy(f => (f.Reclamo, f.Alcance, ClaveFactura(f.Factura)))
                              .ToDictionary(g => g.Key, g => g.First().Clave!.Substring(10, 13));

        var atenciones = new List<AtencionPrevia>();
        foreach (var g in filas.GroupBy(f => (f.Reclamo, f.Alcance)))
        {
            var p = g.First();
            var dx = new[] { p.Dx1, p.Dx2, p.Dx3 }.Concat(g.Select(f => f.DxLinea)).Select(Cie10).Where(c => c != null).Select(c => c!).Distinct().ToList();
            var prestador = g.Select(f => f.Prestador?.Trim()).Where(s => !string.IsNullOrEmpty(s)).GroupBy(s => s!, StringComparer.OrdinalIgnoreCase)
                             .OrderByDescending(x => x.Count()).Select(x => x.Key).FirstOrDefault() ?? "";
            var nums = g.Select(f => f.Factura?.Trim()).Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).Distinct().ToList();
            var ruc = nums.Select(n => rucLr22.GetValueOrDefault((g.Key.Reclamo, g.Key.Alcance, ClaveFactura(n)))).FirstOrDefault(r => r != null)
                      ?? rucLr22.Where(kv => kv.Key.Reclamo == g.Key.Reclamo && kv.Key.Alcance == g.Key.Alcance).Select(kv => kv.Value).FirstOrDefault();
            // ¿Alguna de sus facturas es una de este sobre? Mismo número, y mismo RUC cuando los dos se conocen.
            var deEste = nums.FirstOrDefault(n => nuestras.Any(x => x.Clave == ClaveFactura(n) && (x.Ruc == null || ruc == null || x.Ruc == ruc)));
            atenciones.Add(new AtencionPrevia
            {
                Reclamo = g.Key.Reclamo, Alcance = g.Key.Alcance, Sobre = p.Sobre, Fecha = p.Fecha.Date,
                Estado = Estado(p.Estado, p.EstadoNombre),
                Presentado = p.Presentado, NoCubierto = p.NoCubierto, Pagado = p.Pagado,
                Diagnosticos = dx, MismoDx = dx.Where(c => categorias.Contains(c[..3])).ToList(),
                Prestador = prestador, Ruc = ruc, Facturas = nums, FacturaDeEsteSobre = deEste,
                Concepto = string.Join(" · ", g.Select(f => Corto(f.Concepto, 38)).Where(s => s.Length > 0).Distinct()),
            });
        }
        atenciones = atenciones.OrderByDescending(a => a.Fecha).ThenByDescending(a => a.Reclamo).ThenByDescending(a => a.Alcance).ToList();

        var negado = filas.Where(f => f.NoCubiertoLinea > 0 && !string.IsNullOrWhiteSpace(f.Motivo))
            .GroupBy(f => Regex.Replace(f.Motivo!.Trim(), @"\s+", " "))
            .Select(g => new NegacionPrevia(Corto(g.Key, 220), Corto(g.First().Concepto, 38), g.Count(), g.Sum(f => f.NoCubiertoLinea),
                                            g.Max(f => f.Fecha).Date, g.OrderByDescending(f => f.Fecha).First().Sobre))
            .OrderByDescending(n => n.Ultima).ThenByDescending(n => n.Valor).ToList();

        var h = new HistorialPaciente
        {
            Meses = Meses, Hoy = hoy.Date, Atenciones = atenciones, Cie10DelSobre = delSobre, Negado = negado.Take(8).ToList(),
            LineasNegadas = negado.Sum(n => n.Veces), MotivosNegados = negado.Count,
            Descripciones = new Dictionary<string, string>(descripciones, StringComparer.OrdinalIgnoreCase),
        };
        h.Senales.AddRange(Senales(h, nuestras.Select(x => x.Ruc).Where(r => r != null).Select(r => r!).ToHashSet()));
        return h;
    }

    /// <summary>Los avisos con reglas fijas. La misma factura en otra atención pesa más que la frecuencia.</summary>
    private static IEnumerable<SenalHistorial> Senales(HistorialPaciente h, HashSet<string> rucsDelSobre)
    {
        foreach (var a in h.Atenciones.Where(a => a.FacturaDeEsteSobre != null))
            yield return new SenalHistorial("bad", "Factura ya liquidada",
                $"La factura {a.FacturaDeEsteSobre} de este sobre ya se liquidó {(a.Sobre != null ? "en el sobre " + a.Sobre : "como atención en red")} " +
                $"el {Fecha(a.Fecha, h.Hoy)} (pagado US$ {Dinero(a.Pagado)}): revisar si este sobre completa lo que no se cubrió (reconsideración) o la vuelve a cobrar.");

        // Mismo prestador por el mismo diagnóstico, 3 o más veces en 30 días (contando este sobre si su factura es del mismo RUC).
        // Se avisa la ventana más cargada; a igual cantidad, la más reciente.
        (List<AtencionPrevia> Ventana, int N, bool Este)? mejor = null;
        foreach (var g in h.MismoDx.Where(a => a.FacturaDeEsteSobre == null && a.Prestador.Length > 0)
                               .GroupBy(a => a.Ruc ?? a.Prestador.ToUpperInvariant()))
        {
            var lista = g.OrderBy(a => a.Fecha).ToList();
            var este = g.Key.Length == 13 && rucsDelSobre.Contains(g.Key);
            for (var i = 0; i < lista.Count; i++)
            {
                var ventana = lista.Skip(i).TakeWhile(a => (a.Fecha - lista[i].Fecha).TotalDays <= 30).ToList();
                var n = ventana.Count + (este ? 1 : 0);
                if (n >= 3 && (mejor == null || n > mejor.Value.N || (n == mejor.Value.N && ventana[^1].Fecha > mejor.Value.Ventana[^1].Fecha)))
                    mejor = (ventana, n, este);
            }
        }
        if (mejor is not { } m) yield break;
        var v = m.Ventana;
        var distintas = v.SelectMany(a => a.Facturas).Distinct().Count() >= v.Count;
        yield return new SenalHistorial("warn", $"{m.N} veces en 30 días",
            $"{v[0].Prestador}, por el mismo diagnóstico ({string.Join(", ", v.SelectMany(a => a.MismoDx).Distinct())}): " +
            $"{v.Count} en 30 días ({string.Join(", ", v.Select(a => Fecha(a.Fecha, h.Hoy)))}) por US$ {Dinero(v.Sum(a => a.Presentado))}" +
            $"{(m.Este ? ", y este sobre" : "")}.{(distintas ? " Las facturas son distintas: no es doble pago." : "")} Revisar si la receta justifica esa frecuencia.");
    }

    /// <summary>Lo mismo, para el modelo: hechos de la base. Null si el paciente no tiene atenciones ni avisos.</summary>
    public static string? TextoParaModelo(HistorialPaciente? h)
    {
        if (h == null || h.Atenciones.Count == 0) return null;
        var sb = new StringBuilder();
        sb.AppendLine($"## Historial del paciente en Armonix (últimos {h.Meses} meses, sin este sobre; hechos de la base, no hipótesis)");
        sb.AppendLine($"- {h.Atenciones.Count} atenciones ({h.Reembolsos} por reembolso, {h.EnRed} en la red): presentado US$ {Dinero(h.Presentado)}, no cubierto US$ {Dinero(h.NoCubierto)}, pagado US$ {Dinero(h.Pagado)}. Prestadores más usados: {string.Join(", ", h.Prestadores.Select(p => $"{p.Nombre} ({p.Veces})"))}.");
        sb.AppendLine(h.Cie10DelSobre.Count == 0
            ? "- No se leyó un CIE-10 en los documentos de este sobre: no se buscó el mismo diagnóstico."
            : $"- CIE-10 leídos en los documentos de este sobre: {string.Join(", ", h.Cie10DelSobre.Select(h.ConDescripcion))}.");
        foreach (var s in h.Senales) sb.AppendLine($"- {(s.Tono == "bad" ? "ALERTA" : "AVISO")}: {s.Texto}");
        if (h.Cie10DelSobre.Count > 0)
        {
            var mismo = h.MismoDx;
            sb.AppendLine($"### Con el mismo diagnóstico que este sobre ({mismo.Count})");
            foreach (var a in mismo.Take(15)) sb.AppendLine("- " + Linea(a, h));
            if (mismo.Count > 15) sb.AppendLine($"- … y {mismo.Count - 15} más.");
        }
        if (h.Negado.Count > 0)
        {
            sb.AppendLine("### Lo que ya se le negó (y el motivo que se le dio)");
            foreach (var n in h.Negado)
                sb.AppendLine($"- {n.Ultima:dd/MM/yyyy} · {n.Concepto} · US$ {Dinero(n.Valor)} no cubierto{(n.Veces > 1 ? $" ({n.Veces} veces)" : "")}: {n.Motivo}");
            if (h.MotivosNegados > h.Negado.Count) sb.AppendLine($"- … y {h.MotivosNegados - h.Negado.Count} motivos más, anteriores.");
        }
        sb.AppendLine("Atenciones repetidas del mismo diagnóstico NO son un duplicado: duplicado es la MISMA factura. Usa esto para valorar la frecuencia y las cantidades frente a la receta, y para no contradecir sin motivo lo que ya se le negó.");
        return sb.ToString().TrimEnd();
    }

    private static string Linea(AtencionPrevia a, HistorialPaciente h) =>
        $"{a.Fecha:dd/MM/yyyy} · {(a.Sobre != null ? "sobre " + a.Sobre : "en la red")} · reclamo {a.Reclamo}-{a.Alcance} · {a.Prestador} · {a.Concepto}" +
        $"{(a.Facturas.Count > 0 ? " · factura " + string.Join(", ", a.Facturas) : "")} · dx {string.Join(", ", a.Diagnosticos)} · " +
        $"presentado US$ {Dinero(a.Presentado)}, pagado US$ {Dinero(a.Pagado)} ({a.Estado})";

    // ── Antecedentes para la carta al cliente ────────────────────────────────────────────────
    // La carta de una preexistencia no declarada se apoya en lo que el paciente ya reclamó con ese diagnóstico ANTES de entrar al
    // contrato actual, a menudo en un contrato anterior sin continuidad (regla 23 de Auditoría Médica). Eso no está en los 12 meses
    // del historial: NA-2868457 tenía 13 reclamos con E28 en el contrato anterior, de sep-2022 a jun-2024, y la carta validada los
    // cita. Aquí: todas las fichas del documento del paciente, todos sus contratos, sin límite de meses, solo por el diagnóstico.

    /// <summary>Máximo de reclamos que se le pasan al modelo como antecedente (los más recientes).</summary>
    public const int MaxAntecedentes = 40;

    private const string ConsultaAntecedentes = @"
SELECT TOP (@max) r.PersonaNumero, RTRIM(r.CodigoProducto), r.ContratoNumero, r.NumeroReclamo, r.NumeroAlcance,
       NULLIF(LTRIM(RTRIM(r.NumeroSobre)), ''), r.FechaIncurrencia,
       RTRIM(r.CodigoDiagnostico), RTRIM(r.CodigoDiagnostico2), RTRIM(r.CodigoDiagnostico3), d.NombrePrestador, p.NombreEspanol
FROM Salud.dbo.Lr02Reclamos r WITH (NOLOCK)
OUTER APPLY (SELECT TOP 1 x.NombrePrestador, x.NumeroProcedimiento FROM Salud.dbo.Lr04DetalleReclamo x WITH (NOLOCK)
             WHERE x.PersonaNumero = r.PersonaNumero AND x.NumeroReclamo = r.NumeroReclamo AND x.NumeroAlcance = r.NumeroAlcance
             ORDER BY x.NumeroLineaDetalle) d
LEFT JOIN Salud.dbo.Lr05Procedimientos p WITH (NOLOCK) ON p.NumeroProcedimiento = d.NumeroProcedimiento
WHERE r.PersonaNumero IN ({personas}) AND r.FechaIncurrencia < @antes AND r.EstadoReclamo NOT IN (2, 201)
  AND (LEFT(r.CodigoDiagnostico, 3) IN ({cats}) OR LEFT(r.CodigoDiagnostico2, 3) IN ({cats}) OR LEFT(r.CodigoDiagnostico3, 3) IN ({cats}))
ORDER BY r.FechaIncurrencia DESC, r.NumeroReclamo DESC, r.NumeroAlcance DESC;";

    /// <summary>
    /// Los reclamos de esas fichas con un diagnóstico de la misma categoría (tres caracteres) que los del sobre, anteriores a
    /// <paramref name="antesDe"/> (la inclusión del paciente en el contrato del caso). Null si no hay conexión. Solo lee.
    /// </summary>
    public async Task<List<ReclamoAntecedente>?> AntecedentesAsync(IReadOnlyCollection<int> personas, IReadOnlyCollection<string> cie10,
                                                                    DateTime antesDe, CancellationToken ct)
    {
        var cs = _config.GetConnectionString("SaludReclamos");
        if (string.IsNullOrWhiteSpace(cs)) return null;
        var cats = cie10.Select(Cie10).Where(c => c != null).Select(c => c![..3]).Distinct().Take(10).ToList();
        var pers = personas.Distinct().Take(10).ToList();
        if (cats.Count == 0 || pers.Count == 0) return new();
        var res = new List<ReclamoAntecedente>();
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 30;
        cmd.CommandText = ConsultaAntecedentes
            .Replace("{personas}", string.Join(",", pers.Select((_, i) => "@p" + i)))
            .Replace("{cats}", string.Join(",", cats.Select((_, i) => "@c" + i)));
        cmd.Parameters.Add(new SqlParameter("@max", System.Data.SqlDbType.Int) { Value = MaxAntecedentes });
        cmd.Parameters.Add(new SqlParameter("@antes", System.Data.SqlDbType.DateTime) { Value = antesDe.Date });
        for (var i = 0; i < pers.Count; i++) cmd.Parameters.Add(new SqlParameter("@p" + i, System.Data.SqlDbType.Int) { Value = pers[i] });
        for (var i = 0; i < cats.Count; i++) cmd.Parameters.Add(new SqlParameter("@c" + i, System.Data.SqlDbType.VarChar, 3) { Value = cats[i] });
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        static string? Txt(SqlDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture)?.Trim();
        while (await rd.ReadAsync(ct))
            res.Add(new ReclamoAntecedente(Convert.ToInt32(rd.GetValue(0)), Txt(rd, 1) ?? "", rd.IsDBNull(2) ? 0 : Convert.ToInt32(rd.GetValue(2)),
                Convert.ToInt64(rd.GetValue(3)), Convert.ToInt32(rd.GetValue(4)), Txt(rd, 5), Convert.ToDateTime(rd.GetValue(6)).Date,
                new[] { Txt(rd, 7), Txt(rd, 8), Txt(rd, 9) }.Select(Cie10).Where(c => c != null).Select(c => c!).Distinct().ToList(),
                Txt(rd, 10), Txt(rd, 11)));
        return res;
    }

    /// <summary>
    /// Los antecedentes para el modelo, por contrato: cada reclamo con su fecha, prestador, concepto y diagnósticos. Null si no
    /// hay. Sin montos ni estados: la carta no dice si se pagaron («se gestionaron solicitudes de reembolso a su nombre»).
    /// </summary>
    public static string? TextoAntecedentes(IReadOnlyList<ReclamoAntecedente>? lista, IReadOnlyCollection<string> cie10, DateTime antesDe,
                                            int? contratoDelCaso)
    {
        if (lista == null || lista.Count == 0) return null;
        static string F(DateTime d) => d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        var cats = cie10.Select(Cie10).Where(c => c != null).Select(c => c![..3]).Distinct().OrderBy(c => c).ToList();
        sb.AppendLine($"Reclamos del paciente en Armonix con diagnósticos de la categoría {string.Join(", ", cats)}, anteriores al {F(antesDe)} " +
                      "(su inclusión en el contrato del caso), de todas sus fichas y contratos. Son registros de solicitudes gestionadas a su nombre: " +
                      "fecha de la atención, prestador, concepto y diagnóstico. Sirven de evidencia con fecha (reglas 22 a 24).");
        foreach (var g in lista.GroupBy(a => (a.Producto, a.Contrato)).OrderByDescending(g => g.Max(a => a.Fecha)))
        {
            var orden = g.OrderBy(a => a.Fecha).ToList();
            sb.AppendLine($"### Contrato {g.Key.Producto} N.° {g.Key.Contrato}{(g.Key.Contrato == contratoDelCaso ? " (el contrato del caso)" : "")}: " +
                          $"{orden.Count} reclamo(s) entre el {F(orden[0].Fecha)} y el {F(orden[^1].Fecha)}");
            foreach (var a in orden)
                sb.AppendLine($"- {F(a.Fecha)} · {(a.Sobre != null ? "reembolso " + a.Sobre : "atención en la red")} · {Corto(a.Prestador, 60)} · " +
                              $"{Corto(a.Concepto, 70)} · dx {string.Join(", ", a.Dx)}");
        }
        if (lista.Count >= MaxAntecedentes) sb.AppendLine($"- (se muestran los {MaxAntecedentes} más recientes; hay más)");
        return sb.ToString().TrimEnd();
    }

    // ── Utilidades (públicas para las pruebas y la vista) ────────────────────────────────────

    private static readonly Regex RxAncla = new(@"(?i)(?:cie[\s-]*10|\bcie\b|\bdx\b|diagn[oó]sticos?)", RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly Regex RxCodigo = new(@"(?<![A-Za-z0-9])[A-TV-Z]\d{2}(?:\.\d{1,2}|\d{1,2})?(?![A-Za-z0-9])", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>Los CIE-10 que se leen en los documentos: códigos en los 160 caracteres que siguen a «diagnóstico», «CIE» o «Dx».</summary>
    public static List<string> Cie10DeTextos(IEnumerable<string?> textos)
    {
        var res = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var t in textos.Where(t => !string.IsNullOrWhiteSpace(t)))
            foreach (Match m in RxAncla.Matches(t!))
            {
                var fin = Math.Min(t!.Length, m.Index + m.Length + 160);
                foreach (Match c in RxCodigo.Matches(t[(m.Index + m.Length)..fin]))
                    if (Cie10(c.Value) is { } cod) res.Add(cod);
            }
        return res.ToList();
    }

    private static readonly Regex RxDeclarado = new(@"(?<![A-Za-z0-9])([A-TV-Z]\d{2}(?:\.?\d{1,2})?)\s+-\s+[A-ZÁÉÍÓÚÑ]", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>Los CIE-10 tal como los declara el afiliado en el sobre del App: «E784 - OTRA HIPERLIPIDEMIA, M891 - …».</summary>
    public static List<string> Cie10Declarados(string? texto) =>
        RxDeclarado.Matches(texto ?? "").Select(m => Cie10(m.Groups[1].Value)).Where(c => c != null).Select(c => c!).Distinct().ToList();

    /// <summary>«E78.4» → «E784»; null si no es un CIE-10.</summary>
    public static string? Cie10(string? c)
    {
        var s = (c ?? "").Replace(".", "").Trim().ToUpperInvariant();
        return s.Length is >= 3 and <= 5 && s[0] is >= 'A' and <= 'Z' && s[1..].All(char.IsDigit) ? s : null;
    }

    /// <summary>«006-100-000066363», «6-100-66363» y «006100000066363» → «6-100-66363». Null si no parece un número de factura.</summary>
    public static string? ClaveFactura(string? numero)
    {
        var g = Regex.Matches(numero ?? "", @"\d+").Select(m => m.Value).ToList();
        if (g.Count == 1 && g[0].Length == 15) g = new() { g[0][..3], g[0][3..6], g[0][6..] };
        if (g.Count != 3 || g[2].Length > 9 || g[0].Length > 3 || g[1].Length > 3) return null;
        return $"{long.Parse(g[0])}-{long.Parse(g[1])}-{long.Parse(g[2])}";
    }

    /// <summary>
    /// El estado del reclamo con el nombre del catálogo de Armonix (Cl13EstadoContrato). Los del pago se dicen con lo que
    /// significan en el reembolso (api-pago, ConstantesPI): 6 «Asume Pagado» = liquidado con la orden de pago creada y sin
    /// enviar al banco; 22 «En Proceso» = el lote de Pago Inteligente ya lo mandó al banco y espera su respuesta; 10 = pagado.
    /// </summary>
    public static string Estado(int codigo, string? nombreCatalogo) => codigo switch
    {
        10 => "pagado",
        6  => "por pagar",
        22 => "en pago (enviado al banco)",
        32 => "a ventanilla",
        _  => string.IsNullOrWhiteSpace(nombreCatalogo) ? $"estado {codigo}" : nombreCatalogo.Trim().ToLowerInvariant(),
    };

    private static string? Ruc(string? r) { var s = (r ?? "").Trim(); return s.Length == 13 && s.All(char.IsDigit) ? s : null; }

    private static string Corto(string? s, int max)
    {
        s = Regex.Replace(s ?? "", @"\s+", " ").Trim();
        if (s.Length <= max) return s;
        var corte = s.LastIndexOf(' ', max);
        return (corte > max / 2 ? s[..corte] : s[..max]).TrimEnd(',', '.', ';', ' ') + "…";
    }

    private static readonly string[] MesesCortos = { "ene", "feb", "mar", "abr", "may", "jun", "jul", "ago", "sep", "oct", "nov", "dic" };

    /// <summary>«16-sep»; con el año si no es el de hoy («18-dic-25»).</summary>
    public static string Fecha(DateTime d, DateTime hoy) =>
        $"{d.Day:00}-{MesesCortos[d.Month - 1]}{(d.Year != hoy.Year ? "-" + (d.Year % 100).ToString("00") : "")}";

    public static string Dinero(decimal v) => v.ToString("N2", CultureInfo.GetCultureInfo("es-EC"));
}
