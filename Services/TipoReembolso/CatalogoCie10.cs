using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace app_ocr_ai_models.Services.TipoReembolso;

/// <summary>
/// Las categorías CIE-10 (letra y dos números: O82, J34) con su nombre, del catálogo de diagnósticos de Saludsa
/// (Salud.dbo.Lr13Diagnosticos). Va dentro de la aplicación (Data/Catalogos/cie10-categorias.json): las listas de
/// diagnósticos de los tipos solo aceptan lo que está aquí, y el nombre sale de aquí, no de lo que escribe la persona.
/// El motor compara por categoría (los documentos traen O82.0 u O820 y cuenta como O82), por eso son solo de 3 caracteres.
/// </summary>
public static class CatalogoCie10
{
    public sealed record Categoria(string Codigo, string Nombre);

    private static readonly Lazy<IReadOnlyList<Categoria>> _lista = new(Cargar);
    private static readonly Lazy<IReadOnlyDictionary<string, string>> _porCodigo =
        new(() => _lista.Value.ToDictionary(c => c.Codigo, c => c.Nombre, StringComparer.Ordinal));
    private static readonly Lazy<IReadOnlyList<(Categoria C, string Busca)>> _busqueda =
        new(() => _lista.Value.Select(c => (c, Normalizar(c.Nombre))).ToList());

    public static IReadOnlyList<Categoria> Todas => _lista.Value;

    /// <summary>El nombre de la categoría, o null si no existe.</summary>
    public static string? Nombre(string? codigo) =>
        codigo != null && _porCodigo.Value.TryGetValue(Codigo(codigo), out var n) ? n : null;

    /// <summary>«o82», «O82.0», «O820» → «O82». Lo que no tiene forma de código queda como venía, en mayúsculas.</summary>
    public static string Codigo(string valor)
    {
        var v = (valor ?? "").Trim().ToUpperInvariant().Replace(".", "").Replace(" ", "");
        return Regex.IsMatch(v, @"^[A-Z]\d{2}\d{0,2}$") ? v[..3] : v;
    }

    /// <summary>Las categorías que empiezan por el inicio dado (C, D0, O82): la primera, la última y cuántas. Null si ninguna.</summary>
    public static (string Desde, string Hasta, int Cuantas)? Rango(string inicio)
    {
        var p = (inicio ?? "").Trim().ToUpperInvariant().Replace(".", "");
        if (!Regex.IsMatch(p, @"^[A-Z]\d{0,2}$")) return null;
        var cs = _lista.Value.Where(c => c.Codigo.StartsWith(p, StringComparison.Ordinal)).ToList();
        return cs.Count == 0 ? null : (cs[0].Codigo, cs[^1].Codigo, cs.Count);
    }

    /// <summary>Lo que se muestra junto al valor de una lista: el nombre de la categoría o, para un inicio, qué abarca.</summary>
    public static string? Describir(string valor)
    {
        if (Nombre(valor) is { } n && valor.Trim().Length >= 3) return n;
        return Rango(valor) is { } r ? $"De {r.Desde} a {r.Hasta} ({r.Cuantas.ToString("N0", CultureInfo.GetCultureInfo("es-EC"))} categorías)" : null;
    }

    /// <summary>
    /// Lo que se ofrece al escribir: por código (lo que empieza así) o por nombre (todas las palabras, sin tildes).
    /// Primero los códigos, luego los nombres; como mucho <paramref name="max"/>.
    /// </summary>
    public static IReadOnlyList<Categoria> Buscar(string? texto, int max = 15)
    {
        var q = (texto ?? "").Trim();
        if (q.Length == 0) return Array.Empty<Categoria>();
        var cod = q.ToUpperInvariant().Replace(".", "");
        var porCodigo = Regex.IsMatch(cod, @"^[A-Z]\d{0,3}$")
            ? _lista.Value.Where(c => c.Codigo.StartsWith(cod.Length > 3 ? cod[..3] : cod, StringComparison.Ordinal)).ToList()
            : new List<Categoria>();
        var palabras = Normalizar(q).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var porNombre = palabras.Length == 0 || (porCodigo.Count > 0 && q.Length <= 3) ? new List<Categoria>()
            : _busqueda.Value.Where(x => palabras.All(p => x.Busca.Contains(p, StringComparison.Ordinal))).Select(x => x.C).ToList();
        return porCodigo.Concat(porNombre).DistinctBy(c => c.Codigo).Take(max).ToList();
    }

    private static string Normalizar(string s)
    {
        var d = s.Normalize(NormalizationForm.FormD);
        var b = new StringBuilder(d.Length);
        foreach (var ch in d)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) b.Append(char.IsLetterOrDigit(ch) ? char.ToUpperInvariant(ch) : ' ');
        return " " + Regex.Replace(b.ToString(), @"\s+", " ").Trim() + " ";
    }

    private static IReadOnlyList<Categoria> Cargar()
    {
        var asm = Assembly.GetExecutingAssembly();
        var nombre = asm.GetManifestResourceNames().Single(n => n.EndsWith("cie10-categorias.json", StringComparison.Ordinal));
        using var s = asm.GetManifestResourceStream(nombre)!;
        var filas = JsonSerializer.Deserialize<List<Fila>>(s) ?? new();
        return filas.Where(f => !string.IsNullOrWhiteSpace(f.c) && !string.IsNullOrWhiteSpace(f.n))
                    .Select(f => new Categoria(f.c!.Trim().ToUpperInvariant(), f.n!.Trim()))
                    .OrderBy(c => c.Codigo, StringComparer.Ordinal).ToList();
    }

    private sealed class Fila { public string? c { get; set; } public string? n { get; set; } }
}
