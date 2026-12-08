using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.Atencion;

// =============================================================================
// ATENCIÓN AL CLIENTE — lo que completa la ficha del cliente, además de la tarjeta de Auditoría:
//
//   · Cliente especial ..... Saludsa.Excepciones.ClientesEspeciales + ExcepcionesClientesEspeciales (salud34), activos
//                            (Estado = 1): VIP, con excepciones o coberturas especiales, «cliente complicado». Es lo que
//                            Armonix muestra al autorizar (api-armonix ClientesEspecialesService). Además, Armonix trata
//                            como VIP todo contrato Experience (XPR).
//   · Observaciones ........ Cl04Contratos.Observaciones / ObservacionTraspaso / MotivoFactorEspecial: lo que anota Armonix
//                            en el contrato (que se le quitaron carencias, un traspaso, un factor especial).
//   · Exclusiones .......... Cl32ExclusionesDiagnosticos de la persona en ese contrato (las preexistencias ya las da la
//                            ficha de Armonix).
//   · Topes y terapias ..... Pr05Beneficios del plan con tope de VECES en atención AMBULATORIA (TipoCobertura Ambulatorio o
//                            Ambos; CantidadPorPrestacion < 999, porque 999 y 9999 son «sin tope»; la hospitalaria de las
//                            terapias no tiene tope). Lo usado es lo que el motor de liquidación CUBRIÓ: la suma de
//                            CantidadBonificada (la misma que cuenta api-liquidaciones, CalculosLiquidaciones.ControlCantidad…)
//                            de reclamos ambulatorios no anulados, desde la última renovación del contrato. No se replica el motor
//                            (reglas generales, beneficios agrupados, excepciones): si lo cubierto pasa el tope, se dice así.
//                            Medido el 1-dic-2026: las terapias se liquidan sobre todo como AH03 «Terapia física»; hay líneas
//                            con fechas imposibles (año 9898), por eso solo cuentan las de fecha hasta hoy.
// Solo lee; 10 minutos en memoria.
// =============================================================================

/// <summary>Una marca de la lista de clientes especiales de Armonix (VIP, complicado, excepciones de cobertura) con su porqué: la
/// observación (de la excepción y, si es otra, la del cliente), quién la registró, desde cuándo y el sobre o ticket que la originó.</summary>
public sealed record ClienteEspecial(string Codigo, string Motivo, string? Observaciones)
{
    public string? ObservacionCliente { get; init; }
    public string? RegistradoPor { get; init; }
    public DateTime? Desde { get; init; }
    public string? Referencia { get; init; }
    public string? Empresa { get; init; }
}

public sealed record TopeBeneficio(string Codigo, string Nombre, int Tope, int PeriodoDias, decimal Usadas)
{
    /// <summary>Sesiones presentadas en el periodo, por cómo quedó su reclamo (4-dic-2026): pagadas (10, 43, 6), en trámite
    /// (3, 22, 30, 103, 32, 27, 98), anuladas (2, no cuentan), caducadas (37) y el resto. Los agrupadores (201) no se cuentan.</summary>
    public decimal Pagadas { get; init; }
    public decimal Pendientes { get; init; }
    public decimal Anuladas { get; init; }
    public decimal Caducadas { get; init; }
    public decimal Otras { get; init; }
    public bool TieneDesglose => Pagadas + Pendientes + Anuladas + Caducadas + Otras > 0;
    public decimal Quedan => Math.Max(0, Tope - Usadas);
    public bool EsTerapia => Nombre.Contains("TERAP", StringComparison.OrdinalIgnoreCase) || Nombre.Contains("ACUPUN", StringComparison.OrdinalIgnoreCase)
                             || Nombre.Contains("QUIROP", StringComparison.OrdinalIgnoreCase) || Nombre.Contains("HOMEOP", StringComparison.OrdinalIgnoreCase);
    /// <summary>ok: le queda más de la mitad · warn: menos de la mitad · bad: llegó al tope.</summary>
    public string Tono => Quedan <= 0 ? "bad" : Usadas * 2 >= Tope ? "warn" : "ok";
    /// <summary>Se le cubrieron más de las del tope (una excepción autorizada o una regla del motor).</summary>
    public bool PasoElTope => Usadas > Tope;
}

/// <summary>Una exclusión de Cl32 con su detalle: días de carencia propios del diagnóstico, si es congénito y el porcentaje de discapacidad.</summary>
public sealed record ExclusionDiagnostico(string Codigo, string? Nombre, string? Observaciones, DateTime? Desde,
                                          int? DiasCarencia = null, bool EsCongenito = false, long? PorcentajeDiscapacidad = null);

