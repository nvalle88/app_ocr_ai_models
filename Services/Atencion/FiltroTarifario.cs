namespace app_ocr_ai_models.Services.Atencion;

// =============================================================================
// ATENCIÓN AL CLIENTE — los filtros del tarifario: todo lo que trae el tarifario, no solo prestación, servicio y ciudad.
// Los combos son de selección múltiple (varias ciudades, varios prestadores…); la consulta «tarifario_atencion» los recibe como
// listas y pagina en la base.
// =============================================================================
public sealed class FiltroTarifario
{
    public const int Tam = 20;

    public string? Prestacion { get; set; }
    public List<string> Servicios { get; set; } = new();
    public List<string> Ciudades { get; set; } = new();
    /// <summary>Prestadores elegidos: su NumeroConvenio.</summary>
    public List<int> Prestadores { get; set; } = new();
    /// <summary>Tipos de tarifa (tpa = Todos los planes, n3a = Nivel 3 ambulatorio…).</summary>
    public List<string> Tarifas { get; set; } = new();
    /// <summary>«Ambulatorio», «Hospitalario» o null.</summary>
    public string? Cobertura { get; set; }
    /// <summary>«red», «fuera» o null.</summary>
    public string? Red { get; set; }
    /// <summary>«si», «no» o null.</summary>
    public string? Convenio { get; set; }
    public decimal? Desde { get; set; }
    public decimal? Hasta { get; set; }
    public bool ConPrecio { get; set; }
    /// <summary>«barato» (por defecto), «caro» o «prestador».</summary>
    public string Orden { get; set; } = "barato";
    /// <summary>Todos los precios de cada prestador (si no, los 4 más baratos de cada uno).</summary>
    public bool Todos { get; set; }
    public int Pagina { get; set; } = 1;

    /// <summary>Cuántos filtros hay puestos además de la prestación (para decirlo en la pantalla).</summary>
    public int Puestos => Servicios.Count + Ciudades.Count + Prestadores.Count + Tarifas.Count
                          + (Cobertura != null ? 1 : 0) + (Red != null ? 1 : 0) + (Convenio != null ? 1 : 0)
                          + (Desde != null ? 1 : 0) + (Hasta != null ? 1 : 0) + (ConPrecio ? 1 : 0);

    public bool HayQueBuscar => (Prestacion ?? "").Trim().Length >= 3 || Servicios.Count > 0 || Prestadores.Count > 0;
}

/// <summary>Una opción de un combo: el valor que viaja, el nombre que se ve y un detalle (la ciudad del prestador, la cobertura de la tarifa).</summary>
public sealed record OpcionFiltro(string Valor, string Nombre, string? Detalle, int Peso);
