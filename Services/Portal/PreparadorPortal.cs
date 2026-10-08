using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using app_ocr_ai_models.Areas.Studio.Models;
using app_ocr_ai_models.Data;
using app_ocr_ai_models.Services.Afiliado;
using app_ocr_ai_models.Services.Ai;
using app_ocr_ai_models.Services.ContratoArmonix;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.Portal;

// =============================================================================
// Lo que el portal sabe del caso ANTES de llamar al modelo.
//
// El paso que resolvía el portal era el del auditor: un agente con dieciséis
// tools que decidía qué consultar, una por una. Medido: 98 s la resolución y
// 80 s la revisión médica, y dos de esas tools fallaban siempre (el convenio por
// RUC apunta a una conexión que no existe; el anexo se busca por un código que
// la biblioteca no guarda). En el portal no hay preguntas abiertas: en cuanto se
// identifica la factura se sabe qué hay que comprobar. Así que se comprueba por
// código, todo a la vez, y al modelo se le da el resultado ya masticado.
//
// Se lanza en segundo plano en cuanto el último documento queda identificado,
// así que cuando el afiliado pulsa «Calcular» lo normal es que ya esté hecho.
// Se recuerda por HUELLA (documentos, lo leído de ellos y a quién va dirigido):
// si cambia cualquiera de esas cosas, lo de antes no vale y se rehace.
// =============================================================================

public sealed class DocumentoDelCaso
{
    public int DocId { get; init; }
    public string? Nombre { get; init; }
    public string? Tipo { get; init; }
    public string? Soporte { get; init; }
    public bool EsFactura { get; init; }
    public decimal Valor { get; init; }
    public string? Emisor { get; init; }
    public string? EmisorRuc { get; init; }
    public string? EmisorTipo { get; init; }
    public string? NumeroFactura { get; init; }
    public string? ClaveAcceso { get; init; }
    public DateTime? FechaEmision { get; init; }
    public DateTime? FechaAtencion { get; init; }
    public string? Medico { get; init; }
    public string? Especialidad { get; init; }
    public string? Resumen { get; init; }
    public string? PacienteCoincide { get; init; }
    public int? PacienteNumero { get; init; }
    public string? PacienteJustificacion { get; init; }
    public decimal? Descuentos { get; init; }
    public decimal? Servicio { get; init; }
    public string? Texto { get; init; }
}

/// <summary>Una línea de la factura con lo que dice el plan de ella.</summary>
public sealed class GastoDelCaso
{
    public int Numero { get; init; }
    public int DocId { get; init; }
    public string Descripcion { get; init; } = string.Empty;
    public string? Rubro { get; init; }
    public decimal? Cantidad { get; init; }
    public decimal? Valor { get; init; }
    public int? Pagina { get; init; }
    public string? CodigoBeneficio { get; set; }
    public int? NumeroProcedimiento { get; set; }
    public string? NombreLr05 { get; set; }
    public bool Ambigua { get; set; }
    public string? Correlacion { get; set; }
    public GastoEvaluado? Plan { get; set; }
}

public sealed class FacturaDelCaso
{
    public int DocId { get; init; }
    public string? Numero { get; init; }
    public string? Clave { get; init; }
    public string? Ruc { get; init; }
    public string? Emisor { get; init; }
    public DateTime? Fecha { get; init; }
    public decimal Valor { get; init; }
    public ResultadoSri? Sri { get; set; }
    public IReadOnlyList<ConsultasDirectasPortal.ConvenioDelEmisor>? Convenios { get; set; }
}

public sealed record PasajeDelContrato(string Tema, string? Documento, string? Anexo, string? Clausula,
                                       string? Numeral, int? Pagina, string Texto, string? Aviso);

public sealed class DatosDelCasoPortal
{
    public string Huella { get; init; } = string.Empty;
    public DateTime PreparadoEn { get; init; } = DateTime.UtcNow;
    public double Segundos { get; set; }

    public FichaAfiliado? Ficha { get; set; }
    public List<DocumentoDelCaso> Documentos { get; init; } = new();
    public List<GastoDelCaso> Gastos { get; init; } = new();
    public List<(int DocId, string Codigo, string? Descripcion)> Diagnosticos { get; init; } = new();
    public List<FacturaDelCaso> Facturas { get; init; } = new();

    public VeredictoFacturaRepetida? Repetida { get; set; }
    public List<ConsultasDirectasPortal.SobreParecido> SobresParecidos { get; set; } = new();

