using app_ocr_ai_models.Services.Auditoria;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// El dictamen afirmaba «ya fue pagada» solo porque el documento estaba en un sobre anterior (reporte de Janina por Freda,
// 11-nov-2026). Medido: de 19 dictámenes que afirmaban un pago con el número de factura, 6 no tenían pago en Armonix.
// Ahora recibe, factura por factura, lo que dice Armonix, y la regla de no afirmar un pago sin verlo aquí.
// =============================================================================
public class FacturasEnOtrosReclamosTests
{
    // Clave de 49 dígitos: fecha 11092026 · tipo 01 (factura) · RUC 1790000000001 · ambiente 2 · serie 001001 · secuencial 000008979 · …
    private const string Clave = "1109202601" + "1790000000001" + "2" + "001001" + "000008979" + "12345678" + "1" + "9";

    [Fact]
    public void La_clave_dice_el_numero_y_el_ruc_de_la_factura()
    {
        Assert.Equal(49, Clave.Length);
        Assert.Equal("001-001-000008979", FacturasEnOtrosReclamos.NumeroDeLaClave(Clave));
        Assert.Equal("1790000000001", FacturasEnOtrosReclamos.RucDeLaClave(Clave));
    }

    [Fact]
    public void Del_texto_salen_solo_claves_de_factura_sin_repetir()
    {
        var notaDeCredito = Clave.Substring(0, 8) + "04" + Clave.Substring(10);
        var texto = $"AUTORIZACIÓN {Clave}\nOtra vez {Clave}\nNota de crédito {notaDeCredito}\nTeléfono 0990376254 y un número largo {Clave}1";
        Assert.Equal(new[] { Clave }, FacturasEnOtrosReclamos.ClavesDelTexto(texto));
        Assert.Empty(FacturasEnOtrosReclamos.ClavesDelTexto(null));
    }

    private static FacturaEnReclamo R(string coincidencia, bool pagado, bool anulada = false, string? sobre = "NA-2974250") =>
        new(coincidencia, 2133945662, 0, sobre, pagado ? 10 : 3, pagado ? new DateTime(2026, 10, 5) : null, pagado ? 123.61m : null, pagado, anulada);

    [Fact]
    public void Dice_por_cada_factura_si_esta_pagada_sin_pago_anulada_o_en_ningun_otro_reclamo()
    {
        var t = FacturasEnOtrosReclamos.TextoParaModelo(new[]
        {
            new FacturaComprobada("001-001-000000001", "1790000000001", true, new[] { R("MISMA", true) }),
            new FacturaComprobada("001-001-000000002", "1790000000001", true, new[] { R("MISMA", false) }),
            new FacturaComprobada("001-001-000000003", "1790000000001", true, new[] { R("MISMA", false, anulada: true) }),
            new FacturaComprobada("001-001-000000004", "1790000000001", true, Array.Empty<FacturaEnReclamo>()),
            new FacturaComprobada("001-001-000000005", "1790000000001", true, new[] { R("POSIBLE", true) }),
            new FacturaComprobada("001-001-000000006", null, false, Array.Empty<FacturaEnReclamo>()),
            new FacturaComprobada("001-001-000000007", "1790000000001", true, new[] { R("MISMA", true) with { MontoPagado = 0m } }),
        })!;
        Assert.Contains("Factura 001-001-000000001 (RUC 1790000000001): está en el reclamo 2133945662 (sobre NA-2974250), PAGADA el 05/10/2026 (el reclamo pagó USD 123.61)", t);
        Assert.Contains("Factura 001-001-000000002 (RUC 1790000000001): está en el reclamo 2133945662 (sobre NA-2974250), presentada SIN PAGO. Es un reingreso", t);
        Assert.Contains("Factura 001-001-000000003 (RUC 1790000000001): está en el reclamo 2133945662 (sobre NA-2974250), ANULADA: no está pagada", t);
        Assert.Contains("Factura 001-001-000000004 (RUC 1790000000001): no consta en ningún otro reclamo.", t);
        Assert.Contains("Factura 001-001-000000005 (RUC 1790000000001): POSIBLE", t);
        Assert.Contains("ese reclamo está pagado. No es seguro", t);
        Assert.Contains("Factura 001-001-000000006: sin clave de acceso legible", t);
        // NA-3016373: el reclamo figura «pagado» pero pagó USD 0,00: no es un doble pago de dinero.
        Assert.Contains("Factura 001-001-000000007 (RUC 1790000000001): está en el reclamo 2133945662 (sobre NA-2974250), liquidada en USD 0,00 el 05/10/2026: no se pagó dinero", t);
        Assert.Contains("No es un doble pago de dinero", t);
        Assert.Contains("solo afirma que una factura ya fue pagada, o que hay un doble pago, si aquí figura PAGADA", t);
    }

    // Armonix guarda el sobre «00002991406»; Nexus, «NA-2991406». Sin normalizar, el reclamo del PROPIO sobre (ya liquidado)
    // salía como «otro reclamo, PAGADA»: justo el falso doble pago que se quería evitar.
    [Theory]
    [InlineData("00002991406", "2991406")]
    [InlineData("NA-2991406", "2991406")]
    [InlineData(" na-0002991406 ", "2991406")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void El_sobre_se_compara_por_sus_digitos(string? sobre, string? comparable)
    {
        Assert.Equal(comparable, FacturasEnOtrosReclamos.SobreComparable(sobre));
        Assert.Contains("(sobre NA-2991406)", FacturasEnOtrosReclamos.TextoParaModelo(new[] {
            new FacturaComprobada("001-001-000000001", null, true, new[] { R("MISMA", false, sobre: "00002991406") }) })!);
    }

    [Fact]
    public void Sin_facturas_no_hay_bloque() => Assert.Null(FacturasEnOtrosReclamos.TextoParaModelo(Array.Empty<FacturaComprobada>()));
}
