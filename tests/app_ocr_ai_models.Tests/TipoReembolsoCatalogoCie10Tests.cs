using app_ocr_ai_models.Services.TipoReembolso;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Las listas de diagnósticos de los tipos solo aceptan lo que está en el catálogo CIE-10 de Saludsa, y el nombre sale
// del catálogo: nadie puede guardar un diagnóstico inventado ni ponerle el nombre que quiera.
// =============================================================================
public class TipoReembolsoCatalogoCie10Tests
{
    [Fact]
    public void El_catalogo_viene_dentro_de_la_aplicacion()
    {
        Assert.True(CatalogoCie10.Todas.Count > 2000);
        Assert.All(CatalogoCie10.Todas, c => Assert.Matches("^[A-Z][0-9]{2}$", c.Codigo));
    }

    [Theory]
    [InlineData("O82", "PARTO UNICO POR CESAREA")]
    [InlineData("o82", "PARTO UNICO POR CESAREA")]
    [InlineData("O82.0", "PARTO UNICO POR CESAREA")]
    [InlineData("O80", "PARTO UNICO ESPONTANEO")]
    [InlineData("Z37", "PRODUCTO DEL PARTO")]
    public void El_nombre_sale_del_catalogo(string codigo, string nombre) =>
        Assert.Equal(nombre, CatalogoCie10.Nombre(codigo));

    [Theory]
    [InlineData("X99Z")]
    [InlineData("parto")]
    [InlineData("U99")]
    [InlineData("")]
    public void Lo_que_no_esta_en_el_catalogo_no_tiene_nombre(string valor) =>
        Assert.Null(CatalogoCie10.Nombre(valor));

    [Fact]
    public void Se_busca_por_nombre_sin_tildes()
    {
        var r = CatalogoCie10.Buscar("cesárea");
        Assert.Contains(r, c => c.Codigo == "O82");
    }

    [Fact]
    public void Se_busca_por_codigo()
    {
        var r = CatalogoCie10.Buscar("O8");
        Assert.Contains(r, c => c.Codigo == "O80");
        Assert.All(r, c => Assert.StartsWith("O8", c.Codigo));
    }

    [Fact]
    public void Un_inicio_dice_que_abarca()
    {
        Assert.Equal(("C00", "C97"), CatalogoCie10.Rango("C") is { } r ? (r.Desde, r.Hasta) : default);
        Assert.StartsWith("De C00 a C97", CatalogoCie10.Describir("C"));
        Assert.Null(CatalogoCie10.Describir("U9"));
    }
}
