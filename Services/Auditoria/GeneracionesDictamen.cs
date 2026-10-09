using System.Collections.Concurrent;
using System.Security.Claims;
using System.Threading.Channels;

namespace app_ocr_ai_models.Services.Auditoria;

// ============================================================
// El dictamen se genera EN EL SERVIDOR, desligado de la pantalla.
//
// Antes la generación vivía dentro del request: si el auditor cerraba o recargaba la pantalla, se cortaba a
// mitad, y lo que Claude ya había trabajado se cobraba igual sin dejar dictamen. Medido del 28-sep al
// 6-oct-2026: 32 generaciones cortadas (5 a 18 consultas cada una), y en 23 de ellas el MISMO caso se volvió
// a lanzar en menos de 2 minutos — el 6-oct a las 21:06, 13 cortes en solo 3 casos.
//
// Ahora: una sola generación a la vez por caso; quien la pide de nuevo se engancha a la que corre. La
// pantalla solo SIGUE el avance (y lo retoma si se reconecta); cerrar la pantalla ya no corta nada.
// La aplicación corre en una sola instancia (P1v3), así que el registro en memoria alcanza.
// ============================================================

/// <summary>Una generación de dictamen: sus eventos (para quien se conecte tarde) y quiénes la siguen.</summary>
public sealed class GeneracionDictamen
{
    private readonly object _l = new();
    private readonly List<(string Evento, object Datos)> _eventos = new();
    private readonly List<Channel<(string Evento, object Datos)>> _seguidores = new();
    private readonly TaskCompletionSource<string?> _fin = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public GeneracionDictamen(Guid caseCode, string? usuario) { CaseCode = caseCode; Usuario = usuario; }

    public Guid CaseCode { get; }
    public string? Usuario { get; }
    public DateTime Inicio { get; } = DateTime.UtcNow;
    public DateTime? Fin { get; private set; }
    /// <summary>Null si salió bien; el mensaje para el auditor si no.</summary>
    public string? Error { get; private set; }
    public bool Terminada => Fin != null;

    /// <summary>Termina cuando termina la generación; devuelve el error o null.</summary>
    public Task<string?> Terminado => _fin.Task;

    public void Publicar(string evento, object datos)
    {
        lock (_l)
        {
            if (Terminada) return;
            _eventos.Add((evento, datos));
            foreach (var s in _seguidores) s.Writer.TryWrite((evento, datos));
        }
    }

    /// <summary>Cierra la generación: publica «done» o «error» y suelta a quienes la seguían.</summary>
    public void Terminar(string? error)
    {
        lock (_l)
        {
            if (Terminada) return;
            var final = error == null ? ("done", (object)new { }) : ("error", (object)new { mensaje = error });
            _eventos.Add(final);
            foreach (var s in _seguidores) { s.Writer.TryWrite(final); s.Writer.TryComplete(); }
            _seguidores.Clear();
            Error = error;
            Fin = DateTime.UtcNow;
        }
        _fin.TrySetResult(error);
    }

    /// <summary>Todo lo que pasó hasta ahora y lo que venga, hasta que termine (quien llega tarde no se pierde nada).</summary>
    public ChannelReader<(string Evento, object Datos)> Seguir()
    {
        var c = Channel.CreateUnbounded<(string Evento, object Datos)>(new UnboundedChannelOptions { SingleReader = true });
        lock (_l)
        {
            foreach (var e in _eventos) c.Writer.TryWrite(e);
            if (Terminada) c.Writer.TryComplete(); else _seguidores.Add(c);
        }
        return c.Reader;
    }

    /// <summary>Quien deja de seguir (cerró la pantalla) se quita; la generación sigue.</summary>
    public void DejarDeSeguir(ChannelReader<(string Evento, object Datos)> lector)
    {
        lock (_l) _seguidores.RemoveAll(s => s.Reader == lector);
    }
}