/// <summary>
/// La discapacidad del beneficiario en el contrato (Cl05Beneficiarios). El porcentaje solo existe cuando lo registraron en el
/// formulario: el Registro Civil no lo entrega (medido el 2-dic-2026: los 171 activos con porcentaje vienen del formulario).
/// </summary>
public sealed record Discapacidad(bool Tiene, long? Porcentaje, bool PorRegistroCivil, bool PorFormulario)
{
    public string Fuente => PorRegistroCivil && PorFormulario ? "Registro Civil y formulario" : PorRegistroCivil ? "Registro Civil" : PorFormulario ? "formulario de inclusión" : "contrato";
}

public sealed class FichaPlan
{
    public List<ClienteEspecial> Especial { get; init; } = new();
    public List<string> Observaciones { get; init; } = new();
    public List<TopeBeneficio> Topes { get; init; } = new();
    public List<ExclusionDiagnostico> Exclusiones { get; init; } = new();
    public DateTime? Desde { get; init; }
    /// <summary>null si el beneficiario no tiene discapacidad registrada en el contrato.</summary>
    public Discapacidad? Discapacidad { get; init; }
    /// <summary>Lo descontado como deducible en sus reclamos no anulados del año de contrato, por tipo de atención (AMBULATORIO / HOSPITALARIO).</summary>
    public Dictionary<string, decimal> DeducibleUsado { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Si el contrato está al día o bloqueado (la consulta del chat); null si no se pudo ver.</summary>
    public Fila? Pagos { get; set; }
    public bool EsVip => Especial.Any(e => e.Codigo is "VIP" or "XPR");
}

public sealed class FichaPlanService
{
    private readonly IConfiguration _config;
    private readonly IMemoryCache _cache;
    private readonly ILogger<FichaPlanService> _log;

    public FichaPlanService(IConfiguration config, IMemoryCache cache, ILogger<FichaPlanService> log)
    {
        _config = config; _cache = cache; _log = log;
    }

    /// <summary>La última renovación: el aniversario de la fecha de inicio del contrato que ya pasó (o el inicio, si es de este año).</summary>
    public static DateTime? Renovacion(DateTime? inicio, DateTime hoy)
    {
        if (inicio is not DateTime i) return null;
        var d = new DateTime(hoy.Year, i.Month, Math.Min(i.Day, DateTime.DaysInMonth(hoy.Year, i.Month)));
        if (d > hoy.Date) d = d.AddYears(-1);
        return d < i.Date ? i.Date : d;
    }

    public async Task<FichaPlan?> DeAsync(IReadOnlyCollection<int> fichas, IReadOnlyCollection<string> documentos, string region, string producto, int numero,
                                          string? plan, int? version, DateTime? inicioContrato, CancellationToken ct, bool forzar = false)
    {
        var clave = $"atn:plan:{string.Join(",", fichas.OrderBy(f => f))}:{region}|{producto}|{numero}";
        if (!forzar && _cache.TryGetValue(clave, out FichaPlan? ya) && ya != null) return ya;
        var desde = Renovacion(inicioContrato, DateTime.Today);
        try
        {
            var especial = EspecialAsync(documentos, ct);
            var salud = SaludAsync(fichas, region, producto, numero, plan, version, desde, ct);
            await Task.WhenAll(especial, salud);
            var (obs, topes, excl, ded, disc) = salud.Result;
            var lista = especial.Result;
            if (string.Equals(producto, "XPR", StringComparison.OrdinalIgnoreCase))
                lista.Insert(0, new ClienteEspecial("XPR", "Cliente Experience", "Armonix trata como VIP a todo contrato Experience."));
            var r = new FichaPlan { Especial = lista, Observaciones = obs, Topes = topes, Exclusiones = excl, Desde = desde, DeducibleUsado = ded, Discapacidad = disc };
            _cache.Set(clave, r, TimeSpan.FromMinutes(10));
            return r;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "[Atención] No se pudo armar la ficha del plan del contrato {Producto} {Numero}.", producto, numero);
            return null;
        }
    }

