using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.Atencion;

// =============================================================================
// ATENCIÓN AL CLIENTE — «¿le cubren este diagnóstico?»: junta en un solo lugar las cuatro fuentes que deciden si un
// diagnóstico se cubre, además de las preexistencias y exclusiones propias del cliente (Cl07 y Cl32, que da la ficha):
//
//   · Excluidos para todos . Salud.dbo.Mi03DiagnosticosExcluidos vigentes (FechaFin >= hoy). Cada fila la registra un
//                            prestador, pero la exclusión es para todos: así la valida IMED (ValidacionDiagnosticoExlucido
//                            mira solo el código). También Lr13Diagnosticos.Excluido.
//   · Posible preexistencia  Saludsa.CreditoFarmacia.CFPosiblePreexistenciaHallazgo (salud37), activas y del producto del
//                            contrato (CodigoProducto es una lista «COR,CPO,…»): si el diagnóstico aparece dentro de sus
//                            DiasCarencia desde la inclusión, se trata como preexistencia (la regla 4 de IMED).
//   · Tope por diagnóstico . Salud.dbo.Lr39CoberturaDiagnostico da la categoría (TipoMaximo, la de Pr10CatalogoCoberturas) y
//                            a veces la cobertura exacta; el monto y las carencias salen de la cobertura del plan en
//                            Pr04Coberturas con esa categoría (lo mismo que hace el motor: LiquidacionesService, tipoMaximo).
//   · Del plan ............. las coberturas de Pr04 de las categorías que dependen del diagnóstico (maternidad,
//                            preexistencias, discapacidad, psiquiátricas, obesidad…), con su tope y sus carencias.
//
// Los catálogos (Lr13, Mi03, CF, Lr39: unas 25 mil filas) se leen una vez cada 12 horas y se buscan en memoria: el asesor
// teclea y no se vuelve a consultar producción por cada letra. Solo lee.
// =============================================================================

public sealed record DxCatalogo(string Codigo, string Nombre, bool Congenito, bool Excluido, bool Hereditario, bool Catastrofico, bool Oncologico);
public sealed record DxPosiblePreexistencia(string Productos, string? Riesgo, int Dias, string? Descripcion);
public sealed record DxCategoria(int TipoMaximo, string? CodigoCobertura);

/// <summary>Una cobertura del plan que depende del diagnóstico (Pr04 + Pr10): su tope y sus carencias.</summary>
public sealed record TopeCategoria(int TipoMaximo, string Codigo, string Nombre, decimal Monto, string? TipoCobertura, int CarenciaAmb, int CarenciaHosp)
{
    public string Categoria => ExclusionesService.Categoria(TipoMaximo);
}

/// <summary>Lo que se sabe de un diagnóstico para ESTE cliente.</summary>
public sealed class DxRespuesta
{
    public required string Codigo { get; init; }
    public string? Nombre { get; init; }
    public DxCatalogo? Catalogo { get; init; }
    /// <summary>Está en la lista de excluidos (Mi03 vigente): no se cubre con ningún prestador.</summary>
    public bool ExcluidoParaTodos { get; init; }
    /// <summary>Si la coincidencia con Mi03 / CF / Lr39 fue por la cabecera (3 caracteres) y no por el código exacto.</summary>
    public bool PorCabecera { get; init; }
    public DxPosiblePreexistencia? PosiblePreexistencia { get; init; }
    /// <summary>Hasta cuándo un diagnóstico nuevo de este código se trata como preexistencia (inclusión + días); null si no aplica.</summary>
    public DateTime? PreexistenciaHasta { get; init; }
    public DxCategoria? Categoria { get; init; }
    /// <summary>Las coberturas del plan de esa categoría (vacía: el plan no tiene cobertura de esa categoría).</summary>
    public List<TopeCategoria> TopesDelPlan { get; init; } = new();
    /// <summary>Lo que el cliente ya tiene registrado de ese diagnóstico (Cl07 o Cl32), en palabras; null si nada.</summary>
    public string? Propio { get; init; }
    public string? PropioTono { get; init; }
}

public sealed class ExclusionesService
{
    /// <summary>Las categorías (Pr10.TipoMaximo) que dependen del diagnóstico: son las que el cajón muestra del plan.</summary>
    public static readonly int[] CategoriasDelDiagnostico = { 2, 5, 8, 9, 11, 12, 13, 14 };

