using app_ocr_ai_models.Services.Atencion;
using Xunit;

namespace app_ocr_ai_models.Tests;

/// <summary>Atención al cliente: cómo se entiende lo que escribe el asesor (sin base).</summary>
public class BuscadorClientesTests
{
    [Theory]
    [InlineData("1712345678", "cedula", "1712345678", null)]
    [InlineData("0912345678", "cedula", "0912345678", "912345678")]
    [InlineData("912345678", "cedula", "0912345678", "912345678")]      // Armonix la guarda a veces sin el cero
    [InlineData(" 171 234-5678 ", "cedula", "1712345678", null)]
    [InlineData("1712345678001", "cedula", "1712345678", "1712345678001")] // un RUC: se busca su cédula
    public void Una_cedula_se_busca_con_y_sin_su_cero(string texto, string como, string doc, string? otra)
    {
        var i = BuscadorClientesService.Interpretar(texto);
        Assert.Equal(como, i.Como);
        Assert.Equal(doc, i.Documento);
        Assert.Equal(otra, i.Documento2);
    }

    [Theory]
    [InlineData("512185", 512185)]
    [InlineData("41873205", 41873205)]
    public void Un_numero_corto_es_un_contrato(string texto, int numero)
    {
        var i = BuscadorClientesService.Interpretar(texto);
        Assert.Equal("contrato", i.Como);
        Assert.Equal(numero, i.Contrato);
    }

    [Theory]
    [InlineData("NA-3011449", "NA-3011449")]
    [InlineData("na 3011449", "NA-3011449")]
    [InlineData("NA3011449", "NA-3011449")]
    public void Un_sobre_se_reconoce_con_o_sin_guion(string texto, string sobre)
    {
        var i = BuscadorClientesService.Interpretar(texto);
        Assert.Equal("sobre", i.Como);
        Assert.Equal(sobre, i.Sobre);
    }

    [Fact]
    public void Letras_y_numeros_juntos_son_un_pasaporte()
    {
        var i = BuscadorClientesService.Interpretar("ab123456");
        Assert.Equal("documento", i.Como);
        Assert.Equal("AB123456", i.Documento);
    }

    [Fact]
    public void Un_nombre_se_parte_en_palabras_sin_signos()
    {
        var i = BuscadorClientesService.Interpretar("  Paredes   Molina, Lucía ");
        Assert.Equal("nombre", i.Como);
        Assert.Equal(new[] { "Paredes", "Molina", "Lucía" }, i.Palabras);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Sin_texto_no_se_busca(string texto) => Assert.Equal("vacio", BuscadorClientesService.Interpretar(texto).Como);

    [Theory]
    [InlineData("ab")]
    [InlineData("a b")]
    public void Dos_letras_no_alcanzan(string texto) => Assert.Equal("corto", BuscadorClientesService.Interpretar(texto).Como);

    [Fact]
    public void La_llave_de_un_contrato_lleva_region_y_producto()
    {
        Assert.Equal("SIERRA|IND|4048913", BuscadorClientesService.Clave("Sierra", "ind", 4048913));
        Assert.NotEqual(BuscadorClientesService.Clave("Costa", "COR", 4048913), BuscadorClientesService.Clave("Sierra", "IND", 4048913));
    }
}
