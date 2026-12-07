namespace app_ocr_ai_models.Services.TipoReembolso;

/// <summary>
/// Freno de una corrida: si fallan <see cref="Seguidos"/> sobres seguidos en el mismo paso (Zendesk o el OCR caídos, el
/// broker sin VPN…), la corrida se detiene sola y dice por qué, en vez de seguir insistiendo contra un servicio caído.
/// Los sobres que no alcanzó a tocar quedan pendientes para la corrida siguiente. Se usa desde varias tareas a la vez.
/// </summary>
public sealed class FrenoCorrida
{
    public const int Seguidos = 5;

    private readonly object _lock = new();
    private string? _paso;
    private int _n;

    /// <summary>Por qué se detuvo (null mientras no se haya detenido).</summary>
    public string? Motivo { get; private set; }

    public bool Detenida { get { lock (_lock) return Motivo != null; } }

    /// <summary>
    /// Anota cómo terminó un sobre: <paramref name="pasoError"/> null si salió bien. Devuelve true si la corrida tiene que
    /// detenerse.
    /// </summary>
    public bool Registrar(string? pasoError, string? mensaje)
    {
        lock (_lock)
        {
            if (pasoError is null) { _paso = null; _n = 0; return Motivo != null; }
            if (pasoError == _paso) _n++; else { _paso = pasoError; _n = 1; }
            if (_n >= Seguidos && Motivo is null)
                Motivo = $"Se detuvo sola: {Seguidos} sobres seguidos fallaron al {PasosError.Nombre(pasoError).ToLowerInvariant()}. " +
                         $"Último error: {mensaje}";
            return Motivo != null;
        }
    }
}