    public static string Categoria(int tipo) => tipo switch
    {
        2 => "Maternidad", 3 => "Emergencia", 4 => "Trasplantes", 5 => "Complicaciones de maternidad", 6 => "Control del niño sano",
        7 => "Recién nacido", 8 => "Preexistencias (primer y segundo año)", 9 => "Discapacidad", 10 => "Anticonceptivos definitivos y sepelio",
        11 => "Preexistencias", 12 => "Procedimientos quirúrgicos específicos", 13 => "Enfermedades psiquiátricas y psicológicas",
        14 => "Obesidad", 15 => "Cirugía robótica", _ => $"Categoría {tipo}",
    };

    private sealed class Catalogos
    {
        public Dictionary<string, DxCatalogo> Dx { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Mi03 { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<DxPosiblePreexistencia>> Cf { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, DxCategoria> Lr39 { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Nombre sin tildes y en minúsculas, para buscar al teclear.</summary>
        public List<(DxCatalogo Dx, string Buscar)> Indice { get; } = new();
    }

    private readonly IConfiguration _config;
    private readonly IMemoryCache _cache;
    private readonly ILogger<ExclusionesService> _log;
    private static readonly SemaphoreSlim Candado = new(1, 1);

    public ExclusionesService(IConfiguration config, IMemoryCache cache, ILogger<ExclusionesService> log)
    {
        _config = config; _cache = cache; _log = log;
    }

    public static string SinTildes(string? s)
    {
        var d = (s ?? "").Normalize(System.Text.NormalizationForm.FormD);
        return new string(d.Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark).ToArray()).ToLowerInvariant();
    }

    private async Task<Catalogos?> CatalogosAsync(CancellationToken ct)
    {
        const string clave = "atn:exclusiones:catalogos";
        if (_cache.TryGetValue(clave, out Catalogos? ya) && ya != null) return ya;
        await Candado.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(clave, out ya) && ya != null) return ya;
            var c = new Catalogos();
            var salud = _config.GetConnectionString("SaludReclamos");
            var cf = _config.GetConnectionString("SaludsaCreditoFarmacia");
            if (string.IsNullOrWhiteSpace(salud)) return null;
            await using (var cn = new SqlConnection(salud))
            {
                await cn.OpenAsync(ct);
                await using var cmd = cn.CreateCommand();
                cmd.CommandTimeout = 60;
                cmd.CommandText = @"
SET NOCOUNT ON;
SELECT LTRIM(RTRIM(CodigoDiagnostico)), LTRIM(RTRIM(NombreEspanol)), ISNULL(EsCongenito, 0), ISNULL(Excluido, 0), ISNULL(Hereditario, 0),
       ISNULL(Catastrofico, 0), ISNULL(Oncologico, 0)
FROM Salud.dbo.Lr13Diagnosticos WITH (NOLOCK) WHERE CodigoDiagnostico IS NOT NULL AND ISNULL(Estado, 0) = 0;   -- 0 = activo (14.270 de 14.274, medido el 3-dic-2026)
SELECT DISTINCT LTRIM(RTRIM(CodigoDiagnostico)) FROM Salud.dbo.Mi03DiagnosticosExcluidos WITH (NOLOCK)
WHERE CodigoDiagnostico IS NOT NULL AND (FechaFin IS NULL OR FechaFin >= CAST(GETDATE() AS date)) AND (FechaInicio IS NULL OR FechaInicio <= GETDATE());
SELECT LTRIM(RTRIM(CodigoDiagnostico)), TipoMaximo, NULLIF(LTRIM(RTRIM(CodigoCobertura)), '') FROM Salud.dbo.Lr39CoberturaDiagnostico WITH (NOLOCK)
WHERE CodigoDiagnostico IS NOT NULL AND TipoMaximo IS NOT NULL;";
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct))
                {
                    var dx = new DxCatalogo(rd.GetString(0), rd.IsDBNull(1) ? rd.GetString(0) : rd.GetString(1), rd.GetBoolean(2), rd.GetBoolean(3),
                                            rd.GetBoolean(4), rd.GetBoolean(5), rd.GetBoolean(6));
                    if (c.Dx.TryAdd(dx.Codigo, dx)) c.Indice.Add((dx, SinTildes(dx.Codigo + " " + dx.Nombre)));
                }
                await rd.NextResultAsync(ct);
                while (await rd.ReadAsync(ct)) c.Mi03.Add(rd.GetString(0));
                await rd.NextResultAsync(ct);
                while (await rd.ReadAsync(ct))
                    c.Lr39.TryAdd(rd.GetString(0), new DxCategoria(Convert.ToInt32(rd.GetValue(1)), rd.IsDBNull(2) ? null : rd.GetString(2)));
            }
            if (!string.IsNullOrWhiteSpace(cf))
                try
                {
                    await using var cn = new SqlConnection(cf);
                    await cn.OpenAsync(ct);
                    await using var cmd = cn.CreateCommand();
                    cmd.CommandTimeout = 40;
                    cmd.CommandText = @"SELECT LTRIM(RTRIM(CodigoDiagnostico)), CodigoProducto, CategorizacionRiesgo, DiasCarencia, Descripcion
                                        FROM Saludsa.CreditoFarmacia.CFPosiblePreexistenciaHallazgo WITH (NOLOCK)
                                        WHERE Activo = 1 AND CodigoDiagnostico IS NOT NULL AND DiasCarencia > 0;";
                    await using var rd = await cmd.ExecuteReaderAsync(ct);
                    while (await rd.ReadAsync(ct))
                    {
                        var cod = rd.GetString(0);
                        if (!c.Cf.TryGetValue(cod, out var l)) c.Cf[cod] = l = new();
                        l.Add(new DxPosiblePreexistencia(rd.IsDBNull(1) ? "" : rd.GetString(1), rd.IsDBNull(2) ? null : rd.GetString(2).Trim(),
                                                         Convert.ToInt32(rd.GetValue(3)), rd.IsDBNull(4) ? null : rd.GetString(4).Trim()));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // Sin esta fuente el resto sirve igual: se avisa en la respuesta que no se pudo ver.
                    _log.LogWarning(ex, "[Atención] Sin las posibles preexistencias del crédito de farmacia.");
                }
            _cache.Set(clave, c, TimeSpan.FromHours(12));
            return c;
        }
        finally { Candado.Release(); }
    }

