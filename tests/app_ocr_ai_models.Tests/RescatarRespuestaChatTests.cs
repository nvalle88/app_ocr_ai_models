using app_ocr_ai_models.Areas.Studio.Controllers;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// «Pregúntale al caso»: cuando la salida del modelo se corta a mitad del JSON (un resumen largo), se rescata el texto que
// alcanzó a escribir. Antes se guardaba el JSON crudo y el auditor veía {"respuesta":"… \n …».
// =============================================================================
public class RescatarRespuestaChatTests
{
    [Fact]
    public void Una_respuesta_cortada_se_rescata_y_avisa()
    {
        var r = AuditoriaCasosController.RescatarRespuesta("{\"respuesta\":\"RESUMEN TÉCNICO\\n\\n1. IDENTIFICACIÓN\\n• Sobre: NA-2888327");
        Assert.NotNull(r);
        Assert.StartsWith("RESUMEN TÉCNICO\n\n1. IDENTIFICACIÓN", r);
        Assert.Contains("quedó incompleta", r);
    }

    [Fact]
    public void Las_comillas_y_unicode_escapados_se_leen()
    {
        var r = AuditoriaCasosController.RescatarRespuesta("{\"respuesta\":\"la \\\"HC\\\" de Semedic \\u00e9\", \"citas\": [");
        Assert.Equal("la \"HC\" de Semedic é", r);
    }

    [Fact]
    public void Sin_respuesta_no_hay_rescate() =>
        Assert.Null(AuditoriaCasosController.RescatarRespuesta("texto libre sin JSON"));
}
