using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Html;

namespace app_ocr_ai_models.Services.Atencion;

/// <summary>
/// Los tickets se nombran unos a otros («Requerimiento #9764618», «ticket 9772419»): esos números se vuelven un botón que abre
/// ese ticket (atencion-cliente.js). Todo lo demás del texto va escapado.
/// </summary>
public static class TextoTickets
{
    // «#9764618», «# 9764618», o el número después de ticket / requerimiento / caso (con «N°», «No.», «#» opcionales).
    private static readonly Regex Referencia = new(
        // «contrato #4547634» no es un ticket: el número que sigue a «contrato» no se toma.
        @"(?<!contrato\s*(?:n(?:ro|o|°|º)?\.?\s*)?)#\s?(\d{6,9})\b|\b(?:ticket|requerimiento|caso)\s*(?:n(?:ro|o|°|º)?\.?\s*)?#?\s*(\d{6,9})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <param name="noSon">Números que se sabe que NO son tickets (los contratos de la persona): no se enlazan.</param>
    public static IHtmlContent Enlazar(string? texto, long? propio = null, ISet<string>? noSon = null)
    {
        var res = new HtmlContentBuilder();
        if (string.IsNullOrEmpty(texto)) return res;
        var i = 0;
        foreach (Match m in Referencia.Matches(texto))
        {
            var id = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            if ((propio is long p && id == p.ToString(System.Globalization.CultureInfo.InvariantCulture)) || noSon?.Contains(id) == true) continue;
            res.Append(texto[i..m.Index]);
            res.AppendHtml($"<button type=\"button\" class=\"fx-tk-ref\" data-atn-ver-tk=\"{id}\" title=\"Ver el ticket #{id}\">");
            res.Append(m.Value);
            res.AppendHtml("</button>");
            i = m.Index + m.Length;
        }
        res.Append(texto[i..]);
        return res;
    }
}
