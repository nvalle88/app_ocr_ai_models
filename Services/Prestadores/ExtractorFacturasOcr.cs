using System.Text.RegularExpressions;

namespace app_ocr_ai_models.Services.Prestadores;

/// <summary>
/// Saca de los documentos del caso quién facturó. En Auditoría de Casos los documentos no pasan por el
/// clasificador (DocumentoClasificacion no trae el RUC), pero el texto OCR sí lo trae: medido el
/// 6-oct-2026 en 62 casos con texto, 59 tienen la CLAVE DE ACCESO de la factura electrónica y 60 algún
/// RUC. La clave de acceso (49 dígitos) es lo más fiable: lleva el RUC del emisor (posiciones 11 a 23)
/// y la serie y el secuencial de la factura. El «RUC: 179…001» del encabezado es el respaldo.
/// </summary>
public static class ExtractorFacturasOcr
{
    private static readonly Regex RxClave = new(@"(?<!\d)(?:\d[ \-]?){49}(?!\d)", RegexOptions.Compiled);
    private static readonly Regex RxRuc = new(@"R\.?\s*U\.?\s*C\.?\s*[:.\-]?\s*(\d{13})(?!\d)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RxFactura = new(@"(?<!\d)(\d{3}-\d{3}-\d{9})(?!\d)", RegexOptions.Compiled);

    public static List<FacturaDelCaso> Extraer(IEnumerable<(string Nombre, string? Texto)> documentos)
    {
        var res = new List<FacturaDelCaso>();
        var vistas = new HashSet<(string, string?)>();
        foreach (var (_, texto) in documentos)
        {
            if (string.IsNullOrWhiteSpace(texto)) continue;
            var halladas = new List<(string ruc, string? factura)>();
            foreach (Match m in RxClave.Matches(texto))
            {
                var clave = Regex.Replace(m.Value, @"\D", "");
                if (clave.Length != 49 || !EsRucValido(clave.Substring(10, 13))) continue;
                // fecha(8) tipo(2) RUC(13) ambiente(1) serie(6) secuencial(9) código(8) emisión(1) verificador(1)
                var tipo = clave.Substring(8, 2);
                if (tipo is not ("01" or "04" or "05" or "06" or "07" or "03")) continue;   // 01 factura; otros comprobantes también traen RUC
                halladas.Add((clave.Substring(10, 13), $"{clave.Substring(24, 3)}-{clave.Substring(27, 3)}-{clave.Substring(30, 9)}"));
            }
            if (halladas.Count == 0)
            {
                // Sin clave: el RUC del encabezado y, si hay uno solo, el número de factura del mismo documento.
                var rucs = RxRuc.Matches(texto).Select(m => m.Groups[1].Value).Where(EsRucValido).Distinct().ToList();
                var facturas = RxFactura.Matches(texto).Select(m => m.Groups[1].Value).Distinct().ToList();
                foreach (var r in rucs) halladas.Add((r, rucs.Count == 1 && facturas.Count == 1 ? facturas[0] : null));
            }
            foreach (var (ruc, factura) in halladas)
                if (vistas.Add((ruc, factura))) res.Add(new FacturaDelCaso(ruc, null, null, factura, null, null));
        }
        return res;
    }

    /// <summary>13 dígitos, termina en 001 y la provincia (dos primeros dígitos) existe: 01-24 o 30 (exterior).</summary>
    public static bool EsRucValido(string ruc)
    {
        if (ruc.Length != 13 || !ruc.All(char.IsDigit) || !ruc.EndsWith("001")) return false;
        var prov = int.Parse(ruc[..2]);
        return (prov >= 1 && prov <= 24) || prov == 30;
    }
}
