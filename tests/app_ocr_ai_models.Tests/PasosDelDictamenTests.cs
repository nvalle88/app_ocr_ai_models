using app_ocr_ai_models.Areas.Studio.Models;
using app_tramites.Services.Ai.Tools;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// «Auditando el caso»: cada consulta del modelo va bajo SU tema. El 9-oct-2026 ACESS salió bajo «Cruzando historial
// y posibles alertas de fraude» (no tenía tema y se quedó en el último), y marcada como fallida aunque respondió bien.
// =============================================================================
public class PasosDelDictamenTests
{
    [Theory]
    [InlineData("verificar_titulos_acess", PasosDelDictamen.Prestador)]
    [InlineData("resolver_convenio_por_ruc", PasosDelDictamen.Prestador)]
    [InlineData("factura_ya_pagada_bd", PasosDelDictamen.Facturas)]
    [InlineData("buscar_medicina_catalogo_cf", PasosDelDictamen.Medicinas)]
    [InlineData("anexo_por_plan", PasosDelDictamen.Cobertura)]
    [InlineData("anexo_carencias", PasosDelDictamen.Condiciones)]
    [InlineData("consultar_preexistencias_por_cedula", PasosDelDictamen.Condiciones)]
    [InlineData("consultar_detalle_sobre_bd", PasosDelDictamen.Historial)]
    [InlineData("verificar_algo_nuevo_en_el_sri", PasosDelDictamen.Prestador)]   // una tool nueva cae por su nombre
    [InlineData("tool_desconocida", -1)]                                          // si no, va en el tema en curso
    public void Cada_tool_va_bajo_su_tema(string tool, int paso) => Assert.Equal(paso, PasosDelDictamen.DeLaTool(tool).Paso);

    [Fact]
    public void Las_frases_son_para_el_auditor_y_lo_desconocido_no_queda_en_blanco()
    {
        Assert.Equal("Verificando los títulos del profesional en ACESS", PasosDelDictamen.DeLaTool("verificar_titulos_acess").Frase);
        Assert.Equal("Consultando tool desconocida", PasosDelDictamen.DeLaTool("tool_desconocida").Frase);
    }

    [Fact]
    public void Sin_preexistencias_no_es_un_fallo_sino_sin_resultados()
    {
        Assert.Equal("sin resultados", PasosDelDictamen.NotaDelError(
            "{\"error\":\"[T5] La tool 'consultar_preexistencias_por_cedula' respondió con error. Detalle: {\\\"Estado\\\":\\\"Error\\\",\\\"Mensajes\\\":[\\\"No existen resultados de búsqueda.\\\"]}\"}"));
        Assert.Null(PasosDelDictamen.NotaDelError("{\"error\":\"HttpRequestException\",\"message\":\"timeout\"}"));
    }

    [Fact]
    public void Una_verificacion_buena_no_es_error_aunque_cada_fuente_traiga_error_null()
    {
        // La respuesta real de ACESS del 9-oct-2026, recortada.
        const string buena = "{\"ruc\":\"1309769188001\",\"nombre\":\"Rivadeneira Murillo Sheyla Raquel\",\"personaNatural\":true," +
                             "\"fuentes\":[{\"fuente\":\"ACESS\",\"estado\":\"ok\",\"resumen\":\"títulos registrados: endocrinologia, medico/a\",\"error\":null}],\"alertas\":[]}";
        Assert.False(InternalApiToolExecutor.EsErrorDeVerificacion(buena));
        Assert.True(InternalApiToolExecutor.EsErrorDeVerificacion("{\"error\":\"RucInvalido\",\"message\":\"Hace falta un RUC de 13 dígitos\"}"));
        Assert.True(InternalApiToolExecutor.EsErrorDeVerificacion("no es json"));
    }
}
