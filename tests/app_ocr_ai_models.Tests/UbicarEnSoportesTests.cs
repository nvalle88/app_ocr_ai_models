using app_ocr_ai_models.Services.Documents;
using app_ocr_ai_models.Services.Prestadores;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// REQ-046y — El RUC y cada factura del detalle de prestadores llevan a su hoja del sobre, con el
// dato marcado. Caso real NA-2981594: cuatro facturas de cuatro emisores en un PDF de 23 hojas.
// =============================================================================
public class UbicarEnSoportesTests
{
    // fecha 05102026 · tipo 01 · RUC · ambiente 2 · serie 001040 · secuencial 000006396 · código · emisión · verificador
    private const string ClaveVozandes = "0510202601" + "1792758270001" + "2" + "001040" + "000006396" + "12345678" + "1" + "7";

    private static PaginaDoc Hoja(int doc, int pagina, string texto, string nombre = "NA-2981594-Sierra-IND-1.pdf") =>
        new() { DataFileId = doc, Nombre = nombre, Pagina = pagina, Norm = " " + CitasDocumentoService.Norm(texto) + " " };

    private static PrestadorVerificado Prestador(string ruc, params string[] facturas)
    {
        var p = new PrestadorVerificado { Ruc = ruc };
        foreach (var f in facturas) { p.Facturas.Add(f); p.Establecimientos.Add(f[..3]); }
        return p;
    }

    [Fact]
    public void Cada_factura_va_a_su_hoja_y_el_RUC_a_la_de_su_factura()
    {
        var hojas = new[]
        {
            Hoja(551, 1, "GASTROMUÑOZ S.A.S. RUC: 0993336017001 FACTURA No.001-005-000005171"),
            Hoja(551, 2, "LABORATORIO CLINICO ALCIVAR R.U.C. 0992570407001 FACTURA 006-101-000033091"),
            Hoja(551, 3, "Resumen: se adjuntan las facturas 001-005-000005171 y 006-101-000033091"),
        };
        var g = Prestador("0993336017001", "001-005-000005171");
        var a = Prestador("0992570407001", "006-101-000033091");
        UbicarEnSoportes.Ubicar(new[] { g, a }, hojas);

        Assert.Equal(1, g.FacturasEn["001-005-000005171"].Pagina);
        Assert.Equal("001 005 000005171", g.FacturasEn["001-005-000005171"].Evidencia);
        Assert.Equal(1, g.RucEn!.Pagina);
        Assert.Equal("0993336017001", g.RucEn.Evidencia);
        Assert.Equal(2, a.FacturasEn["006-101-000033091"].Pagina);   // la hoja 3 lo nombra, pero sin el RUC
        Assert.Equal(551, a.RucEn!.DataFileId);
        Assert.Equal(2, a.RucEn.Pagina);
    }

    [Fact]
    public void El_mismo_numero_de_otro_emisor_no_gana_a_la_hoja_con_el_RUC()
    {
        var hojas = new[]
        {
            Hoja(10, 1, "FARMACIA X RUC 0990858322001 FACTURA 001-001-000000843", "otro.pdf"),
            Hoja(11, 1, "CENTRO MEDICO RUC 1793216197001 FACTURA 001-001-000000843", "este.pdf"),
        };
        var p = Prestador("1793216197001", "001-001-000000843");
        UbicarEnSoportes.Ubicar(new[] { p }, hojas);
        Assert.Equal(11, p.FacturasEn["001-001-000000843"].DataFileId);
        Assert.Equal("este.pdf", p.FacturasEn["001-001-000000843"].Nombre);
    }

    [Fact]
    public void Sin_el_numero_ni_el_RUC_legibles_se_marca_la_clave_de_acceso()
    {
        var hojas = new[] { Hoja(20, 4, "HOSPITAL VOZANDES CLAVE DE ACCESO " + ClaveVozandes + " TOTAL 1.113,98") };
        var p = Prestador("1792758270001", "001-040-000006396");
        UbicarEnSoportes.Ubicar(new[] { p }, hojas);
        Assert.Equal(ClaveVozandes, p.FacturasEn["001-040-000006396"].Evidencia);
        Assert.Equal(4, p.RucEn!.Pagina);
        Assert.Equal(ClaveVozandes, p.RucEn.Evidencia);   // el RUC solo se lee dentro de la clave
    }

    [Fact]
    public void Lo_que_no_esta_en_ninguna_hoja_queda_sin_enlace()
    {
        var p = Prestador("1791984722001", "784-053-000125151");
        UbicarEnSoportes.Ubicar(new[] { p }, new[] { Hoja(30, 1, "RECETA MEDICA PARACETAMOL 500 MG") });
        Assert.Empty(p.FacturasEn);
        Assert.Null(p.RucEn);
    }

    [Fact]
    public void La_alerta_del_establecimiento_lleva_a_esa_factura()
    {
        var hojas = new[]
        {
            Hoja(40, 1, "RUC 1792758270001 FACTURA 001-040-000006396"),
            Hoja(40, 2, "RUC 1792758270001 FACTURA 003-002-000000777"),
        };
        var p = Prestador("1792758270001", "001-040-000006396", "003-002-000000777");
        p.Alertas.Add(new AlertaPrestador { Fuente = FuentesPrestador.SriEstablecimientos, Tono = "bad", Texto = "cerrado", Establecimiento = "003" });
        p.Alertas.Add(new AlertaPrestador { Fuente = FuentesPrestador.Sri, Texto = "la factura dice", DeLaFactura = true });
        p.Alertas.Add(new AlertaPrestador { Fuente = FuentesPrestador.Sri, Texto = "fantasma" });
        UbicarEnSoportes.Ubicar(new[] { p }, hojas);
        Assert.Equal(2, p.DondeVer(p.Alertas[0])!.Pagina);
        Assert.Equal(1, p.DondeVer(p.Alertas[1])!.Pagina);
        Assert.Null(p.DondeVer(p.Alertas[2]));
    }
}
