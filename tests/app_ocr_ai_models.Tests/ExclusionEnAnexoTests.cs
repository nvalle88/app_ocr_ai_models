using app_ocr_ai_models.Areas.Studio.Models;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// La referencia de una exclusión abre el documento del que salió.
// =============================================================================
public class ExclusionEnAnexoTests
{
    private static readonly string?[] DelAnexo =
    {
        "Las Prestaciones de Salud no detalladas en el presente Anexo no tendrán cobertura",
        "Tratamientos estéticos",
    };

    [Fact]
    public void La_exclusion_especifica_del_producto_esta_en_el_anexo()
    {
        Assert.True(AnexoSeleccionadoVM.CitaEstaEn(DelAnexo,
            "Las Prestaciones de Salud no detalladas en el presente Anexo no tendrán cobertura",
            "Las Prestaciones de Salud no detalladas en el presente Anexo no tendrán cobertura."));
    }

    [Fact]
    public void Mayusculas_tildes_y_puntuacion_no_importan()
    {
        Assert.True(AnexoSeleccionadoVM.CitaEstaEn(DelAnexo, null,
            "las prestaciones de salud NO DETALLADAS en el presente anexo no tendran cobertura"));
    }

    [Fact]
    public void Una_exclusion_del_contrato_base_no_esta_en_el_anexo()
    {
        Assert.False(AnexoSeleccionadoVM.CitaEstaEn(DelAnexo,
            "Cirugía plástica o reconstructiva con fines estéticos, salvo la reparadora por accidente",
            null));
    }

    [Fact]
    public void Un_texto_corto_no_basta_para_afirmarlo()
    {
        Assert.False(AnexoSeleccionadoVM.CitaEstaEn(DelAnexo, "Anexo", "cobertura"));
    }
}
