namespace app_tramites.Services.Ai;

// ============================================================
// Qué modelo de Claude usa cada agente.
//
// Hasta el 7-oct-2026 el modelo estaba fijo en ClaudeCompletionService ("claude-opus-4-8") y la columna
// Agent.ModelId no se leía. Ahora cada llamada usa el modelo de SU agente (Mantenedores › Agentes); sin modelo,
// Opus como siempre. En el recurso de Azure Foundry (yvall-mr1pokp6-eastus2) hay dos despliegues con la misma
// dirección y la misma clave: el nombre del despliegue es lo único que cambia en la petición.
// ============================================================

/// <summary>Un modelo de Claude desplegado en Azure Foundry y su precio de lista (US$ por millón de tokens).</summary>
public sealed class ModeloClaude
{
    /// <summary>El nombre del DESPLIEGUE en Azure (lo que va en "model" de la petición).</summary>
    public string Id { get; set; } = "";
    public string Nombre { get; set; } = "";
    public decimal Entrada { get; set; }
    public decimal Salida { get; set; }
    public decimal LecturaCache { get; set; }
    public decimal EscrituraCache { get; set; }
}

public static class ModelosClaude
{
    public const string PorDefecto = "claude-opus-4-8";

    /// <summary>
    /// Los desplegados al 7-oct-2026. Opus: precio comprobado contra la factura de Azure (cuadra al centavo).
    /// Sonnet 4.6: precio de lista de Anthropic, a confirmar con la factura en cuanto se use.
    /// Se puede reemplazar con la sección Claude:Modelos de la configuración.
    /// </summary>
    public static readonly IReadOnlyList<ModeloClaude> Desplegados = new[]
    {
        new ModeloClaude { Id = "claude-opus-4-8", Nombre = "Claude Opus 4.8", Entrada = 5m, Salida = 25m, LecturaCache = 0.50m, EscrituraCache = 6.25m },
        new ModeloClaude { Id = "claude-sonnet-4-6-gt", Nombre = "Claude Sonnet 4.6", Entrada = 3m, Salida = 15m, LecturaCache = 0.30m, EscrituraCache = 3.75m },
    };

    public static IReadOnlyList<ModeloClaude> Catalogo(IConfiguration? config)
    {
        var deConfig = config?.GetSection("Claude:Modelos").Get<List<ModeloClaude>>();
        return deConfig is { Count: > 0 } ? deConfig : Desplegados;
    }

    /// <summary>El modelo que va en la petición: el del agente, o Opus si no tiene.</summary>
    public static string Resolver(string? modelo) => string.IsNullOrWhiteSpace(modelo) ? PorDefecto : modelo.Trim();

    /// <summary>El precio de un modelo (el de Opus si no se conoce: es lo que se usó siempre).</summary>
    public static ModeloClaude Precio(IReadOnlyList<ModeloClaude> catalogo, string? modelo)
    {
        var id = Resolver(modelo);
        return catalogo.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
               ?? catalogo.FirstOrDefault(m => m.Id == PorDefecto) ?? Desplegados[0];
    }

    public static string Nombre(IReadOnlyList<ModeloClaude> catalogo, string? modelo)
    {
        var id = Resolver(modelo);
        return catalogo.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))?.Nombre ?? id;
    }
}