/// <summary>Las generaciones de dictamen en curso (una por caso), corriendo en segundo plano.</summary>
public sealed class GeneracionesDictamen
{
    /// <summary>
    /// Genera el dictamen con los servicios de un scope propio. Devuelve null si salió bien o el mensaje de error.
    /// <c>emitir(evento, datos)</c> publica el avance: «paso» (el paso, el texto y los datos de la consulta) y «respuesta».
    /// </summary>
    public delegate Task<string?> Generador(IServiceProvider servicios, ClaimsPrincipal usuario, Guid caseCode, string? codigoPlan,
                                             Func<string, object, Task> emitir, CancellationToken ct);

    /// <summary>Cuánto se recuerda una generación terminada, para la pantalla que se reconecta después.</summary>
    public static readonly TimeSpan Retencion = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<Guid, GeneracionDictamen> _porCaso = new();
    private readonly object _l = new();
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<GeneracionesDictamen> _log;
    private readonly CancellationToken _apagado;

    public GeneracionesDictamen(IServiceScopeFactory scopes, IHostApplicationLifetime vida, ILogger<GeneracionesDictamen> log)
    {
        _scopes = scopes; _log = log; _apagado = vida.ApplicationStopping;
    }

    /// <summary>La última generación del caso (en curso o terminada hace poco), o null.</summary>
    public GeneracionDictamen? Ultima(Guid caseCode) => _porCaso.TryGetValue(caseCode, out var g) ? g : null;

    public GeneracionDictamen? EnCurso(Guid caseCode) => Ultima(caseCode) is { Terminada: false } g ? g : null;

    /// <summary>Los casos con un dictamen generándose ahora (para marcarlos en las listas).</summary>
    public HashSet<Guid> CasosEnCurso() => _porCaso.Values.Where(g => !g.Terminada).Select(g => g.CaseCode).ToHashSet();

    /// <summary>
    /// Arranca la generación del caso, o devuelve la que ya corre (Nueva = false): nunca dos a la vez por caso.
    /// </summary>
    public (GeneracionDictamen Generacion, bool Nueva) Iniciar(Guid caseCode, string? codigoPlan, ClaimsPrincipal usuario, Generador generar)
    {
        GeneracionDictamen g;
        lock (_l)
        {
            if (EnCurso(caseCode) is { } ya) return (ya, false);
            g = new GeneracionDictamen(caseCode, usuario.Identity?.Name);
            _porCaso[caseCode] = g;
        }
        g.Publicar("paso", new { paso = 0, texto = "Conectado. Preparando el caso" });
        // Nada del request (su HttpContext) viaja al hilo de fondo: el request termina antes que la generación.
        using (ExecutionContext.SuppressFlow())
            _ = Task.Run(() => CorrerAsync(g, codigoPlan, usuario, generar));
        Limpiar();
        return (g, true);
    }

    private async Task CorrerAsync(GeneracionDictamen g, string? codigoPlan, ClaimsPrincipal usuario, Generador generar)
    {
        string? error;
        try
        {
            using var scope = _scopes.CreateScope();
            error = await generar(scope.ServiceProvider, usuario, g.CaseCode, codigoPlan,
                (evento, datos) => { g.Publicar(evento, datos); return Task.CompletedTask; }, _apagado);
        }
        catch (OperationCanceledException) when (_apagado.IsCancellationRequested)
        {
            error = "Se reinició el servidor mientras se generaba el dictamen: vuelve a generarlo.";
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "[Dictamen] La generación en segundo plano del caso {CaseCode} falló.", g.CaseCode);
            error = "Error al generar la auditoría: " + ex.Message;
        }
        g.Terminar(error);
    }

    private void Limpiar()
    {
        var limite = DateTime.UtcNow - Retencion;
        foreach (var kv in _porCaso)
            if (kv.Value.Fin is { } fin && fin < limite) _porCaso.TryRemove(kv);
    }
}
