using System.Text.RegularExpressions;
using app_ocr_ai_models.Services.TipoReembolso;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Cada tipo dice hasta dónde llega (TipoReembolsoCategoria): si está activo, si decide con lo leído en los documentos,
// el acierto mínimo de sus reglas aprendidas y si la IA lo puede decir. Las listas por tipo (DX, PRODUCTO, FRASE que
// decide) votan como una regla más. Los sobres van de 5.000 sin «Atención hospitalaria»: dentro de la zona, bajo el
// monto alto, así que deciden las reglas y los votos.
// =============================================================================
public class TipoReembolsoEmbudoPorTipoTests
{
    private static readonly string[] Codigos = { "AMBULATORIO", "HOSPITALARIO", "HOSPITAL_DIA", "HH", "MIXTO", "ONCO" };

    private static ConfiguracionTipoReembolso Cfg(bool documentos = false, decimal precision = 0.80m, string? apagado = null,
                                                  params (string Senal, string Cat, decimal Lo)[] reglas)
    {
        var c = new ConfiguracionTipoReembolso
        {
            DxHH = new() { "H25", "J34" }, DxParto = new() { "O82" }, DxCancerPrefijos = new() { "C" },
            ProductosOnco = new(StringComparer.OrdinalIgnoreCase) { "ONC" },
            NombreCategoria = Codigos.ToDictionary(x => x, x => x),
        };
        foreach (var k in Codigos.Where(k => k != apagado))
            c.Tipos[k] = new ConfiguracionTipoReembolso.TipoEmbudo(k, k, documentos, false, 0.75m, precision, null);
        c.Frases.Add(("epicrisis", new Regex("epicrisis")));
        var id = 1;
        foreach (var (s, cat, lo) in reglas)
            c.Reglas.Add(new ConfiguracionTipoReembolso.ReglaSenal(id++, s, s.Split(" & "), cat, lo, lo + 0.05m));
        return c;
    }

    private static DatosSobreTipo Sobre(string[]? dx = null, string? producto = null, params string[] textos) => new()
    {
        NumeroSobre = "NA-1", FechaSobre = new DateTime(2026, 11, 10), Valor = 5000,
        Categorias = new(), Diagnosticos = new(dx ?? Array.Empty<string>()), Producto = producto,
        Documentos = textos.Select((t, i) => ($"doc{i}", t)).ToList(),
    };

    [Fact]
    public void Un_tipo_apagado_no_lo_decide_ninguna_regla()
    {
        var regla = ("dx J34", "HH", 0.9m);
        Assert.Equal("HH", MotorTipoReembolso.Evaluar(Sobre(dx: new[] { "J34" }), Cfg(reglas: regla)).Categoria);
        Assert.Null(MotorTipoReembolso.Evaluar(Sobre(dx: new[] { "J34" }), Cfg(apagado: "HH", reglas: regla)).Categoria);
    }

    [Fact]
    public void Una_regla_que_lee_el_documento_solo_cuenta_si_su_tipo_decide_con_documentos()
    {
        var regla = ("texto «epicrisis»", "HOSPITALARIO", 0.9m);
        Assert.Null(MotorTipoReembolso.Evaluar(Sobre(null, null, "EPICRISIS del paciente"), Cfg(documentos: false, reglas: regla)).Categoria);
        Assert.Equal("HOSPITALARIO", MotorTipoReembolso.Evaluar(Sobre(null, null, "EPICRISIS del paciente"), Cfg(documentos: true, reglas: regla)).Categoria);
    }

    [Fact]
    public void Una_regla_aprendida_decide_solo_si_llega_al_acierto_que_pide_su_tipo()
    {
        var regla = ("dx Z38", "HOSPITALARIO", 0.82m);
        Assert.Equal("HOSPITALARIO", MotorTipoReembolso.Evaluar(Sobre(dx: new[] { "Z38" }), Cfg(precision: 0.80m, reglas: regla)).Categoria);
        Assert.Null(MotorTipoReembolso.Evaluar(Sobre(dx: new[] { "Z38" }), Cfg(precision: 0.90m, reglas: regla)).Categoria);
    }

    [Fact]
    public void Un_diagnostico_de_la_lista_del_tipo_vota_por_su_codigo_o_por_su_inicio()
    {
        var c = Cfg();
        c.Votos.Add(new ConfiguracionTipoReembolso.VotoLista(1, "DX", "Z38", "Z38", "HOSPITALARIO"));
        c.Votos.Add(new ConfiguracionTipoReembolso.VotoLista(2, "DX", "S0", "S0", "AMBULATORIO"));
        Assert.Equal("HOSPITALARIO", MotorTipoReembolso.Evaluar(Sobre(dx: new[] { "Z38" }), c).Categoria);
        Assert.Equal("AMBULATORIO", MotorTipoReembolso.Evaluar(Sobre(dx: new[] { "S01" }), c).Categoria);
        // Dos votos que no coinciden: no decide nadie.
        Assert.Null(MotorTipoReembolso.Evaluar(Sobre(dx: new[] { "Z38", "S01" }), c).Categoria);
    }

    [Fact]
    public void Una_frase_que_decide_sola_vota_solo_con_documentos()
    {
        var sin = Cfg(documentos: false);
        var con = Cfg(documentos: true);
        foreach (var c in new[] { sin, con })
            c.Votos.Add(new ConfiguracionTipoReembolso.VotoLista(3, "FRASE", "epicrisis", "epicrisis", "HOSPITALARIO"));
        Assert.Null(MotorTipoReembolso.Evaluar(Sobre(null, null, "epicrisis"), sin).Categoria);
        Assert.Equal("HOSPITALARIO", MotorTipoReembolso.Evaluar(Sobre(null, null, "epicrisis"), con).Categoria);
    }

    [Fact]
    public void La_IA_solo_puede_responder_un_tipo_que_decide_con_IA()
    {
        var permitidos = new List<ConfiguracionTipoReembolso.TipoEmbudo>
        {
            new("HOSPITAL_DIA", "Hospital del día", false, true, 0.75m, 0.8m, "Ingreso y alta el mismo día."),
        };
        Assert.Equal(IaTipoReembolso.Ninguna, IaTipoReembolso.Interpretar("{\"categoria\":\"HOSPITALARIO\",\"confianza\":0.9}", permitidos)!.Categoria);
        Assert.Equal("HOSPITAL_DIA", IaTipoReembolso.Interpretar("{\"categoria\":\"Hospital del día\",\"confianza\":0.9}", permitidos)!.Categoria);
        var prompt = IaTipoReembolso.Prompt(null, permitidos);
        Assert.Contains("HOSPITAL_DIA: Ingreso y alta el mismo día.", prompt);
        Assert.DoesNotContain("HOSPITALARIO:", prompt);
    }
}
