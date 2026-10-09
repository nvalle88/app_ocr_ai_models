using app_ocr_ai_models.Areas.Studio.Models;
using Xunit;

namespace app_ocr_ai_models.Tests;

// =============================================================================
// «Auditando el caso»: con qué datos consultó el modelo cada tool, legibles. Antes salía
// «numeroFactura=002-006-000031344, claveAcceso=2609202601099245440700…, contratoActual=4017032».
// =============================================================================
public class DatosDeConsultaTests
{
    [Fact]
    public void La_factura_ya_pagada_se_lee_con_etiquetas_y_la_clave_de_acceso_dice_de_quien_y_de_que_dia()
    {
        var datos = DatosDeConsulta.ParaPantalla(new Dictionary<string, object?>
        {
            ["numeroFactura"] = "002-006-000031344",
            ["claveAcceso"] = "2609202601099245440700120020060000313440003134411",
            ["contratoActual"] = "4017032",
        });
        Assert.Equal(new[] { "Factura", "Clave de acceso", "Contrato" }, datos.Select(d => d.Etiqueta));
        Assert.Equal("002-006-000031344", datos[0].Valor);
        Assert.Equal("RUC 0992454407001 del 26/09/2026", datos[1].Valor);
        Assert.Equal("2609202601099245440700120020060000313440003134411", datos[1].Completo);   // entera, al pasar el mouse
        Assert.Equal("4017032", datos[2].Valor);
    }

    [Fact]
    public void Sin_vacios_ni_paginacion_ni_repetidos_y_como_mucho_cuatro()
    {
        var datos = DatosDeConsulta.ParaPantalla(new Dictionary<string, object?>
        {
            ["numeroPagina"] = "1", ["caseCodeExcluir"] = "600b04c5-9d88-4703-8201-639b3fcee88f",
            ["cedula"] = "", ["contrato"] = "4017032", ["numeroContrato"] = "4017032",   // el mismo dato por dos nombres
            ["codigoPlan"] = "ESEN-S", ["versionPlan"] = "33", ["region"] = "Costa", ["nivel"] = "3",
        });
        Assert.Equal(new[] { "Contrato", "Plan", "Versión del plan", "Región" }, datos.Select(d => d.Etiqueta));
        Assert.Equal(DatosDeConsulta.Maximo, datos.Count);
    }

    [Fact]
    public void Fechas_montos_si_no_listas_y_un_parametro_nuevo_sin_etiqueta()
    {
        var datos = DatosDeConsulta.ParaPantalla(new Dictionary<string, object?>
        {
            ["fechaDesde"] = "2026-01-15",
            ["valorTotal"] = 1234.5,
            ["esAccidente"] = true,
            ["codigoBeneficioExtra"] = "A010",
        });
        Assert.Equal("15/01/2026", datos[0].Valor);
        Assert.Equal("US$ 1.234,50", datos[1].Valor);
        Assert.Equal(("Accidente", "sí"), (datos[2].Etiqueta, datos[2].Valor));
        Assert.Equal("Codigo beneficio extra", datos[3].Etiqueta);

        var lista = Assert.Single(DatosDeConsulta.ParaPantalla(new Dictionary<string, object?> { ["identificaciones"] = "[\"0911002475\",\"0922334455\"]" }));
        Assert.Equal(("Cédulas", "0911002475, 0922334455"), (lista.Etiqueta, lista.Valor));
    }

    [Fact]
    public void Las_consultas_predefinidas_muestran_sus_parametros_de_adentro_y_lo_largo_va_resumido()
    {
        var datos = DatosDeConsulta.ParaPantalla(new Dictionary<string, object?>
        {
            ["queryName"] = "sobres_cliente",
            ["params"] = "{\"cedula\":\"0911002475\",\"desde\":\"2026-01-01\"}",
        });
        Assert.Equal(new[] { ("Cédula", "0911002475"), ("Desde", "01/01/2026") }, datos.Select(d => (d.Etiqueta, d.Valor)));

        var largo = Assert.Single(DatosDeConsulta.ParaPantalla(new Dictionary<string, object?>
            { ["texto"] = "carencia para maternidad y parto normal en planes individuales" }));
        Assert.EndsWith("…", largo.Valor);
        Assert.True(largo.Valor.Length <= 40);
        Assert.Equal("carencia para maternidad y parto normal en planes individuales", largo.Completo);
    }
}