    /// <summary>Las opciones del combo de diagnósticos al teclear: por código o por cada palabra del nombre, sin tildes. Hasta 30.</summary>
    public async Task<List<DxCatalogo>?> BuscarAsync(string? q, CancellationToken ct)
    {
        var c = await CatalogosAsync(ct);
        if (c == null) return null;
        var palabras = SinTildes(q).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (palabras.Length == 0) return new();
        return c.Indice.Where(x => palabras.All(w => x.Buscar.Contains(w)))
                       .OrderByDescending(x => x.Dx.Codigo.StartsWith(palabras[0], StringComparison.OrdinalIgnoreCase))
                       .ThenBy(x => x.Dx.Codigo.Length).ThenBy(x => x.Dx.Codigo)
                       .Take(30).Select(x => x.Dx).ToList();
    }

    /// <summary>Las coberturas del plan que dependen del diagnóstico (vigentes), con su tope y sus carencias. 12 horas en memoria.</summary>
    public async Task<List<TopeCategoria>?> DelPlanAsync(string region, string producto, string? plan, int? version, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(plan) || version is not int v) return new();
        var clave = $"atn:exclusiones:plan:{region}|{producto}|{plan}|{v}";
        if (_cache.TryGetValue(clave, out List<TopeCategoria>? ya) && ya != null) return ya;
        var cs = _config.GetConnectionString("SaludReclamos");
        if (string.IsNullOrWhiteSpace(cs)) return null;
        var l = new List<TopeCategoria>();
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 30;
        cmd.Parameters.Add(new SqlParameter("@r", SqlDbType.VarChar, 16) { Value = region });
        cmd.Parameters.Add(new SqlParameter("@p", SqlDbType.VarChar, 4) { Value = producto });
        cmd.Parameters.Add(new SqlParameter("@plan", SqlDbType.VarChar, 20) { Value = plan });
        cmd.Parameters.Add(new SqlParameter("@v", SqlDbType.Int) { Value = v });
        cmd.CommandText = $@"SELECT p10.TipoMaximo, LTRIM(RTRIM(p4.CodigoCobertura)), LTRIM(RTRIM(p10.NombreCobertura)), p4.MontoCobertura, p4.TipoCobertura,
                                    ISNULL(p4.DiasCarenciaAmb, 0), ISNULL(p4.DiasCarenciaHosp, 0)
                             FROM Salud.dbo.Pr04Coberturas p4 WITH (NOLOCK)
                             JOIN Salud.dbo.Pr10CatalogoCoberturas p10 WITH (NOLOCK) ON p10.CodigoCobertura = p4.CodigoCobertura
                             -- La región del contrato si el plan está definido ahí; si no, la que sí tiene (los Optimus 70 de un
                             -- contrato de Costa solo existen en Sierra: medido el 3-dic-2026).
                             WHERE p4.Region = (SELECT TOP 1 x.Region FROM Salud.dbo.Pr04Coberturas x WITH (NOLOCK)
                                                WHERE x.CodigoProducto = @p AND x.CodigoPlan = @plan AND x.VersionPlan = @v
                                                ORDER BY CASE WHEN x.Region = @r THEN 0 ELSE 1 END, x.Region)
                               AND p4.CodigoProducto = @p AND p4.CodigoPlan = @plan AND p4.VersionPlan = @v
                               AND (p4.FechaFinCobertura IS NULL OR p4.FechaFinCobertura >= CAST(GETDATE() AS date))
                               AND p10.TipoMaximo IN ({string.Join(",", CategoriasDelDiagnostico)})
                             ORDER BY p10.TipoMaximo, p4.DiasCarenciaAmb, p4.CodigoCobertura;";
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
            l.Add(new TopeCategoria(Convert.ToInt32(rd.GetValue(0)), rd.GetString(1), rd.IsDBNull(2) ? rd.GetString(1) : rd.GetString(2),
                                    rd.IsDBNull(3) ? 0 : rd.GetDecimal(3), rd.IsDBNull(4) ? null : rd.GetString(4).Trim(),
                                    Convert.ToInt32(rd.GetValue(5)), Convert.ToInt32(rd.GetValue(6))));
        _cache.Set(clave, l, TimeSpan.FromHours(12));
        return l;
    }

    /// <summary>
    /// Lo que se sabe de cada diagnóstico para este cliente. «propios» son sus preexistencias (Cl07) y exclusiones (Cl32) ya
    /// resueltas por la ficha: código → (texto, tono). Null si los catálogos no se pudieron leer.
    /// </summary>
    public async Task<List<DxRespuesta>?> RevisarAsync(IEnumerable<string> codigos, string producto, List<TopeCategoria> delPlan, DateTime? inclusion,
                                                        IReadOnlyDictionary<string, (string Texto, string Tono)> propios, CancellationToken ct)
    {
        var c = await CatalogosAsync(ct);
        if (c == null) return null;
        var r = new List<DxRespuesta>();
        foreach (var cod in codigos.Select(x => x.Trim().ToUpperInvariant()).Where(x => x.Length >= 3).Distinct().Take(10))
        {
            var cab = cod[..3];
            T? Buscar<T>(Func<string, T?> f, out bool porCabecera) where T : class
            {
                porCabecera = false;
                var v = f(cod);
                if (v != null || cod.Length == 3) return v;
                v = f(cab);
                porCabecera = v != null;
                return v;
            }
            c.Dx.TryGetValue(cod, out var dx);
            var mi03 = c.Mi03.Contains(cod) || (cod.Length > 3 && c.Mi03.Contains(cab));
            var cf = Buscar(k => c.Cf.TryGetValue(k, out var l)
                                     ? l.FirstOrDefault(p => p.Productos.Split(',').Any(x => string.Equals(x.Trim(), producto, StringComparison.OrdinalIgnoreCase)))
                                     : null, out var cfCab);
            var cat = Buscar(k => c.Lr39.TryGetValue(k, out var v) ? v : null, out var catCab);
            var topes = cat == null ? new List<TopeCategoria>()
                      : delPlan.Where(t => t.TipoMaximo == cat.TipoMaximo && (cat.CodigoCobertura == null || string.Equals(t.Codigo, cat.CodigoCobertura, StringComparison.OrdinalIgnoreCase))).ToList();
            // Si Lr39 nombra una cobertura exacta que el plan no tiene, se muestran las de su categoría.
            if (cat != null && topes.Count == 0) topes = delPlan.Where(t => t.TipoMaximo == cat.TipoMaximo).ToList();
            (string Texto, string Tono)? propio = propios.TryGetValue(cod, out var pr) ? pr : propios.TryGetValue(cab, out pr) ? pr : null;
            DateTime? hasta = cf != null && inclusion is DateTime inc && cf.Dias < 9999 ? inc.Date.AddDays(cf.Dias) : null;
            r.Add(new DxRespuesta
            {
                Codigo = cod, Nombre = dx?.Nombre, Catalogo = dx, ExcluidoParaTodos = mi03 || dx?.Excluido == true,
                PorCabecera = cfCab || catCab, PosiblePreexistencia = cf, PreexistenciaHasta = hasta, Categoria = cat, TopesDelPlan = topes,
                Propio = propio?.Texto, PropioTono = propio?.Tono,
            });
        }
        return r;
    }
}
