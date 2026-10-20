using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.Sobres;

/// <summary>Una factura liquidada en un alcance del reclamo (Lr22FacturasReclamos).</summary>
public sealed record FacturaLiquidada(string Numero, DateTime? Emitida, decimal Valor, string? Convenio, string? Prestador, string? Ruc, string? Clave)
{
    /// <summary>Qué hace única a la factura: su clave de acceso; si no la tiene, el RUC (o el convenio) y el número.</summary>
    public string Llave => Clave is { Length: 49 } ? Clave : $"{Ruc ?? Convenio}|{Numero}";
}

/// <summary>Un alcance del reclamo: su sobre, si es el sobre del caso, el pago y las facturas que se liquidaron en él.</summary>
public sealed class AlcanceLiquidado
{
    public int Alcance { get; init; }
    public string? Sobre { get; init; }
    public bool EsEste { get; init; }
    public DateTime? FechaPago { get; init; }
    public decimal? Pagado { get; init; }
    public List<FacturaLiquidada> Facturas { get; } = new();
}

/// <summary>
/// Una factura liquidada en más de un alcance del mismo reclamo. Puede ser una reconsideración (el alcance nuevo completa lo que el
/// anterior no cubrió: NA-2846069, 13-oct-2026) o un doble pago: se dice qué pagó cada alcance para que el auditor lo juzgue.
/// </summary>
public sealed record FacturaRepetida(FacturaLiquidada Factura, List<AlcanceLiquidado> Alcances);

/// <summary>Un reclamo de Armonix con todos sus alcances, y lo que dicen sus facturas.</summary>
public sealed class ReclamoLiquidado
{
    public long NumeroReclamo { get; init; }
    public List<AlcanceLiquidado> Alcances { get; } = new();
    public List<FacturaRepetida> Repetidas { get; } = new();
    public bool TieneOtrosAlcances => Alcances.Count(a => !a.EsEste) > 0;
}

/// <summary>Una fila de la consulta (para armar el reclamo sin la base: pruebas).</summary>
public sealed record FilaLiquidacion(long NumeroReclamo, int Alcance, string? Sobre, DateTime? FechaPago, decimal? Pagado,
                                     string? Codigo1, string? Codigo2, string? Codigo3, DateTime? Emitida, decimal? Valor,
                                     string? Convenio, string? Prestador, string? Autorizacion);

/// <summary>
/// Las liquidaciones del reclamo del sobre, con la FACTURA de cada alcance. En Armonix el mismo NumeroReclamo con distinto
/// NumeroAlcance es otro gasto del mismo tratamiento (se repite mes a mes, a veces por el mismo valor): no es un duplicado.
/// Duplicado es la MISMA factura liquidada dos veces. El 12-oct-2026 el dictamen de NA-2268147 marcó «doble cobro» tres veces
/// por «mismo reclamo y mismo valor» (alcances 0 y 1 del reclamo 2131502472, facturas 001-003-000002661 y 001-006-010001130):
/// las consultas de liquidación no traían la factura y el modelo no podía compararlas. Esto se arma con datos de la base y lo
/// ven igual el auditor (en la pantalla) y el modelo (como hecho). Solo lectura.
/// </summary>
public sealed class LiquidacionesReclamoService
{
    private readonly IConfiguration _config;
    private readonly ILogger<LiquidacionesReclamoService> _log;

    private readonly IMemoryCache? _cache;
    /// <summary>Lo leído de un sobre sirve media hora a la pantalla, al dictamen y al chat: no se vuelve a consultar Armonix.</summary>
    public static readonly TimeSpan Vigencia = TimeSpan.FromMinutes(30);

    public LiquidacionesReclamoService(IConfiguration config, ILogger<LiquidacionesReclamoService> log, IMemoryCache? cache = null)
    {
        _config = config; _log = log; _cache = cache;
    }

