using app_ocr_ai_models.Services.TipoReembolso;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Confianza de cada regla. El % de una regla fija lo ponemos nosotros después de medirla (CONF_<regla>); la regla decide
// solo si llega a la confianza mínima de su tipo. Si no llega, el embudo sigue; si nada llega, va a revisión con la mejor
// como sugerencia. Cada regla deja su voto aunque otra haya decidido antes (así se mide sola, también la del OCR).
// =============================================================================
public class TipoReembolsoConfianzaTests
{
    private static ConfiguracionTipoReembolso Cfg(decimal minimo = 0.75m)
    {
        var c = new ConfiguracionTipoReembolso
        {
            DxHH = new() { "H25", "J34" }, DxParto = new() { "O82" },
            NombreCategoria = new() { ["AMBULATORIO"] = "Ambulatorio", ["HOSPITALARIO"] = "Hospitalario", ["HOSPITAL_DIA"] = "Hospital del día", ["HH"] = "HH" },
        };
        foreach (var k in c.NombreCategoria.Keys)
            c.Tipos[k] = new ConfiguracionTipoReembolso.TipoEmbudo(k, c.NombreCategoria[k], true, true, minimo, 0.8m, null);
        return c;
    }

    private static DatosSobreTipo Sobre(decimal valor, string[]? cats = null, string[]? dx = null, params string[] textos) => new()
    {
        NumeroSobre = "NA-1", FechaSobre = new DateTime(2026, 11, 10), Valor = valor,
        Categorias = new(cats ?? Array.Empty<string>()), Diagnosticos = new(dx ?? Array.Empty<string>()),
        Documentos = textos.Select((t, i) => ($"doc{i}", t)).ToList(),
    };

    private const string Noche = "Fecha de ingreso: 03/11/2026\nFecha de alta: 05/11/2026";
    private const string MismoDia = "Fecha de ingreso: 03/11/2026\nFecha de alta: 03/11/2026";

    [Fact]
    public void Sin_medir_decide_como_siempre_y_sin_porcentaje()
    {
        var r = MotorTipoReembolso.Evaluar(Sobre(200, new[] { "CON_MED" }), Cfg());
        Assert.Equal(("AMBULATORIO", ReglaFija.AmbMonto), (r.Categoria, r.Regla));
        Assert.Null(r.Confianza);
    }

    [Fact]
    public void Regla_medida_por_debajo_del_minimo_no_decide_y_queda_como_sugerencia()
    {
        var c = Cfg(); c.ConfianzaRegla[ReglaFija.AmbMonto] = 0.60m;
        var r = MotorTipoReembolso.Evaluar(Sobre(200, new[] { "CON_MED" }), c);
        Assert.Null(r.Categoria);
        Assert.Equal("5 revisión", r.Paso);
        Assert.Equal(("AMBULATORIO", 0.60m), (r.Sugerencia, r.Confianza));
        Assert.Contains("Sugiere Ambulatorio", r.Explicacion);
    }

    [Fact]
    public void Regla_medida_que_llega_decide_con_su_porcentaje()
    {
        var c = Cfg(); c.ConfianzaRegla[ReglaFija.AmbMonto] = 0.92m;
        var r = MotorTipoReembolso.Evaluar(Sobre(200, new[] { "CON_MED" }), c);
        Assert.Equal(("AMBULATORIO", 0.92m), (r.Categoria, r.Confianza));
    }

    [Fact]
    public void Si_una_regla_no_llega_decide_la_siguiente_del_embudo()
    {
        // Monto alto con 50 % no decide; las fechas del documento (sin medir) sí.
        var c = Cfg(); c.ConfianzaRegla[ReglaFija.MontoAlto] = 0.50m;
        var r = MotorTipoReembolso.Evaluar(Sobre(15000, new[] { "ATE_HOS" }, null, Noche), c);
        Assert.Equal(("HOSPITALARIO", ReglaFija.OcrIngresoAlta), (r.Categoria, r.Regla));
        Assert.Contains(r.Evidencia.Votos, v => v.Regla == ReglaFija.MontoAlto && !v.Decide);
    }

    [Fact]
    public void El_ocr_vota_aunque_otra_regla_haya_decidido_antes()
    {
        var r = MotorTipoReembolso.Evaluar(Sobre(200, new[] { "CON_MED" }, null, MismoDia), Cfg());
        Assert.Equal("AMBULATORIO", r.Categoria);
        var ocr = Assert.Single(r.Evidencia.Votos, v => v.Paso == "3 fechas OCR");
        Assert.Equal((ReglaFija.OcrMismoDia, "HOSPITAL_DIA"), (ocr.Regla, ocr.Tipo));
    }

    [Fact]
    public void Ocr_de_un_tipo_que_no_decide_con_documentos_vota_pero_no_decide()
    {
        var c = Cfg();
        c.Tipos["HOSPITALARIO"] = c.Tipos["HOSPITALARIO"] with { Documentos = false };
        var r = MotorTipoReembolso.Evaluar(Sobre(1500, new[] { "ATE_HOS" }, null, Noche), c);
        Assert.Null(r.Categoria);
        Assert.Equal("HOSPITALARIO", r.Sugerencia);
        Assert.Contains(r.Evidencia.Votos, v => v.Regla == ReglaFija.OcrIngresoAlta && v.NoDecide == "su tipo no decide con documentos");
    }

    [Fact]
    public void Atencion_hospitalaria_con_monto_bajo_no_es_ambulatorio()
    {
        var r = MotorTipoReembolso.Evaluar(Sobre(226.70m, new[] { "ATE_HOS" }), Cfg());
        Assert.NotEqual("AMBULATORIO", r.Categoria);
        Assert.DoesNotContain(r.Evidencia.Votos, v => v.Regla == ReglaFija.AmbMonto);
    }
}
