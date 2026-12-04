using System.Globalization;
using System.Text.RegularExpressions;

namespace app_ocr_ai_models.Services.TipoReembolso;

// =============================================================================
// Las señales del motor ("dx O82 & monto < 1000", "texto «epicrisis»") en palabras de negocio, y al revés: lo que arma una
// persona en el mantenedor ("Diagnóstico O82" + "Monto menor a US$ 1.000") convertido a la señal que entiende el motor.
// El texto de la señal no se cambia: es la llave de la regla y lo que produce MotorTipoReembolso.Senales.
// =============================================================================

public static class SenalesLegibles
{
    /// <summary>Lo que marca el cliente en el App al presentar el sobre.</summary>
    public static readonly IReadOnlyDictionary<string, string> CategoriasCliente = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["CON_MED"] = "Consulta médica", ["MED"] = "Medicinas", ["LAB_CLI"] = "Laboratorio clínico", ["TER"] = "Terapias",
        ["PRO"] = "Procedimientos", ["ATE_HOS"] = "Atención hospitalaria", ["LAB_IMA"] = "Imagen", ["BEN_ADI"] = "Beneficios adicionales",
    };

    /// <summary>Los cortes de monto que el motor sabe medir (MotorTipoReembolso.Cortes).</summary>
    public static readonly int[] Cortes = { 300, 500, 1000, 1500, 2000, 3000, 5000, 10000 };

    /// <summary>Tipos de condición que se pueden armar en el mantenedor.</summary>
    public static readonly (string Codigo, string Nombre)[] TiposCondicion =
    {
        ("dx", "Diagnóstico"), ("dxgrupo", "Diagnóstico del grupo (letra)"), ("monto<", "Monto menor a"), ("monto>=", "Monto desde"),
        ("cliente", "El cliente marcó"), ("texto", "El documento dice"), ("producto", "Producto del contrato"), ("ruc", "Factura emitida por el RUC"),
        ("dxhh", "Diagnóstico de la lista HH"), ("dxcancer", "Diagnóstico de cáncer"), ("sincat", "El cliente no marcó nada"),
    };

    private static readonly CultureInfo Es = CultureInfo.GetCultureInfo("es-EC");
    private static string Usd(string n) => decimal.TryParse(n, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? "US$ " + v.ToString("N0", Es) : "US$ " + n;
    private static string Cli(string c) => CategoriasCliente.TryGetValue(c, out var n) ? n : c;

    /// <summary>Una regla completa, con sus partes unidas por «y».</summary>
    public static string Regla(string senal) =>
        string.Join(" y ", senal.Split(" & ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Parte).Select((p, i) => i == 0 ? p : Minuscula(p)));

    private static string Minuscula(string s) => s.Length > 1 && char.IsUpper(s[0]) && !char.IsUpper(s[1]) ? char.ToLowerInvariant(s[0]) + s[1..] : s;

    /// <summary>Una señal suelta.</summary>
    public static string Parte(string p)
    {
        Match m;
        if ((m = Regex.Match(p, @"^monto < (\d+)$")).Success) return "Monto menor a " + Usd(m.Groups[1].Value);
        if ((m = Regex.Match(p, @"^monto >= (\d+)$")).Success) return "Monto desde " + Usd(m.Groups[1].Value);
        if ((m = Regex.Match(p, @"^valor <(\d+)$")).Success) return "Valor por debajo de " + Usd(m.Groups[1].Value);
        if (p == "valor >=20000") return "Valor desde US$ 20.000";
        if ((m = Regex.Match(p, @"^dx grupo (\w)$")).Success) return $"Diagnóstico del grupo {m.Groups[1].Value}";
        if ((m = Regex.Match(p, @"^dx (\S+)$")).Success) return $"Diagnóstico {m.Groups[1].Value}";
        if (p == "dx en lista HH") return "Diagnóstico de la lista HH";
        if (p == "dx cáncer") return "Diagnóstico de cáncer";
        if ((m = Regex.Match(p, @"^cliente marcó (\S+)$")).Success) return $"El cliente marcó «{Cli(m.Groups[1].Value)}»";
        if ((m = Regex.Match(p, @"^categorías marcadas: (.+)$")).Success)
            return "El cliente marcó solo " + string.Join(" + ", m.Groups[1].Value.Split('+').Select(x => $"«{Cli(x)}»"));
        if (p == "sin categoría") return "El cliente no marcó nada";
        if ((m = Regex.Match(p, @"^texto «(.+)»$")).Success) return $"El documento dice «{m.Groups[1].Value}»";
        if ((m = Regex.Match(p, @"^RUC (\d+)$")).Success) return $"Factura emitida por el RUC {m.Groups[1].Value}";
        if ((m = Regex.Match(p, @"^producto (.+)$")).Success) return $"Producto {m.Groups[1].Value}";
        if ((m = Regex.Match(p, @"^marca (.+)$")).Success) return $"Marca del sobre: {m.Groups[1].Value}";
        return p;
    }

    /// <summary>De lo que eligió la persona a la señal del motor. Null si el valor no sirve (y por qué).</summary>
    public static (string? Senal, string? Error) Armar(string tipo, string? valor)
    {
        valor = (valor ?? "").Trim();
        switch (tipo)
        {
            case "dx":
                var dx = valor.ToUpperInvariant().Replace(".", "");
                return Regex.IsMatch(dx, @"^[A-Z]\d{2}$") ? ("dx " + dx, null) : (null, "El diagnóstico va como letra y dos números (por ejemplo J34).");
            case "dxgrupo":
                var g = valor.ToUpperInvariant();
                return Regex.IsMatch(g, @"^[A-Z]$") ? ("dx grupo " + g, null) : (null, "El grupo es una sola letra (por ejemplo O).");
            case "monto<":
            case "monto>=":
                return int.TryParse(valor, out var k) && Cortes.Contains(k) ? ((tipo == "monto<" ? "monto < " : "monto >= ") + k, null)
                     : (null, "Elige uno de los montos de la lista.");
            case "cliente":
                return CategoriasCliente.ContainsKey(valor) ? ("cliente marcó " + valor, null) : (null, "Elige qué marcó el cliente.");
            case "texto":
                return valor.Length >= 3 ? ($"texto «{valor}»", null) : (null, "Elige una de las frases del documento.");
            case "producto":
                return Regex.IsMatch(valor, @"^[A-Za-z0-9]{2,10}$") ? ("producto " + valor.ToUpperInvariant(), null) : (null, "El producto va como su código (por ejemplo ONC).");
            case "ruc":
                return Regex.IsMatch(valor, @"^\d{10}001$") ? ("RUC " + valor, null) : (null, "El RUC tiene 13 dígitos y termina en 001.");
            case "dxhh": return ("dx en lista HH", null);
            case "dxcancer": return ("dx cáncer", null);
            case "sincat": return ("sin categoría", null);
            default: return (null, "Condición no reconocida.");
        }
    }

    /// <summary>
    /// Una palabra o frase escrita por una persona, como la busca el motor: sin tildes, en minúsculas, con los espacios
    /// flexibles. Lo demás se escapa: nadie tiene que saber expresiones regulares.
    /// </summary>
    public static (string Etiqueta, string Expresion) Frase(string texto)
    {
        var n = Regex.Replace(MotorTipoReembolso.Normalizar(texto), @"\s+", " ").Trim();
        var rx = string.Join(@"\s+", n.Split(' ').Select(Regex.Escape));
        return (n, rx);
    }

    /// <summary>Lo que busca una frase guardada, para mostrarlo: «hospitalizacion», «hospitalizado» o «internacion».</summary>
    public static string FraseLegible(string expresion)
    {
        var alternativas = expresion.Split('|')
            .Select(a => Regex.Replace(a, @"\\s[\*\+]|\\s", " "))
            .Select(a => Regex.Replace(a, @"\(\?:([^)]*)\)\?", "$1"))
            .Select(a => Regex.Replace(a, @"\\b|[\\()?:^$]", ""))
            .Select(a => Regex.Replace(a, @"\s+", " ").Trim())
            .Where(a => a.Length > 0).Distinct();
        return string.Join(" · ", alternativas);
    }
}
