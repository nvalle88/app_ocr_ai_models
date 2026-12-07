using System.Text.RegularExpressions;
using app_ocr_ai_models.Services.TipoReembolso;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Piezas del motor de tipo de reembolso que no deciden por sí solas: las fechas del documento, las señales (se escriben
// igual que en el análisis en Python) y la huella. Cómo se decide el tipo está en TipoReembolsoAnalisisPorTipoTests.
// =============================================================================
public class MotorTipoReembolsoTests
{
    private static ConfiguracionTipoReembolso Cfg()
    {
        var c = new ConfiguracionTipoReembolso
        {
            DxHH = new() { "H25", "H26", "J34" },
            DxParto = new() { "O82", "Z37", "O34" },
            DxCancerPrefijos = new() { "C", "D0" },
            ProductosOnco = new(StringComparer.OrdinalIgnoreCase) { "ONC" },
            NombreCategoria = new() { ["AMBULATORIO"] = "Ambulatorio", ["HOSPITALARIO"] = "Hospitalario", ["HOSPITAL_DIA"] = "Hospital del día", ["HH"] = "HH", ["MIXTO"] = "Mixto", ["ONCO"] = "Onco" },
        };
        c.Frases.Add(("epicrisis", new Regex("epicrisis")));
        c.Frases.Add(("neonato", new Regex(@"neonat|recien\s+nacido")));
        return c;
    }

    private static DatosSobreTipo Sobre(decimal valor, string[]? cats = null, string[]? dx = null, string? producto = null, params string[] textos) => new()
    {
        NumeroSobre = "NA-1", FechaSobre = new DateTime(2026, 11, 10), Valor = valor,
        Categorias = new(cats ?? Array.Empty<string>()), Diagnosticos = new(dx ?? Array.Empty<string>()), Producto = producto,
        Documentos = textos.Select((t, i) => ($"doc{i}", t)).ToList(),
    };

    [Fact]
    public void Varias_fechas_de_ingreso_toma_de_la_primera_a_la_ultima_alta()
    {
        // Un sobre trae varias «fecha de ingreso» (la de admisión y la de cada orden): no vale la diferencia más chica.
        var f = MotorTipoReembolso.Fechas(new[] { ("d", MotorTipoReembolso.Normalizar(
            "Fecha de ingreso 01/11/2026  Fecha de ingreso 03/11/2026  Fecha de alta 03/11/2026")) }, new DateTime(2026, 11, 10), 30);
        Assert.Equal(2, f.IngresoAlta);
    }

    [Fact]
    public void Las_senales_se_escriben_igual_que_en_el_analisis()
    {
        var s = MotorTipoReembolso.Senales(Sobre(750, new[] { "MED", "ATE_HOS" }, new[] { "J34" }, "COR"),
            new[] { ("d", MotorTipoReembolso.Normalizar("RUC: 1790011674001 EPICRISIS")) }, Cfg());
        Assert.Contains("valor <1000", s);
        Assert.Contains("categorías marcadas: ATE_HOS+MED", s);
        Assert.Contains("cliente marcó ATE_HOS", s);
        Assert.Contains("dx J34", s);
        Assert.Contains("dx en lista HH", s);
        Assert.Contains("producto COR", s);
        Assert.Contains("monto >= 500", s);
        Assert.Contains("monto < 1000", s);
        Assert.Contains("texto «epicrisis»", s);
        Assert.Contains("RUC 1790011674001", s);
    }

    [Fact]
    public void La_huella_cambia_si_cambian_los_datos_o_la_version_de_reglas()
    {
        var a = Sobre(900, new[] { "ATE_HOS" }, new[] { "J34" }, null, "texto");
        var h = MotorTipoReembolso.Huella(a, 1);
        Assert.Equal(h, MotorTipoReembolso.Huella(Sobre(900, new[] { "ATE_HOS" }, new[] { "J34" }, null, "texto"), 1));
        Assert.NotEqual(h, MotorTipoReembolso.Huella(a, 2));
        Assert.NotEqual(h, MotorTipoReembolso.Huella(Sobre(900, new[] { "ATE_HOS" }, new[] { "J34" }, null, "texto", "otro documento"), 1));
    }
}
