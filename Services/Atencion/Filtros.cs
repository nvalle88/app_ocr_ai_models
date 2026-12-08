using System.Globalization;
using System.Text;

namespace app_ocr_ai_models.Services.Atencion;

// =============================================================================
// ATENCIÓN AL CLIENTE — piezas comunes de los buscadores de los cajones (tarifario, red, vademécum, correlaciones):
//   · ComboVm: un combo de selección múltiple (combo-multiple.js) con su etiqueta y, si trae, los valores con que arranca
//     (los del cliente: las tarifas de su plan, la ciudad donde vive). Lo pinta _Combo.cshtml; «Limpiar» vuelve a ellos.
//   · PaginasVm: la barra de páginas (la página la pide la base: data-atn-pag). La pinta _Paginas.cshtml.
//   · OpcionesFiltro.Buscar: las opciones de un combo al teclear, sin tildes y por cada palabra, sobre un catálogo en memoria.
// =============================================================================

/// <summary>Un combo de selección múltiple de un buscador de cajón.</summary>
/// <param name="Clave">Identifica el combo (lo usa combo-multiple.js para recordar los últimos elegidos de este asesor).</param>
/// <param name="Nombre">El nombre del campo que viaja en el formulario (varios = lista).</param>
/// <param name="Fuente">La URL de las opciones (ya trae «?caseCode=…»; el combo le agrega «&amp;q=»).</param>
public sealed record ComboVm(string Clave, string Nombre, string Fuente, string Etiqueta, string? Placeholder = null,
                             IReadOnlyList<OpcionFiltro>? Iniciales = null, string? Nota = null, string? Ayuda = null)
{
    public static string Mostrar(OpcionFiltro o) => o.Detalle != null ? $"{o.Nombre} · {o.Detalle}" : o.Nombre;
}

/// <summary>La barra de páginas de unos resultados paginados en la base.</summary>
public sealed record PaginasVm(int Pagina, int Total, int Tam, string Etiqueta)
{
    public int Paginas => Math.Max(1, (Total + Tam - 1) / Tam);
}

/// <summary>Lo que se busca en la red desde la consola del asesor (consulta «red_atencion»): cada combo es una lista.</summary>
public sealed class FiltroRed
{
    public const int Tam = 20;
    public List<int> Ciudades { get; set; } = new();
    public List<string> Tipos { get; set; } = new();
    public List<string> Especialidades { get; set; } = new();
    public List<string> Sectores { get; set; } = new();
    public List<int> Prestadores { get; set; } = new();
    /// <summary>Centros o clínicas: salen sus médicos de staff.</summary>
    public List<int> Centros { get; set; } = new();
    /// <summary>«si» (en convenio o en su red: por defecto), «no» o null (todos).</summary>
    public string? Convenio { get; set; } = "si";
    /// <summary>«red», «fuera» o null.</summary>
    public string? Red { get; set; }
    /// <summary>«red» (lo que le conviene primero) o «nombre».</summary>
    public string Orden { get; set; } = "red";
    public int Pagina { get; set; } = 1;

    public bool HayQueBuscar => Ciudades.Count + Tipos.Count + Especialidades.Count + Sectores.Count + Prestadores.Count + Centros.Count > 0;
}

/// <summary>Lo que se busca en el vademécum desde la consola (consulta «vademecum_atencion»).</summary>
public sealed class FiltroVademecum
{
    public const int Tam = 20;
    /// <summary>El nombre como lo dice el cliente («Losartán 50 mg»).</summary>
    public string? Nombre { get; set; }
    public List<string> Principios { get; set; } = new();
    /// <summary>Cadenas de farmacia (NumeroConvenio): solo lo que despachan por crédito.</summary>
    public List<int> Farmacias { get; set; } = new();
    /// <summary>«GENERICO», «MARCA» o null.</summary>
    public string? Tipo { get; set; }
    /// <summary>«AGUDO», «CRÓNICO», «MIXTO» o null.</summary>
    public string? Tratamiento { get; set; }
    public bool Continuo { get; set; }
    public bool ConCredito { get; set; }
    public bool Inactivas { get; set; }
    public int Pagina { get; set; } = 1;

