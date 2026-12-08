using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.Atencion;

// =============================================================================
// ATENCIÓN AL CLIENTE — las autorizaciones y las citas médicas de una persona, dichas como se le dicen a quien llama.
//
//   bdd_Salud_Consultas.dbo.Autorizacion ........ las solicitudes de cobertura (cirugía programada, emergencia,
//                                                 hospitalización y las que salen en línea en el prestador: IMED y portal).
//   Saludsa.ServiciosMedicos.ControlCita ........ las citas médicas agendadas por la App, la web o el call center.
// Las dos por la conexión «SaludConsultas» (salud34). Solo lee; cada lectura queda 10 minutos en memoria.
//
// El ESTADO de una autorización no es «Cubierto / No Cubierto»: una programada nace «No Cubierto» mientras está por
// gestionar, y una anulada conserva el «Cubierto» que tenía. La regla de aquí (el grupo: aprobada, negada, en trámite,
// anulada, va por reembolso, sin movimiento, por confirmar) es la misma del chat del cliente (Req046r,
// consultar_autorizaciones), que se validó contra producción el 30-sep-2026: sale de EstadoId y, en las atenciones en
// línea, de EstadoCobertura.
// =============================================================================

/// <summary>Una autorización, con su estado en palabras y lo que se le dice al cliente.</summary>
public sealed class AutorizacionDeLlamada
{
    public int Id { get; init; }
    public string Numero { get; init; } = "";
    public DateTime Fecha { get; init; }
    public string? TipoSolicitud { get; init; }
    public string? TipoCobertura { get; init; }
    public string? TipoAplicacion { get; init; }
    public bool EnLinea { get; init; }
    public int? EstadoId { get; init; }
    public string? EstadoEnSistema { get; init; }
    /// <summary>aprobada | negada | en_tramite | anulada | reembolso | sin_movimiento | por_confirmar.</summary>
    public string Grupo { get; init; } = "por_confirmar";
    public string? Prestador { get; init; }
    public string? Paciente { get; init; }
    public DateTime? Ingreso { get; init; }
    public DateTime? Alta { get; init; }
    public decimal? Cupo { get; init; }
    public DateTime? UltimoMovimiento { get; init; }
    public bool CoberturaParcial { get; init; }
    public string? MotivoNoCubierto { get; init; }
    public string? DetalleNoCubierto { get; init; }
    public string? ObservacionImportante { get; init; }
    public string? Observaciones { get; init; }
    public string? FaltaDelCliente { get; init; }
    public string? FaltaDelPrestador { get; init; }
    public string? MotivoReembolso { get; init; }
    public string? MotivoFueraDeRed { get; init; }
    public DateTime? FueraDeRedDesde { get; init; }
    public DateTime? FueraDeRedHasta { get; init; }
    public string? MotivoParcial { get; init; }

