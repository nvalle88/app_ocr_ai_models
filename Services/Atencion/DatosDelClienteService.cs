using System.Data;
using System.Reflection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.Atencion;

// =============================================================================
// ATENCIÓN AL CLIENTE — lo demás que preguntan por teléfono: si el contrato está al día o bloqueado, Vitality, los
// certificados, dónde atenderse (la red de su plan) y sus datos de contacto.
//
// Las cuatro primeras son las MISMAS consultas que usa el chat del cliente (Consultas/*.sql, copiadas de Req046r, validadas
// contra producción el 30-sep-2026), con sus mismas reglas y textos: aquí solo se les dan los parámetros desde la ficha.
// Los contactos salen de Cl03Personas. Todo de solo lectura; cada respuesta queda 10 minutos en memoria.
// =============================================================================

/// <summary>Una fila de una consulta, por el nombre de la columna (sin distinguir mayúsculas).</summary>
public sealed class Fila : Dictionary<string, object?>
{
    public Fila() : base(StringComparer.OrdinalIgnoreCase) { }
    public string? S(string c) => TryGetValue(c, out var v) && v is not null && v is not DBNull && Convert.ToString(v)?.Trim() is { Length: > 0 } s ? s : null;
    public decimal? M(string c) => TryGetValue(c, out var v) && v is not null && v is not DBNull ? Convert.ToDecimal(v) : null;
    public int? I(string c) => TryGetValue(c, out var v) && v is not null && v is not DBNull ? Convert.ToInt32(v) : null;
}

public sealed class ContactoCliente
{
    public string Nombre { get; init; } = "";
    public List<(string Que, string Valor)> Telefonos { get; init; } = new();
    public List<(string Que, string Valor)> Correos { get; init; } = new();
    public string? Direccion { get; init; }
    public bool Vacio => Telefonos.Count == 0 && Correos.Count == 0 && Direccion == null;
}

/// <summary>Lo que se busca en la red: lo escribe el asesor, en las palabras del cliente.</summary>
public sealed record BusquedaRed(string? Ciudad, string? Tipo, string? Especialidad, string? Nombre, bool SinConvenio)
{
    public bool Vacia => string.IsNullOrWhiteSpace(Ciudad) && string.IsNullOrWhiteSpace(Tipo) && string.IsNullOrWhiteSpace(Especialidad) && string.IsNullOrWhiteSpace(Nombre);
}

public sealed class DatosDelClienteService
{
    private readonly IConfiguration _config;
    private readonly IMemoryCache _cache;
    private readonly ILogger<DatosDelClienteService> _log;

    public DatosDelClienteService(IConfiguration config, IMemoryCache cache, ILogger<DatosDelClienteService> log)
    {
        _config = config; _cache = cache; _log = log;
    }

    private static readonly Dictionary<string, string> Textos = new();

    /// <summary>El texto de una consulta de Consultas/*.sql (recurso del ensamblado).</summary>
    private static string Consulta(string nombre)
    {
        lock (Textos)
        {
            if (Textos.TryGetValue(nombre, out var t)) return t;
            var asm = Assembly.GetExecutingAssembly();
            var recurso = asm.GetManifestResourceNames().FirstOrDefault(r => r.EndsWith($".{nombre}.sql", StringComparison.OrdinalIgnoreCase))
                          ?? throw new InvalidOperationException($"No está la consulta {nombre}.sql en el ensamblado.");
            using var s = asm.GetManifestResourceStream(recurso)!;
            using var rd = new StreamReader(s);
            return Textos[nombre] = rd.ReadToEnd();
        }
    }

