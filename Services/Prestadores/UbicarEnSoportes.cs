using app_ocr_ai_models.Services.Documents;

namespace app_ocr_ai_models.Services.Prestadores;

/// <summary>
/// En qué hoja del sobre está cada factura de un prestador y su RUC, para que el detalle lleve al documento con el
/// dato marcado (como las citas del dictamen). Se busca en el texto OCR de cada hoja, normalizado igual que el visor.
/// Medido el 7-oct-2026 en 80 casos (224 facturas): el RUC se lee en su hoja en 217, el número de factura en 201 y
/// al menos uno de los dos en 220. Lo que no se encuentra queda sin enlace: mejor eso que uno equivocado.
/// </summary>
public static class UbicarEnSoportes
{
    public static void Ubicar(IReadOnlyList<PrestadorVerificado> prestadores, IReadOnlyList<PaginaDoc> paginas)
    {
        foreach (var p in prestadores)
        {
            p.FacturasEn = new();
            p.RucEn = null;
            if (paginas.Count == 0) continue;
            var ruc = " " + p.Ruc + " ";

            foreach (var factura in p.Facturas)
            {
                var numero = CitasDocumentoService.Norm(factura);   // «001 005 000005171»
                var aguja = " " + numero + " ";
                PaginaDoc? mejor = null; string? marca = null; var puntos = 0;
                foreach (var h in paginas)
                {
                    // El número tal cual; si el OCR no lo leyó, la clave de acceso de esa factura y de ESTE emisor.
                    var conNumero = h.Norm.Contains(aguja, StringComparison.Ordinal);
                    var clave = conNumero ? null : CitasDocumentoService.ClaveDeAccesoEnHoja(h.Norm, numero);
                    if (clave != null && clave.Replace(" ", "").Substring(10, 13) != p.Ruc) clave = null;
                    if (!conNumero && clave == null) continue;
                    // El mismo número puede ser de otro emisor: pesa más la hoja que además trae el RUC.
                    var pts = (conNumero ? 2 : 1) + (clave != null || h.Norm.Contains(ruc, StringComparison.Ordinal) ? 2 : 0);
                    if (pts > puntos) { puntos = pts; mejor = h; marca = conNumero ? numero : clave; }
                }
                if (mejor != null) p.FacturasEn[factura] = Cita(mejor, marca!, "Factura " + factura);
            }

            // El RUC: en la hoja de una de sus facturas si se lee ahí; si no, en la primera hoja que lo traiga; y si
            // solo está dentro de la clave de acceso, se marca la clave.
            var hojasFactura = p.FacturasEn.Values.Select(c => (c.DataFileId, c.Pagina)).ToHashSet();
            var conRuc = paginas.Where(h => h.Norm.Contains(ruc, StringComparison.Ordinal)).ToList();
            var hoja = conRuc.FirstOrDefault(h => hojasFactura.Contains((h.DataFileId, h.Pagina))) ?? conRuc.FirstOrDefault();
            if (hoja != null) p.RucEn = Cita(hoja, p.Ruc, "RUC " + p.Ruc);
            else
            {
                var enClave = p.FacturasEn.Values.FirstOrDefault(c => c.Evidencia.Replace(" ", "").Length == 49);
                if (enClave != null) p.RucEn = new CitaDocumento { DataFileId = enClave.DataFileId, Nombre = enClave.Nombre, Pagina = enClave.Pagina, Evidencia = enClave.Evidencia, Etiqueta = "RUC " + p.Ruc };
            }
        }
    }

    private static CitaDocumento Cita(PaginaDoc h, string marca, string etiqueta) =>
        new() { DataFileId = h.DataFileId, Nombre = h.Nombre, Pagina = h.Pagina, Evidencia = marca, Etiqueta = etiqueta };
}
