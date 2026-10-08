using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;

namespace app_ocr_ai_models.Services.Portal;

/// <summary>
/// Lo que el paso propio del portal va comprobando, para enseñarlo MIENTRAS corre.
///
/// El paso trae los datos del caso en paralelo (ficha, convenio, SRI, factura pagada…) y
/// después llama al modelo. Sin esto el afiliado veía un rótulo fijo durante un minuto. Cada
/// comprobación se anuncia cuando TERMINA, con su resultado: el componente de progreso no
/// actualiza una línea ya pintada (deduplica por id), así que no se anuncia «comprobando…».
///
/// Vive en memoria y por caso; el endpoint Progreso del portal lo devuelve junto a lo que
/// registran las tools.
/// </summary>
public sealed class ProgresoPortal
{
    public sealed record Avance(string Id, int Orden, string Que, string? Resultado, string Tono, double? Segundos);

    private readonly IMemoryCache _cache;
    public ProgresoPortal(IMemoryCache cache) => _cache = cache;

    private sealed class Registro
    {
        public readonly ConcurrentDictionary<string, Avance> Avances = new();
        public int Siguiente;
    }

    private static string Llave(Guid caso) => "portal:avance:" + caso;

    private Registro Del(Guid caso) =>
        _cache.GetOrCreate(Llave(caso), e => { e.SlidingExpiration = TimeSpan.FromMinutes(30); return new Registro(); })!;

    /// <summary>Empieza una corrida nueva: lo de la anterior ya no aplica.</summary>
    public void Empezar(Guid caso) =>
        _cache.Set(Llave(caso), new Registro(), new MemoryCacheEntryOptions { SlidingExpiration = TimeSpan.FromMinutes(30) });

    /// <param name="tono">ok | atencion | fallo | neutro (los del componente st-progreso).</param>
    public void Marcar(Guid caso, string id, string que, string? resultado = null, string tono = "neutro", double? segundos = null)
    {
        var r = Del(caso);
        var orden = Interlocked.Increment(ref r.Siguiente);
        r.Avances.TryAdd(id, new Avance(id, orden, que, resultado, tono, segundos));
    }

    public IReadOnlyList<Avance> Leer(Guid caso) =>
        _cache.TryGetValue(Llave(caso), out Registro? r) && r != null
            ? r.Avances.Values.OrderBy(a => a.Orden).ToList()
            : Array.Empty<Avance>();
}
