using System.Text.RegularExpressions;
using app_ocr_ai_models.Services.TipoReembolso;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Embudo de tipo de reembolso. Cada paso decide solo lo que le toca y en orden:
// Onco → Ambulatorio fuera de zona (con rescate de parto) → monto alto → señales → fechas del OCR → revisión.
// Los montos y listas son los de la semilla (TipoReembolso01_Tablas.sql).
// =============================================================================
public class MotorTipoReembolsoTests
{
    private static ConfiguracionTipoReembolso Cfg(params (string Senal, string Cat, decimal Lo)[] reglas)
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
        var id = 1;
        foreach (var (s, cat, lo) in reglas)
            c.Reglas.Add(new ConfiguracionTipoReembolso.ReglaSenal(id++, s, s.Split(" & "), cat, lo, lo + 0.05m));
        return c;
    }

    private static DatosSobreTipo Sobre(decimal valor, string[]? cats = null, string[]? dx = null, string? producto = null, params string[] textos) => new()
    {
        NumeroSobre = "NA-1", FechaSobre = new DateTime(2026, 11, 10), Valor = valor,
        Categorias = new(cats ?? Array.Empty<string>()), Diagnosticos = new(dx ?? Array.Empty<string>()), Producto = producto,
        Documentos = textos.Select((t, i) => ($"doc{i}", t)).ToList(),
    };

    [Fact]
    public void Onco_necesita_producto_onco_y_diagnostico_de_cancer()
    {
        Assert.Equal("ONCO", MotorTipoReembolso.Evaluar(Sobre(80, dx: new[] { "C50" }, producto: "ONC"), Cfg()).Categoria);
        // Cáncer sin OncoCare no es Onco (decidido 3-dic-2026): sigue el embudo y aquí cae en Ambulatorio por monto.
        Assert.Equal("AMBULATORIO", MotorTipoReembolso.Evaluar(Sobre(80, dx: new[] { "C50" }, producto: "IND"), Cfg()).Categoria);
    }

    [Fact]
    public void Fuera_de_zona_es_ambulatorio_salvo_parto()
    {
        var a = MotorTipoReembolso.Evaluar(Sobre(450, cats: new[] { "CON_MED" }), Cfg());
        Assert.Equal(("AMBULATORIO", "1 Ambulatorio"), (a.Categoria, a.Paso));
        // Si marcó «Atención hospitalaria», el monto bajo ya no lo vuelve Ambulatorio: sigue el embudo.
        Assert.NotEqual("1 Ambulatorio", MotorTipoReembolso.Evaluar(Sobre(226.70m, cats: new[] { "ATE_HOS" }), Cfg()).Paso);
        var p = MotorTipoReembolso.Evaluar(Sobre(200, dx: new[] { "Z37" }), Cfg());
        Assert.Equal(("HOSPITALARIO", "1 parto"), (p.Categoria, p.Paso));
        // Sin «Atención hospitalaria», 3.000 exactos todavía es ambulatorio; 3.000,01 ya entra a la zona.
        Assert.Equal("1 Ambulatorio", MotorTipoReembolso.Evaluar(Sobre(3000), Cfg()).Paso);
        Assert.NotEqual("1 Ambulatorio", MotorTipoReembolso.Evaluar(Sobre(3000.01m), Cfg()).Paso);
    }

    [Fact]
    public void Monto_alto_es_hospitalario()
    {
        var r = MotorTipoReembolso.Evaluar(Sobre(12000, cats: new[] { "ATE_HOS" }), Cfg());
        Assert.Equal(("HOSPITALARIO", "1b monto alto"), (r.Categoria, r.Paso));
    }

    [Fact]
    public void Una_regla_con_todas_sus_senales_decide()
    {
        var cfg = Cfg(("texto «neonato» & monto < 1000", "HOSPITALARIO", 0.92m));
        var r = MotorTipoReembolso.Evaluar(Sobre(800, new[] { "ATE_HOS" }, null, null, "Atención del RECIÉN NACIDO en sala"), cfg);
        Assert.Equal(("HOSPITALARIO", "2 señales"), (r.Categoria, r.Paso));
        Assert.Single(r.Evidencia.Reglas);
        // Con una sola de las dos señales no decide.
        var r2 = MotorTipoReembolso.Evaluar(Sobre(1500, new[] { "ATE_HOS" }, null, null, "recien nacido"), cfg);
        Assert.NotEqual("2 señales", r2.Paso);
    }

    [Fact]
    public void Reglas_que_se_contradicen_no_deciden()
    {
        var cfg = Cfg(("dx J34", "HH", 0.85m), ("texto «epicrisis»", "HOSPITALARIO", 0.83m));
        var r = MotorTipoReembolso.Evaluar(Sobre(900, new[] { "ATE_HOS" }, new[] { "J34" }, null, "EPICRISIS del paciente"), cfg);
        Assert.Null(r.Categoria);
        Assert.Equal("5 revisión", r.Paso);
        Assert.Contains("se contradicen", r.Explicacion);
    }

    [Fact]
    public void Regla_medida_bajo_el_umbral_vigente_no_cuenta()
    {
        var cfg = Cfg(("dx J34", "HH", 0.70m));
        Assert.NotEqual("2 señales", MotorTipoReembolso.Evaluar(Sobre(900, new[] { "ATE_HOS" }, new[] { "J34" }), cfg).Paso);
    }

    [Fact]
    public void Fechas_ingreso_y_alta_en_dias_distintos_es_hospitalario()
    {
        var r = MotorTipoReembolso.Evaluar(Sobre(1800, new[] { "ATE_HOS" }, null, null,
            "EPICRISIS\nFecha de ingreso: 03/11/2026 08:00\nFecha de alta: 05/11/2026 10:00"), Cfg());
        Assert.Equal(("HOSPITALARIO", "3 fechas OCR"), (r.Categoria, r.Paso));
        Assert.Equal(2, r.Evidencia.Fechas!.IngresoAlta);
    }

    [Fact]
    public void Ingreso_y_alta_el_mismo_dia_es_HH_o_hospital_del_dia_segun_el_diagnostico()
    {
        const string t = "Fecha de ingreso: 2026-11-04\nFecha de alta: 2026-11-04";
        Assert.Equal("HH", MotorTipoReembolso.Evaluar(Sobre(1200, new[] { "ATE_HOS" }, new[] { "H25" }, null, t), Cfg()).Categoria);
        Assert.Equal("HOSPITAL_DIA", MotorTipoReembolso.Evaluar(Sobre(1200, new[] { "ATE_HOS" }, new[] { "K80" }, null, t), Cfg()).Categoria);
    }

    [Fact]
    public void Varias_fechas_de_ingreso_toma_de_la_primera_a_la_ultima_alta()
    {
        // Un sobre trae varias «fecha de ingreso» (la de admisión y la de cada orden): no vale la diferencia más chica.
        var f = MotorTipoReembolso.Fechas(new[] { ("d", MotorTipoReembolso.Normalizar(
            "Fecha de ingreso 01/11/2026  Fecha de ingreso 03/11/2026  Fecha de alta 03/11/2026")) }, new DateTime(2026, 11, 10), 30);
        Assert.Equal(2, f.IngresoAlta);
    }

    [Fact]
    public void Sin_texto_ni_reglas_queda_para_revision()
    {
        var r = MotorTipoReembolso.Evaluar(Sobre(1500, new[] { "ATE_HOS" }), Cfg());
        Assert.Null(r.Categoria);
        Assert.Contains("no tiene texto OCR", r.Explicacion);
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
