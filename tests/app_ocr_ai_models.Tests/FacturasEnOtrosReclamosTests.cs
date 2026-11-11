using app_ocr_ai_models.Services.Auditoria;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// El dictamen afirmaba «ya fue pagada» solo porque el documento estaba en un sobre anterior (reporte de Janina por Freda,
// 11-nov-2026). Medido: de 19 dictámenes que afirmaban un pago con el número de factura, 6 no tenían pago en Armonix.
// Ahora cada factura del sobre se busca en Armonix por su clave y por número + RUC, y el dictamen recibe lo que hay.
// =============================================================================
public class FacturasEnOtrosReclamosTests
{
    // Clave real de una factura (NA-2957424): 03/08/2026 · factura · RUC 1790710319001 · serie 773-003 · secuencial 60428.
    private const string Clave = "0308202601179071031900127730030000604285658032319";

    [Fact]
    public void La_clave_dice_el_numero_y_el_ruc_y_se_valida_con_su_digito_verificador()
    {
        Assert.Equal("773-003-000060428", FacturasEnOtrosReclamos.NumeroDeLaClave(Clave));
        Assert.Equal("1790710319001", FacturasEnOtrosReclamos.RucDeLaClave(Clave));
        Assert.True(FacturasEnOtrosReclamos.EsClaveDeFactura(Clave));
        Assert.True(FacturasEnOtrosReclamos.DigitoVerificadorOk(Clave));
        Assert.False(FacturasEnOtrosReclamos.DigitoVerificadorOk(Clave[..48] + "0"));   // un dígito mal leído
        Assert.False(FacturasEnOtrosReclamos.EsClaveDeFactura(Clave[..8] + "04" + Clave[10..]));   // nota de crédito, no factura
    }

    [Fact]
    public void Del_texto_sale_la_clave_aunque_venga_cortada_si_su_verificador_cuadra()
    {
        var cortada = string.Join(" ", Enumerable.Range(0, 7).Select(i => Clave.Substring(i * 7, 7)));
        Assert.Equal(new[] { Clave }, FacturasEnOtrosReclamos.DelTexto($"AUTORIZACIÓN\n{cortada}\nGracias").Select(f => f.Clave));
        // Cortada y con un dígito mal: no se toma como clave (podría ser cualquier tira de números).
        var mala = string.Join(" ", Enumerable.Range(0, 7).Select(i => (Clave[..48] + "0").Substring(i * 7, 7)));
        Assert.DoesNotContain(FacturasEnOtrosReclamos.DelTexto(mala), f => f.PorClave);
        // Seguida, se toma aunque el verificador no cuadre: si un dígito está mal, la búsqueda por número + RUC la encuentra igual.
        Assert.Single(FacturasEnOtrosReclamos.DelTexto("Clave " + Clave[..48] + "0"), f => f.PorClave);
    }

    [Fact]
    public void Sin_clave_se_busca_por_numero_de_factura_y_RUC()
    {
        var f = FacturasEnOtrosReclamos.DelTexto("FARMACIA X  R.U.C.: 1790710319001\nFACTURA No. 001-104-000003454\nTotal 20,00");
        var una = Assert.Single(f);
        Assert.Null(una.Clave);
        Assert.Equal(("001-104-000003454", "1790710319001"), (una.Numero, una.Ruc));
        Assert.Empty(FacturasEnOtrosReclamos.DelTexto("Recibo sin número ni RUC"));
    }

    [Fact]
    public void Al_juntar_el_sobre_queda_una_factura_por_numero_y_RUC_con_su_clave_si_alguna_la_trae()
    {
        var unidas = FacturasEnOtrosReclamos.Unir(new[]
        {
            new FacturaParaBuscar(null, "773-003-000060428", "1790710319001"),
            new FacturaParaBuscar(Clave, "773-003-000060428", "1790710319001"),
            new FacturaParaBuscar(null, "001-104-000003454", "1790710319001"),
        });
        Assert.Equal(2, unidas.Count);
        Assert.Equal(Clave, unidas.Single(u => u.Numero == "773-003-000060428").Clave);
    }

