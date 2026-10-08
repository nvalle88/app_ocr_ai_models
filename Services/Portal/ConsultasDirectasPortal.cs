using Microsoft.Data.SqlClient;

namespace app_ocr_ai_models.Services.Portal;

/// <summary>
/// Consultas de SOLO LECTURA que el portal hace por código, sin pasar por tools.
///
/// Son copias de las consultas de las tools resolver_convenio_por_ruc e
/// historial_reembolsos_cliente_bd, pero corridas desde aquí y por conexiones que sí
/// existen en web-nexus-aud. Así el portal no depende de cómo esté configurada una tool que
/// comparten Auditoría y el análisis de sobres (la de convenio apunta a una conexión que no
/// existe y falla siempre), y un cambio en ellas no le cambia el resultado al afiliado.
/// </summary>
public sealed class ConsultasDirectasPortal
{
    private readonly IConfiguration _config;
    private readonly ILogger<ConsultasDirectasPortal> _log;

    public ConsultasDirectasPortal(IConfiguration config, ILogger<ConsultasDirectasPortal> log)
    {
        _config = config; _log = log;
    }

    public sealed record ConvenioDelEmisor(int NumeroConvenio, string? Prestador, string? NombreComercial,
                                           int? EstadoConvenio, string? FechaFin)
    {
        /// <summary>Solo EstadoConvenio = 1 es convenio (41 = «No Convenio»).</summary>
        public bool Vigente => EstadoConvenio == 1;
    }

