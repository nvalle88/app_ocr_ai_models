using System.Globalization;
using System.Text;

namespace app_ocr_ai_models.Services.Anexos;

/// <summary>Una fila de la biblioteca a la que puede pertenecer una cita: del anexo del plan o del contrato base.</summary>
/// <param name="Documento">"anexo" o "contrato": el PDF que se abre.</param>
/// <param name="Texto">Todo lo que la describe (beneficio, título, texto): contra esto se compara.</param>
/// <param name="Evid">El segmento literal del PDF (TextoOrigen): lo que el visor marca.</param>
public sealed record CandidatoCita(string Documento, int? Pagina, string? Texto, string? Evid);

/// <summary>Dónde está de verdad lo que cita el dictamen.</summary>
public sealed record CitaResuelta(string Documento, int? Pagina, string? Evid, double Puntaje);

/// <summary>
/// Ubica una cita contractual del dictamen (cobertura, carencia, exclusión) en la fila de la
/// biblioteca de la que sale, para abrir el PDF correcto en la página correcta.
///
/// La página y el documento que pone el modelo no son de fiar. Medido el 5-oct-2026 en el caso
/// 8e230106: la carencia de «Preexistencias declaradas 24 meses» venía con «pág. 17»
/// y el botón abría el ANEXO, que solo tiene carencias en las páginas 1 a 3. El texto es del
/// CONTRATO individual, cláusula trigésima primera, página 30 (la 17 es la de reembolso). Y el
/// modelo además lo había resumido con sus palabras («Ambulatoria 30 días» por «Atención
/// Ambulatoria 30 días»), así que una búsqueda literal no lo encontraba.
///
/// Primero se CONFIRMA lo que dijo el modelo: si en el documento y la página que citó hay una fila
/// que contiene lo citado, manda esa (una carencia de «90 días» bien citada en la pág. 1 del anexo
/// no se cambia por la cláusula del contrato que también la menciona). Solo si ahí no está, se busca
/// en toda la biblioteca, por PALABRAS (incluidos los números, que son lo que distingue una carencia
/// de otra): qué parte de lo citado aparece en cada fila. Gana la que más cubre; si ninguna cubre al
/// menos la mitad, no se toca nada y queda lo que dijo el modelo.
/// </summary>
public static class CitaContractual
{
    private const double Minimo = 0.5;

    /// <param name="textos">Lo citado, en orden de preferencia: el segmento que el modelo dice copiar y,
    /// si ese falta o no se ubica, su explicación.</param>
    /// <param name="documento">Lo que dijo el modelo ("anexo"/"contrato"), para confirmarlo antes que nada.</param>
    public static CitaResuelta? Resolver(IReadOnlyList<CandidatoCita> candidatos, string? documento, int? pagina, params string?[] textos)
    {
        var citados = textos.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToList();
        if (citados.Count == 0 || candidatos.Count == 0) return null;

        if (!string.IsNullOrWhiteSpace(documento))
        {
            var alli = candidatos.Where(c => string.Equals(c.Documento, documento, StringComparison.OrdinalIgnoreCase)
                                          && (pagina == null || c.Pagina == pagina)).ToList();
            foreach (var t in citados)
            {
                var n = Normal(t);
                var literal = alli.FirstOrDefault(c => Contiene(c.Evid, n) || Contiene(c.Texto, n));
                if (literal != null) return Resuelta(literal, 1);
                if (Mejor(t, alli) is { } r) return r;
            }
        }
        foreach (var t in citados)
            if (Mejor(t, candidatos) is { } r) return r;
        return null;
    }

    /// <summary>Atajo para una sola cita sin documento ni página confirmables.</summary>
    public static CitaResuelta? Resolver(string? citado, IReadOnlyList<CandidatoCita> candidatos) =>
        Resolver(candidatos, null, null, citado);

    private static CitaResuelta? Mejor(string citado, IEnumerable<CandidatoCita> candidatos)
    {
        var buscadas = Palabras(citado);
        if (buscadas.Count < 3) return null;
        CitaResuelta? mejor = null;
        var mejorLargo = int.MaxValue;
        foreach (var c in candidatos)
        {
            var palabras = Palabras(c.Texto + " " + c.Evid);
            if (palabras.Count == 0) continue;
            var comunes = buscadas.Count(palabras.Contains);
            if (comunes < 3) continue;
            var puntaje = (double)comunes / buscadas.Count;
            // A igual puntaje, la fila más corta: es la más específica (una carencia antes que el contrato entero).
            if (puntaje > (mejor?.Puntaje ?? 0) + 1e-9 || (Math.Abs(puntaje - (mejor?.Puntaje ?? -1)) < 1e-9 && palabras.Count < mejorLargo))
            {
                mejor = Resuelta(c, puntaje);
                mejorLargo = palabras.Count;
            }
        }
        return mejor != null && mejor.Puntaje >= Minimo ? mejor : null;
    }

    private static CitaResuelta Resuelta(CandidatoCita c, double puntaje) =>
        new(c.Documento, c.Pagina, string.IsNullOrWhiteSpace(c.Evid) ? null : c.Evid, puntaje);

    /// <summary>¿Lo citado (ya normalizado) está tal cual dentro de este texto de la fila?</summary>
    private static bool Contiene(string? texto, string citadoNormal) =>
        citadoNormal.Length >= 4 && !string.IsNullOrWhiteSpace(texto) && (" " + Normal(texto) + " ").Contains(" " + citadoNormal + " ");

    /// <summary>Sin tildes, en minúsculas, los signos como espacios y los espacios de uno en uno.</summary>
    private static string Normal(string? texto) => string.Join(' ', Tokens(texto));

    private static IEnumerable<string> Tokens(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto)) yield break;
        var d = texto.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : ' ');
        }
        foreach (var p in sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)) yield return p;
    }

    private static readonly HashSet<string> Vacias = new(StringComparer.Ordinal)
    {
        "de", "la", "el", "los", "las", "del", "al", "en", "y", "o", "a", "por", "para", "con", "sin", "se", "que",
        "un", "una", "su", "sus", "es", "lo", "le", "como", "desde", "hasta", "este", "esta", "son", "sera", "seran"
    };

    /// <summary>Las palabras que cuentan: sin tildes, en minúsculas, sin las vacías; los números sí cuentan.</summary>
    public static HashSet<string> Palabras(string? texto)
    {
        var res = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in Tokens(texto))
            if ((p.Length >= 3 || p.All(char.IsDigit)) && !Vacias.Contains(p)) res.Add(p);
        return res;
    }
}