    public bool HayQueBuscar => (Nombre ?? "").Trim().Length >= 3 || Principios.Count > 0 || Farmacias.Count > 0;
}

/// <summary>Lo que se busca en las correlaciones desde la consola (consulta «correlaciones_atencion»): códigos exactos.</summary>
public sealed class FiltroCorrelaciones
{
    public const int Tam = 25;
    public List<string> Diagnosticos { get; set; } = new();
    /// <summary>Prestaciones o medicinas (NumeroProcedimiento).</summary>
    public List<int> Prestaciones { get; set; } = new();
    /// <summary>Principios activos exactos (CFMedicina.PrincipioActivo, como los ofrece el combo del vademécum): trae todas sus medicinas.</summary>
    public List<string> Principios { get; set; } = new();
    /// <summary>Los códigos de prestación de las medicinas de esos principios (resueltos en el catálogo de farmacia, que es otra base).</summary>
    public List<int> MedicinasDePrincipios { get; set; } = new();
    /// <summary>«portal», «farmacia» o null.</summary>
    public string? Proceso { get; set; }
    /// <summary>Solo las que aplican (las que el Portal o el crédito de farmacia de verdad aceptan).</summary>
    public bool Aplica { get; set; }
    public int Pagina { get; set; } = 1;
    /// <summary>Cuántas por página: 25 en el cajón de Correlaciones; más en la lista corta de diagnósticos dentro del vademécum.</summary>
    public int TamPagina { get; set; } = Tam;

    public bool HayQueBuscar => Diagnosticos.Count > 0 || Prestaciones.Count > 0 || Principios.Count > 0;
}

/// <summary>Cuándo aplica una correlación (consulta «correlacion_reglas»): el crédito de farmacia la acepta confirmada por una persona
/// o con Probabilidad MAYOR que <paramref name="Corte"/>; el Portal, con solo estar activa.</summary>
public sealed record ReglasCorrelacion(decimal Corte, string ProcesosFarmacia, string ProcesosPortal)
{
    /// <summary>La probabilidad mínima, como se le dice a una persona: corte 69 → «70 %».</summary>
    public decimal Minimo => decimal.Truncate(Corte) + 1;
}

public static class OpcionesFiltro
{
    public static string SinTildes(string? s)
    {
        var d = (s ?? "").Normalize(NormalizationForm.FormD);
        return new string(d.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray()).ToLowerInvariant();
    }

    /// <summary>Hasta <paramref name="tope"/> opciones que tienen TODAS las palabras escritas (en el nombre, el detalle o el valor):
    /// primero las que empiezan por la primera palabra, después las más usadas.</summary>
    public static IEnumerable<OpcionFiltro> Buscar(IEnumerable<OpcionFiltro> lista, string? q, int tope = 30)
    {
        var palabras = SinTildes(q).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return lista.Where(o => palabras.All(w => SinTildes(o.Nombre + " " + o.Detalle + " " + o.Valor).Contains(w)))
                    .OrderByDescending(o => palabras.Length > 0 && (SinTildes(o.Nombre).StartsWith(palabras[0]) || SinTildes(o.Valor).StartsWith(palabras[0])))
                    .ThenByDescending(o => o.Peso)
                    .Take(tope);
    }

    /// <summary>Los valores de un campo de lista del formulario (llegan repetidos o separados por coma), sin vacíos ni repetidos.
    /// <paramref name="porComa"/> = false para los que pueden llevar comas dentro (un principio activo): solo repetidos.</summary>
    public static List<string> Lista(string[]? v, int tope = 30, bool porComa = true) =>
        (v ?? Array.Empty<string>()).SelectMany(x => porComa ? (x ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : new[] { (x ?? "").Trim() })
                                    .Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(tope).ToList();

    public static List<int> Numeros(string[]? v, int tope = 30) =>
        Lista(v, tope).Select(x => int.TryParse(x, out var n) ? n : 0).Where(n => n > 0).Distinct().ToList();
}