    /// <summary>El convenio del prestador que emite la factura, por su RUC (Salud.dbo.Co03Convenio).</summary>
    public async Task<IReadOnlyList<ConvenioDelEmisor>> ConvenioPorRucAsync(string? ruc, CancellationToken ct)
    {
        var limpio = new string((ruc ?? string.Empty).Where(char.IsDigit).ToArray());
        if (limpio.Length < 10) return Array.Empty<ConvenioDelEmisor>();
        var cs = _config.GetConnectionString("SaludReclamos");
        if (string.IsNullOrWhiteSpace(cs)) return Array.Empty<ConvenioDelEmisor>();

        const string sql = @"
SELECT TOP (10) c.NumeroConvenio, c.NombrePrestador, c.NombreComercial, c.EstadoConvenio,
       CONVERT(varchar(10), c.FechaFinConvenio, 23) AS FechaFin
FROM Salud.dbo.Co03Convenio c WITH (NOLOCK)
WHERE REPLACE(RTRIM(LTRIM(c.Rucins)), ' ', '') = @ruc
ORDER BY CASE WHEN c.EstadoConvenio = 1 THEN 0 ELSE 1 END, c.NumeroConvenio";
        var lista = new List<ConvenioDelEmisor>();
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 20 };
        cmd.Parameters.Add(new SqlParameter("@ruc", System.Data.SqlDbType.VarChar, 20) { Value = limpio });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            lista.Add(new ConvenioDelEmisor(
                Convert.ToInt32(r["NumeroConvenio"]),
                r["NombrePrestador"] as string, r["NombreComercial"] as string,
                r["EstadoConvenio"] == DBNull.Value ? null : Convert.ToInt32(r["EstadoConvenio"]),
                r["FechaFin"] as string));
        return lista;
    }

    public sealed record SobreDeLaFactura(string NumeroSobre, string? NumeroContrato, string? Estado, string? Fecha, decimal? ValorPresentado);

    /// <summary>
    /// Los sobres del App que traen ESTA factura, por su clave de acceso. La lectura de
    /// facturas del App (ClasificacionFacturaIA) guarda la clave de cada factura del sobre,
    /// así que esto no es un parecido: es la misma factura. Tiene índice por clave (0,14 s).
    /// </summary>
    public async Task<IReadOnlyList<SobreDeLaFactura>> SobresDeLaFacturaAsync(string? clave, CancellationToken ct)
    {
        var c = new string((clave ?? string.Empty).Where(char.IsDigit).ToArray());
        if (c.Length != 49) return Array.Empty<SobreDeLaFactura>();
        var cs = _config.GetConnectionString("SaludConsultas");
        if (string.IsNullOrWhiteSpace(cs)) return Array.Empty<SobreDeLaFactura>();

        const string sql = @"
SELECT DISTINCT TOP (5) f.NumeroSobre, CONVERT(varchar(20), s.NumeroContrato) AS NumeroContrato, es.NombreEstado,
       CONVERT(varchar(10), s.FechaRecepcion, 23) AS Fecha, s.ValorPresentado
FROM bdd_Salud_Consultas.dbo.ClasificacionFacturaIA f WITH (NOLOCK)
LEFT JOIN bdd_Salud_Consultas.dbo.Sobre s WITH (NOLOCK) ON s.NumeroSobre = f.NumeroSobre
LEFT JOIN bdd_Salud_Consultas.dbo.EstadosSobre es WITH (NOLOCK) ON es.IdEstadoSobre = s.IdEstadoSobre
WHERE f.ClaveAcceso = @clave";
        var lista = new List<SobreDeLaFactura>();
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 20 };
        cmd.Parameters.Add(new SqlParameter("@clave", System.Data.SqlDbType.VarChar, 100) { Value = c });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            lista.Add(new SobreDeLaFactura(r["NumeroSobre"] as string ?? "", r["NumeroContrato"] as string, r["NombreEstado"] as string,
                                           r["Fecha"] as string, r["ValorPresentado"] == DBNull.Value ? null : Convert.ToDecimal(r["ValorPresentado"])));
        return lista;
    }

    /// <summary>Una línea de la liquidación real, como la lee el chat (detalle_liquidacion_bd).</summary>
    public sealed record LineaLiquidada(
        string? NumeroSobre, long Reclamo, string? Factura, string? Prestador, string? Concepto,
        decimal Presentado, decimal Cubierto, decimal NoCubierto, decimal Deducible, decimal Copago, decimal Pagado,
        string? MotivoNoCubierto,
        decimal TotalPresentado, decimal TotalCubierto, decimal TotalNoCubierto, decimal TotalDeducible, decimal TotalCopago,
        decimal? PorcentajeCopago, decimal Bonificado, decimal CopagoDeServicio, decimal TotalARecibir,
        string? FechaLiquidacion, string? FechaPago, string Estado);

    /// <summary>
    /// La liquidación REAL de un sobre o de un reclamo, con la misma consulta que usa el chat
    /// del cliente. Solo del contrato del afiliado y de las personas que él ve: nunca se
    /// enseña la liquidación de otra persona.
    /// </summary>
    public async Task<IReadOnlyList<LineaLiquidada>> LiquidacionAsync(string? numeroSobre, long? numeroReclamo,
        string? numeroContrato, IEnumerable<int> personas, CancellationToken ct)
    {
        var lasPersonas = string.Join(",", personas.Distinct());
        if (lasPersonas.Length == 0 || string.IsNullOrWhiteSpace(numeroContrato)
            || (string.IsNullOrWhiteSpace(numeroSobre) && numeroReclamo == null))
            return Array.Empty<LineaLiquidada>();
        var cs = _config.GetConnectionString("SaludReclamos");
        if (string.IsNullOrWhiteSpace(cs)) return Array.Empty<LineaLiquidada>();

        const string sql = @"
SELECT TOP 80 r.NumeroSobre, Reclamo = r.NumeroReclamo, Factura = d.NroFacturaPrestador, Prestador = d.NombrePrestador,
       Concepto = ISNULL(NULLIF(LTRIM(RTRIM(d.DescripcionGastoIncurrido)), ''), p.NombreEspanol),
       Presentado = CONVERT(decimal(12,2), d.ValorPresentado), Cubierto = CONVERT(decimal(12,2), d.ValorCubierto),
       NoCubierto = CONVERT(decimal(12,2), d.ValorNoCubierto), Deducible = CONVERT(decimal(12,2), d.ValorDeducible),
       Copago = CONVERT(decimal(12,2), d.ValorCopago), Pagado = CONVERT(decimal(12,2), d.ValorPagado),
       MotivoNoCubierto = CASE WHEN d.ValorNoCubierto > 0 THEN ISNULL(NULLIF(CASE WHEN LOWER(LTRIM(RTRIM(ISNULL(d.Observaciones, '')))) IN ('copago', 'deducible') THEN '' ELSE LTRIM(RTRIM(ISNULL(d.Observaciones, ''))) END, ''), 'no quedó registrado el motivo') END,
       TotalPresentado = CONVERT(decimal(12,2), r.MontoPresentado), TotalCubierto = CONVERT(decimal(12,2), r.MontoCubierto),
       TotalNoCubierto = CONVERT(decimal(12,2), r.MontoNoCubierto), TotalDeducible = CONVERT(decimal(12,2), r.MontoDeducible),
       TotalCopago = CONVERT(decimal(12,2), r.MontoCopago),
       PorcentajeCopago = CASE WHEN r.MontoCubierto - r.MontoDeducible > 0 THEN CONVERT(decimal(5,1), 100.0 * r.MontoCopago / (r.MontoCubierto - r.MontoDeducible)) END,
       Bonificado = CONVERT(decimal(12,2), r.MontoBonificado), CopagoDeServicio = CONVERT(decimal(12,2), r.MontoGastoAdministrativo),
       TotalARecibir = CONVERT(decimal(12,2), r.MontoPagado),
       FechaLiquidacion = CONVERT(varchar(10), r.FechaLiquidacionReclamo, 23), FechaPago = CONVERT(varchar(10), r.FechaPagoReclamo, 23),
       Estado = CASE r.EstadoReclamo WHEN 10 THEN 'liquidado y pagado' WHEN 27 THEN 'pagado' WHEN 61 THEN 'aprobado, en cola de pago' ELSE 'en proceso' END
FROM Salud.dbo.Lr02Reclamos r WITH (NOLOCK)
JOIN Salud.dbo.Lr04DetalleReclamo d WITH (NOLOCK)
  ON d.PersonaNumero = r.PersonaNumero AND d.Region = r.Region AND d.CodigoProducto = r.CodigoProducto
 AND d.ContratoNumero = r.ContratoNumero AND d.NumeroReclamo = r.NumeroReclamo AND d.NumeroAlcance = r.NumeroAlcance
LEFT JOIN Salud.dbo.Lr05Procedimientos p WITH (NOLOCK) ON p.NumeroProcedimiento = d.NumeroProcedimiento
WHERE r.ContratoNumero = TRY_CAST(@contrato AS int)
  AND r.FechaAnulacion IS NULL
  AND ((@sobre IS NOT NULL AND r.NumeroSobre = @sobre) OR (@reclamo IS NOT NULL AND r.NumeroReclamo = @reclamo))
  AND r.PersonaNumero IN (SELECT TRY_CAST(LTRIM(RTRIM(value)) AS int) FROM STRING_SPLIT(@personas, ','))
ORDER BY r.NumeroReclamo, d.NroFacturaPrestador, d.NumeroLineaDetalle";
        var lista = new List<LineaLiquidada>();
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 30 };
        cmd.Parameters.Add(new SqlParameter("@contrato", System.Data.SqlDbType.VarChar, 20) { Value = numeroContrato.Trim() });
        cmd.Parameters.Add(new SqlParameter("@sobre", System.Data.SqlDbType.VarChar, 50) { Value = (object?)numeroSobre?.Trim() ?? DBNull.Value });
        cmd.Parameters.Add(new SqlParameter("@reclamo", System.Data.SqlDbType.BigInt) { Value = (object?)numeroReclamo ?? DBNull.Value });
        cmd.Parameters.Add(new SqlParameter("@personas", System.Data.SqlDbType.VarChar, 400) { Value = lasPersonas });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        decimal D(string c) => r[c] == DBNull.Value ? 0m : Convert.ToDecimal(r[c]);
        while (await r.ReadAsync(ct))
            lista.Add(new LineaLiquidada(
                r["NumeroSobre"] as string, Convert.ToInt64(r["Reclamo"]), (r["Factura"] as string)?.Trim(), (r["Prestador"] as string)?.Trim(),
                (r["Concepto"] as string)?.Trim(),
                D("Presentado"), D("Cubierto"), D("NoCubierto"), D("Deducible"), D("Copago"), D("Pagado"), r["MotivoNoCubierto"] as string,
                D("TotalPresentado"), D("TotalCubierto"), D("TotalNoCubierto"), D("TotalDeducible"), D("TotalCopago"),
                r["PorcentajeCopago"] == DBNull.Value ? null : Convert.ToDecimal(r["PorcentajeCopago"]),
                D("Bonificado"), D("CopagoDeServicio"), D("TotalARecibir"),
                r["FechaLiquidacion"] as string, r["FechaPago"] as string, r["Estado"] as string ?? "en proceso"));
        return lista;
    }

    public sealed record SobreParecido(string NumeroSobre, string? Fecha, string? Estado, decimal? ValorPresentado);

    /// <summary>
    /// Sobres del mismo contrato, del último año, por el MISMO valor (±0,05). El sobre no guarda
    /// el número de factura, así que esto solo sirve de aviso («parece que ya la presentó»), nunca
    /// para bloquear: un reclamo con la misma factura lo dice <see cref="BuscadorFacturaRepetida"/>.
    /// </summary>
    public async Task<IReadOnlyList<SobreParecido>> SobresConElMismoValorAsync(string? numeroContrato, decimal valor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(numeroContrato) || valor <= 0) return Array.Empty<SobreParecido>();
        var cs = _config.GetConnectionString("SaludConsultas");
        if (string.IsNullOrWhiteSpace(cs)) return Array.Empty<SobreParecido>();

        const string sql = @"