    public List<string> DocumentosDelPlan { get; set; } = new();
    public List<PasajeDelContrato> Pasajes { get; set; } = new();

    /// <summary>Lo que no se pudo comprobar. Con algo aquí no se liquida en automático.</summary>
    public ConcurrentBag<string> NoSePudo { get; } = new();
}

public sealed class PreparadorPortal
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IMemoryCache _cache;
    private readonly ProgresoPortal _progreso;
    private readonly IConfiguration _config;
    private readonly ILoggerFactory _logs;
    private readonly ILogger<PreparadorPortal> _log;

    private static readonly ConcurrentDictionary<string, Lazy<Task<DatosDelCasoPortal>>> EnCurso = new();

    // La homologación al catálogo Lr05 lee por la cadena SaludProcedimientos, que en
    // web-nexus-aud NO existe: falla siempre y ningún gasto llega con su beneficio, así
    // que el porcentaje del plan no salía nunca (medido: 0 de 7 procedimientos con
    // beneficio desde septiembre). Las consultas van con el nombre de la base completo
    // (Salud.dbo.Lr05Procedimientos) y la cadena SaludReclamos llega al mismo servidor:
    // el portal usa su PROPIA instancia apuntando ahí. Con caché propia a propósito: si
    // compartiera la del resto, la clasificación de Auditoría empezaría a homologar de
    // rebote y cambiaría su resultado sin que nadie lo decidiera.
    private static readonly MemoryCache CacheHomologacion = new(new MemoryCacheOptions());
    private IHomologadorProcedimientos? _homologador;

    public PreparadorPortal(IServiceScopeFactory scopes, IMemoryCache cache, ProgresoPortal progreso,
                            IConfiguration config, ILoggerFactory logs)
    {
        _scopes = scopes; _cache = cache; _progreso = progreso; _config = config; _logs = logs;
        _log = logs.CreateLogger<PreparadorPortal>();
    }

    private IHomologadorProcedimientos Homologador()
    {
        if (_homologador != null) return _homologador;
        var cfg = _config;
        if (string.IsNullOrWhiteSpace(_config.GetConnectionString("SaludProcedimientos"))
            && !string.IsNullOrWhiteSpace(_config.GetConnectionString("SaludReclamos")))
        {
            cfg = new ConfigurationBuilder()
                .AddConfiguration(_config)
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:SaludProcedimientos"] = _config.GetConnectionString("SaludReclamos")
                })
                .Build();
        }
        return _homologador = new HomologadorProcedimientos(cfg, CacheHomologacion,
            _logs.CreateLogger<HomologadorProcedimientos>());
    }

    private static string Llave(Guid caso, string huella) => $"portal:datos:{caso}:{huella}";

    /// <summary>
    /// Lo que identifica el estado del caso: si cambia, lo preparado deja de valer.
    /// Documentos, su última lectura y a quién va dirigido el reembolso.
    /// </summary>
    public static async Task<string?> HuellaAsync(OCRDbContext db, Guid caso, CancellationToken ct)
    {
        var sol = await db.SolicitudCliente.AsNoTracking()
            .Where(s => s.CaseCode == caso)
            .Select(s => new { s.NumeroPersona, s.NumeroContrato, s.CodigoPlan })
            .FirstOrDefaultAsync(ct);
        if (sol == null) return null;

        var docs = await db.DataFile.AsNoTracking()
            .Where(d => d.CaseCode == caso).OrderBy(d => d.Id).Select(d => d.Id).ToListAsync(ct);
        var lect = await db.DocumentoClasificacion.AsNoTracking()
            .Where(c => c.DataFileNavigation.CaseCode == caso && c.IsCurrent)
            .Select(c => new { c.DataFileId, c.CreatedDate }).ToListAsync(ct);

        var sb = new StringBuilder();
        sb.Append(sol.NumeroContrato).Append('|').Append(sol.CodigoPlan).Append('|').Append(sol.NumeroPersona).Append('|');
        sb.Append(string.Join(",", docs)).Append('|');
        foreach (var l in lect.OrderBy(x => x.DataFileId))
            sb.Append(l.DataFileId).Append(':').Append(l.CreatedDate.Ticks).Append(',');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..16];
    }

    /// <summary>Lanza la preparación sin esperarla. Si ya está hecha o en curso, no hace nada.</summary>
    public void Precalentar(Guid caso)
    {
        _ = Task.Run(async () =>
        {
            try { await ObtenerAsync(caso, CancellationToken.None); }
            catch (Exception ex) { _log.LogWarning(ex, "[Portal] No se pudo preparar por adelantado el caso {Caso}", caso); }
        });
    }

    /// <summary>
    /// Lo que no depende de los documentos y es lo más lento, sin esperar: el contrato
    /// de Armonix (se baja de M-Files) y el catálogo de prestaciones Lr05 (37 mil
    /// filas). Se lanza al elegir el plan, mientras el afiliado busca sus papeles.
    /// </summary>
    public void PrecalentarContrato(Guid caso)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var scope = _scopes.CreateScope();
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                await scope.ServiceProvider.GetRequiredService<IContratoArmonixService>().PrecalentarAsync(caso, cts.Token);
            }
            catch (Exception ex) { _log.LogWarning(ex, "[Portal] No se pudo adelantar el contrato del caso {Caso}", caso); }
        });
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                await Homologador().HomologarAsync("consulta medica", cts.Token);
            }
            catch (Exception ex) { _log.LogWarning(ex, "[Portal] No se pudo adelantar el catálogo de prestaciones"); }
        });
    }

    /// <summary>
    /// Los datos del caso. Si ya se prepararon para el estado actual, salen de memoria;
    /// si se están preparando, se espera a esa misma preparación en vez de repetirla.
    /// El token solo corta la ESPERA: la preparación sigue y queda para la próxima vez.
    /// </summary>
    public async Task<DatosDelCasoPortal?> ObtenerAsync(Guid caso, CancellationToken ct)
    {
        string? huella;
        using (var scope = _scopes.CreateScope())
            huella = await HuellaAsync(scope.ServiceProvider.GetRequiredService<OCRDbContext>(), caso, ct);
        if (huella == null) return null;

        var llave = Llave(caso, huella);
        if (_cache.TryGetValue(llave, out DatosDelCasoPortal? listos) && listos != null) return listos;

        var tarea = EnCurso.GetOrAdd(llave, k => new Lazy<Task<DatosDelCasoPortal>>(() => Task.Run(async () =>
        {
            try
            {
                var d = await PrepararAsync(caso, huella);
                _cache.Set(llave, d, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(40) });
                return d;
            }
            finally { EnCurso.TryRemove(llave, out _); }
        })));

        return await tarea.Value.WaitAsync(ct);
    }

    // ─────────────────────────────────────────────────────────────────────
    // La preparación
    // ─────────────────────────────────────────────────────────────────────

    private async Task<DatosDelCasoPortal> PrepararAsync(Guid caso, string huella)
    {
        var reloj = Stopwatch.StartNew();
        _progreso.Empezar(caso);
        var pre = "p" + huella[..6] + ":";   // ids nuevos por corrida: el componente deduplica por id

        // Sin token de la petición: esto puede correr en segundo plano mientras el
        // afiliado mira la pantalla. El tope lo pone cada consulta.
        var ct = CancellationToken.None;

        var datos = await LeerCasoAsync(caso, huella, ct);
        var sol = datos.Sol;
        var d = datos.Datos;

        // ── Todo a la vez ─────────────────────────────────────────────────
        var tFicha     = FichaAsync(caso, sol, d, pre);
        var tRepetida  = RepetidaAsync(caso, sol, d, pre);
        var tSri       = SriAsync(caso, d, pre);
        var tConvenio  = ConveniosAsync(caso, d, pre);
        var tSobres    = SobresAsync(caso, sol, d, pre);
        var tCobertura = CoberturaAsync(caso, sol, d, pre);
        var tContrato  = ContratoAsync(caso, d, pre);

        await Task.WhenAll(tFicha, tRepetida, tSri, tConvenio, tSobres, tCobertura, tContrato);

        d.Segundos = Math.Round(reloj.Elapsed.TotalSeconds, 1);
        _log.LogInformation("[Portal] Caso {Caso} preparado en {Seg}s (huella {Huella}; sin comprobar: {No})",
            caso, d.Segundos, huella, string.Join(", ", d.NoSePudo));
        return d;
    }

    private sealed record SolicitudLeida(string? NumeroContrato, string? CodigoProducto, string? CodigoRegion,
                                         string? CodigoPlan, string? ContratoJson, int? NumeroPersona,
                                         decimal? ValorPresentado);

    private async Task<(SolicitudLeida Sol, DatosDelCasoPortal Datos)> LeerCasoAsync(Guid caso, string huella, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OCRDbContext>();

        var s = await db.SolicitudCliente.AsNoTracking()
            .Where(x => x.CaseCode == caso)
            .Select(x => new SolicitudLeida(x.NumeroContrato, x.CodigoProducto, x.CodigoRegion, x.CodigoPlan,
                                            x.ContratoJson, x.NumeroPersona, x.ValorPresentado))
            .FirstAsync(ct);

        var clas = await db.DocumentoClasificacion.AsNoTracking()
            .Where(c => c.DataFileNavigation.CaseCode == caso && c.IsCurrent)
            .Select(c => new
            {
                c.DataFileId, c.TipoArchivo, c.TipoSoporte, c.EsFacturaValida, c.ValorTotal,
                c.EmisorNombre, c.EmisorRuc, c.EmisorTipo, c.NumeroFactura, c.ClaveAcceso, c.NumeroAutorizacion,
                c.FechaEmision, c.FechaAtencion, c.MedicoNombre, c.MedicoEspecialidad, c.ResumenSoporte,
                c.PacienteCoincide, c.PacienteNumeroPersona, c.PacienteJustificacion, c.Descuentos, c.ServicioValor
            }).ToListAsync(ct);

        var docs = await db.DataFile.AsNoTracking()
            .Where(f => f.CaseCode == caso).OrderBy(f => f.Id)
            .Select(f => new { f.Id, f.OriginalName, f.Text }).ToListAsync(ct);
        var ids = docs.Select(x => x.Id).ToList();

        var items = await db.DocumentoItem.AsNoTracking()
            .Where(i => ids.Contains(i.DataFileId))
            .OrderBy(i => i.DataFileId).ThenBy(i => i.Orden)
            .Select(i => new { i.DataFileId, i.Descripcion, i.TipoRubro, i.Cantidad, i.ValorTotal, i.PageNumber })
            .ToListAsync(ct);
        var procs = await db.DocumentoProcedimiento.AsNoTracking()
            .Where(x => ids.Contains(x.DataFileId))
            .Select(x => new { x.DataFileId, x.Descripcion, x.CodigoBeneficio, x.NumeroProcedimiento, x.NombreLr05, x.HomologacionAmbigua })
            .ToListAsync(ct);
        var dxs = await db.DocumentoDiagnostico.AsNoTracking()
            .Where(x => ids.Contains(x.DataFileId))
            .Select(x => new { x.DataFileId, x.Codigo, x.Descripcion }).ToListAsync(ct);

        var d = new DatosDelCasoPortal { Huella = huella };

        foreach (var f in docs)
        {
            var c = clas.FirstOrDefault(x => x.DataFileId == f.Id);
            d.Documentos.Add(new DocumentoDelCaso
            {
                DocId = f.Id, Nombre = f.OriginalName,
                Tipo = c?.TipoArchivo, Soporte = c?.TipoSoporte, EsFactura = c?.EsFacturaValida ?? false,
                Valor = c?.ValorTotal ?? 0m, Emisor = c?.EmisorNombre, EmisorRuc = c?.EmisorRuc, EmisorTipo = c?.EmisorTipo,
                NumeroFactura = c?.NumeroFactura,
                ClaveAcceso = !string.IsNullOrWhiteSpace(c?.ClaveAcceso) ? c!.ClaveAcceso : c?.NumeroAutorizacion,
                FechaEmision = c?.FechaEmision, FechaAtencion = c?.FechaAtencion,
                Medico = c?.MedicoNombre, Especialidad = c?.MedicoEspecialidad, Resumen = c?.ResumenSoporte,
                PacienteCoincide = c?.PacienteCoincide, PacienteNumero = c?.PacienteNumeroPersona,
                PacienteJustificacion = c?.PacienteJustificacion, Descuentos = c?.Descuentos, Servicio = c?.ServicioValor,
                Texto = f.Text
            });
        }

        foreach (var x in dxs.GroupBy(x => (x.DataFileId, (x.Codigo ?? "").Trim().ToUpperInvariant())).Select(g => g.First()))
            d.Diagnosticos.Add((x.DataFileId, x.Codigo, x.Descripcion));

        // Los gastos son las líneas de la factura. Si el clasificador ya dejó un
        // procedimiento homologado con la misma descripción, se aprovecha.
        var n = 0;
        foreach (var i in items)
        {
            var p = procs.FirstOrDefault(x => x.DataFileId == i.DataFileId
                                              && string.Equals(Plano(x.Descripcion), Plano(i.Descripcion), StringComparison.Ordinal)
                                              && !string.IsNullOrWhiteSpace(x.CodigoBeneficio));
            d.Gastos.Add(new GastoDelCaso
            {
                Numero = ++n, DocId = i.DataFileId, Descripcion = i.Descripcion, Rubro = i.TipoRubro,
                Cantidad = i.Cantidad, Valor = i.ValorTotal, Pagina = i.PageNumber,
                CodigoBeneficio = p?.CodigoBeneficio, NumeroProcedimiento = p?.NumeroProcedimiento,
                NombreLr05 = p?.NombreLr05, Ambigua = p?.HomologacionAmbigua == true
            });
        }

        // Una factura sin líneas leídas sigue siendo un gasto: entra por su total.
        foreach (var f in d.Documentos.Where(x => x.EsFactura && !d.Gastos.Any(g => g.DocId == x.DocId)))
            d.Gastos.Add(new GastoDelCaso
            {
                Numero = ++n, DocId = f.DocId,
                Descripcion = string.IsNullOrWhiteSpace(f.Resumen) ? $"Factura {f.NumeroFactura}" : f.Resumen!,
                Valor = f.Valor
            });

        foreach (var f in d.Documentos.Where(x => x.EsFactura))
            d.Facturas.Add(new FacturaDelCaso
            {
                DocId = f.DocId, Numero = f.NumeroFactura, Clave = SoloDigitos(f.ClaveAcceso),
                Ruc = RucDe(f), Emisor = f.Emisor, Fecha = f.FechaEmision, Valor = f.Valor
            });

        return (s, d);
    }

    /// <summary>El RUC del emisor: el leído, o el que va dentro de la clave (posiciones 11-23).</summary>
    private static string? RucDe(DocumentoDelCaso f)
    {
        var ruc = SoloDigitos(f.EmisorRuc);
        if (ruc is { Length: 13 }) return ruc;
        var clave = SoloDigitos(f.ClaveAcceso);
        return clave is { Length: 49 } ? clave.Substring(10, 13) : ruc;
    }

    private static string? SoloDigitos(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var d = new string(s.Where(char.IsDigit).ToArray());
        return d.Length == 0 ? null : d;
    }

    // ── Cada comprobación, con su tope y su línea de progreso ─────────────

    private async Task<T?> ConTope<T>(Func<CancellationToken, Task<T>> trabajo, int segundos, string que, Guid caso)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(segundos));
        try { return await trabajo(cts.Token); }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[Portal] Caso {Caso}: no se pudo {Que}", caso, que);
            return default;
        }
    }

    private async Task FichaAsync(Guid caso, SolicitudLeida sol, DatosDelCasoPortal d, string pre)
    {
        var reloj = Stopwatch.StartNew();
        var ficha = await ConTope(async ct =>
        {
            using var scope = _scopes.CreateScope();
            var svc = scope.ServiceProvider.GetRequiredService<FichaAfiliadoService>();
            return await svc.ResolverAsync(null, sol.NumeroContrato, sol.CodigoProducto, sol.CodigoRegion, sol.NumeroPersona, ct);
        }, 35, "leer la ficha del afiliado", caso);
        d.Ficha = ficha;

        // Frases CORTAS: el componente de progreso deja el resultado en una sola
        // línea y aprieta el título; una frase larga lo partía palabra por palabra.
        string resultado; string tono;
        if (ficha == null)
        {
            d.NoSePudo.Add("la ficha del contrato (vigencia, carencias y preexistencias)");
            (resultado, tono) = ("No se pudo consultar", "atencion");
        }
        else
            (resultado, tono) = ficha.ContratoVigente == false ? ("Contrato no vigente", "fallo")
                              : ficha.PacienteVigente == false ? ("Persona no activa", "fallo")
                              : ficha.CarenciaAmbCumplida == false ? ("En periodo de espera", "atencion")
                              : ficha.PacientePreexistencias.Count > 0 ? ("Vigente, con preexistencias", "atencion")
                              : ("Vigente", "ok");
        _progreso.Marcar(caso, pre + "ficha", "Revisando su contrato y su plan", resultado, tono, Seg(reloj));
    }

    private async Task RepetidaAsync(Guid caso, SolicitudLeida sol, DatosDelCasoPortal d, string pre)
    {
        if (d.Facturas.Count == 0) return;
        var reloj = Stopwatch.StartNew();
        var json = await ConTope(async ct =>
        {
            using var scope = _scopes.CreateScope();
            var svc = scope.ServiceProvider.GetRequiredService<IBuscadorFacturaRepetida>();
            return await svc.BuscarAsync(d.Facturas.Select(f => (f.Numero, f.Clave)), ct);
        }, 25, "buscar la factura en reclamos anteriores", caso);

        var clavesValidas = d.Facturas.Count(f => f.Clave is { Length: 49 });
        if (json == null && clavesValidas > 0)
        {
            d.NoSePudo.Add("si la factura ya se presentó en otro reclamo");
            _progreso.Marcar(caso, pre + "repetida", "Comprobando que esa factura no se haya pagado antes",
                "No se pudo consultar", "atencion", Seg(reloj));
            return;
        }

        d.Repetida = FacturaRepetida.Juzgar(json, sol.NumeroContrato);
        var (res, tono) = d.Repetida.Bloquea
            ? ("Ya consta en otro reclamo", "fallo")
            : d.Repetida.Posibles.Count > 0
                ? ("Posible duplicado", "atencion")
                : clavesValidas == 0
                    ? ("Sin clave de acceso legible", "atencion")
                    : ("No consta pagada antes", "ok");
        if (clavesValidas == 0) d.NoSePudo.Add("si la factura ya se presentó (no tiene clave de acceso legible)");
        _progreso.Marcar(caso, pre + "repetida", "Comprobando que esa factura no se haya pagado antes", res, tono, Seg(reloj));
    }

    private async Task SriAsync(Guid caso, DatosDelCasoPortal d, string pre)
    {
        var claves = d.Facturas.Where(f => f.Clave is { Length: 49 }).Select(f => f.Clave!).Distinct().ToList();
        if (claves.Count == 0) return;
        var reloj = Stopwatch.StartNew();
        var res = await ConTope(async ct =>
        {
            using var scope = _scopes.CreateScope();
            var svc = scope.ServiceProvider.GetRequiredService<IVerificadorSri>();
            return await svc.ComprobarAsync(claves, ct);
        }, 45, "comprobar la factura en el SRI", caso);

        foreach (var f in d.Facturas)
            f.Sri = res?.FirstOrDefault(r => r.ClaveAcceso == f.Clave);

        string texto; string tono;
        if (res == null || res.Count == 0 || res.All(r => r.Estado == EstadoSri.NoSePudoComprobar))
        {
            d.NoSePudo.Add("la factura en el SRI");
            (texto, tono) = ("El SRI no respondió", "atencion");
        }
        else if (res.Any(r => r.Estado == EstadoSri.NoEncontrada))
            (texto, tono) = ("El SRI no la reconoce", "atencion");
        else
            (texto, tono) = (res.Count == 1 ? "Está autorizada" : "Todas autorizadas", "ok");
        _progreso.Marcar(caso, pre + "sri", "Comprobando su factura en el SRI", texto, tono, Seg(reloj));
    }

    private async Task ConveniosAsync(Guid caso, DatosDelCasoPortal d, string pre)
    {
        var rucs = d.Facturas.Select(f => f.Ruc).Where(r => r is { Length: >= 10 }).Distinct().ToList();
        if (rucs.Count == 0) return;
        var reloj = Stopwatch.StartNew();
        var porRuc = new Dictionary<string, IReadOnlyList<ConsultasDirectasPortal.ConvenioDelEmisor>?>();
        await Task.WhenAll(rucs.Select(async ruc =>
        {
            var lista = await ConTope(async ct =>
            {
                using var scope = _scopes.CreateScope();
                return await scope.ServiceProvider.GetRequiredService<ConsultasDirectasPortal>().ConvenioPorRucAsync(ruc, ct);
            }, 20, "consultar el convenio del prestador", caso);
            lock (porRuc) porRuc[ruc!] = lista;
        }));

        foreach (var f in d.Facturas)
            if (f.Ruc != null && porRuc.TryGetValue(f.Ruc, out var l)) f.Convenios = l;

        string texto; string tono;
        if (porRuc.Values.Any(v => v == null))
        {
            d.NoSePudo.Add("el convenio del prestador");
            (texto, tono) = ("No se pudo consultar", "atencion");
        }
        else if (d.Facturas.All(f => f.Convenios?.Any(c => c.Vigente) == true))
            (texto, tono) = ("Trabaja con Salud S.A.", "ok");
        else
            (texto, tono) = ("Sin convenio: aplica su plan", "neutro");
        _progreso.Marcar(caso, pre + "convenio", "Comprobando al prestador que le atendió", texto, tono, Seg(reloj));
    }

    private async Task SobresAsync(Guid caso, SolicitudLeida sol, DatosDelCasoPortal d, string pre)
    {
        var valor = d.Facturas.Sum(f => f.Valor);
        if (valor <= 0) valor = sol.ValorPresentado ?? 0m;
        if (valor <= 0) return;
        var lista = await ConTope(async ct =>
        {
            using var scope = _scopes.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<ConsultasDirectasPortal>()
                .SobresConElMismoValorAsync(sol.NumeroContrato, valor, ct);
        }, 20, "buscar sobres por el mismo valor", caso);
        if (lista == null) return;   // es solo un aviso: si no se pudo, no se anuncia nada
        d.SobresParecidos = lista.ToList();
        if (d.SobresParecidos.Count > 0)
            _progreso.Marcar(caso, pre + "sobres", "Revisando sus solicitudes anteriores",
                $"Otra por el mismo valor ({d.SobresParecidos[0].NumeroSobre})", "atencion");
    }

    private async Task CoberturaAsync(Guid caso, SolicitudLeida sol, DatosDelCasoPortal d, string pre)
    {
        if (d.Gastos.Count == 0) return;
        var reloj = Stopwatch.StartNew();
        var dxCodigos = d.Diagnosticos.Select(x => x.Codigo).Distinct().ToList();

        // Lo que el clasificador no homologó, se homologa aquí. El primero va solo:
        // carga el catálogo (37 mil filas, ~10 s en frío; normalmente ya está cargado
        // desde que eligió el plan). Los demás ya buscan en memoria y van a la vez,
        // igual que la correlación, que es un viaje a la base por gasto.
        var homologador = Homologador();
        var sinHomologar = d.Gastos.Where(g => string.IsNullOrWhiteSpace(g.CodigoBeneficio)).ToList();
        async Task Homologar(GastoDelCaso g)
        {
            var homo = await ConTope(ct => homologador.HomologarAsync(g.Descripcion, ct), 50, "homologar un gasto", caso);
            if (homo == null) return;
            g.CodigoBeneficio = homo.CodigoBeneficio;
            g.NumeroProcedimiento = homo.NumeroProcedimiento;
            g.NombreLr05 = homo.NombreLr05;
            g.Ambigua = homo.Ambigua;
        }
        if (sinHomologar.Count > 0)
        {
            await Homologar(sinHomologar[0]);
            await Task.WhenAll(sinHomologar.Skip(1).Select(Homologar));
        }

        if (dxCodigos.Count > 0)
            await Task.WhenAll(d.Gastos.Where(g => g.NumeroProcedimiento != null).Select(async g =>
            {
                var corr = await ConTope(ct => homologador.ValidarCorrelacionAsync(g.NumeroProcedimiento!.Value, g.CodigoBeneficio, dxCodigos, ct),
                                         20, "validar la correlación con el diagnóstico", caso);
                if (corr != null) g.Correlacion = corr.Explicacion;
            }));

        var evaluados = await ConTope(async ct =>
        {
            using var scope = _scopes.CreateScope();
            var svc = scope.ServiceProvider.GetRequiredService<IEvaluadorDeCobertura>();
            return await svc.EvaluarAsync(
                d.Gastos.Select(g => (g.Descripcion, g.Valor ?? 0m, g.CodigoBeneficio, g.NumeroProcedimiento, g.NombreLr05, g.Ambigua)),
                sol.CodigoPlan, ContratoLeido.Version(sol.ContratoJson), sol.CodigoProducto, ct);
        }, 25, "consultar la cobertura del plan", caso);

        if (evaluados != null)
            for (var i = 0; i < d.Gastos.Count && i < evaluados.Count; i++)
                d.Gastos[i].Plan = evaluados[i];

        var conPct = d.Gastos.Count(g => g.Plan?.PorcentajeDelPlan != null);
        string texto; string tono;
        if (evaluados == null)
        {
            d.NoSePudo.Add("la cobertura del plan para cada gasto");
            (texto, tono) = ("No se pudo consultar", "atencion");
        }
        else if (conPct == d.Gastos.Count)
            (texto, tono) = (d.Gastos.Count == 1 ? "Tiene cobertura" : $"Los {conPct} con cobertura", "ok");
        else
        {
            d.NoSePudo.Add("el porcentaje del plan de algún gasto");
            (texto, tono) = ($"{conPct} de {d.Gastos.Count} identificados", "atencion");
        }
        _progreso.Marcar(caso, pre + "cobertura", "Consultando qué cubre su plan para cada gasto", texto, tono, Seg(reloj));
    }

    /// <summary>
    /// Las condiciones del contrato que vienen al caso, del documento de ARMONIX: es el
    /// que tiene el cliente. Se pregunta por lo que se facturó y por los temas que deciden
    /// siempre un reembolso (exclusiones, plazo, deducible, carencias).
    /// </summary>
    private async Task ContratoAsync(Guid caso, DatosDelCasoPortal d, string pre)
    {
        var reloj = Stopwatch.StartNew();
        var temas = new List<(string Tema, string Consulta)>
        {
            ("exclusiones", "que no cubre el contrato exclusiones"),
            ("reembolso", "reembolso documentos requisitos plazo presentacion"),
            ("deducible", "deducible copago coaseguro"),
            ("carencia", "carencia periodo de espera preexistencia"),
        };
        foreach (var g in d.Gastos.Take(6))
        {
            var palabras = string.Join(' ', Plano(g.NombreLr05 ?? g.Descripcion).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 3).Take(4));
            if (palabras.Length > 0 && temas.All(t => t.Consulta != palabras)) temas.Add(("gasto " + g.Numero, palabras.ToLowerInvariant()));
        }

        var ok = await ConTope(async ct =>
        {
            using var scope = _scopes.CreateScope();
            var svc = scope.ServiceProvider.GetRequiredService<IContratoArmonixService>();
            var docs = await svc.DocumentosAsync(caso, ct);
            d.DocumentosDelPlan = docs.Select(x => x.Nombre).ToList();
            if (docs.Count == 0) return true;

            var vistos = new HashSet<string>();
            foreach (var (tema, consulta) in temas)
            {
                var json = await svc.BuscarJsonAsync(caso, consulta, null, ct);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("fragmentos", out var frs) || frs.ValueKind != JsonValueKind.Array) continue;
                foreach (var f in frs.EnumerateArray().Take(tema.StartsWith("gasto") ? 2 : 3))
                {
                    string? S(string p) => f.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                    var texto = S("textoLiteral");
                    if (string.IsNullOrWhiteSpace(texto) || !vistos.Add(texto)) continue;
                    int? pag = f.TryGetProperty("pagina", out var pg) && pg.ValueKind == JsonValueKind.Number ? pg.GetInt32() : null;
                    d.Pasajes.Add(new PasajeDelContrato(tema, S("documento"), S("anexo"), S("clausula"), S("numeral"), pag, texto!, S("aviso")));
                }
            }
            return true;
        }, 60, "leer las condiciones del contrato", caso);

        string texto2; string tono;
        if (!ok)
        {
            d.NoSePudo.Add("las condiciones del contrato en Armonix");
            (texto2, tono) = ("No se pudo abrir", "atencion");
        }
        else if (d.DocumentosDelPlan.Count == 0)
        {
            d.NoSePudo.Add("las condiciones del contrato (su plan no tiene documento en Armonix)");
            (texto2, tono) = ("Su plan no tiene documento", "atencion");
        }
        else
            (texto2, tono) = (d.Pasajes.Count == 0 ? "Nada específico" : $"{d.Pasajes.Count} cláusulas aplican", "ok");
        _progreso.Marcar(caso, pre + "contrato", "Leyendo las condiciones de su contrato", texto2, tono, Seg(reloj));
    }

    private static double Seg(Stopwatch r) => Math.Round(r.Elapsed.TotalSeconds, 1);

    /// <summary>Mayúsculas, sin tildes ni signos: para emparejar textos del mismo OCR.</summary>
    public static string Plano(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) return string.Empty;
        var sb = new StringBuilder();
        foreach (var c in texto.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToUpperInvariant(c));
            else if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
        }
        return sb.ToString().Trim();
    }
}