    /// <summary>Sigue abierta: en revisión, devuelta, aprobada sin ingreso o con el paciente ingresado. Son las que preguntan.</summary>
    public bool Abierta => Grupo is "en_tramite" or "aprobada" && EstadoId is 35 or 40 or 41 or 37 or 4 or 5;
    public int Persona { get; init; }
    public int Contrato { get; init; }
    public string Tipo => EnLinea ? "En línea en el prestador" : (TipoSolicitud ?? "Autorización");
    /// <summary>
    /// De dónde salió, que es lo primero que pregunta el asesor: «IMED» (la clínica la pide en línea por IMED), «Portal prestador»
    /// (en línea por el portal), «Hospitalaria» (la revisa un auditor: programada, emergente u hospitalización) u otra.
    /// </summary>
    public string Clase => TipoSolicitud switch
    {
        "Autorización IMED" => "IMED",
        "Portal Prestador" => "Portal prestador",
        null => "En línea",
        _ => "Hospitalaria",
    };
    /// <summary>imed | portal | hospitalaria | linea: para filtrar y para el color de la etiqueta.</summary>
    public string ClaseCorta => Clase switch { "IMED" => "imed", "Portal prestador" => "portal", "Hospitalaria" => "hospitalaria", _ => "linea" };
    /// <summary>Ya puede tener liquidación (el reclamo que nació de ella): aprobada, negada o va por reembolso.</summary>
    public bool PuedeTenerLiquidacion => Grupo is "aprobada" or "reembolso" or "negada" or "sin_movimiento";
    public string Estado => AutorizacionesCitasService.EstadoDe(this);
    /// <summary>ok | bad | warn | info | muted: el color del estado.</summary>
    public string Tono => AutorizacionesCitasService.TonoDe(this);
    public string ParaElCliente => AutorizacionesCitasService.ParaElClienteDe(this);
    public string? PorQue => AutorizacionesCitasService.PorQueDe(this);
    /// <summary>Lo que escribió el auditor (copago, diferencias de nivel, paquete). En una negativa sin motivo de catálogo ya va en PorQue.</summary>
    public string? Condiciones => Grupo == "negada" && MotivoNoCubierto == null && string.IsNullOrWhiteSpace(DetalleNoCubierto)
        ? null : AutorizacionesCitasService.Limpio(ObservacionImportante, 260);
    /// <summary>Hay carta que mostrar: solo de lo que ya tiene decisión (de una solicitud en revisión, devuelta o anulada no existe).</summary>
    public bool ConCarta => EnLinea ? Grupo == "aprobada"
        : Grupo is "aprobada" or "negada" or "reembolso" || (Grupo == "sin_movimiento" && EstadoId is 4 or 5 or 37);
}

public sealed class AutorizacionesCliente
{
    public List<AutorizacionDeLlamada> Lista { get; init; } = new();
    public int Total { get; init; }
    public int Meses { get; init; }
    public DateTime Leido { get; init; } = DateTime.Now;
    public int Abiertas => Lista.Count(a => a.Abierta);
}

/// <summary>Una cita médica.</summary>
public sealed class CitaDeLlamada
{
    public long Id { get; init; }
    public DateTime Fecha { get; init; }
    public string? Hora { get; init; }
    /// <summary>1 pendiente · 2 atendida · 3 cancelada (catálogo EstadoAtencion). Otro número no está en el catálogo.</summary>
    public int EstadoId { get; init; }
    public string? Medico { get; init; }
    public string? Especialidad { get; init; }
    public string? Centro { get; init; }
    public string? Direccion { get; init; }
    public string? Telefono { get; init; }
    public int? Contrato { get; init; }
    public string? Paciente { get; init; }

    /// <summary>La fecha con su hora, si la hora se entiende («08:30»).</summary>
    public DateTime Cuando => TimeSpan.TryParse(Hora, out var h) ? Fecha.Date + h : Fecha.Date;
    public bool Cancelada => EstadoId == 3;
    public bool Atendida => EstadoId == 2;
    /// <summary>Agendada y todavía no llega su día.</summary>
    public bool Proxima => EstadoId == 1 && Fecha.Date >= DateTime.Today;
    /// <summary>
    /// «Pendiente» con la fecha ya pasada: el estado no siempre se actualiza a «Atendida» (medido el 3-sep-2026), así que no se
    /// puede afirmar ni que fue ni que faltó.
    /// </summary>
    public bool PasadaSinConstancia => EstadoId == 1 && Fecha.Date < DateTime.Today;
    public string Estado => Cancelada ? "Cancelada" : Atendida ? "Atendida" : Proxima ? "Agendada"
        : PasadaSinConstancia ? "Sin constancia de atención" : $"Estado {EstadoId} (no está en el catálogo)";
    public string Tono => Cancelada ? "bad" : Atendida ? "ok" : Proxima ? "info" : "muted";
}

public sealed class CitasCliente
{
    public List<CitaDeLlamada> Lista { get; init; } = new();
    public int Meses { get; init; }
    public DateTime Leido { get; init; } = DateTime.Now;
    public List<CitaDeLlamada> Proximas => Lista.Where(c => c.Proxima).OrderBy(c => c.Cuando).ToList();
    public List<CitaDeLlamada> Anteriores => Lista.Where(c => !c.Proxima).OrderByDescending(c => c.Cuando).ToList();
}

public sealed class AutorizacionesCitasService
{
    public const int MesesAutorizaciones = 18, MesesCitas = 24, Tope = 60;