SELECT TOP (5) s.NumeroSobre, CONVERT(varchar(10), s.FechaRecepcion, 23) AS Fecha, es.NombreEstado, s.ValorPresentado
FROM dbo.Sobre s WITH (NOLOCK)
LEFT JOIN dbo.EstadosSobre es WITH (NOLOCK) ON es.IdEstadoSobre = s.IdEstadoSobre
WHERE s.NumeroContrato = @contrato
  AND s.FechaRecepcion >= DATEADD(day, -365, GETDATE())
  AND ABS(ISNULL(s.ValorPresentado, 0) - @valor) <= 0.05
ORDER BY s.FechaRecepcion DESC";
        var lista = new List<SobreParecido>();
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = new SqlCommand(sql, cn) { CommandTimeout = 20 };
        cmd.Parameters.Add(new SqlParameter("@contrato", System.Data.SqlDbType.VarChar, 30) { Value = numeroContrato.Trim() });
        cmd.Parameters.Add(new SqlParameter("@valor", System.Data.SqlDbType.Decimal) { Precision = 18, Scale = 2, Value = valor });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            lista.Add(new SobreParecido(r["NumeroSobre"] as string ?? "", r["Fecha"] as string, r["NombreEstado"] as string,
                                        r["ValorPresentado"] == DBNull.Value ? null : Convert.ToDecimal(r["ValorPresentado"])));
        return lista;
    }
}
