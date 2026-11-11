using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace app_ocr_ai_models.Services.Auditoria;

// =============================================================================
// ¿La factura de este sobre ya se pagó en otro reclamo? (11-nov-2026)
//
// El dictamen veía los documentos de los sobres anteriores del paciente, pero no si esa factura se liquidó y pagó en
// otro reclamo: la consulta de liquidaciones solo mira los reclamos del MISMO sobre. Con eso, cuando un cliente
// reingresa un sobre devuelto (y vuelve a cargar los documentos de antes) o presenta la misma factura en dos sobres
// sin que ninguno se haya pagado, el dictamen afirmaba «ya fue pagada». Medido en los dictámenes desde el 15-oct-2026:
// de 19 que afirmaban un pago con el número de la factura, 6 no tenían pago en Armonix. Lo reportó Janina (Auditoría
// Médica) por Freda.
//
// Cada factura del sobre se busca en TODOS los reclamos de Armonix con dos búsquedas a la vez:
//   1. por la CLAVE DE ACCESO (49 dígitos), contra ClaveAcceso y NumeroAutorizacion de Lr04: es esa factura, seguro;
//   2. por NÚMERO DE FACTURA + RUC del emisor: «posible». Sirve para los reclamos guardados sin clave (la mayoría de
//      los viejos) y para las facturas del sobre cuya clave no se leyó.
// Medido en 864 documentos de factura de casos desde el 1-oct-2026: 86 % trae la clave legible; 4 % solo número (y
// casi siempre RUC); 10 % nada legible. De 77 facturas pagadas en otro sobre, 45 se pagaron en un sobre POSTERIOR
// (el reingreso de una devolución): eso no es que este sobre la cobre dos veces.
// =============================================================================

/// <summary>Una factura del sobre que se va a buscar: con su clave si se leyó; si no, solo número y RUC.</summary>
public sealed record FacturaParaBuscar(string? Clave, string Numero, string Ruc)
{
    public bool PorClave => Clave != null;
    /// <summary>El documento del sobre donde se leyó (null si la agregó el auditor).</summary>
    public int? DataFileId { get; init; }
    public string? Documento { get; init; }
}

/// <summary>Un reclamo de Armonix en el que aparece una factura del sobre.</summary>
public sealed record FacturaEnReclamo(string Coincidencia, long NumeroReclamo, int Alcance, string? Sobre, int? Estado,
                                      DateTime? FechaPago, decimal? MontoPagado, bool YaPagado, bool Anulada)
{
    /// <summary>De qué contrato y persona es ese reclamo (la liquidación y Armonix se abren con la persona).</summary>
    public long? Contrato { get; init; }
    public int? Persona { get; init; }
}

/// <summary>Una factura del sobre y los OTROS reclamos donde está.</summary>
public sealed record FacturaComprobada(string Numero, string? Ruc, bool SePudoComprobar, IReadOnlyList<FacturaEnReclamo> Otros,
                                       bool PorClave = true)
{
    /// <summary>Lo que se buscó: dónde se leyó en el sobre.</summary>
    public FacturaParaBuscar? Origen { get; init; }
}