    private readonly IConfiguration _config;
    private readonly IMemoryCache _cache;
    private readonly ILogger<AutorizacionesCitasService> _log;

    public AutorizacionesCitasService(IConfiguration config, IMemoryCache cache, ILogger<AutorizacionesCitasService> log)
    {
        _config = config; _cache = cache; _log = log;
    }

    public bool Activo => !string.IsNullOrWhiteSpace(_config.GetConnectionString("SaludConsultas"));

    private static string Lista(SqlCommand cmd, IEnumerable<int> personas)
    {
        var nombres = new List<string>();
        foreach (var p in personas.Where(p => p > 0).Distinct().Take(8))
        {
            var n = $"@p{nombres.Count}";
            cmd.Parameters.Add(new SqlParameter(n, SqlDbType.Int) { Value = p });
            nombres.Add(n);
        }
        return nombres.Count == 0 ? "NULL" : string.Join(", ", nombres);
    }

    // ── De qué autorización nació cada atención en la red ───────────────────────────────────────────────

    /// <summary>
    /// El número de autorización de cada reclamo de la persona (todas sus fichas) desde <paramref name="desde"/>: es la unión que usa
    /// Armonix para la carta electrónica de IMED y del Portal (Lr02.NumeroAutorizacion). Solo los que tienen autorización.
    /// Null si la base no responde.
    /// </summary>
    public async Task<Dictionary<(long Reclamo, int Alcance), string>?> AutorizacionDeReclamosAsync(IReadOnlyCollection<int> personas, DateTime desde,
                                                                                                    CancellationToken ct, bool forzar = false)
    {
        var cs = _config.GetConnectionString("SaludReclamos");
        if (string.IsNullOrWhiteSpace(cs) || personas.Count == 0) return null;
        var clave = $"atn:recl-aut:{desde:yyyyMMdd}:" + string.Join(",", personas.OrderBy(p => p));
        if (!forzar && _cache.TryGetValue(clave, out Dictionary<(long, int), string>? ya) && ya != null) return ya;
        try
        {
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);
            await using var cmd = cn.CreateCommand();
            cmd.CommandTimeout = 30;
            var @in = Lista(cmd, personas);
            cmd.Parameters.Add(new SqlParameter("@desde", SqlDbType.DateTime) { Value = desde });
            cmd.CommandText = $@"
SELECT TOP (500) r.NumeroReclamo, r.NumeroAlcance, r.NumeroAutorizacion
FROM Salud.dbo.Lr02Reclamos r WITH (NOLOCK)
WHERE r.PersonaNumero IN ({@in}) AND r.FechaIncurrencia >= @desde AND r.NumeroAutorizacion > 0 AND r.EstadoReclamo NOT IN (2, 201);";
            var d = new Dictionary<(long, int), string>();
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
                d[(Convert.ToInt64(rd.GetValue(0)), Convert.ToInt32(rd.GetValue(1)))] = Convert.ToString(rd.GetValue(2), System.Globalization.CultureInfo.InvariantCulture)!.Trim();
            _cache.Set(clave, d, TimeSpan.FromMinutes(10));
            return d;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "[Atención] No se pudo leer de qué autorización nació cada reclamo.");
            return null;
        }
    }

    // ── Autorizaciones ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>Las autorizaciones de la persona (todas sus fichas) de los últimos meses: primero las que siguen abiertas. Null si la base no responde.</summary>
    public async Task<AutorizacionesCliente?> AutorizacionesAsync(IReadOnlyCollection<int> personas, CancellationToken ct, bool forzar = false)
    {
        var cs = _config.GetConnectionString("SaludConsultas");
        if (string.IsNullOrWhiteSpace(cs) || personas.Count == 0) return null;
        var clave = "atn:aut:" + string.Join(",", personas.OrderBy(p => p));
        if (!forzar && _cache.TryGetValue(clave, out AutorizacionesCliente? ya) && ya != null) return ya;
        try
        {
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);
            await using var cmd = cn.CreateCommand();
            cmd.CommandTimeout = 30;
            var @in = Lista(cmd, personas);
            cmd.Parameters.Add(new SqlParameter("@meses", SqlDbType.Int) { Value = MesesAutorizaciones });
            cmd.Parameters.Add(new SqlParameter("@tope", SqlDbType.Int) { Value = Tope });
            cmd.CommandText = $@"
WITH f AS (
    SELECT x.Id, x.NumeroAutorizacion, x.FechaCreacion, x.TipoSolicitud, x.TipoCobertura, x.TipoAplicacion,
           x.EstadoId, x.EstadoCobertura, x.CodigoMotivoNoCubierto, x.DetalleMotivoNoCubierto,
           x.ObservacionImportante, x.Observaciones, x.MotivoDevolucionCliente, x.MotivoDevolucionPrestador,
           x.IdMotivoReembolso, x.IdMotivoInsatisfaccionRed, x.FechaDesdeInsatisfaccionRed, x.FechaHastaInsatisfaccionRed,
           x.EsCoberturaParcial, x.IdMotivoCoberturaParcial, x.FechaHospitalizacion, x.FechaAlta,
           x.MontoFinalAutorizado, x.MontoAutorizado, x.NombrePrestadorEmpresa, x.NombreBeneficiario, x.PersonaNumero, x.ContratoNumero,
           /* FechaActualizacion se llenó de golpe el 13-ago-2026 entre las 20:15 y las 20:59 para 5,77 millones de filas:
              esa hora no es un movimiento real. */
           FechaMov = CASE WHEN x.FechaActualizacion >= '2026-08-13 21:00' THEN x.FechaActualizacion END,
           e.EsElectronica, g.Grupo
    FROM dbo.Autorizacion x WITH (NOLOCK)
    CROSS APPLY (SELECT EsElectronica = CASE WHEN x.TipoSolicitud IN (N'Autorización IMED', N'Portal Prestador')
                                                  OR x.TipoSolicitud IS NULL THEN 1 ELSE 0 END) e
    CROSS APPLY (SELECT Grupo = CASE
        WHEN x.EstadoId IN (1, 34) THEN 'anulada'
        WHEN e.EsElectronica = 1 THEN CASE x.EstadoCobertura WHEN N'Cubierto' THEN 'aprobada'
                                                              WHEN N'No Cubierto' THEN 'negada'
                                                              ELSE 'por_confirmar' END
        /* Quedó abierta en el sistema y nadie la cerró. */
        WHEN x.EstadoId IN (35, 40, 41, 37, 4, 5)
             AND x.FechaCreacion < DATEADD(day, -90, GETDATE())
             AND ISNULL(x.FechaHospitalizacion, x.FechaCreacion) < DATEADD(day, -30, GETDATE())
             AND (x.FechaActualizacion < DATEADD(day, -90, GETDATE()) OR x.FechaActualizacion < '2026-08-13 21:00')
             THEN 'sin_movimiento'
        WHEN x.EstadoId = 39 THEN 'negada'
        WHEN x.EstadoId = 6 AND x.EstadoCobertura = N'No Cubierto' THEN 'negada'
        WHEN x.EstadoId = 38 THEN 'reembolso'
        WHEN x.EstadoId IN (35, 40, 41) THEN 'en_tramite'
        WHEN x.EstadoId IN (2, 3, 4, 5, 6, 36, 37, 42, 44) AND x.EstadoCobertura = N'Cubierto' THEN 'aprobada'
        ELSE 'por_confirmar' END) g
    WHERE x.PersonaNumero IN ({@in})
      AND x.FechaCreacion >= DATEADD(month, -@meses, CAST(GETDATE() AS date))
),
t AS (
    /* Primero las que siguen abiertas, que son por las que llaman, y después las más recientes. */
    SELECT TOP (@tope) f.*, Total = COUNT(*) OVER ()
    FROM f
    ORDER BY CASE WHEN f.Grupo IN ('en_tramite', 'aprobada') AND f.EstadoId IN (35, 40, 41, 37, 4, 5) THEN 1 ELSE 0 END DESC, f.FechaCreacion DESC
)
SELECT t.Id, t.NumeroAutorizacion, t.FechaCreacion, t.TipoSolicitud, t.TipoCobertura, t.TipoAplicacion, t.EsElectronica, t.EstadoId,
       EstadoEnSistema = c.Valor, t.Grupo, t.NombrePrestadorEmpresa, t.NombreBeneficiario, t.PersonaNumero, t.ContratoNumero, t.FechaHospitalizacion, t.FechaAlta,
       Cupo = NULLIF(CASE WHEN t.EsElectronica = 0 THEN t.MontoFinalAutorizado ELSE t.MontoAutorizado END, 0),
       t.FechaMov, t.EsCoberturaParcial, MotivoNoCubierto = m.Descripcion, t.DetalleMotivoNoCubierto, t.ObservacionImportante, t.Observaciones,
       t.MotivoDevolucionCliente, t.MotivoDevolucionPrestador, MotivoReembolso = mr.Descripcion, MotivoFueraDeRed = mi.Descripcion,
       t.FechaDesdeInsatisfaccionRed, t.FechaHastaInsatisfaccionRed, MotivoParcial = mp.Descripcion, t.Total
FROM t
LEFT JOIN dbo.Catalogo c WITH (NOLOCK) ON c.Id = t.EstadoId AND c.Tipo = 'ESTADO_AUTORIZACION'
LEFT JOIN dbo.MotivoNoCubierto m WITH (NOLOCK) ON m.Id = t.CodigoMotivoNoCubierto
LEFT JOIN dbo.MotivoReembolso mr WITH (NOLOCK) ON mr.Id = t.IdMotivoReembolso
LEFT JOIN dbo.MotivoInsatisfaccionRed mi WITH (NOLOCK) ON mi.Id = t.IdMotivoInsatisfaccionRed
LEFT JOIN dbo.MotivoCoberturaParcial mp WITH (NOLOCK) ON mp.Id = t.IdMotivoCoberturaParcial
ORDER BY CASE WHEN t.Grupo IN ('en_tramite', 'aprobada') AND t.EstadoId IN (35, 40, 41, 37, 4, 5) THEN 1 ELSE 0 END DESC, t.FechaCreacion DESC;";
            var lista = new List<AutorizacionDeLlamada>();
            var total = 0;
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                string? S(string c) => rd[c] is DBNull ? null : Convert.ToString(rd[c])?.Trim() is { Length: > 0 } s ? s : null;
                int? I(string c) => rd[c] is DBNull ? null : Convert.ToInt32(rd[c]);
                DateTime? D(string c) => rd[c] is DBNull ? null : Convert.ToDateTime(rd[c]);
                decimal? M(string c) => rd[c] is DBNull ? null : Convert.ToDecimal(rd[c]);
                bool B(string c) => rd[c] is not DBNull && Convert.ToInt32(rd[c]) != 0;
                total = I("Total") ?? 0;
                lista.Add(new AutorizacionDeLlamada
                {
                    Id = I("Id") ?? 0, Numero = S("NumeroAutorizacion") ?? "", Fecha = D("FechaCreacion") ?? DateTime.MinValue,
                    TipoSolicitud = S("TipoSolicitud"), TipoCobertura = S("TipoCobertura"), TipoAplicacion = S("TipoAplicacion"),
                    EnLinea = B("EsElectronica"), EstadoId = I("EstadoId"), EstadoEnSistema = S("EstadoEnSistema"), Grupo = S("Grupo") ?? "por_confirmar",
                    Prestador = S("NombrePrestadorEmpresa"), Paciente = S("NombreBeneficiario"), Persona = I("PersonaNumero") ?? 0, Contrato = I("ContratoNumero") ?? 0, Ingreso = D("FechaHospitalizacion"), Alta = D("FechaAlta"),
                    Cupo = M("Cupo"), UltimoMovimiento = D("FechaMov"), CoberturaParcial = B("EsCoberturaParcial"),
                    MotivoNoCubierto = S("MotivoNoCubierto"), DetalleNoCubierto = S("DetalleMotivoNoCubierto"),
                    ObservacionImportante = S("ObservacionImportante"), Observaciones = S("Observaciones"),
                    FaltaDelCliente = S("MotivoDevolucionCliente"), FaltaDelPrestador = S("MotivoDevolucionPrestador"),
                    MotivoReembolso = S("MotivoReembolso"), MotivoFueraDeRed = S("MotivoFueraDeRed"),
                    FueraDeRedDesde = D("FechaDesdeInsatisfaccionRed"), FueraDeRedHasta = D("FechaHastaInsatisfaccionRed"), MotivoParcial = S("MotivoParcial"),
                });
            }
            var r = new AutorizacionesCliente { Lista = lista, Total = Math.Max(total, lista.Count), Meses = MesesAutorizaciones };
            _cache.Set(clave, r, TimeSpan.FromMinutes(10));
            return r;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "[Atención] No se pudieron leer las autorizaciones.");
            return null;
        }
    }

    /// <summary>Lo necesario para pedir la carta de una autorización, solo si es de una de esas personas. Null si no es suya.</summary>
    public async Task<(string Numero, string? Estado, string? Ciudad, string? AutorizadoPor, string? TipoSolicitud)?> DeLaPersonaAsync(
        int id, IReadOnlyCollection<int> personas, CancellationToken ct)
    {
        var cs = _config.GetConnectionString("SaludConsultas");
        if (string.IsNullOrWhiteSpace(cs) || id <= 0 || personas.Count == 0) return null;
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 20;
        var @in = Lista(cmd, personas);
        cmd.Parameters.Add(new SqlParameter("@id", SqlDbType.Int) { Value = id });
        cmd.CommandText = $@"SELECT TOP 1 a.NumeroAutorizacion, a.EstadoCobertura, a.RegionPrestadorEmpresa, a.AutorizadoPor, a.TipoSolicitud
                             FROM dbo.Autorizacion a WITH (NOLOCK) WHERE a.Id = @id AND a.PersonaNumero IN ({@in});";
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct)) return null;
        string? S(int i) => rd.IsDBNull(i) ? null : Convert.ToString(rd.GetValue(i))?.Trim();
        return (S(0) ?? id.ToString(), S(1), S(2), S(3), S(4));
    }

    // Lo que se dice de cada autorización (puro: se prueba sin base).

    public static string? Limpio(string? texto, int max)
    {
        var t = (texto ?? "").Replace("\r", " ").Replace("\n", " ").Replace("*", "").Trim();
        while (t.Contains("  ")) t = t.Replace("  ", " ");
        return t.Length == 0 ? null : t.Length <= max ? t : t[..max].TrimEnd() + "…";
    }

    /// <summary>«["Pedido médico","Historia clínica"]» → «Pedido médico, Historia clínica».</summary>
    public static string? ListaDe(string? json)
    {
        var t = (json ?? "").Trim();
        if (t.Length == 0) return null;
        t = t.Replace("[\"", "").Replace("\"]", "").Replace("\",\"", ", ").Replace("\", \"", ", ").Trim();
        return t.Length == 0 || t == "[]" ? null : t;
    }

    public static string EstadoDe(AutorizacionDeLlamada a) => a.Grupo switch
    {
        "por_confirmar" => "Por confirmar",
        "sin_movimiento" => "Sin movimiento",
        _ => a.EstadoId switch
        {
            1 => "Anulada",
            34 => "Anulada (duplicada)",
            _ when a.EnLinea && a.Grupo == "negada" => "No salió por crédito",
            _ when a.EnLinea => "Aprobada",
            35 => "En revisión",
            40 => "Devuelta: falta un documento del cliente",
            41 => "Devuelta a la clínica",
            4 or 37 => "Aprobada, falta el ingreso",
            5 => "Aprobada, paciente ingresado",
            36 => "Alta aprobada",
            38 => "Va por reembolso",
            42 => "Aprobada por crédito",
            44 => "Aprobada fuera de su red",
            2 => "Fuera de red, ya pagada",
            _ when a.Grupo == "negada" => "No autorizada",
            6 => "Aprobada, trámite cerrado",
            _ => "Aprobada",
        },
    };

    public static string TonoDe(AutorizacionDeLlamada a) => a.Grupo switch
    {
        "aprobada" => "ok",
        "negada" => "bad",
        "en_tramite" => a.EstadoId == 40 ? "warn" : "info",
        "reembolso" => "warn",
        _ => "muted",
    };

    private static string En(AutorizacionDeLlamada a) => a.Prestador == null ? "" : " en " + a.Prestador;

    public static string ParaElClienteDe(AutorizacionDeLlamada a)
    {
        string F(DateTime? d) => d is DateTime x ? x.ToString("dd/MM/yyyy") : "la fecha indicada";
        if (a.Grupo == "por_confirmar") return "El sistema no da un estado claro: no la dé por aprobada ni por negada. Hay que confirmarla con Autorizaciones antes de responder.";
        if (a.Grupo == "sin_movimiento") return "Quedó abierta en el sistema hace más de 90 días, sin movimiento: no la dé por vigente. Si el cliente la necesita, se confirma con Autorizaciones.";
        return a.EstadoId switch
        {
            1 => "Esa autorización está anulada y ya no vale: que no se presente con ella. Revise si hay otra más reciente del mismo trámite.",
            34 => "Es un registro repetido y no cuenta: vale la otra solicitud del mismo trámite.",
            _ when a.EnLinea && a.Grupo == "negada" => $"La atención del {F(a.Fecha)}{En(a)} no salió por crédito. No siempre es una negativa de cobertura: a menudo puede pagar y pedir el reembolso.",
            _ when a.EnLinea => $"La atención del {F(a.Fecha)}{En(a)} se aprobó en línea, por crédito.",
            35 => "Su solicitud está recibida y en revisión: todavía no hay respuesta. No es una negativa.",
            40 => "Se la devolvimos porque falta un documento de su parte. En cuanto lo envíe se revisa de nuevo. No es una negativa.",
            41 => (a.TipoAplicacion ?? "").Contains("alta", StringComparison.OrdinalIgnoreCase)
                ? "El alta se devolvió a la clínica para que complete documentos. Los envía la clínica, no usted."
                : "Se devolvió a la clínica para que complete documentos. Los envía la clínica, no usted.",
            4 or 37 => $"Está aprobada: puede ingresar el {F(a.Ingreso)} con esta autorización.",
            5 => "Está aprobada y el paciente sigue ingresado: el alta todavía no se aprueba.",
            36 => a.Alta != null ? $"El alta ya está aprobada, del {F(a.Alta)}." : "El alta ya está aprobada.",
            38 => "No va por crédito: se paga en la clínica y se presenta el reembolso. La cobertura se decide al liquidarlo.",
            42 => "Está aprobada por crédito: se atiende con esta autorización y la clínica le cobra a Saludsa lo cubierto.",
            44 => "Está aprobada para atenderse fuera de su red. Se paga por reembolso, que sigue pendiente.",
            2 => "Fue aprobada fuera de su red y el reembolso ya se pagó.",
            _ when a.Grupo == "negada" => "No fue autorizada. El motivo es el que consta abajo.",
            6 => "Fue aprobada y el trámite ya se cerró.",
            _ => "Está aprobada.",
        };
    }

    public static string? PorQueDe(AutorizacionDeLlamada a)
    {
        string? r = a.Grupo switch
        {
            "negada" => a.MotivoNoCubierto ?? a.DetalleNoCubierto ?? Limpio(a.ObservacionImportante, 400) ?? Limpio(a.Observaciones, 400),
            "anulada" or "por_confirmar" => null,
            _ => a.EstadoId switch
            {
                40 => "Falta: " + (ListaDe(a.FaltaDelCliente) ?? "no consta qué documento"),
                41 => "Falta, de la clínica: " + (ListaDe(a.FaltaDelPrestador) ?? "no consta qué documento"),
                38 => a.MotivoReembolso,
                2 or 44 => a.MotivoFueraDeRed == null ? null
                    : a.MotivoFueraDeRed + (a.FueraDeRedDesde is DateTime d && a.FueraDeRedHasta is DateTime h ? $" Vale del {d:dd/MM/yyyy} al {h:dd/MM/yyyy}." : ""),
                _ when a.Grupo == "aprobada" && a.CoberturaParcial => "Cobertura parcial: " + (a.MotivoParcial ?? "no consta el motivo"),
                _ => null,
            },
        };
        return Limpio(r, 400);
    }

    // ── Citas médicas ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Las citas de la persona (todas sus fichas): las próximas y las de los últimos meses. Null si la base no responde.</summary>
    public async Task<CitasCliente?> CitasAsync(IReadOnlyCollection<int> personas, CancellationToken ct, bool forzar = false)
    {
        var cs = _config.GetConnectionString("SaludConsultas");
        if (string.IsNullOrWhiteSpace(cs) || personas.Count == 0) return null;
        var clave = "atn:citas:" + string.Join(",", personas.OrderBy(p => p));
        if (!forzar && _cache.TryGetValue(clave, out CitasCliente? ya) && ya != null) return ya;
        try
        {
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);
            await using var cmd = cn.CreateCommand();
            cmd.CommandTimeout = 30;
            var @in = Lista(cmd, personas);
            cmd.Parameters.Add(new SqlParameter("@meses", SqlDbType.Int) { Value = MesesCitas });
            cmd.Parameters.Add(new SqlParameter("@tope", SqlDbType.Int) { Value = Tope });
            // Las tablas viven en la base Saludsa (se nombran con sus tres partes). El valor de la cita no se muestra: ValorFinal
            // no se refresca y Costo no es lo que paga el cliente.
            cmd.CommandText = $@"
SELECT TOP (@tope) cc.Id, cc.Fecha, Hora = CAST(cc.Hora AS varchar(16)), cc.EstadoAtencionId, cc.NombreMedicoPrestador, cc.CodigoEspecialidad,
       Especialidad = es.NombreEspecialidad, cc.NombreSucursalCentroMedico, cc.Direccion, cc.Telefono, cc.NumeroContrato, cc.NombrePaciente
FROM Saludsa.ServiciosMedicos.ControlCita cc WITH (NOLOCK)
OUTER APPLY (SELECT TOP 1 e.NombreEspecialidad FROM Saludsa.ServiciosMedicos.EspecialidadesStaffMedico e WITH (NOLOCK)
             WHERE e.CodigoEspecialidad = cc.CodigoEspecialidad AND e.NombreEspecialidad IS NOT NULL) es
/* PacienteId y NumeroPersonaPaciente traen el mismo número (5.000 de 5.000 en las últimas citas, 1-dic-2026); se mira en los
   dos por si uno viene vacío. Hay fechas imposibles (año 2565): una cita a más de un año no es real. */
WHERE (cc.PacienteId IN ({@in}) OR cc.NumeroPersonaPaciente IN ({@in}))
  AND cc.Fecha >= DATEADD(month, -@meses, CAST(GETDATE() AS date))
  AND cc.Fecha < DATEADD(year, 1, CAST(GETDATE() AS date))
ORDER BY cc.Fecha DESC, cc.Hora DESC;";
            var lista = new List<CitaDeLlamada>();
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                string? S(string c) => rd[c] is DBNull ? null : Convert.ToString(rd[c])?.Trim() is { Length: > 0 } s ? s : null;
                lista.Add(new CitaDeLlamada
                {
                    Id = Convert.ToInt64(rd["Id"]), Fecha = Convert.ToDateTime(rd["Fecha"]), Hora = S("Hora"),
                    EstadoId = rd["EstadoAtencionId"] is DBNull ? 0 : Convert.ToInt32(rd["EstadoAtencionId"]),
                    Medico = S("NombreMedicoPrestador"), Especialidad = S("Especialidad") ?? S("CodigoEspecialidad"), Centro = S("NombreSucursalCentroMedico"),
                    Direccion = S("Direccion"), Telefono = S("Telefono"),
                    Contrato = rd["NumeroContrato"] is DBNull ? null : int.TryParse(Convert.ToString(rd["NumeroContrato"]), out var n) ? n : null,
                    Paciente = S("NombrePaciente"),
                });
            }
            var r = new CitasCliente { Lista = lista, Meses = MesesCitas };
            _cache.Set(clave, r, TimeSpan.FromMinutes(10));
            return r;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "[Atención] No se pudieron leer las citas médicas.");
            return null;
        }
    }
}