    /// <summary>Corre una consulta del chat con sus parámetros (todos de texto, como los recibe el chat). Null si la base no responde.</summary>
    private async Task<List<Fila>?> CorrerAsync(string conexion, string consulta, IReadOnlyDictionary<string, string?> parametros, int tope, CancellationToken ct, bool forzar,
                                                int segundos = 40, bool guardar = true)
    {
        var cs = _config.GetConnectionString(conexion);
        if (string.IsNullOrWhiteSpace(cs)) return null;
        var clave = $"atn:q:{consulta}:" + string.Join("|", parametros.OrderBy(p => p.Key).Select(p => $"{p.Key}={p.Value}"));
        if (!forzar && _cache.TryGetValue(clave, out List<Fila>? ya) && ya != null) return ya;
        try
        {
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);
            await using var cmd = cn.CreateCommand();
            cmd.CommandTimeout = segundos;
            cmd.CommandText = Consulta(consulta);
            foreach (var (k, v) in parametros)
                cmd.Parameters.Add(new SqlParameter("@" + k, SqlDbType.NVarChar, 4000) { Value = (object?)v ?? DBNull.Value });
            var filas = new List<Fila>();
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (filas.Count < tope && await rd.ReadAsync(ct))
            {
                var f = new Fila();
                for (var i = 0; i < rd.FieldCount; i++) f[rd.GetName(i)] = rd.IsDBNull(i) ? null : rd.GetValue(i);
                filas.Add(f);
            }
            if (guardar) _cache.Set(clave, filas, TimeSpan.FromMinutes(10));
            return filas;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "[Atención] La consulta {Consulta} no respondió.", consulta);
            return null;
        }
    }

    private static string Personas(IEnumerable<int> personas) => string.Join(",", personas.Where(p => p > 0).Distinct().Take(40));

    /// <summary>Los movimientos de una autorización: un renglón por campo que cambió en cada movimiento (sin fecha: Armonix no la guarda).</summary>
    public Task<List<Fila>?> MovimientosAutorizacionAsync(string numero, CancellationToken ct, bool forzar = false) =>
        CorrerAsync("SaludConsultas", "autorizacion_movimientos", new Dictionary<string, string?> { ["numero"] = numero }, 600, ct, forzar);

    /// <summary>Las sesiones de una terapia (un beneficio) desde el inicio del año de contrato: un renglón por reclamo, con su estado.</summary>
    public Task<List<Fila>?> TerapiaSesionesAsync(IEnumerable<int> personas, string beneficio, DateTime? desde, CancellationToken ct, bool forzar = false) =>
        CorrerAsync("SaludReclamos", "terapia_sesiones", new Dictionary<string, string?>
        {
            ["personas"] = Personas(personas), ["beneficio"] = beneficio, ["desde"] = desde?.ToString("yyyy-MM-dd"),
        }, 200, ct, forzar);

    /// <summary>Si el contrato está al día o bloqueado, y por qué. Null si la base no responde; vacía si el contrato no es de esas personas.</summary>
    public Task<List<Fila>?> MoraAsync(int numero, string region, string producto, IEnumerable<int> personas, CancellationToken ct, bool forzar = false) =>
        CorrerAsync("SaludReclamos", "estado_mora_contrato", new Dictionary<string, string?>
        {
            ["personas"] = Personas(personas), ["numeroContrato"] = numero.ToString(), ["region"] = region, ["codigoProducto"] = producto,
        }, 5, ct, forzar);

    /// <summary>La membresía Vitality de cada persona (una fila por persona; primero el titular).</summary>
    public Task<List<Fila>?> VitalityAsync(IEnumerable<int> personas, int? numero, string? region, string? producto, CancellationToken ct, bool forzar = false) =>
        CorrerAsync("SaludConsultas", "membresia_vitality", new Dictionary<string, string?>
        {
            ["personas"] = Personas(personas), ["numeroPersona"] = null, ["numeroContrato"] = numero?.ToString(), ["region"] = region, ["codigoProducto"] = producto,
        }, 20, ct, forzar);

    /// <summary>Los certificados del contrato (cobertura y Travel) de los últimos 12 meses: los vigentes y los dos últimos vencidos.</summary>
    public Task<List<Fila>?> CertificadosAsync(int numero, string region, string producto, IEnumerable<int> personas, CancellationToken ct, bool forzar = false) =>
        CorrerAsync("SaludConsultas", "mis_certificados", new Dictionary<string, string?>
        {
            ["personas"] = Personas(personas), ["numeroContrato"] = numero.ToString(), ["region"] = region, ["codigoProducto"] = producto, ["tipo"] = null,
        }, 12, ct, forzar);

    /// <summary>Prestadores de su red, con lo que escribió el asesor y el plan del contrato (sin el plan no se mira la red).</summary>
    public Task<List<Fila>?> RedAsync(BusquedaRed b, string producto, string? plan, int? version, int? nivel, CancellationToken ct) =>
        CorrerAsync("SaludReclamos", "buscar_prestador_convenio", new Dictionary<string, string?>
        {
            ["ruc"] = null, ["nombre"] = Corto(b.Nombre), ["numeroConvenio"] = null, ["ciudad"] = Corto(b.Ciudad), ["tipo"] = Corto(b.Tipo),
            ["especialidad"] = Corto(b.Especialidad), ["cerca"] = null, ["enCentro"] = null, ["incluirSinConvenio"] = b.SinConvenio ? "true" : null,
            ["codigoProducto"] = producto, ["codigoPlan"] = plan, ["versionPlan"] = version?.ToString(), ["nivel"] = nivel?.ToString(),
        }, 20, ct, forzar: false);

    /// <summary>La liquidación de una autorización: el TOTAL de cada reclamo, los honorarios de cada médico y el resto por beneficio, con sus motivos.</summary>
    public Task<List<Fila>?> LiquidacionDeAutorizacionAsync(string numero, int contrato, IEnumerable<int> personas, CancellationToken ct) =>
        CorrerAsync("SaludReclamos", "liquidacion_de_autorizacion_bd", new Dictionary<string, string?>
        {
            ["personas"] = Personas(personas), ["contrato"] = contrato.ToString(), ["codigoProducto"] = null, ["region"] = null, ["numeroAutorizacion"] = numero,
        }, 36, ct, forzar: false);

    /// <summary>Cuánto cuesta una prestación con los prestadores (tarifario), de más barato a más caro, mirando si están en la red del plan.</summary>
    public Task<List<Fila>?> TarifarioAsync(string? prestacion, string? servicio, string? ciudad, string producto, string? plan, int? version, CancellationToken ct) =>
        CorrerAsync("SaludsaCreditoFarmacia", "tarifario_prestador", new Dictionary<string, string?>
        {
            ["ciudad"] = Corto(ciudad), ["codigoPlan"] = plan, ["codigoProducto"] = producto, ["codigoSaludsa"] = null, ["numeroConvenio"] = null,
            ["prestacion"] = Corto(prestacion), ["servicio"] = Corto(servicio), ["tipoTarifa"] = null, ["versionPlan"] = version?.ToString(),
        }, 25, ct, forzar: false);

    /// <summary>El tarifario de la consola del asesor, con todos sus filtros y paginado en la base (consulta «tarifario_atencion»).
    /// Cada fila trae Total: cuántas cumplen en todas las páginas.</summary>
    public Task<List<Fila>?> TarifarioAtencionAsync(FiltroTarifario f, string producto, string? plan, int? version, CancellationToken ct)
    {
        static string Lista(IEnumerable<string> l, char sep) => string.Join(sep, l.Select(x => x.Replace(sep, ' ').Trim()).Where(x => x.Length > 0).Distinct().Take(30));
        string? D(decimal? d) => d?.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return CorrerAsync("SaludsaCreditoFarmacia", "tarifario_atencion", new Dictionary<string, string?>
        {
            ["prestacion"] = Corto(f.Prestacion), ["servicios"] = Lista(f.Servicios, ','), ["ciudades"] = Lista(f.Ciudades, '|'),
            ["convenios"] = string.Join(",", f.Prestadores.Distinct().Take(30)), ["tarifas"] = Lista(f.Tarifas, ','),
            ["cobertura"] = f.Cobertura, ["red"] = f.Red, ["enConvenio"] = f.Convenio, ["precioMin"] = D(f.Desde), ["precioMax"] = D(f.Hasta),
            ["conPrecio"] = f.ConPrecio ? "1" : null, ["orden"] = f.Orden, ["porPrestador"] = f.Todos ? "todos" : null,
            ["pagina"] = f.Pagina.ToString(), ["tam"] = FiltroTarifario.Tam.ToString(),
            ["codigoProducto"] = producto, ["codigoPlan"] = plan, ["versionPlan"] = version?.ToString(),
        }, FiltroTarifario.Tam, ct, forzar: false);
    }

    /// <summary>Las opciones de los combos del tarifario (servicios, tarifas, prestadores, ciudades), leídas una vez cada 12 horas.
    /// Null si la base no respondió.</summary>
    public Task<Dictionary<string, List<OpcionFiltro>>?> OpcionesTarifarioAsync(CancellationToken ct) => OpcionesAsync("tarifario", ct);

    /// <summary>Dónde vive cada catálogo de opciones de los combos (consulta «{catálogo}_opciones»).</summary>
    private static readonly Dictionary<string, string> ConexionDeOpciones = new(StringComparer.OrdinalIgnoreCase)
    {
        ["tarifario"] = "SaludsaCreditoFarmacia", ["red"] = "SaludReclamos", ["vademecum"] = "SaludsaCreditoFarmacia", ["correlaciones"] = "SaludReclamos",
    };
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> CandadoOpciones = new();

    /// <summary>
    /// Las opciones de los combos de un buscador de cajón (tarifario, red, vademécum, correlaciones), por campo: la consulta
    /// «{catálogo}_opciones» (Campo, Valor, Nombre, Detalle, Orden), leída una vez cada 12 horas y una sola a la vez (si dos asesores
    /// abren el cajón en frío, la segunda espera a la primera en vez de repetirla). Null si la base no respondió.
    /// </summary>
    public async Task<Dictionary<string, List<OpcionFiltro>>?> OpcionesAsync(string catalogo, CancellationToken ct)
    {
        if (!ConexionDeOpciones.TryGetValue(catalogo, out var conexion)) return null;
        var clave = "atn:opciones:" + catalogo.ToLowerInvariant();
        if (_cache.TryGetValue(clave, out Dictionary<string, List<OpcionFiltro>>? ya) && ya != null) return ya;
        var candado = CandadoOpciones.GetOrAdd(clave, _ => new SemaphoreSlim(1, 1));
        await candado.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(clave, out ya) && ya != null) return ya;
            var filas = await CorrerAsync(conexion, catalogo.ToLowerInvariant() + "_opciones", new Dictionary<string, string?>(), 60000, ct, forzar: true, segundos: 120, guardar: false);
            if (filas == null) return null;
            var res = filas.Where(f => f.S("Campo") != null && f.S("Valor") != null)
                .GroupBy(f => f.S("Campo")!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(f => new OpcionFiltro(f.S("Valor")!, f.S("Nombre") ?? f.S("Valor")!, f.S("Detalle"), f.I("Orden") ?? 0))
                                                 .OrderByDescending(o => o.Peso).ToList(), StringComparer.OrdinalIgnoreCase);
            _cache.Set(clave, res, TimeSpan.FromHours(12));
            return res;
        }
        finally { candado.Release(); }
    }

    /// <summary>Lee de una vez los catálogos de los combos que todavía no están en memoria (al abrir un cliente): así el primer
    /// asesor de la mañana no espera unos segundos al abrir el tarifario o la red, ni el filtro de tarifa le llega vacío.</summary>
    public void Calentar()
    {
        foreach (var c in ConexionDeOpciones.Keys)
        {
            if (_cache.TryGetValue("atn:opciones:" + c, out object? _)) continue;
            var catalogo = c;
            _ = Task.Run(async () =>
            {
                try { await OpcionesAsync(catalogo, CancellationToken.None); }
                catch (Exception ex) { _log.LogWarning(ex, "[Atención] No se pudo precargar el catálogo {Catalogo}.", catalogo); }
            });
        }
    }

    /// <summary>La red de la consola del asesor, con todos sus filtros y paginada en la base (consulta «red_atencion»).</summary>
    public Task<List<Fila>?> RedAtencionAsync(FiltroRed f, string producto, string? plan, int? version, int? nivel, CancellationToken ct) =>
        CorrerAsync("SaludReclamos", "red_atencion", new Dictionary<string, string?>
        {
            ["ciudades"] = string.Join(",", f.Ciudades), ["tipos"] = string.Join("|", f.Tipos.Select(t => t.Replace('|', ' '))),
            ["especialidades"] = string.Join(",", f.Especialidades.Select(e => e.Replace(',', ' '))), ["sectores"] = string.Join("|", f.Sectores.Select(s => s.Replace('|', ' '))),
            ["convenios"] = string.Join(",", f.Prestadores), ["centros"] = string.Join(",", f.Centros),
            ["convenio"] = f.Convenio, ["red"] = f.Red, ["orden"] = f.Orden, ["pagina"] = f.Pagina.ToString(), ["tam"] = FiltroRed.Tam.ToString(),
            ["codigoProducto"] = producto, ["codigoPlan"] = plan, ["versionPlan"] = version?.ToString(), ["nivel"] = nivel?.ToString(),
        }, FiltroRed.Tam, ct, forzar: false);

    /// <summary>El vademécum de la consola del asesor, con todos sus filtros y paginado en la base (consulta «vademecum_atencion»).</summary>
    public Task<List<Fila>?> VademecumAtencionAsync(FiltroVademecum f, CancellationToken ct) =>
        CorrerAsync("SaludsaCreditoFarmacia", "vademecum_atencion", new Dictionary<string, string?>
        {
            ["nombre"] = Corto(f.Nombre), ["principios"] = string.Join("|", f.Principios.Select(p => p.Replace('|', ' '))),
            ["farmacias"] = string.Join(",", f.Farmacias), ["tipo"] = f.Tipo, ["tratamiento"] = f.Tratamiento,
            ["continuo"] = f.Continuo ? "1" : null, ["conCredito"] = f.ConCredito ? "1" : null, ["inactivas"] = f.Inactivas ? "1" : null,
            ["pagina"] = f.Pagina.ToString(), ["tam"] = FiltroVademecum.Tam.ToString(),
        }, FiltroVademecum.Tam, ct, forzar: false);

    /// <summary>Con cuántos diagnósticos acepta el crédito de farmacia cada medicina (las de una página del vademécum): solo las
    /// correlaciones que aplican. Vacío si no se pudieron leer las reglas.</summary>
    public async Task<Dictionary<int, int>> CorrelacionesDeProcedimientosAsync(IEnumerable<int> procedimientos, CancellationToken ct)
    {
        var lista = procedimientos.Where(p => p > 0).Distinct().Take(50).ToList();
        if (lista.Count == 0) return new();
        if (await ReglasCorrelacionAsync(ct) is not { } reglas) return new();
        var filas = await CorrerAsync("SaludReclamos", "correlaciones_de_procedimientos", new Dictionary<string, string?>
        {
            ["lista"] = string.Join(",", lista),
            ["corte"] = reglas.Corte.ToString(System.Globalization.CultureInfo.InvariantCulture), ["procFarmacia"] = reglas.ProcesosFarmacia,
        }, 50, ct, forzar: false);
        return (filas ?? new()).Where(f => f.I("NumeroProcedimiento") is int).ToDictionary(f => f.I("NumeroProcedimiento")!.Value, f => f.I("Diagnosticos") ?? 0);
    }

    /// <summary>Cuándo aplica una correlación según cada consumidor, leído de su configuración (consulta «correlacion_reglas»): el corte
    /// de probabilidad y los Proceso del crédito de farmacia, y los Proceso de la valorización del Portal. Null si no se pudo leer.</summary>
    public async Task<ReglasCorrelacion?> ReglasCorrelacionAsync(CancellationToken ct)
    {
        var f = (await CorrerAsync("SaludsaCreditoFarmacia", "correlacion_reglas", new Dictionary<string, string?>(), 1, ct, forzar: false))?.FirstOrDefault();
        if (f?.M("Corte") is not decimal corte) return null;
        return new ReglasCorrelacion(corte, f.S("ProcesosFarmacia") ?? "", f.S("ProcesosPortal") ?? "");
    }

    /// <summary>Las correlaciones de la consola del asesor, con códigos exactos y paginadas en la base (consulta «correlaciones_atencion»),
    /// cada una con si APLICA según las reglas de su consumidor.</summary>
    public Task<List<Fila>?> CorrelacionesAtencionAsync(FiltroCorrelaciones f, ReglasCorrelacion reglas, CancellationToken ct) =>
        CorrerAsync("SaludReclamos", "correlaciones_atencion", new Dictionary<string, string?>
        {
            ["dxs"] = string.Join(",", f.Diagnosticos.Select(d => d.Replace(',', ' '))), ["prestaciones"] = string.Join(",", f.Prestaciones.Concat(f.MedicinasDePrincipios).Distinct()),
            ["proceso"] = f.Proceso, ["aplica"] = f.Aplica ? "1" : null,
            ["corte"] = reglas.Corte.ToString(System.Globalization.CultureInfo.InvariantCulture), ["procFarmacia"] = reglas.ProcesosFarmacia, ["procPortal"] = reglas.ProcesosPortal,
            ["pagina"] = f.Pagina.ToString(), ["tam"] = f.TamPagina.ToString(),
        }, f.TamPagina, ct, forzar: false);

    /// <summary>En qué farmacias va cada medicina por crédito, con el código y el nombre que le da esa farmacia (consulta «vademecum_farmacias»).</summary>
    public Task<List<Fila>?> VademecumFarmaciasAsync(IEnumerable<string> codigos, CancellationToken ct) =>
        CorrerAsync("SaludsaCreditoFarmacia", "vademecum_farmacias", new Dictionary<string, string?>
        {
            ["codigos"] = string.Join(",", codigos.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim().Replace(",", "")).Distinct().Take(60)),
        }, 400, ct, forzar: false);

    /// <summary>El porcentaje con que el crédito de farmacia aprobó estas medicinas (clave «M»+código) y estos beneficios (clave «B»+código)
    /// a los clientes de su mismo plan en los últimos 6 meses: el que más se repite (consulta «vademecum_credito»).</summary>
    public Task<List<Fila>?> VademecumCreditoAsync(IEnumerable<string> codigos, IEnumerable<string> beneficios, string producto, string plan, int? version, CancellationToken ct) =>
        CorrerAsync("SaludsaCreditoFarmacia", "vademecum_credito", new Dictionary<string, string?>
        {
            ["codigos"] = string.Join(",", codigos.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim().Replace(",", "")).Distinct().OrderBy(c => c).Take(60)),
            ["beneficios"] = string.Join(",", beneficios.Where(b => !string.IsNullOrWhiteSpace(b)).Select(b => b.Trim()).Distinct().OrderBy(b => b).Take(20)),
            ["producto"] = producto, ["plan"] = plan, ["version"] = version?.ToString(),
        }, 200, ct, forzar: false, segundos: 30);

    /// <summary>Las medicinas del catálogo de farmacia para Correlaciones (consulta «medicinas_correlacion»): las de unos principios
    /// activos, o el principio de unos códigos de prestación. Clave: el código de prestación (= Lr46.NumeroProcedimiento).</summary>
    public async Task<Dictionary<int, Fila>?> MedicinasCorrelacionAsync(IEnumerable<string>? principios, IEnumerable<int>? codigos, CancellationToken ct)
    {
        var pri = (principios ?? []).Select(p => p.Replace('|', ' ').Trim()).Where(p => p.Length > 0).Distinct().Take(10).ToList();
        var cod = (codigos ?? []).Where(c => c > 0).Distinct().Take(50).ToList();
        if (pri.Count == 0 && cod.Count == 0) return new();
        var filas = await CorrerAsync("SaludsaCreditoFarmacia", "medicinas_correlacion", new Dictionary<string, string?>
        {
            ["principios"] = string.Join("|", pri), ["lista"] = string.Join(",", cod),
        }, 500, ct, forzar: false);
        return filas?.Where(f => f.I("CodigoProcedimiento") is int).GroupBy(f => f.I("CodigoProcedimiento")!.Value).ToDictionary(g => g.Key, g => g.First());
    }

    /// <summary>Prestadores SIN convenio (o con el convenio anulado) cuyo nombre o RUC tiene lo escrito: el combo «Prestador» los
    /// suma a los del catálogo en memoria (que son solo los en convenio, 1.314 de 63.000).</summary>
    public async Task<List<OpcionFiltro>> PrestadoresFueraDeConvenioAsync(string q, CancellationToken ct)
    {
        var palabras = OpcionesFiltro.SinTildes(q).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 2).Take(4).ToList();
        if (palabras.Count == 0 || palabras.Sum(w => w.Length) < 4) return new();
        var filas = await CorrerAsync("SaludReclamos", "red_prestador_buscar", new Dictionary<string, string?>
        {
            ["p1"] = palabras.ElementAtOrDefault(0), ["p2"] = palabras.ElementAtOrDefault(1), ["p3"] = palabras.ElementAtOrDefault(2), ["p4"] = palabras.ElementAtOrDefault(3),
        }, 20, ct, forzar: false);
        return (filas ?? new()).Select(f => new OpcionFiltro(f.S("Valor")!, f.S("Nombre") ?? "", f.S("Detalle"), 0)).ToList();
    }

    /// <summary>La ciudad donde vive la persona (Cl03Personas.DomicilioCiudad), para que el buscador de la red arranque ahí.</summary>
    public async Task<(int Codigo, string Nombre)?> CiudadDeAsync(int persona, CancellationToken ct)
    {
        var filas = await CorrerAsync("SaludReclamos", "ciudad_de_persona", new Dictionary<string, string?> { ["persona"] = persona.ToString() }, 1, ct, forzar: false);
        return filas?.FirstOrDefault() is { } f && f.I("CodigoCiudad") is int c && c > 0 && f.S("NombreCiudad") is string n ? (c, n) : null;
    }

    /// <summary>Del nombre que dice el cliente («resonancia de rodilla») a la prestación del catálogo, con su código de beneficio
    /// (laboratorio, imagen, procedimiento…). Columna Coincide: «todas las palabras» o «parcial, no aparece: …».</summary>
    public Task<List<Fila>?> PrestacionAsync(string? texto, CancellationToken ct) =>
        CorrerAsync("SaludReclamos", "buscar_prestacion", new Dictionary<string, string?> { ["texto"] = Corto(texto) }, 8, ct, forzar: false);

    /// <summary>Cuánto le cubre su plan una prestación: porcentaje con y sin convenio, si se descuenta deducible, tope, carencia y la
    /// frase redactada (QueSignifica). Con el código de beneficio manda el código; sin él, lo que dice <paramref name="que"/>.</summary>
    public Task<List<Fila>?> CoberturaAsync(string producto, string? plan, int? version, string? que, string? beneficio, IEnumerable<int> personas, CancellationToken ct) =>
        CorrerAsync("SaludReclamos", "porcentaje_por_beneficio", new Dictionary<string, string?>
        {
            ["codigoPlan"] = plan, ["versionPlan"] = version?.ToString(), ["codigoProducto"] = producto, ["que"] = Corto(que),
            ["codigoBeneficio"] = beneficio, ["situacion"] = null, ["tipoCobertura"] = "ambulatorio", ["personas"] = Personas(personas),
        }, 12, ct, forzar: false);

    /// <summary>Una medicina en el vademécum de Saludsa: genérica o de marca, si está activa y en cuántas farmacias va por crédito.</summary>
    public Task<List<Fila>?> MedicinaAsync(string? nombre, string? principioActivo, CancellationToken ct) =>
        CorrerAsync("SaludsaCreditoFarmacia", "buscar_medicina", new Dictionary<string, string?>
        {
            ["nombre"] = Corto(nombre), ["principioActivo"] = Corto(principioActivo), ["codigoSaludsa"] = null, ["tipoProducto"] = null,
        }, 15, ct, forzar: false);

    /// <summary>Las correlaciones activas diagnóstico ↔ prestación o medicina que coinciden con lo que escribió el asesor.</summary>
    public Task<List<Fila>?> CorrelacionesAsync(string? dx, string? prestacion, CancellationToken ct) =>
        CorrerAsync("SaludReclamos", "correlaciones", new Dictionary<string, string?>
        {
            ["dx"] = Corto(dx), ["prestacion"] = Corto(prestacion),
        }, 40, ct, forzar: false);

    private static string? Corto(string? s) { var t = (s ?? "").Trim(); return t.Length == 0 ? null : t.Length > 80 ? t[..80] : t; }

    /// <summary>¿El certificado es de ese contrato? (para bajarlo solo si lo es).</summary>
    public async Task<bool> CertificadoDelContratoAsync(string certificado, int numero, string region, string producto, CancellationToken ct)
    {
        var cs = _config.GetConnectionString("SaludConsultas");
        if (string.IsNullOrWhiteSpace(cs)) return false;
        await using var cn = new SqlConnection(cs);
        await cn.OpenAsync(ct);
        await using var cmd = cn.CreateCommand();
        cmd.CommandTimeout = 20;
        cmd.CommandText = "SELECT COUNT(*) FROM dbo.Certificados WITH (NOLOCK) WHERE NumeroCertificado = @n AND NumeroContrato = @c AND Region = @r AND CodigoProducto = @p";
        cmd.Parameters.Add(new SqlParameter("@n", SqlDbType.NVarChar, 255) { Value = certificado });
        cmd.Parameters.Add(new SqlParameter("@c", SqlDbType.Int) { Value = numero });
        cmd.Parameters.Add(new SqlParameter("@r", SqlDbType.NVarChar, 50) { Value = region });
        cmd.Parameters.Add(new SqlParameter("@p", SqlDbType.NVarChar, 50) { Value = producto });
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct)) > 0;
    }

    /// <summary>Los teléfonos, correos y la dirección registrados de la persona (todas sus fichas, sin repetir). Null si la base no responde.</summary>
    public async Task<ContactoCliente?> ContactoAsync(IReadOnlyCollection<int> fichas, string nombre, CancellationToken ct, bool forzar = false)
    {
        var cs = _config.GetConnectionString("SaludReclamos");
        if (string.IsNullOrWhiteSpace(cs) || fichas.Count == 0) return null;
        var clave = "atn:contacto:" + string.Join(",", fichas.OrderBy(f => f));
        if (!forzar && _cache.TryGetValue(clave, out ContactoCliente? ya) && ya != null) return ya;
        try
        {
            await using var cn = new SqlConnection(cs);
            await cn.OpenAsync(ct);
            await using var cmd = cn.CreateCommand();
            cmd.CommandTimeout = 20;
            var nombres = new List<string>();
            foreach (var f in fichas.Distinct().Take(8))
            {
                var n = $"@f{nombres.Count}";
                cmd.Parameters.Add(new SqlParameter(n, SqlDbType.Int) { Value = f });
                nombres.Add(n);
            }
            cmd.CommandText = $@"SELECT PersonaNumero, CelularConsulta, AutenticacionTelefonoMovil, DomicilioTelefono, DomicilioTelefono1, DomicilioTelefono2,
                                        DomicilioTelefono3, TrabajoTelefono, AutenticacionEmail, DomicilioEmail, TrabajoEmail, DomicilioEmailCorporativo, DomicilioCalle
                                 FROM Salud.dbo.Cl03Personas WITH (NOLOCK) WHERE PersonaNumero IN ({string.Join(", ", nombres)});";
            var tel = new List<(string, string)>();
            var cor = new List<(string, string)>();
            string? dir = null;
            void Poner(List<(string, string)> l, string que, object v, bool esCorreo)
            {
                var s = v is DBNull ? "" : (Convert.ToString(v) ?? "").Trim();
                if (esCorreo ? !s.Contains('@') : s.Count(char.IsDigit) < 7) return;   // vacíos y rellenos («0», «.», «NA»)
                var k = esCorreo ? s.ToLowerInvariant() : new string(s.Where(char.IsDigit).ToArray());
                if (l.Any(x => (esCorreo ? x.Item2.ToLowerInvariant() : new string(x.Item2.Where(char.IsDigit).ToArray())) == k)) return;
                l.Add((que, s));
            }
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                Poner(tel, "Celular", rd["CelularConsulta"], false);
                Poner(tel, "Celular (de su acceso a la App)", rd["AutenticacionTelefonoMovil"], false);
                foreach (var c in new[] { "DomicilioTelefono", "DomicilioTelefono1", "DomicilioTelefono2", "DomicilioTelefono3" }) Poner(tel, "Domicilio", rd[c], false);
                Poner(tel, "Trabajo", rd["TrabajoTelefono"], false);
                Poner(cor, "Correo de su acceso a la App", rd["AutenticacionEmail"], true);
                Poner(cor, "Personal", rd["DomicilioEmail"], true);
                Poner(cor, "Trabajo", rd["TrabajoEmail"], true);
                Poner(cor, "Corporativo", rd["DomicilioEmailCorporativo"], true);
                if (dir == null && rd["DomicilioCalle"] is not DBNull && Convert.ToString(rd["DomicilioCalle"])?.Trim() is { Length: > 3 } d) dir = d;
            }
            var r = new ContactoCliente { Nombre = nombre, Telefonos = tel, Correos = cor, Direccion = dir };
            _cache.Set(clave, r, TimeSpan.FromMinutes(10));
            return r;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "[Atención] No se pudieron leer los datos de contacto.");
            return null;
        }
    }
}