public static class FacturasEnOtrosReclamos
{
    // La clave puede venir cortada por espacios o guiones en el OCR: se juntan los dígitos y se valida con el verificador.
    private static readonly Regex RxClave = new(@"(?<!\d)(?:\d[ \-]?){49}(?!\d)", RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly Regex RxRuc = new(@"R\.?\s*U\.?\s*C\.?\s*[:.\-]?\s*(\d{13})(?!\d)", RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
    private static readonly Regex RxFactura = new(@"(?<!\d)(\d{3})\s*-\s*(\d{3})\s*-\s*(\d{6,9})(?!\d)", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>¿Es una clave de acceso de FACTURA? 49 dígitos, tipo de comprobante 01 y un RUC válido.</summary>
    public static bool EsClaveDeFactura(string? clave) =>
        clave != null && clave.Length == 49 && clave.All(char.IsDigit) && clave.Substring(8, 2) == "01"
        && Prestadores.ExtractorFacturasOcr.EsRucValido(clave.Substring(10, 13));

    /// <summary>
    /// El dígito verificador de la clave (módulo 11 del SRI: pesos 2 a 7 de derecha a izquierda sobre los 48 primeros;
    /// 11 → 0, 10 → 1). Medido en 710 claves leídas de casos reales: pasan 693; las 17 que no, tienen un dígito mal leído.
    /// Por eso se exige solo a la clave que viene cortada en el texto: así no se juntan dígitos que no son una clave.
    /// </summary>
    public static bool DigitoVerificadorOk(string clave)
    {
        if (clave.Length != 49 || !clave.All(char.IsDigit)) return false;
        int suma = 0, peso = 2;
        for (var i = 47; i >= 0; i--) { suma += (clave[i] - '0') * peso; peso = peso == 7 ? 2 : peso + 1; }
        var dv = 11 - suma % 11;
        dv = dv == 11 ? 0 : dv == 10 ? 1 : dv;
        return clave[48] - '0' == dv;
    }

    /// <summary>
    /// Las facturas que se pueden buscar en el texto de un documento: cada clave válida (aunque venga cortada); y si el
    /// documento no trae ninguna, el número de factura con el RUC del emisor (hasta 2 RUC × 3 números: la base dirá cuál
    /// existe; un par equivocado no encuentra nada).
    /// </summary>
    public static List<FacturaParaBuscar> DelTexto(string? texto)
    {
        var res = new List<FacturaParaBuscar>();
        if (string.IsNullOrWhiteSpace(texto)) return res;
        foreach (Match m in RxClave.Matches(texto))
        {
            var clave = new string(m.Value.Where(char.IsDigit).ToArray());
            var cortada = m.Value.Length != clave.Length;
            if (EsClaveDeFactura(clave) && (!cortada || DigitoVerificadorOk(clave))) res.Add(new FacturaParaBuscar(clave, NumeroDeLaClave(clave), RucDeLaClave(clave)));
        }
        if (res.Count > 0) return res.DistinctBy(f => f.Clave).ToList();
        var rucs = RxRuc.Matches(texto).Select(m => m.Groups[1].Value).Where(Prestadores.ExtractorFacturasOcr.EsRucValido).Distinct().Take(2).ToList();
        var numeros = RxFactura.Matches(texto).Select(m => $"{m.Groups[1].Value}-{m.Groups[2].Value}-{m.Groups[3].Value.PadLeft(9, '0')}")
                                             .Distinct().Take(3).ToList();
        foreach (var r in rucs) foreach (var n in numeros) res.Add(new FacturaParaBuscar(null, n, r));
        return res;
    }

    /// <summary>
    /// Lo que escribe el auditor en «Buscar otra factura»: la clave de acceso, o el número de factura con el RUC. Devuelve la
    /// factura o el motivo por el que no se puede buscar, en palabras del auditor.
    /// </summary>
    public static (FacturaParaBuscar? Factura, string? Error) LeerIngreso(string? clave, string? numero, string? ruc)
    {
        var c = new string((clave ?? "").Where(char.IsDigit).ToArray());
        if (c.Length > 0)
        {
            if (c.Length != 49) return (null, $"La clave de acceso tiene 49 dígitos; escribiste {c.Length}.");
            if (c.Substring(8, 2) != "01") return (null, "Esa clave no es de una factura (los dígitos 9 y 10 no son 01).");
            if (!Prestadores.ExtractorFacturasOcr.EsRucValido(c.Substring(10, 13))) return (null, "El RUC que trae esa clave no es válido: revisa los dígitos.");
            if (!DigitoVerificadorOk(c)) return (null, "El último dígito de la clave no cuadra con los demás: revisa que esté bien copiada.");
            return (new FacturaParaBuscar(c, NumeroDeLaClave(c), RucDeLaClave(c)), null);
        }
        var m = RxFactura.Match(numero ?? "");
        if (!m.Success) return (null, "Escribe la clave de acceso, o el número de factura (001-001-000000123) con el RUC del prestador.");
        var r = new string((ruc ?? "").Where(char.IsDigit).ToArray());
        if (!Prestadores.ExtractorFacturasOcr.EsRucValido(r)) return (null, "Con el número de factura hace falta el RUC del prestador: 13 dígitos, terminado en 001.");
        return (new FacturaParaBuscar(null, $"{m.Groups[1].Value}-{m.Groups[2].Value}-{m.Groups[3].Value.PadLeft(9, '0')}", r), null);
    }

    /// <summary>Lo que dice el chip: cuántas facturas se pagaron antes o después en otro sobre, cuántas están en otro sin pago.</summary>
    public sealed record ResumenFacturas(int Total, int PagadasAntes, int PagadasDespues, int EnOtroSinPago, int SinComprobar)
    {
        public bool Alerta => PagadasAntes > 0;
        public int ConOtros => PagadasAntes + PagadasDespues + EnOtroSinPago;
        public string Chip =>
            Total == 0 ? "Facturas: no se leyó ninguna"
            : PagadasAntes > 0 ? $"Facturas: {PagadasAntes} pagada{(PagadasAntes == 1 ? "" : "s")} antes en otro sobre"
            : PagadasDespues > 0 ? $"Facturas: {PagadasDespues} pagada{(PagadasDespues == 1 ? "" : "s")} después (reingreso)"
            : EnOtroSinPago > 0 ? $"Facturas: {EnOtroSinPago} en otro sobre sin pago"
            : $"Facturas: {Total} revisada{(Total == 1 ? "" : "s")} · ninguna en otro reclamo";
    }

    public static ResumenFacturas Resumir(IReadOnlyList<FacturaComprobada> facturas, string? sobreActual)
    {
        int antes = 0, despues = 0, sinPago = 0, sin = 0;
        foreach (var f in facturas)
        {
            if (!f.SePudoComprobar) { sin++; continue; }
            var pagados = f.Otros.Where(PagadaConDinero).ToList();
            if (pagados.Any(o => Orden(o.Sobre, sobreActual) <= 0)) antes++;
            else if (pagados.Count > 0) despues++;
            else if (f.Otros.Count > 0) sinPago++;
        }
        return new ResumenFacturas(facturas.Count, antes, despues, sinPago, sin);
    }

    /// <summary>Junta las facturas de todo el sobre: una por número + RUC, con la clave si alguna fuente la trae.</summary>
    public static List<FacturaParaBuscar> Unir(IEnumerable<FacturaParaBuscar> facturas) =>
        facturas.GroupBy(f => (f.Numero, f.Ruc)).Select(g =>
        {
            var f = g.FirstOrDefault(x => x.PorClave) ?? g.First();
            var doc = g.FirstOrDefault(x => x.DataFileId != null);
            return f.DataFileId == null && doc != null ? f with { DataFileId = doc.DataFileId, Documento = doc.Documento } : f;
        }).ToList();

    /// <summary>
    /// El número de sobre comparable: Armonix lo guarda «00002991406» y Nexus «NA-2991406». Solo los dígitos, sin ceros a la
    /// izquierda. Null si no trae dígitos.
    /// </summary>
    public static string? SobreComparable(string? sobre)
    {
        var d = new string((sobre ?? "").Where(char.IsDigit).ToArray()).TrimStart('0');
        return d.Length == 0 ? null : d;
    }

    /// <summary>«00002991406» → «NA-2991406», como lo ve el auditor.</summary>
    public static string? SobreParaMostrar(string? sobre) => SobreComparable(sobre) is string d ? "NA-" + d : sobre;

    /// <summary>«001-001-000008979» desde la clave (posiciones 25-39).</summary>
    public static string NumeroDeLaClave(string clave) => $"{clave.Substring(24, 3)}-{clave.Substring(27, 3)}-{clave.Substring(30, 9)}";

    /// <summary>El RUC del emisor dentro de la clave (posiciones 11-23).</summary>
    public static string RucDeLaClave(string clave) => clave.Substring(10, 13);

    private static string F(DateTime d) => d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
    private static string Usd(decimal v) => v.ToString("N2", CultureInfo.InvariantCulture);

    private static string Reclamo(FacturaEnReclamo r) =>
        $"el reclamo {r.NumeroReclamo}{(r.Alcance > 0 ? $" alcance {r.Alcance}" : "")}{(SobreParaMostrar(r.Sobre) is string s ? $" (sobre {s})" : "")}";

    /// <summary>Pagada con dinero: el reclamo está pagado y pagó algo. Pagado en USD 0 (abonado al deducible o cerrado sin
    /// pago) no es un doble pago de dinero (NA-3016373, 11-nov-2026).</summary>
    public static bool PagadaConDinero(FacturaEnReclamo r) => r.YaPagado && r.MontoPagado is decimal m && m > 0;

    /// <summary>¿El otro sobre es anterior (-1) o posterior (1) a este? 0 si no se sabe. Los números de sobre crecen con el tiempo.</summary>
    public static int Orden(string? otro, string? este) =>
        long.TryParse(SobreComparable(otro), out var a) && long.TryParse(SobreComparable(este), out var b) && a != b ? (a < b ? -1 : 1) : 0;

    private static string Estado(FacturaEnReclamo r) =>
        r.YaPagado && !PagadaConDinero(r) ? $"liquidada en USD 0,00{(r.FechaPago is DateTime p0 ? " el " + F(p0) : "")}: no se pagó dinero (pudo abonarse al deducible o cerrarse sin pago)"
        : r.YaPagado ? $"PAGADA{(r.FechaPago is DateTime p ? " el " + F(p) : "")}{(r.MontoPagado is decimal m && m > 0 ? $" (el reclamo pagó USD {Usd(m)})" : "")}"
        : r.Anulada ? "ANULADA: no está pagada"
        : "presentada SIN PAGO";

    /// <summary>Qué significa que esté pagada en otro sobre: antes (posible doble cobro o reconsideración) o después (el
    /// reingreso de este sobre ya se pagó: aquí no se paga otra vez).</summary>
    private static string QueSignifica(FacturaEnReclamo r, string? sobreActual) => Orden(r.Sobre, sobreActual) switch
    {
        -1 => " Se pagó ANTES, en un sobre anterior: si este sobre pide lo mismo, es un doble cobro; si pide solo lo que no se cubrió entonces, es una reconsideración.",
        1 => " Se pagó DESPUÉS, en un sobre posterior (el reingreso de este sobre): ya está pagada por ahí y aquí no se paga otra vez; no es que este sobre la cobre dos veces.",
        _ => " Si es la misma atención, no se paga otra vez."
    };

    /// <summary>El bloque para el dictamen. Null si el sobre no tiene facturas que buscar.</summary>
    public static string? TextoParaModelo(IReadOnlyList<FacturaComprobada>? facturas, string? sobreActual = null)
    {
        if (facturas == null || facturas.Count == 0) return null;
        var sb = new StringBuilder();
        sb.AppendLine("## La misma factura en OTROS reclamos de Armonix (consulta directa: por la clave de acceso, y por número de factura + RUC; es lo que dice si una factura YA SE PAGÓ)");
        foreach (var f in facturas)
        {
            var quien = $"- Factura {f.Numero}{(f.Ruc != null ? $" (RUC {f.Ruc})" : "")}{(f.PorClave ? "" : " [sin clave legible: buscada por número y RUC]")}";
            if (!f.SePudoComprobar) { sb.AppendLine($"{quien}: no se pudo comprobar en Armonix."); continue; }
            var mismas = f.Otros.Where(o => o.Coincidencia == "MISMA").ToList();
            var posibles = f.Otros.Where(o => o.Coincidencia != "MISMA").ToList();
            if (mismas.Count == 0 && posibles.Count == 0) { sb.AppendLine($"{quien}: no consta en ningún otro reclamo."); continue; }
            foreach (var r in mismas)
                sb.AppendLine($"{quien}: está en {Reclamo(r)}, {Estado(r)}." + (PagadaConDinero(r) ? QueSignifica(r, sobreActual)
                    : r.YaPagado ? " No es un doble pago de dinero; si se abonó al deducible, no se vuelve a abonar."
                    : " Es un reingreso o una presentación repetida: NO está pagada."));
            foreach (var r in posibles)
                sb.AppendLine($"{quien}: POSIBLE: el mismo número del mismo prestador está en {Reclamo(r)}"
                              + (f.PorClave ? ", guardado sin clave o con otra clave (puede ser una reimpresión, o el documento del sobre no tiene valor tributario)" : "")
                              + $"; ese reclamo está {(PagadaConDinero(r) ? "pagado" : r.YaPagado ? "liquidado en USD 0,00" : r.Anulada ? "anulado" : "sin pago")}."
                              + (PagadaConDinero(r) ? QueSignifica(r, sobreActual) : "")
                              + " Sin la clave no es seguro que sea la misma factura: pide verificarlo.");
        }
        sb.AppendLine("- REGLA: solo afirma que una factura ya fue pagada, o que hay un doble pago, si aquí figura PAGADA (y como «posible» si es POSIBLE). Que "
                      + "el mismo documento aparezca en sobres anteriores del paciente NO prueba que se pagó: si aquí está sin pago, anulada o en ningún otro "
                      + "reclamo, es un reingreso (por ejemplo, de una devolución) y se audita como cualquier gasto. Si una factura no se pudo comprobar, "
                      + "no afirmes un doble pago: si lo sospechas, pide verificarlo.");
        return sb.ToString().TrimEnd();
    }
}