    private const string Consulta = @"
SELECT r.NumeroReclamo, r.NumeroAlcance, r.NumeroSobre, r.FechaPagoReclamo, r.MontoPagado,
       f.Codigo1, f.Codigo2, f.Codigo3, f.FechaEmision, f.ValorFactura, f.NumeroConvenio,
       COALESCE(NULLIF(LTRIM(RTRIM(c.NombreComercial)), ''), c.NombrePrestador), f.NumeroAutorizacion
FROM Salud.dbo.Lr02Reclamos r WITH (NOLOCK)
LEFT JOIN Salud.dbo.Lr22FacturasReclamos f WITH (NOLOCK)
       ON f.NumeroReclamo = r.NumeroReclamo AND f.NumeroAlcance = r.NumeroAlcance AND f.FechaAnulacion IS NULL
LEFT JOIN Salud.dbo.Co03Convenio c WITH (NOLOCK) ON c.NumeroConvenio = f.NumeroConvenio
WHERE r.NumeroReclamo IN (SELECT NumeroReclamo FROM Salud.dbo.Lr02Reclamos WITH (NOLOCK) WHERE NumeroSobre = @sobre)
ORDER BY r.NumeroReclamo, r.NumeroAlcance, f.NumeroLineaDetalle";

    /// <summary>Los reclamos en los que se liquidó el sobre, con todos sus alcances. Vacío si el sobre aún no se liquidó.
    /// Se lee una vez cada media hora; <paramref name="forzar"/> (el ↻ del auditor) vuelve a consultar.</summary>
    public async Task<List<ReclamoLiquidado>> DelSobreAsync(string? numeroSobre, CancellationToken ct, bool forzar = false)
    {
        if (_cache == null || string.IsNullOrWhiteSpace(numeroSobre)) return await LeerDelSobreAsync(numeroSobre, ct);
        var clave = "liq:v1:" + numeroSobre.Trim().ToUpperInvariant();
        if (!forzar && _cache.TryGetValue(clave, out List<ReclamoLiquidado>? guardado) && guardado != null) return guardado;
        var leido = await LeerDelSobreAsync(numeroSobre, ct);
        _cache.Set(clave, leido, Vigencia);
        return leido;
    }

