using app_ocr_ai_models.Services.TipoReembolso;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// Cada tipo dice hasta dónde llega (TipoReembolsoCategoria): si está activo y si la IA lo puede decir. Un tipo apagado
// no se elige aunque sus documentos lo confirmen (TipoReembolsoAnalisisPorTipoTests.Con_HH_apagado_queda_hospital_del_dia).
// =============================================================================
public class TipoReembolsoEmbudoPorTipoTests
{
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