    private async Task<List<ClienteEspecial>> EspecialAsync(IReadOnlyCollection<string> documentos, CancellationToken ct)
    {
        var l = new List<ClienteEspecial>();
        var cs = _config.GetConnectionString("SaludConsultas");
        var docs = documentos.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d.Trim()).Distinct().Take(6).ToList();
        if (string.IsNullOrWhiteSpace(cs) || docs.Count == 0) return l;
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 20;
        var nombres = docs.Select((d, i) => { cmd.Parameters.Add(new SqlParameter($"@d{i}", SqlDbType.NVarChar, 30) { Value = d }); return $"@d{i}"; });
        cmd.CommandText = $@"SELECT ece.CodigoMotivo, ece.DescripcionMotivo, COALESCE(NULLIF(LTRIM(RTRIM(ece.Observaciones)), ''), NULLIF(LTRIM(RTRIM(ce.Observaciones)), '')),
                                    NULLIF(LTRIM(RTRIM(ce.Observaciones)), ''), COALESCE(ece.UsuarioModificacion, ece.UsuarioCreacion), ece.FechaCreacion,
                                    COALESCE(NULLIF(LTRIM(RTRIM(ece.NumeroSobre)), ''), NULLIF(LTRIM(RTRIM(ece.NumeroTicket)), '')),
                                    COALESCE(NULLIF(LTRIM(RTRIM(ece.EmpresaReferencia)), ''), NULLIF(LTRIM(RTRIM(ce.EmpresaReferencia)), ''))
                             FROM Saludsa.Excepciones.ClientesEspeciales ce WITH (NOLOCK)
                             JOIN Saludsa.Excepciones.ExcepcionesClientesEspeciales ece WITH (NOLOCK) ON ece.IdClienteEspecial = ce.Id
                             WHERE ce.NumeroDocumento IN ({string.Join(", ", nombres)}) AND ce.Estado = 1 AND ece.Estado = 1 AND ece.CodigoMotivo <> 'INAC';";
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            string? T(int i) => rd.IsDBNull(i) ? null : Convert.ToString(rd.GetValue(i))?.Trim() is { Length: > 0 } s ? s : null;
            l.Add(new ClienteEspecial(rd.GetString(0).Trim(), rd.IsDBNull(1) ? rd.GetString(0) : rd.GetString(1).Trim(), T(2))
            {
                ObservacionCliente = T(3), RegistradoPor = T(4), Desde = rd.IsDBNull(5) ? null : rd.GetDateTime(5), Referencia = T(6), Empresa = T(7),
            });
        }
        return l.GroupBy(e => e.Codigo).Select(g => g.First()).ToList();
    }

    private async Task<(List<string>, List<TopeBeneficio>, List<ExclusionDiagnostico>, Dictionary<string, decimal>, Discapacidad?)> SaludAsync(
        IReadOnlyCollection<int> fichas, string region, string producto, int numero, string? plan, int? version, DateTime? desde, CancellationToken ct)
    {
        var cs = _config.GetConnectionString("SaludReclamos");
        var obs = new List<string>();
        var topes = new List<TopeBeneficio>();
        var excl = new List<ExclusionDiagnostico>();
        var ded = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        Discapacidad? disc = null;
        if (string.IsNullOrWhiteSpace(cs)) return (obs, topes, excl, ded, disc);
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 40;
        var personas = fichas.Distinct().Take(8).Select((f, i) => { cmd.Parameters.Add(new SqlParameter($"@f{i}", SqlDbType.Int) { Value = f }); return $"@f{i}"; }).ToList();
        cmd.Parameters.Add(new SqlParameter("@r", SqlDbType.VarChar, 20) { Value = region });
        cmd.Parameters.Add(new SqlParameter("@p", SqlDbType.VarChar, 10) { Value = producto });
        cmd.Parameters.Add(new SqlParameter("@n", SqlDbType.Int) { Value = numero });
        cmd.Parameters.Add(new SqlParameter("@plan", SqlDbType.VarChar, 20) { Value = (object?)plan ?? DBNull.Value });
        cmd.Parameters.Add(new SqlParameter("@v", SqlDbType.Int) { Value = (object?)version ?? DBNull.Value });
        cmd.Parameters.Add(new SqlParameter("@desde", SqlDbType.Date) { Value = (object?)desde ?? DateTime.Today.AddYears(-1) });
        var @in = string.Join(", ", personas);
        cmd.CommandText = $@"
SET NOCOUNT ON;
SELECT c.Observaciones, c.ObservacionTraspaso, c.MotivoFactorEspecial FROM Salud.dbo.Cl04Contratos c WITH (NOLOCK)
WHERE c.Region = @r AND c.CodigoProducto = @p AND c.ContratoNumero = @n;

DECLARE @t TABLE (CodigoBeneficio varchar(10) PRIMARY KEY, Nombre nvarchar(200), Tope int, Periodo int);
INSERT INTO @t
SELECT b.CodigoBeneficio, MAX(cb.NombreBeneficio), MIN(b.CantidadPorPrestacion), MAX(b.PeriodoCantidad)
FROM Salud.dbo.Pr05Beneficios b WITH (NOLOCK)
LEFT JOIN Salud.dbo.Pr07CatalogoBeneficios cb WITH (NOLOCK) ON cb.CodigoBeneficio = b.CodigoBeneficio
WHERE b.CodigoProducto = @p AND b.CodigoPlan = @plan AND b.VersionPlan = @v
  /* La región del contrato si el plan está definido ahí; si no, la que sí tiene (Optimus 70 de Costa: solo en Sierra). */
  AND b.Region = (SELECT TOP 1 x.Region FROM Salud.dbo.Pr05Beneficios x WITH (NOLOCK) WHERE x.CodigoProducto = @p AND x.CodigoPlan = @plan
                  AND x.VersionPlan = @v ORDER BY CASE WHEN x.Region = @r THEN 0 ELSE 1 END, x.Region)
  AND (b.FechaFinCobertura IS NULL OR b.FechaFinCobertura >= GETDATE()) AND b.CantidadPorPrestacion > 0 AND b.CantidadPorPrestacion < 999
  AND b.TipoCobertura IN ('Ambulatorio', 'Ambos')
GROUP BY b.CodigoBeneficio;
/* Lo usado: lo bonificado en reclamos no anulados (2) ni agrupadores (201). Y las sesiones presentadas por cómo quedó el reclamo. */
SELECT t.CodigoBeneficio, t.Nombre, t.Tope, t.Periodo,
       Usadas = ISNULL(u.Usadas, 0), Pagadas = ISNULL(u.Pagadas, 0), Pendientes = ISNULL(u.Pendientes, 0),
       Anuladas = ISNULL(u.Anuladas, 0), Caducadas = ISNULL(u.Caducadas, 0), Otras = ISNULL(u.Otras, 0)
FROM @t t
OUTER APPLY (SELECT Usadas = SUM(CASE WHEN rc.EstadoReclamo NOT IN (2, 201) THEN d.CantidadBonificada END),
                    Pagadas = SUM(CASE WHEN rc.EstadoReclamo IN (10, 43, 6) THEN d.CantidadPresentada END),
                    Pendientes = SUM(CASE WHEN rc.EstadoReclamo IN (3, 22, 30, 103, 32, 27, 98) THEN d.CantidadPresentada END),
                    Anuladas = SUM(CASE WHEN rc.EstadoReclamo = 2 THEN d.CantidadPresentada END),
                    Caducadas = SUM(CASE WHEN rc.EstadoReclamo = 37 THEN d.CantidadPresentada END),
                    Otras = SUM(CASE WHEN rc.EstadoReclamo NOT IN (10, 43, 6, 3, 22, 30, 103, 32, 27, 98, 2, 37, 201) THEN d.CantidadPresentada END)
             FROM Salud.dbo.Lr04DetalleReclamo d WITH (NOLOCK)
             JOIN Salud.dbo.Lr02Reclamos rc WITH (NOLOCK) ON rc.PersonaNumero = d.PersonaNumero AND rc.Region = d.Region AND rc.CodigoProducto = d.CodigoProducto
                  AND rc.ContratoNumero = d.ContratoNumero AND rc.NumeroReclamo = d.NumeroReclamo AND rc.NumeroAlcance = d.NumeroAlcance
             WHERE d.PersonaNumero IN ({@in}) AND d.CodigoBeneficio = t.CodigoBeneficio
               AND rc.TipoCobertura IN ('AMBULATORIO', 'AMBOS')
               AND d.FechaIncurrenciaDetalle >= @desde AND d.FechaIncurrenciaDetalle <= GETDATE()) u
ORDER BY t.Nombre;

SELECT x.CodigoDiagnostico, dx.NombreDiagnostico, x.Observaciones, x.FechaInicio, x.DiasCarenciaDiagnostico, x.EsCongenito, x.PorcentajeDiscapacidad
FROM Salud.dbo.Cl32ExclusionesDiagnosticos x WITH (NOLOCK)
OUTER APPLY (SELECT TOP 1 NombreDiagnostico = LTRIM(RTRIM(c.NombreEspanol)) FROM Salud.dbo.Lr13Diagnosticos c WITH (NOLOCK) WHERE c.CodigoDiagnostico = x.CodigoDiagnostico) dx
WHERE x.Region = @r AND x.CodigoProducto = @p AND x.ContratoNumero = @n AND x.PersonaNumero IN ({@in}) AND x.FechaAnulacion IS NULL;

/* El deducible usado en el año de contrato: lo que sus reclamos no anulados descontaron como deducible, por tipo de atención. */
SELECT rc.TipoCobertura, SUM(d.ValorDeducible)
FROM Salud.dbo.Lr04DetalleReclamo d WITH (NOLOCK)
JOIN Salud.dbo.Lr02Reclamos rc WITH (NOLOCK) ON rc.PersonaNumero = d.PersonaNumero AND rc.Region = d.Region AND rc.CodigoProducto = d.CodigoProducto
     AND rc.ContratoNumero = d.ContratoNumero AND rc.NumeroReclamo = d.NumeroReclamo AND rc.NumeroAlcance = d.NumeroAlcance
WHERE d.PersonaNumero IN ({@in}) AND rc.EstadoReclamo <> 2 AND d.ValorDeducible > 0
  AND d.FechaIncurrenciaDetalle >= @desde AND d.FechaIncurrenciaDetalle <= GETDATE()
GROUP BY rc.TipoCobertura;

/* La discapacidad registrada en el contrato: la fila vigente de la persona. FechaExclusion es el fin de su vigencia (viene
   llena también en los vigentes), así que manda la más lejana. */
SELECT TOP 1 b.TieneDiscapacidad, b.PorcentajeDiscapacidad, b.DiscapacidadRegistroCivil, b.DiscapacidadFormulario
FROM Salud.dbo.Cl05Beneficiarios b WITH (NOLOCK)
WHERE b.Region = @r AND b.CodigoProducto = @p AND b.ContratoNumero = @n AND b.PersonaNumero IN ({@in})
ORDER BY ISNULL(b.FechaExclusion, '99991231') DESC, b.FechaInclusion DESC;";
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
            for (var i = 0; i < 3; i++)
                if (!rd.IsDBNull(i) && Convert.ToString(rd.GetValue(i))?.Trim() is { Length: > 2 } s && !obs.Contains(s)) obs.Add(s);
        await rd.NextResultAsync(ct);
        while (await rd.ReadAsync(ct))
            topes.Add(new TopeBeneficio(rd.GetString(0).Trim(), rd.IsDBNull(1) ? rd.GetString(0) : rd.GetString(1).Trim(), Convert.ToInt32(rd.GetValue(2)),
                                        rd.IsDBNull(3) ? 365 : Convert.ToInt32(rd.GetValue(3)), Convert.ToDecimal(rd.GetValue(4)))
            {
                Pagadas = Convert.ToDecimal(rd.GetValue(5)), Pendientes = Convert.ToDecimal(rd.GetValue(6)), Anuladas = Convert.ToDecimal(rd.GetValue(7)),
                Caducadas = Convert.ToDecimal(rd.GetValue(8)), Otras = Convert.ToDecimal(rd.GetValue(9)),
            });
        await rd.NextResultAsync(ct);
        while (await rd.ReadAsync(ct))
            excl.Add(new ExclusionDiagnostico(rd.GetString(0).Trim(), rd.IsDBNull(1) ? null : rd.GetString(1), rd.IsDBNull(2) ? null : rd.GetString(2).Trim(),
                                              rd.IsDBNull(3) ? null : rd.GetDateTime(3), rd.IsDBNull(4) ? null : rd.GetInt32(4),
                                              !rd.IsDBNull(5) && rd.GetBoolean(5), rd.IsDBNull(6) || rd.GetInt64(6) <= 0 ? null : rd.GetInt64(6)));
        await rd.NextResultAsync(ct);
        while (await rd.ReadAsync(ct))
            if (!rd.IsDBNull(0)) ded[rd.GetString(0).Trim()] = rd.IsDBNull(1) ? 0 : Convert.ToDecimal(rd.GetValue(1));
        await rd.NextResultAsync(ct);
        if (await rd.ReadAsync(ct))
        {
            bool B(int i) => !rd.IsDBNull(i) && rd.GetBoolean(i);
            long? pct = rd.IsDBNull(1) || rd.GetInt64(1) <= 0 ? null : rd.GetInt64(1);
            // Tiene discapacidad si lo marcaron, o si hay porcentaje, o si la vio el Registro Civil o el formulario.
            if (B(0) || pct != null || B(2) || B(3)) disc = new Discapacidad(true, pct, B(2), B(3));
        }
        return (obs, topes, excl, ded, disc);
    }
}
