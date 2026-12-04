namespace app_ocr_ai_models.Services.TipoReembolso;

// =============================================================================
// Clasificador de TIPO DE REEMBOLSO (Ambulatorio, Hospitalario, Hospital del día, HH, Mixto, Onco).
// Tablas del script Data/Migrations/SQL/TipoReembolso01_Tablas.sql, en la base de Identity (DefaultConnection):
// en producción es db-nexus-aud y en local es LocalDB, así que probar no escribe en producción.
// Todo lo que decide el motor (montos, listas, reglas) vive en tablas para que se mantenga sin publicar.
// =============================================================================

/// <summary>Una de las 6 categorías y cómo se llama en el campo «Tipo de Reembolso» de Zendesk.</summary>
public sealed class TipoReembolsoCategoria
{
    public string Codigo { get; set; } = null!;
    public string Nombre { get; set; } = null!;
    public string ValorZendesk { get; set; } = null!;
    public int Orden { get; set; }
    public bool Activa { get; set; }
}

/// <summary>Monto o umbral del embudo (MONTO_ZONA, PRECISION_MINIMA…).</summary>
public sealed class TipoReembolsoParametro
{
    public string Clave { get; set; } = null!;
    public string Valor { get; set; } = null!;
    public string? Descripcion { get; set; }
    public string? ModificadoPor { get; set; }
    public DateTime? Modificado { get; set; }
}

/// <summary>Un valor de una lista editable: DX_HH, DX_PARTO, DX_CANCER (prefijos), PRODUCTO_ONCO, FRASE (expresión del OCR).</summary>
public sealed class TipoReembolsoLista
{
    public int Id { get; set; }
    public string Lista { get; set; } = null!;
    public string Valor { get; set; } = null!;
    public string? Etiqueta { get; set; }
    public bool Activa { get; set; }
    public string? ModificadoPor { get; set; }
    public DateTime? Modificado { get; set; }
}

/// <summary>Regla del paso 2: si el sobre tiene TODAS las señales de <see cref="Senal"/> (separadas por « &amp; »), vota por <see cref="Categoria"/>.</summary>
public sealed class TipoReembolsoRegla
{
    public int Id { get; set; }
    public string Senal { get; set; } = null!;
    public string Categoria { get; set; } = null!;
    public int? Muestra { get; set; }
    public int? Aciertos { get; set; }
    public decimal? Precision { get; set; }
    public decimal? PrecisionMinima { get; set; }
    public string? Origen { get; set; }
    public bool Activa { get; set; }
    public string? Nota { get; set; }
    public string? ModificadoPor { get; set; }
    public DateTime? Modificado { get; set; }
}

/// <summary>Una evaluación de un sobre. Versionada: una sola vigente por sobre; las anteriores quedan como historia.</summary>
public sealed class TipoReembolsoEvaluacion
{
    public long Id { get; set; }
    public string NumeroSobre { get; set; } = null!;
    public Guid? CaseCode { get; set; }
    public long? TicketZendesk { get; set; }
    public int Numero { get; set; }
    public bool Vigente { get; set; }
    /// <summary>Código de categoría; null = el motor no decide y queda para revisión.</summary>
    public string? Categoria { get; set; }
    public string Paso { get; set; } = null!;
    public string? Explicacion { get; set; }
    public string? EvidenciaJson { get; set; }
    public string Huella { get; set; } = null!;
    public int VersionReglas { get; set; }
    public string VersionMotor { get; set; } = null!;
    /// <summary>AL_ABRIR | RECALIFICAR | LOTE.</summary>
    public string Origen { get; set; } = null!;
    public string? CategoriaZendesk { get; set; }
    public string? EvaluadoPor { get; set; }
    public DateTime FechaHora { get; set; }
}

/// <summary>Lo que confirma o corrige una persona sobre una evaluación. Es la verdad contra la que se mide el motor (y Zendesk).</summary>
public sealed class TipoReembolsoRevision
{
    public long Id { get; set; }
    public long EvaluacionId { get; set; }
    public string NumeroSobre { get; set; } = null!;
    public string Categoria { get; set; } = null!;
    public string? CategoriaMotor { get; set; }
    public string? CategoriaZendesk { get; set; }
    public string? Motivo { get; set; }
    public string Usuario { get; set; } = null!;
    public string? Nombre { get; set; }
    public DateTime FechaHora { get; set; }
}

/// <summary>Bitácora de los mantenedores.</summary>
public sealed class TipoReembolsoCambio
{
    public long Id { get; set; }
    public string Tabla { get; set; } = null!;
    public string Clave { get; set; } = null!;
    public string? Antes { get; set; }
    public string? Despues { get; set; }
    public string Usuario { get; set; } = null!;
    public DateTime FechaHora { get; set; }
}
