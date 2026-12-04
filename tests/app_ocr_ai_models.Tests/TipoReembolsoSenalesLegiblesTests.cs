using System.Text.RegularExpressions;
using app_ocr_ai_models.Services.TipoReembolso;
using Xunit;

namespace app_ocr_ai_models.Tests;

/// <summary>Las reglas en palabras de negocio y, al revés, lo que arma una persona convertido a la señal del motor.</summary>
public class TipoReembolsoSenalesLegiblesTests
{
    [Theory]
    [InlineData("dx O82 & monto < 1000", "Diagnóstico O82 y monto menor a US$ 1.000")]
    [InlineData("texto «epicrisis» & dx Z37", "El documento dice «epicrisis» y diagnóstico Z37")]
    [InlineData("cliente marcó LAB_IMA & monto < 1000", "El cliente marcó «Imagen» y monto menor a US$ 1.000")]
    [InlineData("RUC 1791889789001 & monto >= 1500", "Factura emitida por el RUC 1791889789001 y monto desde US$ 1.500")]
    [InlineData("dx en lista HH", "Diagnóstico de la lista HH")]
    public void Regla_en_palabras(string senal, string esperado) => Assert.Equal(esperado, SenalesLegibles.Regla(senal));

    [Theory]
    [InlineData("dx", "j34", "dx J34")]
    [InlineData("monto<", "1000", "monto < 1000")]
    [InlineData("monto>=", "3000", "monto >= 3000")]
    [InlineData("cliente", "ATE_HOS", "cliente marcó ATE_HOS")]
    [InlineData("texto", "epicrisis", "texto «epicrisis»")]
    [InlineData("dxhh", null, "dx en lista HH")]
    public void Armar_da_la_senal_del_motor(string tipo, string? valor, string esperado) => Assert.Equal(esperado, SenalesLegibles.Armar(tipo, valor).Senal);

    [Theory]
    [InlineData("dx", "J3")]
    [InlineData("monto<", "1234")]      // solo los cortes que mide el motor
    [InlineData("ruc", "179188978")]
    [InlineData("cliente", "OTRA")]
    public void Armar_rechaza_valores_que_el_motor_no_entiende(string tipo, string valor)
    {
        var (s, e) = SenalesLegibles.Armar(tipo, valor);
        Assert.Null(s);
        Assert.False(string.IsNullOrEmpty(e));
    }

    [Fact]
    public void Frase_escrita_por_una_persona_se_busca_sin_tildes_y_sin_regex()
    {
        var (etiqueta, rx) = SenalesLegibles.Frase("  Día   Cama (UCI)");
        Assert.Equal("dia cama (uci)", etiqueta);
        var r = new Regex(rx);
        Assert.Matches(r, MotorTipoReembolso.Normalizar("cobro de DÍA cama (uci) 3"));
        Assert.DoesNotMatch(r, "dia cama uci");   // los paréntesis son texto, no un grupo
    }

    [Fact]
    public void Frase_guardada_se_muestra_legible()
    {
        Assert.Equal("hospitalizacion · hospitalizado · internacion", SenalesLegibles.FraseLegible("hospitalizacion|hospitalizado|internacion"));
        Assert.Equal("protocolo operatorio · quirurgico", SenalesLegibles.FraseLegible(@"protocolo\s+(?:operatorio|quirurgico)"));
    }
}
