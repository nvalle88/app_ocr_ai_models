namespace app_ocr_ai_models.Services.Atencion;

// =============================================================================
// ATENCIÓN AL CLIENTE — lo que le cubre su plan de la prestación que busca en el tarifario, para contestar la pregunta que
// sigue al precio: «¿y cuánto pago yo?».
//
// El porcentaje y las reglas (deducible, tope, carencia) son los de la herramienta «porcentaje_por_beneficio» del chat del
// cliente. Lo que pagaría es una REFERENCIA con la regla simple: primero lo que le falta del deducible (si aplica) y del resto
// el porcentaje que no se cubre. La liquidación real (api-liquidaciones, ObtenerPorcentajeCobertura) tiene más ramas
// —coordinación de beneficios, convenio aliado, castigo por nivel, topes por prestación— y es la que decide: por eso la
// pantalla lo dice «aproximado» y no se usa para nada más.
// =============================================================================
public sealed class CoberturaTarifa
{
    /// <summary>La prestación del catálogo que se reconoció («RESONANCIA MAGNETICA DE RODILLA»), si se reconoció entera.</summary>
    public string? Prestacion { get; init; }
    /// <summary>El beneficio con que se mira el porcentaje (Imagen, Laboratorio clínico…).</summary>
    public string? Beneficio { get; init; }
    public string? CodigoBeneficio { get; init; }
    public decimal? Con { get; init; }
    public decimal? Sin { get; init; }
    /// <summary>«si», «no» o «solo fuera de su red».</summary>
    public string? Deducible { get; init; }
    /// <summary>La frase de la consulta: «Con un prestador en convenio le cubre el 80 %, sin convenio el 60 %. Primero se descuenta…».</summary>
    public string? Frase { get; init; }
    public string? Alerta { get; init; }
    public decimal? TopeAnual { get; init; }
    public int? CarenciaDias { get; init; }
    /// <summary>El deducible ambulatorio del año y lo que le falta (null si no se pudo leer).</summary>
    public decimal? DeducibleMonto { get; init; }
    public decimal? DeducibleFalta { get; init; }
    /// <summary>Desde cuándo está en el contrato (para saber si la carencia de esta prestación ya pasó).</summary>
    public DateTime? Incluido { get; init; }

    /// <summary>El día en que termina la carencia de esta prestación, si tiene carencia y se sabe desde cuándo está.</summary>
    public DateTime? FinCarencia => CarenciaDias is int d && d > 0 && Incluido is DateTime i ? i.Date.AddDays(d) : null;
    public bool EnCarencia => FinCarencia is DateTime f && DateTime.Today < f;

    /// <summary>Hay números que se pueden decir: los dos porcentajes y ninguna alerta de valor mal cargado.</summary>
    public bool HayNumeros => Con is not null && Sin is not null && (Con > 0 || Sin > 0)
                              && (Alerta == null || Alerta.StartsWith("El plan trae dos", StringComparison.OrdinalIgnoreCase));

    public bool NoCubre => Con == 0 && Sin == 0;

    public bool AplicaDeducible(bool enRed) =>
        string.Equals(Deducible, "si", StringComparison.OrdinalIgnoreCase)
        || (string.Equals(Deducible, "solo fuera de su red", StringComparison.OrdinalIgnoreCase) && !enRed);

    /// <summary>Lo que pagaría el cliente de ese precio, aproximado. Null si falta un dato para decirlo (no se inventa).</summary>
    public decimal? Paga(decimal precio, bool enConvenio, bool enRed)
    {
        if (!HayNumeros || precio <= 0) return null;
        if (EnCarencia) return precio;   // en carencia no se le cubre todavía
        var pct = enConvenio ? Con!.Value : Sin!.Value;
        if (pct < 0 || pct > 100) return null;
        decimal falta = 0;
        if (AplicaDeducible(enRed))
        {
            if (DeducibleFalta is not decimal f) return null;
            falta = Math.Max(0, f);
        }
        var deducible = Math.Min(precio, falta);
        return Math.Round(deducible + (precio - deducible) * (100 - pct) / 100, 2);
    }

    /// <summary>De lo que pagaría, cuánto es por el deducible (para explicarlo).</summary>
    public decimal PorDeducible(decimal precio, bool enRed) =>
        AplicaDeducible(enRed) && DeducibleFalta is decimal f ? Math.Min(precio, Math.Max(0, f)) : 0;
}