    // El cajón dice en qué documento del sobre se leyó: la clave de la clasificación no lo sabe, el texto del documento sí.
    [Fact]
    public void Al_juntar_conserva_el_documento_donde_se_leyo()
    {
        var u = Assert.Single(FacturasEnOtrosReclamos.Unir(new[]
        {
            new FacturaParaBuscar(Clave, "773-003-000060428", "1790710319001"),
            new FacturaParaBuscar(null, "773-003-000060428", "1790710319001") { DataFileId = 77, Documento = "factura.pdf" },
        }));
        Assert.Equal((Clave, 77, "factura.pdf"), (u.Clave, u.DataFileId, u.Documento));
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
            new FacturaComprobada("001-001-000000008", "1790000000001", true, new[] { R("POSIBLE", false) }, PorClave: false),
        }, "NA-3000000")!;
        Assert.Contains("Factura 001-001-000000001 (RUC 1790000000001): está en el reclamo 2133945662 (sobre NA-2974250), PAGADA el 05/10/2026 (el reclamo pagó USD 123.61)", t);
        Assert.Contains("Factura 001-001-000000002 (RUC 1790000000001): está en el reclamo 2133945662 (sobre NA-2974250), presentada SIN PAGO. Es un reingreso", t);
        Assert.Contains("ANULADA: no está pagada", t);
        Assert.Contains("Factura 001-001-000000004 (RUC 1790000000001): no consta en ningún otro reclamo.", t);
        Assert.Contains("Factura 001-001-000000005 (RUC 1790000000001): POSIBLE: el mismo número del mismo prestador está en el reclamo 2133945662 (sobre NA-2974250), guardado sin clave o con otra clave (puede ser una reimpresión, o el documento del sobre no tiene valor tributario); ese reclamo está pagado.", t);
        Assert.Contains("Factura 001-001-000000006: no se pudo comprobar en Armonix.", t);
        Assert.Contains("liquidada en USD 0,00 el 05/10/2026: no se pagó dinero", t);
        Assert.Contains("Factura 001-001-000000008 (RUC 1790000000001) [sin clave legible: buscada por número y RUC]: POSIBLE", t);
        Assert.Contains("solo afirma que una factura ya fue pagada, o que hay un doble pago, si aquí figura PAGADA", t);
    }

    // De 77 facturas pagadas en otro sobre, 45 se pagaron en un sobre POSTERIOR (el reingreso de una devolución): decir
    // «este sobre la vuelve a cobrar» habría sido falso.
    [Fact]
    public void Distingue_si_se_pago_antes_o_despues_de_este_sobre()
    {
        var antes = FacturasEnOtrosReclamos.TextoParaModelo(new[] { new FacturaComprobada("001-001-000000001", null, true, new[] { R("MISMA", true, sobre: "00002974250") }) }, "NA-3000000")!;
        Assert.Contains("Se pagó ANTES, en un sobre anterior: si este sobre pide lo mismo, es un doble cobro", antes);
        Assert.Contains("reconsideración", antes);
        var despues = FacturasEnOtrosReclamos.TextoParaModelo(new[] { new FacturaComprobada("001-001-000000001", null, true, new[] { R("MISMA", true, sobre: "NA-3012637") }) }, "NA-2999258")!;
        Assert.Contains("Se pagó DESPUÉS, en un sobre posterior", despues);
        Assert.DoesNotContain("es un doble cobro", despues);
        Assert.Equal(0, FacturasEnOtrosReclamos.Orden(null, "NA-1"));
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

    // «Validar facturas»: lo que escribe el auditor en «Buscar otra factura».
    [Theory]
    [InlineData(Clave, null, null, "773-003-000060428", true, null)]
    [InlineData(" 0308 2026 0117 9071 0319 0012 7730 0300 0060 4285 6580 3231 9 ", null, null, "773-003-000060428", true, null)]
    [InlineData("12345", null, null, null, false, "49 dígitos")]
    [InlineData("0308202601179071031900127730030000604285658032310", null, null, null, false, "último dígito")]
    [InlineData(null, "1-104-3454", null, null, false, "número de factura")]
    [InlineData(null, "001-104-000003454", "123", null, false, "RUC del prestador")]
    [InlineData(null, "001-104-000003454", "1790710319001", "001-104-000003454", false, null)]
    [InlineData(null, "001 - 104 - 3454567", "1790710319001", "001-104-003454567", false, null)]
    public void Lee_lo_que_escribe_el_auditor(string? clave, string? numero, string? ruc, string? esperado, bool porClave, string? error)
    {
        var (f, e) = FacturasEnOtrosReclamos.LeerIngreso(clave, numero, ruc);
        Assert.Equal(esperado, f?.Numero);
        if (f != null) Assert.Equal(porClave, f.PorClave);
        if (error == null) Assert.Null(e); else Assert.Contains(error, e);
    }

    [Fact]
    public void El_chip_dice_primero_lo_que_pide_atencion()
    {
        FacturaComprobada C(params FacturaEnReclamo[] o) => new("001-001-000000001", null, true, o);
        Assert.Equal("Facturas: no se leyó ninguna", FacturasEnOtrosReclamos.Resumir(Array.Empty<FacturaComprobada>(), "NA-3000000").Chip);
        Assert.Equal("Facturas: 2 revisadas · ninguna en otro reclamo", FacturasEnOtrosReclamos.Resumir(new[] { C(), C() }, "NA-3000000").Chip);
        var r = FacturasEnOtrosReclamos.Resumir(new[] { C(R("MISMA", true, sobre: "NA-2900000")), C(R("MISMA", true, sobre: "NA-3100000")), C(R("MISMA", false)) }, "NA-3000000");
        Assert.Equal((1, 1, 1, 3), (r.PagadasAntes, r.PagadasDespues, r.EnOtroSinPago, r.ConOtros));
        Assert.True(r.Alerta);
        Assert.Equal("Facturas: 1 pagada antes en otro sobre", r.Chip);
        Assert.Equal("Facturas: 1 pagada después (reingreso)", FacturasEnOtrosReclamos.Resumir(new[] { C(R("MISMA", true, sobre: "NA-3100000")) }, "NA-3000000").Chip);
        Assert.False(FacturasEnOtrosReclamos.Resumir(new[] { C(R("MISMA", true, sobre: "NA-3100000")) }, "NA-3000000").Alerta);
    }

    [Fact]
    public void Sin_facturas_no_hay_bloque() => Assert.Null(FacturasEnOtrosReclamos.TextoParaModelo(Array.Empty<FacturaComprobada>()));
}