    private async Task<List<ReclamoLiquidado>> LeerDelSobreAsync(string? numeroSobre, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(numeroSobre)) return new();
        var cs = _config.GetConnectionString("SaludReclamos");
        if (string.IsNullOrWhiteSpace(cs)) return new();
        var filas = new List<FilaLiquidacion>();
        await using (var cn = new SqlConnection(cs))
        {
            await cn.OpenAsync(ct);
            await using var cmd = cn.CreateCommand();
            cmd.CommandTimeout = 30;
            cmd.CommandText = Consulta;
            cmd.Parameters.Add(new SqlParameter("@sobre", System.Data.SqlDbType.VarChar, 30) { Value = numeroSobre.Trim() });
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            static string? Txt(SqlDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture)?.Trim();
            while (await rd.ReadAsync(ct))
                filas.Add(new FilaLiquidacion(
                    Convert.ToInt64(rd.GetValue(0)), Convert.ToInt32(rd.GetValue(1)), Txt(rd, 2),
                    rd.IsDBNull(3) ? null : Convert.ToDateTime(rd.GetValue(3)), rd.IsDBNull(4) ? null : Convert.ToDecimal(rd.GetValue(4)),
                    Txt(rd, 5), Txt(rd, 6), Txt(rd, 7), rd.IsDBNull(8) ? null : Convert.ToDateTime(rd.GetValue(8)),
                    rd.IsDBNull(9) ? null : Convert.ToDecimal(rd.GetValue(9)), Txt(rd, 10), Txt(rd, 11), Txt(rd, 12)));
        }
        return Armar(filas, numeroSobre.Trim());
    }

    /// <summary>Arma los reclamos con sus alcances y busca la misma factura en dos alcances. Función pura.</summary>
    public static List<ReclamoLiquidado> Armar(IEnumerable<FilaLiquidacion> filas, string numeroSobre)
    {
        var reclamos = new List<ReclamoLiquidado>();
        foreach (var porReclamo in filas.GroupBy(f => f.NumeroReclamo))
        {
            var rec = new ReclamoLiquidado { NumeroReclamo = porReclamo.Key };
            foreach (var porAlcance in porReclamo.GroupBy(f => f.Alcance).OrderBy(g => g.Key))
            {
                var p = porAlcance.First();
                var a = new AlcanceLiquidado
                {
                    Alcance = porAlcance.Key, Sobre = p.Sobre, FechaPago = p.FechaPago, Pagado = p.Pagado,
                    EsEste = string.Equals(p.Sobre?.Trim(), numeroSobre, StringComparison.OrdinalIgnoreCase),
                };
                foreach (var f in porAlcance.Where(f => f.Codigo3 != null))
                {
                    var clave = (f.Autorizacion ?? "").Trim();
                    a.Facturas.Add(new FacturaLiquidada(NumeroFactura(f.Codigo1, f.Codigo2, f.Codigo3), f.Emitida, f.Valor ?? 0, f.Convenio,
                        f.Prestador, clave.Length == 49 && clave.All(char.IsDigit) ? clave.Substring(10, 13) : null, clave.Length > 0 ? clave : null));
                }
                rec.Alcances.Add(a);
            }
            foreach (var g in rec.Alcances.SelectMany(a => a.Facturas.Select(f => (a, f))).GroupBy(x => x.f.Llave))
            {
                var alcances = g.Select(x => x.a).Distinct().ToList();
                if (alcances.Count > 1) rec.Repetidas.Add(new FacturaRepetida(g.First().f, alcances));
            }
            reclamos.Add(rec);
        }
        return reclamos;
    }

    /// <summary>001-003-000002661 a partir de los tres códigos de Lr22.</summary>
    public static string NumeroFactura(string? establecimiento, string? punto, string? secuencial) =>
        $"{(establecimiento ?? "").Trim().PadLeft(3, '0')}-{(punto ?? "").Trim().PadLeft(3, '0')}-{(secuencial ?? "").Trim().PadLeft(9, '0')}";

    /// <summary>
    /// Lo mismo, para el modelo: un hecho de la base, no una pista. Null si el sobre no se liquidó o no tiene otros alcances
    /// ni facturas que comparar.
    /// </summary>
    public static string? TextoParaModelo(IReadOnlyList<ReclamoLiquidado> reclamos)
    {
        if (reclamos.Count == 0) return null;
        var sb = new StringBuilder();
        sb.AppendLine("## Liquidaciones del mismo reclamo en Armonix (de la base; hechos, no hipótesis)");
        sb.AppendLine("Un mismo NumeroReclamo con distinto alcance es OTRO gasto del mismo tratamiento (se repite mes a mes, a veces por el mismo valor), NO un duplicado. Si la MISMA factura aparece en dos alcances se marca abajo: puede ser una reconsideración que completa lo no cubierto o un doble pago; compara lo que pagó cada alcance contra el valor de la factura.");
        foreach (var r in reclamos)
        {
            sb.AppendLine($"- Reclamo {r.NumeroReclamo}:");
            foreach (var a in r.Alcances)
            {
                var facturas = a.Facturas.Count == 0 ? "sin factura registrada" : string.Join("; ", a.Facturas.Select(f =>
                    $"factura {f.Numero}{(f.Emitida is DateTime e ? $" emitida {e:dd/MM/yyyy}" : "")} por USD {f.Valor.ToString("N2", CultureInfo.InvariantCulture)}{(f.Prestador != null ? $" de {f.Prestador}" : "")}{(f.Ruc != null ? $" (RUC {f.Ruc})" : "")}"));
                sb.AppendLine($"  - alcance {a.Alcance} · sobre {a.Sobre ?? "?"}{(a.EsEste ? " (ESTE sobre)" : "")}{(a.FechaPago is DateTime p ? $" · pagado {p:dd/MM/yyyy}{(a.Pagado is decimal m ? $" por USD {m.ToString("N2", CultureInfo.InvariantCulture)}" : "")}" : " · sin pago")}: {facturas}");
            }
            if (r.Repetidas.Count > 0)
                foreach (var rep in r.Repetidas)
                    sb.AppendLine($"  - ATENCIÓN: la factura {rep.Factura.Numero} (USD {rep.Factura.Valor.ToString("N2", CultureInfo.InvariantCulture)}) está liquidada en los alcances {string.Join(" y ", rep.Alcances.Select(a => $"{a.Alcance} (sobre {a.Sobre})"))}: revisar si el alcance posterior completa lo no cubierto del anterior (reconsideración) o la vuelve a pagar.");
            else if (r.TieneOtrosAlcances)
                sb.AppendLine("  - Las facturas de los alcances son distintas: no es un doble pago.");
        }
        return sb.ToString().TrimEnd();
    }
}
