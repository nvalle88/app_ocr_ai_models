using System.Collections.Concurrent;

namespace app_ocr_ai_models.Services.Sobres;

// =============================================================================
// La lectura de los soportes de los sobres anteriores que empieza al ABRIR el cajón «Previos», antes de que el auditor busque:
// la primera búsqueda tardaba ~40 s (cada documento se baja de M-Files y los escaneados pasan por el OCR; medido el 30-oct-2026)
// y el auditor pasa ese tiempo mirando los sobres. Cuando pulsa «Buscar», lo leído ya está guardado y la búsqueda solo espera lo
// que falte (el mismo documento nunca se baja dos veces: comparten el guardado y su candado). Si nadie abre el cajón, no se lee.
// Una por caso; corre fuera del request (su propio scope por documento) y termina aunque el auditor cierre el cajón.
// =============================================================================
public sealed class PreparacionDocumentosPrevios
{
    /// <summary>Cuánto va: la pantalla lo pregunta cada 2 s mientras no termine.</summary>
    public sealed class Estado
    {
        private int _listos, _fallidos;
        private volatile bool _terminada;
        public int Total { get; init; }
        public int Listos => Volatile.Read(ref _listos);
        /// <summary>Los que M-Files u OCR no dieron: la búsqueda los vuelve a intentar.</summary>
        public int Fallidos => Volatile.Read(ref _fallidos);
        public bool Terminada => _terminada;
        public DateTime Inicio { get; } = DateTime.UtcNow;
        /// <summary>Qué es cada soporte ya leído («NA-…|2» → «Receta»): el cajón cambia «Soporte» por eso a medida que llega.</summary>
        public ConcurrentDictionary<string, string> Tipos { get; } = new(StringComparer.OrdinalIgnoreCase);
        internal void Listo(string documento, string tipo) { Tipos[documento] = tipo; Interlocked.Increment(ref _listos); }
        internal void Fallo() => Interlocked.Increment(ref _fallidos);
        internal void Terminar() => _terminada = true;
    }

    /// <summary>Una preparación terminada vale este tiempo; después, abrir el cajón la vuelve a correr (lo leído ya está guardado).</summary>
    private static readonly TimeSpan Vigencia = TimeSpan.FromMinutes(30);
    /// <summary>Tope de una preparación: los documentos que no alcance los lee la búsqueda.</summary>
    private static readonly TimeSpan Tope = TimeSpan.FromMinutes(4);

    private readonly ConcurrentDictionary<Guid, Estado> _estados = new();
    private readonly IServiceScopeFactory _scopes;
    private readonly IHostApplicationLifetime _vida;
    private readonly ILogger<PreparacionDocumentosPrevios> _log;

    public PreparacionDocumentosPrevios(IServiceScopeFactory scopes, IHostApplicationLifetime vida, ILogger<PreparacionDocumentosPrevios> log)
    {
        _scopes = scopes; _vida = vida; _log = log;
    }

    /// <summary>La preparación del caso, si hay una corriendo o terminada hace poco.</summary>
    public Estado? Ver(Guid caso) =>
        _estados.TryGetValue(caso, out var e) && !(e.Terminada && DateTime.UtcNow - e.Inicio > Vigencia) ? e : null;

    /// <summary>Empieza a leer <paramref name="docs"/> (una vez por caso: si ya hay una vigente, devuelve esa).</summary>
    public Estado Empezar(Guid caso, IReadOnlyList<(string Sobre, SoportePrevio Soporte)> docs)
    {
        foreach (var kv in _estados)
            if (kv.Value.Terminada && DateTime.UtcNow - kv.Value.Inicio > Vigencia) _estados.TryRemove(kv);
        var nuevo = new Estado { Total = docs.Count };
        var e = _estados.GetOrAdd(caso, nuevo);
        if (!ReferenceEquals(e, nuevo)) return e;
        _ = Task.Run(() => LeerAsync(caso, nuevo, docs));
        return nuevo;
    }

    private async Task LeerAsync(Guid caso, Estado e, IReadOnlyList<(string Sobre, SoportePrevio Soporte)> docs)
    {
        var reloj = System.Diagnostics.Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_vida.ApplicationStopping);
        cts.CancelAfter(Tope);
        using var cupo = new SemaphoreSlim(DocumentosPreviosService.LecturasALaVez);
        try
        {
            await Task.WhenAll(docs.Select(async x =>
            {
                await cupo.WaitAsync(cts.Token);
                try
                {
                    // Un scope por documento: el servicio es por request (su DbContext no admite dos consultas a la vez).
                    using var scope = _scopes.CreateScope();
                    var svc = scope.ServiceProvider.GetRequiredService<DocumentosPreviosService>();
                    if (await svc.PrepararAsync(x.Sobre, x.Soporte, cts.Token) is { } tipo) e.Listo(DocumentosPreviosService.ClaveDocumento(x.Sobre, x.Soporte), tipo);
                    else e.Fallo();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning(ex, "No se pudo preparar el soporte {N} del sobre {Sobre}.", x.Soporte.Posicion, x.Sobre);
                    e.Fallo();
                }
                finally { cupo.Release(); }
            }));
        }
        catch (OperationCanceledException) { /* el tope o la app que se apaga: lo que falte lo lee la búsqueda */ }
        finally
        {
            e.Terminar();
            _log.LogInformation("Sobres anteriores de {CaseCode}: preparados {Listos} de {Total} soportes en {Ms} ms ({Fallidos} sin leer).",
                caso, e.Listos, e.Total, reloj.ElapsedMilliseconds, e.Fallidos);
        }
    }
}
